using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Core.Interfaces;
using TaiNgheVN.Core.Models;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Infrastructure.Repositories;
using TaiNgheVN.Infrastructure.Services;
using TaiNgheVN.Web.Controllers;
using TaiNgheVN.Web.Hubs;
using TaiNgheVN.Web.Models;
using TaiNgheVN.Web.Services;
using SignInResult = Microsoft.AspNetCore.Identity.SignInResult;

namespace TaiNgheVN.Tests;

/// <summary>
/// Regression tests for ISSUE-CART-002: signing out only cleared the auth cookie while the
/// browser-scoped Session (30-minute idle cookie) kept the previous user's coupon, session cart,
/// MoMo/idempotency keys and scratch state. The next user or guest on the same browser inherited
/// that state. Logout must wipe all user-scoped Session state without deleting the persisted DB
/// cart, and signing in as a different account on a still-live session must discard stale
/// state before merging/using it.
/// </summary>
public class AuditFix_ISSUE_CART_002_Tests
{
    private const string SessionCartKey = "ShoppingCart";
    private const string CouponCodeKey = "CouponCode";
    private const string CouponDiscountKey = "CouponDiscount";
    private const string CouponMaxDiscountKey = "CouponMaxDiscount";
    private const string UserPassword = "Test@123";
    private const int SeedProductId = 1;
    private const int SeedVariantId = 1;

    // ---------------------------------------------------------------------
    // Test infrastructure (real controllers + real EF migrations + fake ISession)
    // ---------------------------------------------------------------------

    private sealed class FakeWebHostEnvironment : IWebHostEnvironment
    {
        public FakeWebHostEnvironment(string environmentName) => EnvironmentName = environmentName;
        public string ApplicationName { get; set; } = "TaiNgheVN.Tests";
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = "";
        public string EnvironmentName { get; set; }
        public string ContentRootPath { get; set; } = "";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class DummyTempDataProvider : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }

    private sealed class FakeSession : ISession
    {
        private readonly Dictionary<string, byte[]> _store = new();
        public bool IsAvailable => true;
        public string Id => "test-session";
        public IEnumerable<string> Keys => _store.Keys;
        public void Clear() => _store.Clear();
        public Task CommitAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task LoadAsync(CancellationToken ct = default) => Task.CompletedTask;
        public void Remove(string key) => _store.Remove(key);
        public void Set(string key, byte[] value) => _store[key] = value;
        public bool TryGetValue(string key, out byte[] value) => _store.TryGetValue(key, out value!);
    }

    private sealed class SimpleUrlHelper : IUrlHelper
    {
        public ActionContext ActionContext { get; }
        public SimpleUrlHelper(ActionContext ctx) => ActionContext = ctx;

        public string? Action(UrlActionContext actionContext)
        {
            var qs = actionContext.Values is null
                ? ""
                : "?" + string.Join("&", actionContext.Values.GetType().GetProperties()
                    .Select(p => $"{p.Name}={Uri.EscapeDataString(p.GetValue(actionContext.Values)?.ToString() ?? "")}"));
            return $"/{actionContext.Controller ?? "Account"}/{actionContext.Action}{qs}";
        }

        public string Content(string? contentPath) => contentPath ?? "";
        public bool IsLocalUrl(string? url) => !string.IsNullOrEmpty(url) && url.StartsWith('/');
        public string? Link(string? routeName, object? values) => "/";
        public string? RouteUrl(UrlRouteContext routeContext) => "/";
    }

    private sealed class CapturingEmailSender : IEmailSender
    {
        public List<(string To, string Subject, string Body)> Sent { get; } = new();

        public Task SendEmailAsync(string toEmail, string subject, string htmlBody)
        {
            Sent.Add((toEmail, subject, htmlBody));
            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// Records cookie issuance/sign-out without mutating HttpContext.User, matching the real
    /// authentication service: signing in writes a cookie, while the request principal stays
    /// whatever AuthenticationMiddleware resolved at request start (SignInManager updates
    /// Context.User for the login request itself, which is what the cart merge relies on).
    /// </summary>
    private sealed class RecordingAuthenticationService : IAuthenticationService
    {
        public List<(string? Scheme, ClaimsPrincipal Principal, AuthenticationProperties? Properties)> SignInCalls { get; } = new();
        public List<string?> SignOutSchemes { get; } = new();
        public ClaimsPrincipal? TwoFactorUserIdPrincipal { get; set; }

        public Task<AuthenticateResult> AuthenticateAsync(HttpContext context, string? scheme)
        {
            if (scheme == IdentityConstants.TwoFactorUserIdScheme && TwoFactorUserIdPrincipal is not null)
            {
                return Task.FromResult(AuthenticateResult.Success(
                    new AuthenticationTicket(TwoFactorUserIdPrincipal, IdentityConstants.TwoFactorUserIdScheme)));
            }
            return Task.FromResult(AuthenticateResult.NoResult());
        }

        public Task ChallengeAsync(HttpContext context, string? scheme, AuthenticationProperties? properties)
            => Task.CompletedTask;

        public Task ForbidAsync(HttpContext context, string? scheme, AuthenticationProperties? properties)
            => Task.CompletedTask;

        public Task SignInAsync(HttpContext context, string? scheme, ClaimsPrincipal principal, AuthenticationProperties? properties)
        {
            SignInCalls.Add((scheme, principal, properties));
            return Task.CompletedTask;
        }

        public Task SignOutAsync(HttpContext context, string? scheme, AuthenticationProperties? properties)
        {
            SignOutSchemes.Add(scheme);
            return Task.CompletedTask;
        }
    }

    private sealed class TestSignInManager : SignInManager<AppUser>
    {
        public ExternalLoginInfo? ExternalLoginInfo { get; set; }
        public SignInResult AuthenticatorResult { get; set; } = SignInResult.Success;
        public int AuthenticatorCalls { get; private set; }
        public int RecoveryCalls { get; private set; }

        public TestSignInManager(
            UserManager<AppUser> userManager,
            IHttpContextAccessor contextAccessor,
            IUserClaimsPrincipalFactory<AppUser> claimsFactory,
            IOptions<IdentityOptions> optionsAccessor,
            ILogger<SignInManager<AppUser>> logger,
            IAuthenticationSchemeProvider schemes,
            IUserConfirmation<AppUser> confirmation)
            : base(userManager, contextAccessor, claimsFactory, optionsAccessor, logger, schemes, confirmation)
        {
        }

        public override Task<ExternalLoginInfo?> GetExternalLoginInfoAsync(string? expectedXsrf = null)
            => Task.FromResult(ExternalLoginInfo);

        public override async Task<SignInResult> TwoFactorAuthenticatorSignInAsync(
            string code, bool rememberMe, bool rememberMachine)
        {
            AuthenticatorCalls++;
            if (!AuthenticatorResult.Succeeded)
                return AuthenticatorResult;

            var user = await base.GetTwoFactorAuthenticationUserAsync();
            if (user is null)
                return SignInResult.Failed;

            await base.SignInAsync(user, rememberMe);
            return SignInResult.Success;
        }

        public override Task<SignInResult> TwoFactorRecoveryCodeSignInAsync(string recoveryCode)
        {
            RecoveryCalls++;
            return base.TwoFactorRecoveryCodeSignInAsync(recoveryCode);
        }
    }

    private sealed class NoopClientProxy : IClientProxy
    {
        public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class NoopHubClients : IHubClients
    {
        private static readonly NoopClientProxy Proxy = new();
        public IClientProxy All => Proxy;
        public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => Proxy;
        public IClientProxy Client(string connectionId) => Proxy;
        public IClientProxy Clients(IReadOnlyList<string> connectionIds) => Proxy;
        public IClientProxy Group(string groupName) => Proxy;
        public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => Proxy;
        public IClientProxy Groups(IReadOnlyList<string> groupNames) => Proxy;
        public IClientProxy User(string userId) => Proxy;
        public IClientProxy Users(IReadOnlyList<string> userIds) => Proxy;
    }

    private sealed class NoopGroupManager : IGroupManager
    {
        public Task AddToGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RemoveFromGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class NoopHubContext<THub> : IHubContext<THub> where THub : Hub
    {
        public IHubClients Clients { get; } = new NoopHubClients();
        public IGroupManager Groups { get; } = new NoopGroupManager();
    }

    private sealed class NoopPaymentGateway : IPaymentGateway
    {
        public Task<PaymentResult> ProcessPayment(Order order) => Task.FromResult(PaymentResult.Success("MOCK", "OK"));
    }

    private sealed class NoopMoMoPaymentService : IMoMoPaymentService
    {
        public Task<MoMoCreatePaymentResult> CreatePaymentAsync(
            Order order, string redirectUrl, string ipnUrl, CancellationToken cancellationToken = default)
            => Task.FromResult(MoMoCreatePaymentResult.Failure("not configured"));

        public Task<MoMoQueryPaymentResult> QueryPaymentAsync(string momoOrderId, CancellationToken cancellationToken = default)
            => Task.FromResult(MoMoQueryPaymentResult.FromResponse(1000, 0, 0, "not configured"));

        public bool VerifyCallbackSignature(MoMoCallbackPayload payload) => false;
        public bool TryParseOrderId(string? momoOrderId, out int orderId) { orderId = 0; return false; }
    }

    private sealed record DisposableEnv(
        SqliteConnection Connection,
        ServiceProvider Services,
        AppDbContext Db,
        RecordingAuthenticationService Auth) : IDisposable
    {
        public UserManager<AppUser> UserManager => Services.GetRequiredService<UserManager<AppUser>>();

        public void Dispose()
        {
            Db.Dispose();
            Services.Dispose();
            Connection.Dispose();
        }
    }

    private sealed record RequestHarness(
        DefaultHttpContext Http,
        DbCartService CartService,
        TestSignInManager SignInManager,
        AccountController Account,
        CartController Cart,
        CheckoutController Checkout);

    private static async Task<DisposableEnv> CreateEnvAsync()
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();

        var auth = new RecordingAuthenticationService();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<AppDbContext>(o => o.UseSqlite(connection));
        services.AddIdentity<AppUser, IdentityRole>(o =>
        {
            o.Password.RequireDigit = true;
            o.Password.RequireLowercase = true;
            o.Password.RequireUppercase = true;
            o.Password.RequireNonAlphanumeric = true;
            o.Password.RequiredLength = 6;
            o.User.RequireUniqueEmail = true;
            o.SignIn.RequireConfirmedEmail = false;
        })
        .AddEntityFrameworkStores<AppDbContext>()
        .AddDefaultTokenProviders();

        services.AddSingleton<IAuthenticationService>(auth);
        services.AddAuthentication();
        services.AddHttpContextAccessor();

        var sp = services.BuildServiceProvider();
        var db = sp.GetRequiredService<AppDbContext>();
        // DB-011 guard: always use the real EF migration pipeline, never EnsureCreated.
        await db.Database.MigrateAsync();
        var roleManager = sp.GetRequiredService<RoleManager<IdentityRole>>();
        Assert.True((await roleManager.CreateAsync(new IdentityRole("Customer"))).Succeeded);
        return new DisposableEnv(connection, sp, db, auth);
    }

    private static RequestHarness CreateRequest(DisposableEnv env, FakeSession session, ClaimsPrincipal? user = null)
    {
        var http = new DefaultHttpContext
        {
            Session = session,
            RequestServices = env.Services,
            User = user ?? new ClaimsPrincipal(new ClaimsIdentity())
        };
        http.Request.Scheme = "https";
        http.Request.Host = new HostString("tainghe.vn");

        var accessor = env.Services.GetRequiredService<IHttpContextAccessor>();
        accessor.HttpContext = http;

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Site:BaseUrl"] = "https://tainghe.vn",
                ["Identity:RequireConfirmedEmail"] = "false"
            })
            .Build();

        var userManager = env.UserManager;
        var signInManager = new TestSignInManager(
            userManager,
            accessor,
            env.Services.GetRequiredService<IUserClaimsPrincipalFactory<AppUser>>(),
            env.Services.GetRequiredService<IOptions<IdentityOptions>>(),
            NullLogger<SignInManager<AppUser>>.Instance,
            env.Services.GetRequiredService<IAuthenticationSchemeProvider>(),
            env.Services.GetRequiredService<IUserConfirmation<AppUser>>());

        var sender = new CapturingEmailSender();
        var cartService = new DbCartService(accessor, env.Db);

        var account = new AccountController(
            userManager,
            signInManager,
            env.Db,
            cartService,
            new StockService(env.Db),
            sender,
            config,
            NullLogger<AccountController>.Instance);
        var accountCtx = new ControllerContext { HttpContext = http };
        account.ControllerContext = accountCtx;
        account.TempData = new TempDataDictionary(http, new DummyTempDataProvider());
        account.Url = new SimpleUrlHelper(accountCtx);

        var cart = new CartController(cartService, new ProductRepository(env.Db), env.Db);
        cart.ControllerContext = new ControllerContext { HttpContext = http };
        cart.TempData = new TempDataDictionary(http, new DummyTempDataProvider());

        var checkout = new CheckoutController(
            new ProductRepository(env.Db),
            new OrderRepository(env.Db),
            cartService,
            env.Db,
            userManager,
            sender,
            new NoopHubContext<AdminHub>(),
            new NoopPaymentGateway(),
            new NoopMoMoPaymentService(),
            Options.Create(new MoMoOptions()),
            new StockService(env.Db),
            config,
            NullLogger<CheckoutController>.Instance,
            new FakeWebHostEnvironment("Development"),
            Options.Create(new VietQrOptions()));
        checkout.ControllerContext = new ControllerContext { HttpContext = http };
        checkout.TempData = new TempDataDictionary(http, new DummyTempDataProvider());

        return new RequestHarness(http, cartService, signInManager, account, cart, checkout);
    }

    private static async Task<AppUser> CreateUserAsync(
        DisposableEnv env, string email, string fullName = "Cart User", bool twoFactor = false, bool emailConfirmed = true)
    {
        var user = new AppUser
        {
            UserName = email,
            Email = email,
            FullName = fullName,
            EmailConfirmed = emailConfirmed,
            MembershipPoints = 0
        };
        var result = await env.UserManager.CreateAsync(user, UserPassword);
        Assert.True(result.Succeeded, string.Join("; ", result.Errors.Select(e => e.Description)));
        if (twoFactor)
        {
            Assert.True((await env.UserManager.SetTwoFactorEnabledAsync(user, true)).Succeeded);
        }
        return user;
    }

    private static ClaimsPrincipal AuthenticatedPrincipal(AppUser user)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, user.Id),
            new(ClaimTypes.Name, user.UserName ?? user.Email ?? "user"),
            new(ClaimTypes.Email, user.Email ?? "")
        };
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "TestAuth"));
    }

    private static ExternalLoginInfo CreateExternalLoginInfo(string provider, string email, string providerKey)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, providerKey),
            new(ClaimTypes.Email, email),
            new(ClaimTypes.Name, "External Cart User"),
            new("email_verified", "true")
        };
        var identity = new ClaimsIdentity(claims, "External");
        return new ExternalLoginInfo(new ClaimsPrincipal(identity), provider, providerKey, provider);
    }

    private static ClaimsPrincipal TwoFactorPendingPrincipal(AppUser user)
    {
        var identity = new ClaimsIdentity(
            new[] { new Claim(ClaimTypes.Name, user.Id) },
            IdentityConstants.TwoFactorUserIdScheme);
        return new ClaimsPrincipal(identity);
    }

    private static async Task LoginWithPasswordAsync(DisposableEnv env, FakeSession session, AppUser user)
    {
        var req = CreateRequest(env, session);
        var result = await req.Account.Login(new LoginViewModel
        {
            Email = user.Email!,
            Password = UserPassword,
            RememberMe = false
        });
        Assert.IsType<RedirectToActionResult>(result);
        Assert.Contains(env.Auth.SignInCalls, c => c.Scheme == IdentityConstants.ApplicationScheme);
    }

    private static void SeedSessionCart(DisposableEnv env, FakeSession session)
    {
        var req = CreateRequest(env, session);
        req.CartService.AddItem(SeedProductId, "Sony WH-1000XM5", 8_490_000, null, quantity: 2, variantId: SeedVariantId);
    }

    private static Task<JsonDocument> ReadJsonResultAsync(IActionResult result)
    {
        var json = Assert.IsType<JsonResult>(result);
        return Task.FromResult(JsonDocument.Parse(JsonSerializer.Serialize(json.Value)));
    }

    private static async Task<JsonDocument> ReadJsonResultAsync(Task<IActionResult> resultTask)
        => await ReadJsonResultAsync(await resultTask);

    /// <summary>
    /// Simulates user A (already signed in) holding a DB cart plus a coupon and leftover
    /// browser-session state, so a subsequent sign-in can be checked for cross-user leakage.
    /// </summary>
    private static async Task SeedStaleStateForUserASync(DisposableEnv env, FakeSession session, AppUser userA)
    {
        // Step 1: A signs in for real (sets any ownership marker the fix uses).
        await LoginWithPasswordAsync(env, session, userA);

        // Step 2: A has a persisted DB cart, applies a coupon and leaves session state behind.
        var reqA = CreateRequest(env, session, AuthenticatedPrincipal(userA));
        reqA.CartService.AddItem(SeedProductId, "Sony WH-1000XM5", 8_490_000, null, quantity: 1, variantId: SeedVariantId);
        var applyResult = Assert.IsType<JsonResult>(await reqA.Cart.ApplyCouponJson("WELCOME10"));
        var applyDoc = JsonDocument.Parse(JsonSerializer.Serialize(applyResult.Value));
        Assert.True(applyDoc.RootElement.GetProperty("success").GetBoolean());
        Assert.Equal("WELCOME10", session.GetString(CouponCodeKey));
        Assert.Equal(10, session.GetInt32(CouponDiscountKey));

        // Simulate a stale session cart plus other user-scoped scratch keys surviving into the
        // next login (e.g. the previous auth cookie expired without a logout POST).
        var staleCart = JsonSerializer.Serialize(new[]
        {
            new CartItem
            {
                ProductId = SeedProductId,
                VariantId = SeedVariantId,
                ProductName = "Sony WH-1000XM5",
                UnitPrice = 8_490_000,
                Quantity = 3
            }
        });
        session.SetString(SessionCartKey, staleCart);
        session.SetString("MoMoPay_999", "{\"orderId\":999}");
        session.SetString("Idem_checkout_1", "stale-idempotency-key");
    }

    private static async Task AssertUserBDidNotInheritStaleStateAsync(
        DisposableEnv env, FakeSession session, AppUser userB, AppUser? userA = null)
    {
        // Session coupon / cart / scratch keys from A must be gone.
        Assert.Null(session.GetString(CouponCodeKey));
        Assert.Null(session.GetInt32(CouponDiscountKey));
        Assert.Null(session.GetString(CouponMaxDiscountKey));
        Assert.DoesNotContain(SessionCartKey, session.Keys);
        Assert.DoesNotContain("MoMoPay_999", session.Keys);
        Assert.DoesNotContain("Idem_checkout_1", session.Keys);

        // Stale session cart must not be merged into B's persisted cart.
        var bCart = await env.Db.UserCarts.AsNoTracking()
            .Include(c => c.Items)
            .SingleOrDefaultAsync(c => c.UserId == userB.Id);
        Assert.True(bCart is null || bCart.Items.Count == 0, "B must not inherit A's session cart");

        if (userA is not null)
        {
            var aCart = await env.Db.UserCarts.AsNoTracking()
                .Include(c => c.Items)
                .SingleOrDefaultAsync(c => c.UserId == userA.Id);
            Assert.NotNull(aCart);
            Assert.Equal(1, Assert.Single(aCart!.Items).Quantity);
        }

        // Checkout JSON must not auto-apply A's coupon for B.
        var reqB = CreateRequest(env, session, AuthenticatedPrincipal(userB));
        var summary = await ReadJsonResultAsync(await reqB.Checkout.SummaryJson(province: "Hồ Chí Minh", district: "Quận 1"));
        var inner = summary.RootElement.GetProperty("summary");
        Assert.Equal(JsonValueKind.Null, inner.GetProperty("couponCode").ValueKind);
        Assert.Equal(0, inner.GetProperty("couponDiscountPercent").GetInt32());
        Assert.Equal(0, inner.GetProperty("couponDiscountAmount").GetInt64());
    }

    // ---------------------------------------------------------------------
    // Logout must clear all user-scoped session state, keep persisted DB cart
    // ---------------------------------------------------------------------

    [Fact]
    public async Task Logout_ClearsAllUserSessionState_KeepsDbCart_AndGuestSeesNothing()
    {
        using var env = await CreateEnvAsync();
        var userA = await CreateUserAsync(env, "cart002.logout.a@test.vn");
        var session = new FakeSession();

        // Guest adds an item, then A logs in: the guest cart merges into A's persisted DB cart.
        SeedSessionCart(env, session);
        await LoginWithPasswordAsync(env, session, userA);

        var reqA = CreateRequest(env, session, AuthenticatedPrincipal(userA));
        var applyResult = Assert.IsType<JsonResult>(await reqA.Cart.ApplyCouponJson("WELCOME10"));
        var applyDoc = JsonDocument.Parse(JsonSerializer.Serialize(applyResult.Value));
        Assert.True(applyDoc.RootElement.GetProperty("success").GetBoolean());
        Assert.Equal("WELCOME10", session.GetString(CouponCodeKey));

        // Simulate leftover browser-session state of every user-scoped kind in the issue.
        session.SetString(SessionCartKey, JsonSerializer.Serialize(new[]
        {
            new CartItem
            {
                ProductId = SeedProductId,
                VariantId = SeedVariantId,
                ProductName = "Sony WH-1000XM5",
                UnitPrice = 8_490_000,
                Quantity = 4
            }
        }));
        session.SetString("MoMoPay_77", "{\"orderId\":77}");
        session.SetString("Idem_order_77", "idem-value");
        session.SetString($"2fa-enable-stepup:{userA.Id}", "1");

        var logoutResult = await reqA.Account.Logout();

        var redirect = Assert.IsType<RedirectToActionResult>(logoutResult);
        Assert.Equal("Index", redirect.ActionName);
        Assert.Equal("Products", redirect.ControllerName);
        Assert.Contains(env.Auth.SignOutSchemes, s => s == IdentityConstants.ApplicationScheme);

        // Every user-scoped session key is gone.
        Assert.Empty(session.Keys);
        Assert.Null(session.GetString(CouponCodeKey));
        Assert.Null(session.GetInt32(CouponDiscountKey));
        Assert.Null(session.GetString(CouponMaxDiscountKey));
        Assert.DoesNotContain(SessionCartKey, session.Keys);
        Assert.DoesNotContain("MoMoPay_77", session.Keys);
        Assert.DoesNotContain("Idem_order_77", session.Keys);

        // Persisted DB cart is preserved (logout must not call authenticated ClearCart()).
        var dbCart = await env.Db.UserCarts.AsNoTracking()
            .Include(c => c.Items)
            .SingleOrDefaultAsync(c => c.UserId == userA.Id);
        Assert.NotNull(dbCart);
        var item = Assert.Single(dbCart!.Items);
        Assert.Equal(SeedProductId, item.ProductId);
        Assert.Equal(SeedVariantId, item.VariantId);
        Assert.Equal(2, item.Quantity);

        // The next guest on the same browser session gets neither cart nor coupon.
        var guestReq = CreateRequest(env, session);
        Assert.Empty(guestReq.CartService.GetCart());
        var mini = await ReadJsonResultAsync(guestReq.Cart.MiniCartJson());
        Assert.Equal(JsonValueKind.Null, mini.RootElement.GetProperty("couponCode").ValueKind);
        Assert.Equal(0, mini.RootElement.GetProperty("itemCount").GetInt32());
        Assert.Equal(0, mini.RootElement.GetProperty("couponDiscountPercent").GetInt32());
    }

    [Fact]
    public void Logout_RemainsCsrfProtectedPost()
    {
        var method = typeof(AccountController).GetMethod(nameof(AccountController.Logout));
        Assert.NotNull(method);
        Assert.NotNull(method!.GetCustomAttribute<HttpPostAttribute>());
        Assert.NotNull(method.GetCustomAttribute<ValidateAntiForgeryTokenAttribute>());
        Assert.Null(method.GetCustomAttribute<AllowAnonymousAttribute>());
    }

    // ---------------------------------------------------------------------
    // After A logout, B on the same browser must not inherit A's coupon/cart
    // ---------------------------------------------------------------------

    [Fact]
    public async Task AfterLogout_UserB_DoesNotInheritCoupon_AndCheckoutIgnoresStaleState()
    {
        using var env = await CreateEnvAsync();
        var userA = await CreateUserAsync(env, "cart002.after.a@test.vn");
        var userB = await CreateUserAsync(env, "cart002.after.b@test.vn");
        var session = new FakeSession();

        await LoginWithPasswordAsync(env, session, userA);
        var reqA = CreateRequest(env, session, AuthenticatedPrincipal(userA));
        reqA.CartService.AddItem(SeedProductId, "Sony WH-1000XM5", 8_490_000, null, quantity: 2, variantId: SeedVariantId);
        Assert.IsType<JsonResult>(await reqA.Cart.ApplyCouponJson("WELCOME10"));
        Assert.Equal("WELCOME10", session.GetString(CouponCodeKey));

        Assert.IsType<RedirectToActionResult>(await reqA.Account.Logout());

        // B has their own persisted DB cart before signing in, so Checkout/Index renders.
        env.Db.UserCarts.Add(new UserCart
        {
            UserId = userB.Id,
            UpdatedDate = DateTime.UtcNow,
            Items = new List<UserCartItem>
            {
                new() { ProductId = SeedProductId, VariantId = SeedVariantId, Quantity = 1, AddedDate = DateTime.UtcNow }
            }
        });
        await env.Db.SaveChangesAsync();

        await LoginWithPasswordAsync(env, session, userB);
        Assert.Null(session.GetString(CouponCodeKey));

        var reqB = CreateRequest(env, session, AuthenticatedPrincipal(userB));
        var indexResult = Assert.IsType<ViewResult>(await reqB.Checkout.Index());
        var vm = Assert.IsType<CheckoutViewModel>(indexResult.Model);
        Assert.Null(vm.CouponCode);
        Assert.Equal(0, vm.CouponDiscountPercent);
        Assert.Equal(0, vm.CouponDiscountAmount);

        var summary = await ReadJsonResultAsync(await reqB.Checkout.SummaryJson(province: "Hồ Chí Minh", district: "Quận 1"));
        var inner = summary.RootElement.GetProperty("summary");
        Assert.Equal(JsonValueKind.Null, inner.GetProperty("couponCode").ValueKind);
        Assert.Equal(0, inner.GetProperty("couponDiscountAmount").GetInt64());

        var mini = await ReadJsonResultAsync(reqB.Cart.MiniCartJson());
        Assert.Equal(JsonValueKind.Null, mini.RootElement.GetProperty("couponCode").ValueKind);
    }

    // ---------------------------------------------------------------------
    // Sibling/domino: signing in as a different account on a still-live session
    // (expired auth cookie, no logout POST) must discard stale user-scoped state.
    // ---------------------------------------------------------------------

    [Fact]
    public async Task PasswordLogin_AsDifferentUser_ClearsStaleSessionCouponAndCart()
    {
        using var env = await CreateEnvAsync();
        var userA = await CreateUserAsync(env, "cart002.diffpw.a@test.vn");
        var userB = await CreateUserAsync(env, "cart002.diffpw.b@test.vn");
        var session = new FakeSession();

        await SeedStaleStateForUserASync(env, session, userA);

        var reqB = CreateRequest(env, session); // anonymous request (A's auth cookie expired)
        var result = await reqB.Account.Login(new LoginViewModel
        {
            Email = userB.Email!,
            Password = UserPassword,
            RememberMe = false
        });
        Assert.IsType<RedirectToActionResult>(result);

        await AssertUserBDidNotInheritStaleStateAsync(env, session, userB, userA);
    }

    [Fact]
    public async Task Register_NewUser_ClearsStaleSessionCouponAndCart()
    {
        using var env = await CreateEnvAsync();
        var userA = await CreateUserAsync(env, "cart002.diffreg.a@test.vn");
        var session = new FakeSession();

        await SeedStaleStateForUserASync(env, session, userA);

        var req = CreateRequest(env, session);
        const string newEmail = "cart002.diffreg.b@test.vn";
        var result = await req.Account.Register(new RegisterViewModel
        {
            FullName = "New User B",
            Email = newEmail,
            PhoneNumber = "0901234567",
            Password = UserPassword,
            ConfirmPassword = UserPassword
        });
        Assert.IsType<RedirectToActionResult>(result);

        var userB = await env.UserManager.FindByEmailAsync(newEmail);
        Assert.NotNull(userB);
        await AssertUserBDidNotInheritStaleStateAsync(env, session, userB!, userA);
    }

    [Fact]
    public async Task ExternalLogin_LinkedDifferentUser_ClearsStaleSessionCouponAndCart()
    {
        using var env = await CreateEnvAsync();
        var userA = await CreateUserAsync(env, "cart002.diffext.a@test.vn");
        var userB = await CreateUserAsync(env, "cart002.diffext.b@test.vn");
        Assert.True((await env.UserManager.AddLoginAsync(
            userB, new UserLoginInfo("Google", "google-cart002-b", "Google"))).Succeeded);
        var session = new FakeSession();

        await SeedStaleStateForUserASync(env, session, userA);

        var req = CreateRequest(env, session);
        req.SignInManager.ExternalLoginInfo = CreateExternalLoginInfo("Google", userB.Email!, "google-cart002-b");
        var result = await req.Account.ExternalLoginCallback();
        Assert.IsType<RedirectToActionResult>(result);

        await AssertUserBDidNotInheritStaleStateAsync(env, session, userB, userA);
    }

    [Fact]
    public async Task ExternalLogin_NewOAuthUser_ClearsStaleSessionCouponAndCart()
    {
        using var env = await CreateEnvAsync();
        var userA = await CreateUserAsync(env, "cart002.diffextnew.a@test.vn");
        var session = new FakeSession();

        await SeedStaleStateForUserASync(env, session, userA);

        var req = CreateRequest(env, session);
        const string email = "cart002.diffextnew.b@test.vn";
        req.SignInManager.ExternalLoginInfo = CreateExternalLoginInfo("Google", email, "google-cart002-new-b");
        var result = await req.Account.ExternalLoginCallback();
        Assert.IsType<RedirectToActionResult>(result);

        var userB = await env.UserManager.FindByEmailAsync(email);
        Assert.NotNull(userB);
        await AssertUserBDidNotInheritStaleStateAsync(env, session, userB!, userA);
    }

    [Fact]
    public async Task TwoFactorAuthenticator_AsDifferentUser_ClearsStaleSessionCouponAndCart()
    {
        using var env = await CreateEnvAsync();
        var userA = await CreateUserAsync(env, "cart002.diff2fa.a@test.vn");
        var userB = await CreateUserAsync(env, "cart002.diff2fa.b@test.vn", twoFactor: true);
        var session = new FakeSession();

        await SeedStaleStateForUserASync(env, session, userA);

        env.Auth.TwoFactorUserIdPrincipal = TwoFactorPendingPrincipal(userB);
        var req = CreateRequest(env, session);
        req.SignInManager.AuthenticatorResult = SignInResult.Success;
        var result = await req.Account.LoginWith2fa("123456", rememberMe: false, returnUrl: null);
        Assert.IsType<RedirectToActionResult>(result);

        await AssertUserBDidNotInheritStaleStateAsync(env, session, userB, userA);
    }

    [Fact]
    public async Task TwoFactorRecoveryCode_AsDifferentUser_ClearsStaleSessionCouponAndCart()
    {
        using var env = await CreateEnvAsync();
        var userA = await CreateUserAsync(env, "cart002.diffrec.a@test.vn");
        var userB = await CreateUserAsync(env, "cart002.diffrec.b@test.vn", twoFactor: true);
        var codes = (await env.UserManager.GenerateNewTwoFactorRecoveryCodesAsync(userB, 2))!.ToList();
        Assert.NotEmpty(codes);
        var session = new FakeSession();

        await SeedStaleStateForUserASync(env, session, userA);

        env.Auth.TwoFactorUserIdPrincipal = TwoFactorPendingPrincipal(userB);
        var req = CreateRequest(env, session);
        req.SignInManager.AuthenticatorResult = SignInResult.Failed;
        var result = await req.Account.LoginWith2fa(codes[0], rememberMe: false, returnUrl: null);
        Assert.IsType<RedirectToActionResult>(result);

        await AssertUserBDidNotInheritStaleStateAsync(env, session, userB, userA);
    }

    // ---------------------------------------------------------------------
    // Regression guard: anonymous guest state applied before the FIRST login
    // belongs to this browser and must not be nuked by the different-user cleanup.
    // ---------------------------------------------------------------------

    [Fact]
    public async Task GuestCoupon_AndGuestCart_SurviveFirstLogin_AndMergeIntoThatUser()
    {
        using var env = await CreateEnvAsync();
        var userA = await CreateUserAsync(env, "cart002.guestfirst.a@test.vn");
        var session = new FakeSession();

        SeedSessionCart(env, session);
        var guestReq = CreateRequest(env, session);
        var applyResult = Assert.IsType<JsonResult>(await guestReq.Cart.ApplyCouponJson("WELCOME10"));
        var applyDoc = JsonDocument.Parse(JsonSerializer.Serialize(applyResult.Value));
        Assert.True(applyDoc.RootElement.GetProperty("success").GetBoolean());
        Assert.Equal("WELCOME10", session.GetString(CouponCodeKey));

        await LoginWithPasswordAsync(env, session, userA);

        // Guest coupon survives the first sign-in (same browser user), while cart merged to DB.
        Assert.Equal("WELCOME10", session.GetString(CouponCodeKey));
        Assert.Equal(10, session.GetInt32(CouponDiscountKey));
        Assert.DoesNotContain(SessionCartKey, session.Keys);

        var cart = await env.Db.UserCarts.AsNoTracking()
            .Include(c => c.Items)
            .SingleOrDefaultAsync(c => c.UserId == userA.Id);
        Assert.NotNull(cart);
        Assert.Equal(2, Assert.Single(cart!.Items).Quantity);
    }
}

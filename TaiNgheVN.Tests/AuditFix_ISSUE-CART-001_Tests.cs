using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Core.Interfaces;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Web.Controllers;
using TaiNgheVN.Web.Models;
using TaiNgheVN.Web.Services;
using SignInResult = Microsoft.AspNetCore.Identity.SignInResult;

namespace TaiNgheVN.Tests;

/// <summary>
/// Regression tests for ISSUE-CART-001: the merge of the anonymous Session cart into
/// the user's DB cart must happen after EVERY successful login path, even though
/// HttpContext.User is still the anonymous principal of the login request itself.
/// </summary>
public class AuditFix_ISSUE_CART_001_Tests
{
    private const string SessionCartKey = "ShoppingCart";
    private const string UserPassword = "Test@123";

    private sealed class CapturingEmailSender : IEmailSender
    {
        public List<(string To, string Subject, string Body)> Sent { get; } = new();

        public Task SendEmailAsync(string toEmail, string subject, string htmlBody)
        {
            Sent.Add((toEmail, subject, htmlBody));
            return Task.CompletedTask;
        }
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

    /// <summary>
    /// Records cookie issuance without mutating HttpContext.User, matching the real
    /// ASP.NET Core authentication service: signing in writes a cookie but the current
    /// request principal remains whatever AuthenticationMiddleware resolved at the start.
    /// </summary>
    private sealed class RecordingAuthenticationService : IAuthenticationService
    {
        public List<(string? Scheme, ClaimsPrincipal Principal, AuthenticationProperties? Properties)> SignInCalls { get; } = new();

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
            => Task.CompletedTask;
    }

    /// <summary>
    /// Real SignInManager for password / linked OAuth / registration sign-in flows.
    /// Only the external-info and pending-2FA-user reads are supplied by the test,
    /// plus a controllable authenticator result so the recovery-code branch is reachable.
    /// </summary>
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
            {
                return AuthenticatorResult;
            }
            var user = await base.GetTwoFactorAuthenticationUserAsync();
            if (user is null)
            {
                return SignInResult.Failed;
            }
            await base.SignInAsync(user, rememberMe);
            return SignInResult.Success;
        }

        public override Task<SignInResult> TwoFactorRecoveryCodeSignInAsync(string recoveryCode)
        {
            RecoveryCalls++;
            return base.TwoFactorRecoveryCodeSignInAsync(recoveryCode);
        }
    }

    private sealed record DisposableEnv(
        SqliteConnection Connection,
        ServiceProvider Services,
        AppDbContext Db,
        RecordingAuthenticationService Auth) : IDisposable
    {
        public void Dispose()
        {
            Db.Dispose();
            Services.Dispose();
            Connection.Dispose();
        }
    }

    private sealed record Harness(
        AccountController Controller,
        TestSignInManager SignInManager,
        UserManager<AppUser> UserManager,
        DbCartService CartService,
        HttpContext Http,
        FakeSession Session,
        CapturingEmailSender EmailSender);

    private static DisposableEnv CreateEnv(bool requireConfirmedEmail)
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();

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
            o.SignIn.RequireConfirmedEmail = requireConfirmedEmail;
        })
        .AddEntityFrameworkStores<AppDbContext>()
        .AddDefaultTokenProviders();

        services.AddSingleton<IAuthenticationService>(auth);
        services.AddAuthentication();
        services.AddHttpContextAccessor();

        var sp = services.BuildServiceProvider();
        var db = sp.GetRequiredService<AppDbContext>();
        db.Database.Migrate();
        BaselineCatalogSeed.Seed(db);
        var roleManager = sp.GetRequiredService<RoleManager<IdentityRole>>();
        Assert.True(roleManager.CreateAsync(new IdentityRole("Customer")).GetAwaiter().GetResult().Succeeded);
        return new DisposableEnv(connection, sp, db, auth);
    }

    private static Harness BuildHarness(DisposableEnv env, bool requireConfirmedEmail)
    {
        var session = new FakeSession();
        var http = new DefaultHttpContext
        {
            Session = session,
            RequestServices = env.Services,
            // Login request arrives with the anonymous principal resolved at request start.
            User = new ClaimsPrincipal(new ClaimsIdentity())
        };
        http.Request.Scheme = "https";
        http.Request.Host = new HostString("tainghe.vn");

        var accessor = env.Services.GetRequiredService<IHttpContextAccessor>();
        accessor.HttpContext = http;

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Site:BaseUrl"] = "https://tainghe.vn",
                ["Identity:RequireConfirmedEmail"] = requireConfirmedEmail ? "true" : "false"
            })
            .Build();

        var userManager = env.Services.GetRequiredService<UserManager<AppUser>>();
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
        var controller = new AccountController(
            userManager,
            signInManager,
            env.Db,
            cartService,
            new StockService(env.Db),
            sender,
            config,
            NullLogger<AccountController>.Instance);

        var ctx = new ControllerContext { HttpContext = http };
        controller.ControllerContext = ctx;
        controller.TempData = new TempDataDictionary(http, new DummyTempDataProvider());
        controller.Url = new SimpleUrlHelper(ctx);

        return new Harness(controller, signInManager, userManager, cartService, http, session, sender);
    }

    private static async Task<AppUser> CreateUserAsync(
        UserManager<AppUser> userManager,
        string email,
        string fullName = "Cart User",
        bool emailConfirmed = true)
    {
        var user = new AppUser
        {
            UserName = email,
            Email = email,
            FullName = fullName,
            EmailConfirmed = emailConfirmed,
            MembershipPoints = 0
        };
        var result = await userManager.CreateAsync(user, UserPassword);
        Assert.True(result.Succeeded, string.Join("; ", result.Errors.Select(e => e.Description)));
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

    private static ExternalLoginInfo CreateExternalLoginInfo(
        string provider,
        string email,
        string providerKey,
        bool? emailVerified = true)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, providerKey),
            new(ClaimTypes.Email, email),
            new(ClaimTypes.Name, "External Cart User")
        };
        if (emailVerified.HasValue)
        {
            claims.Add(new Claim("email_verified", emailVerified.Value ? "true" : "false"));
        }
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

    private static void SeedGuestCart(Harness h, int quantity = 2)
    {
        h.CartService.AddItem(1, "Sony WH-1000XM5", 8_490_000, null, quantity, variantId: 1);
    }

    private static async Task AssertMergedIntoUserCartAsync(
        DisposableEnv env,
        Harness h,
        string userId,
        int expectedQuantity = 2)
    {
        var cart = await env.Db.UserCarts
            .AsNoTracking()
            .Include(c => c.Items)
            .SingleOrDefaultAsync(c => c.UserId == userId);

        Assert.NotNull(cart);
        Assert.Equal(expectedQuantity, Assert.Single(cart!.Items).Quantity);
        Assert.Equal(1, cart.Items.Single().ProductId);
        Assert.Equal(1, cart.Items.Single().VariantId);

        // Merge must clear the guest cart key from Session once the DB write succeeds.
        Assert.DoesNotContain(SessionCartKey, h.Session.Keys);

        // Next authenticated request reads the merged cart from DB.
        h.Http.User = AuthenticatedPrincipal(await env.Db.Users.AsNoTracking().SingleAsync(u => u.Id == userId));
        var nextRequestCart = h.CartService.GetCart();
        var mergedItem = Assert.Single(nextRequestCart);
        Assert.Equal(1, mergedItem.ProductId);
        Assert.Equal(1, mergedItem.VariantId);
        Assert.Equal(expectedQuantity, mergedItem.Quantity);
        Assert.Equal("Sony WH-1000XM5", mergedItem.ProductName);
    }

    [Fact]
    public async Task PasswordLogin_WithAnonymousHttpUser_MergesGuestCartAndClearsSession()
    {
        using var env = CreateEnv(requireConfirmedEmail: false);
        var h = BuildHarness(env, requireConfirmedEmail: false);
        var user = await CreateUserAsync(h.UserManager, "cart.password@test.vn");
        SeedGuestCart(h);

        var result = await h.Controller.Login(new LoginViewModel
        {
            Email = user.Email!,
            Password = UserPassword,
            RememberMe = false
        });

        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal("Index", redirect.ActionName);
        Assert.Equal("Products", redirect.ControllerName);
        Assert.Contains(env.Auth.SignInCalls, c => c.Scheme == IdentityConstants.ApplicationScheme);
        await AssertMergedIntoUserCartAsync(env, h, user.Id);
    }

    [Fact]
    public async Task Register_AutoSignIn_MergesGuestCartAndClearsSession()
    {
        using var env = CreateEnv(requireConfirmedEmail: false);
        var h = BuildHarness(env, requireConfirmedEmail: false);
        const string email = "cart.register@test.vn";
        SeedGuestCart(h);

        var result = await h.Controller.Register(new RegisterViewModel
        {
            FullName = "New Guest",
            Email = email,
            PhoneNumber = "0901234567",
            Password = UserPassword,
            ConfirmPassword = UserPassword
        });

        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal("Index", redirect.ActionName);
        Assert.Equal("Products", redirect.ControllerName);

        var user = await h.UserManager.FindByEmailAsync(email);
        Assert.NotNull(user);
        Assert.Contains(env.Auth.SignInCalls, c => c.Scheme == IdentityConstants.ApplicationScheme);
        await AssertMergedIntoUserCartAsync(env, h, user!.Id);
    }

    [Fact]
    public async Task ExternalLoginCallback_ExistingLinkedUser_MergesGuestCartAndClearsSession()
    {
        using var env = CreateEnv(requireConfirmedEmail: true);
        var h = BuildHarness(env, requireConfirmedEmail: true);
        var user = await CreateUserAsync(h.UserManager, "cart.oauth.linked@test.vn");
        Assert.True((await h.UserManager.AddLoginAsync(
            user, new UserLoginInfo("Google", "google-cart-linked-key", "Google"))).Succeeded);

        h.SignInManager.ExternalLoginInfo = CreateExternalLoginInfo(
            "Google", user.Email!, "google-cart-linked-key", emailVerified: true);
        SeedGuestCart(h);

        var result = await h.Controller.ExternalLoginCallback();

        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal("Index", redirect.ActionName);
        Assert.Equal("Products", redirect.ControllerName);
        Assert.Contains(env.Auth.SignInCalls, c => c.Scheme == IdentityConstants.ApplicationScheme);
        await AssertMergedIntoUserCartAsync(env, h, user.Id);
    }

    [Fact]
    public async Task ExternalLoginCallback_NewOAuthUser_AutoSignIn_MergesGuestCartAndClearsSession()
    {
        using var env = CreateEnv(requireConfirmedEmail: false);
        var h = BuildHarness(env, requireConfirmedEmail: false);
        const string email = "cart.oauth.new@test.vn";
        const string providerKey = "google-cart-new-key";

        h.SignInManager.ExternalLoginInfo = CreateExternalLoginInfo(
            "Google", email, providerKey, emailVerified: true);
        SeedGuestCart(h);

        var result = await h.Controller.ExternalLoginCallback();

        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal("Index", redirect.ActionName);
        Assert.Equal("Products", redirect.ControllerName);

        var user = await h.UserManager.FindByEmailAsync(email);
        Assert.NotNull(user);
        Assert.Contains(env.Auth.SignInCalls, c => c.Scheme == IdentityConstants.ApplicationScheme);
        await AssertMergedIntoUserCartAsync(env, h, user!.Id);
    }

    [Fact]
    public async Task LoginWith2fa_AuthenticatorSuccess_MergesGuestCartAndClearsSession()
    {
        using var env = CreateEnv(requireConfirmedEmail: false);
        var h = BuildHarness(env, requireConfirmedEmail: false);
        var user = await CreateUserAsync(h.UserManager, "cart.2fa.app@test.vn");
        Assert.True((await h.UserManager.SetTwoFactorEnabledAsync(user, true)).Succeeded);

        env.Auth.TwoFactorUserIdPrincipal = TwoFactorPendingPrincipal(user);
        h.SignInManager.AuthenticatorResult = SignInResult.Success;
        SeedGuestCart(h);

        var result = await h.Controller.LoginWith2fa("123456", rememberMe: false, returnUrl: null);

        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal("Index", redirect.ActionName);
        Assert.Equal("Products", redirect.ControllerName);
        Assert.Equal(1, h.SignInManager.AuthenticatorCalls);
        Assert.Contains(env.Auth.SignInCalls, c => c.Scheme == IdentityConstants.ApplicationScheme);
        await AssertMergedIntoUserCartAsync(env, h, user.Id);
    }

    [Fact]
    public async Task LoginWith2fa_RecoveryCodeSuccess_MergesGuestCartAndClearsSession()
    {
        using var env = CreateEnv(requireConfirmedEmail: false);
        var h = BuildHarness(env, requireConfirmedEmail: false);
        var user = await CreateUserAsync(h.UserManager, "cart.2fa.recovery@test.vn");
        Assert.True((await h.UserManager.SetTwoFactorEnabledAsync(user, true)).Succeeded);
        var codes = (await h.UserManager.GenerateNewTwoFactorRecoveryCodesAsync(user, 2))!.ToList();
        Assert.NotEmpty(codes);

        env.Auth.TwoFactorUserIdPrincipal = TwoFactorPendingPrincipal(user);
        h.SignInManager.AuthenticatorResult = SignInResult.Failed;
        SeedGuestCart(h);

        var result = await h.Controller.LoginWith2fa(codes[0], rememberMe: false, returnUrl: null);

        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal("Index", redirect.ActionName);
        Assert.Equal("Products", redirect.ControllerName);
        Assert.Equal(1, h.SignInManager.AuthenticatorCalls);
        Assert.Equal(1, h.SignInManager.RecoveryCalls);
        Assert.Contains(env.Auth.SignInCalls, c => c.Scheme == IdentityConstants.ApplicationScheme);
        await AssertMergedIntoUserCartAsync(env, h, user.Id);
    }

    [Fact]
    public async Task PasswordLogin_MergesValidLinesOnly_AccumulatesMatchingLine_AndRemovesSessionCart()
    {
        using var env = CreateEnv(requireConfirmedEmail: false);
        var h = BuildHarness(env, requireConfirmedEmail: false);
        var user = await CreateUserAsync(h.UserManager, "cart.invariants@test.vn");

        env.Db.UserCarts.Add(new UserCart
        {
            UserId = user.Id,
            UpdatedDate = DateTime.UtcNow,
            Items = new List<UserCartItem>
            {
                new() { ProductId = 1, VariantId = 1, Quantity = 3, AddedDate = DateTime.UtcNow }
            }
        });
        await env.Db.SaveChangesAsync();

        SeedGuestCart(h, quantity: 2); // matches existing DB line -> 5
        h.CartService.AddItem(2, "Apple AirPods Pro 2", 5_490_000, null, 1, variantId: 3); // valid new line
        h.CartService.AddItem(2, "Apple AirPods Pro 2", 5_490_000, null, 4, variantId: 0); // product has variants, none chosen -> filtered
        h.CartService.AddItem(2, "Apple AirPods Pro 2", 5_490_000, null, 1, variantId: 999); // variant not owned -> filtered
        h.CartService.AddItem(999, "Missing product", 1_000, null, 1, variantId: 0); // missing product -> filtered

        var result = await h.Controller.Login(new LoginViewModel
        {
            Email = user.Email!,
            Password = UserPassword,
            RememberMe = false
        });

        Assert.IsType<RedirectToActionResult>(result);

        var cart = await env.Db.UserCarts
            .AsNoTracking()
            .Include(c => c.Items)
            .SingleAsync(c => c.UserId == user.Id);

        Assert.Equal(2, cart.Items.Count);
        var accumulated = Assert.Single(cart.Items, i => i.ProductId == 1 && i.VariantId == 1);
        Assert.Equal(5, accumulated.Quantity);
        var added = Assert.Single(cart.Items, i => i.ProductId == 2 && i.VariantId == 3);
        Assert.Equal(1, added.Quantity);
        Assert.DoesNotContain(SessionCartKey, h.Session.Keys);
    }

    [Fact]
    public async Task GuestCart_WithoutLogin_StaysInSessionAndCreatesNoDbCart()
    {
        using var env = CreateEnv(requireConfirmedEmail: false);
        var h = BuildHarness(env, requireConfirmedEmail: false);
        SeedGuestCart(h);

        Assert.Contains(SessionCartKey, h.Session.Keys);
        var guestCart = h.CartService.GetCart();
        var item = Assert.Single(guestCart);
        Assert.Equal(1, item.ProductId);
        Assert.Equal(1, item.VariantId);
        Assert.Equal(2, item.Quantity);
        Assert.Equal(0, await env.Db.UserCarts.AsNoTracking().CountAsync());
    }

    [Fact]
    public async Task PasswordLogin_WithEmptySession_DoesNotCreateEmptyDbCart()
    {
        using var env = CreateEnv(requireConfirmedEmail: false);
        var h = BuildHarness(env, requireConfirmedEmail: false);
        var user = await CreateUserAsync(h.UserManager, "cart.empty@test.vn");

        var result = await h.Controller.Login(new LoginViewModel
        {
            Email = user.Email!,
            Password = UserPassword,
            RememberMe = false
        });

        Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal(0, await env.Db.UserCarts.AsNoTracking().CountAsync(c => c.UserId == user.Id));
        Assert.DoesNotContain(SessionCartKey, h.Session.Keys);
    }
}

/// <summary>
/// Explicit baseline catalog for test databases after migration. B3 removed the demo
/// Products/ProductVariants/Coupons from InitFull, so tests that rely on stable IDs
/// (Product 1 = Sony WH-1000XM5 with variants 1/2, WELCOME10, etc.) seed them here.
/// </summary>
internal static class BaselineCatalogSeed
{
    public static void Seed(AppDbContext db)
    {
        if (!db.Categories.Any())
        {
            db.Categories.AddRange(
                new Category { Id = 1, Name = "Over-ear", Description = "Tai nghe trùm đầu, âm thanh rộng, thoải mái đeo lâu.", SortOrder = 1 },
                new Category { Id = 2, Name = "In-ear (TWS)", Description = "Tai nghe true wireless nhỏ gọn, tiện lợi di chuyển.", SortOrder = 2 },
                new Category { Id = 3, Name = "Gaming", Description = "Tai nghe gaming với mic chống ồn, âm thanh vòm.", SortOrder = 3 },
                new Category { Id = 4, Name = "Sport", Description = "Tai nghe thể thao chống nước, ôm khít tai.", SortOrder = 4 });
            db.SaveChanges();
        }

        if (!db.Coupons.Any())
        {
            db.Coupons.AddRange(
                new Coupon { Id = 1, Code = "WELCOME10", DiscountPercent = 10, MinOrderAmount = 0, MaxUsage = 0, IsActive = true },
                new Coupon { Id = 2, Code = "VIP20", DiscountPercent = 20, MinOrderAmount = 5_000_000, MaxUsage = 50, IsActive = true },
                new Coupon { Id = 3, Code = "SALE15", DiscountPercent = 15, MinOrderAmount = 3_000_000, MaxUsage = 100, IsActive = true });
            db.SaveChanges();
        }

        if (!db.Products.Any())
        {
            db.Products.AddRange(
                new Product { Id = 1, Name = "Sony WH-1000XM5", Brand = "Sony", Price = 8_490_000, Stock = 35, CategoryId = 1, ConcurrencyStamp = Guid.NewGuid().ToString(), CreatedDate = DateTime.UtcNow },
                new Product { Id = 2, Name = "Apple AirPods Pro 2", Brand = "Apple", Price = 6_190_000, SalePrice = 5_490_000, SaleEndDate = new DateTime(2026, 12, 31), Stock = 40, CategoryId = 2, ConcurrencyStamp = Guid.NewGuid().ToString(), CreatedDate = DateTime.UtcNow },
                new Product { Id = 3, Name = "Samsung Galaxy Buds2 Pro", Brand = "Samsung", Price = 4_490_000, Stock = 30, CategoryId = 2, ConcurrencyStamp = Guid.NewGuid().ToString(), CreatedDate = DateTime.UtcNow },
                new Product { Id = 4, Name = "SteelSeries Arctis Nova Pro", Brand = "SteelSeries", Price = 7_990_000, SalePrice = 6_990_000, SaleEndDate = new DateTime(2026, 6, 30), Stock = 15, CategoryId = 3, ConcurrencyStamp = Guid.NewGuid().ToString(), CreatedDate = DateTime.UtcNow },
                new Product { Id = 5, Name = "JBL Endurance Peak 3", Brand = "JBL", Price = 2_990_000, Stock = 50, CategoryId = 4, ConcurrencyStamp = Guid.NewGuid().ToString(), CreatedDate = DateTime.UtcNow },
                new Product { Id = 6, Name = "Bose QuietComfort Ultra", Brand = "Bose", Price = 9_290_000, Stock = 20, CategoryId = 1, ConcurrencyStamp = Guid.NewGuid().ToString(), CreatedDate = DateTime.UtcNow });
            db.SaveChanges();

            db.ProductVariants.AddRange(
                new ProductVariant { Id = 1, ProductId = 1, Color = "Đen", OptionName = "Mặc định", PriceType = "fixed", Price = 8_490_000, Stock = 25, SKU = "SONY-XM5-BLK" },
                new ProductVariant { Id = 2, ProductId = 1, Color = "Bạc", OptionName = "Mặc định", PriceType = "fixed", Price = 8_490_000, Stock = 10, SKU = "SONY-XM5-SLV" },
                new ProductVariant { Id = 3, ProductId = 2, Color = "Trắng", OptionName = "Mặc định", PriceType = "fixed", Price = 6_190_000, Stock = 20, SKU = "APP-AIRPOD2-WHT" },
                new ProductVariant { Id = 4, ProductId = 2, Color = "Đen", OptionName = "Mặc định", PriceType = "fixed", Price = 5_490_000, Stock = 20, SKU = "APP-AIRPOD2-BLK" },
                new ProductVariant { Id = 5, ProductId = 3, Color = "Tím", OptionName = "Mặc định", PriceType = "fixed", Price = 4_490_000, Stock = 15, SKU = "SAM-BUDS2P-PRP" },
                new ProductVariant { Id = 6, ProductId = 3, Color = "Đen", OptionName = "Mặc định", PriceType = "fixed", Price = 4_490_000, Stock = 15, SKU = "SAM-BUDS2P-BLK" },
                new ProductVariant { Id = 7, ProductId = 4, Color = "Đen", OptionName = "Có Mic - 3.5mm", PriceType = "fixed", Price = 7_990_000, Stock = 8, SKU = "STL-NOVA-MIC35" },
                new ProductVariant { Id = 8, ProductId = 4, Color = "Đen", OptionName = "Có Mic - USB-C", PriceType = "fixed", Price = 8_490_000, Stock = 7, SKU = "STL-NOVA-MICUSB" },
                new ProductVariant { Id = 9, ProductId = 5, Color = "Đen", OptionName = "Mặc định", PriceType = "fixed", Price = 2_990_000, Stock = 30, SKU = "JBL-PEAK3-BLK" },
                new ProductVariant { Id = 10, ProductId = 5, Color = "Xanh", OptionName = "Mặc định", PriceType = "fixed", Price = 2_990_000, Stock = 20, SKU = "JBL-PEAK3-BLU" },
                new ProductVariant { Id = 11, ProductId = 6, Color = "Đen", OptionName = "Mặc định", PriceType = "fixed", Price = 9_290_000, Stock = 12, SKU = "BOSE-QCU-BLK" },
                new ProductVariant { Id = 12, ProductId = 6, Color = "Trắng", OptionName = "Mặc định", PriceType = "fixed", Price = 9_290_000, Stock = 8, SKU = "BOSE-QCU-WHT" });
            db.SaveChanges();
        }
    }
}

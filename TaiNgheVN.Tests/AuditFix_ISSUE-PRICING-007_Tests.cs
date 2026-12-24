using System.Security.Claims;
using System.Text.Json;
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

namespace TaiNgheVN.Tests;

/// <summary>
/// Regression tests for ISSUE-PRICING-007:
/// - Cart page / MiniCartJson must apply the current user's membership discount (Bronze/Silver/Gold cap)
///   and agree with Checkout/Index, Checkout/SummaryJson and PlaceOrder (no double discount).
/// - MiniCartJson and Checkout/SummaryJson must revalidate the Session coupon against the DB
///   (expired/disabled/max usage/min order) and clear stale Session coupon keys.
/// - Cart/Index view and offcanvas must use the shared summary and show membership/coupon lines.
/// </summary>
public class AuditFix_ISSUE_PRICING_007_Tests
{
    private const string CouponCodeKey = "CouponCode";
    private const string CouponDiscountKey = "CouponDiscount";
    private const string CouponMaxDiscountKey = "CouponMaxDiscount";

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
            return $"/{actionContext.Controller ?? "Checkout"}/{actionContext.Action}{qs}";
        }

        public string? Content(string? contentPath) => contentPath ?? "";
        public bool IsLocalUrl(string? url) => !string.IsNullOrEmpty(url) && url.StartsWith('/');
        public string? Link(string? routeName, object? values) => "/";
        public string? RouteUrl(UrlRouteContext routeContext) => "/";
    }

    private sealed class CountingEmailSender : IEmailSender
    {
        public int SendCount { get; private set; }
        public Task SendEmailAsync(string toEmail, string subject, string htmlBody)
        {
            SendCount++;
            return Task.CompletedTask;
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

    private sealed record DisposableEnv(
        SqliteConnection Connection,
        ServiceProvider Services,
        AppDbContext Db) : IDisposable
    {
        public void Dispose()
        {
            Db.Dispose();
            Services.Dispose();
            Connection.Dispose();
        }
    }

    private sealed record Harness(
        DefaultHttpContext Http,
        FakeSession Session,
        DbCartService CartService,
        CartController CartController,
        CheckoutController CheckoutController);

    private static async Task<DisposableEnv> CreateEnvAsync()
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();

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
        })
        .AddEntityFrameworkStores<AppDbContext>()
        .AddDefaultTokenProviders();
        services.AddHttpContextAccessor();
        services.AddSingleton<IWebHostEnvironment>(new FakeWebHostEnvironment("Development"));
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Site:BaseUrl"] = "https://tainghe.vn"
            })
            .Build());

        var sp = services.BuildServiceProvider();
        var db = sp.GetRequiredService<AppDbContext>();
        // DB-011 guard: build the SQLite schema through the real EF migrations, never EnsureCreated.
        await db.Database.MigrateAsync();
        return new DisposableEnv(connection, sp, db);
    }

    private static ClaimsPrincipal MakePrincipal(AppUser user)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, user.Id),
            new(ClaimTypes.Name, user.UserName ?? user.Email ?? "user"),
            new(ClaimTypes.Email, user.Email ?? "")
        };
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "TestAuth"));
    }

    private static async Task<AppUser> CreateUserAsync(DisposableEnv env, string email, int membershipPoints)
    {
        var userManager = env.Services.GetRequiredService<UserManager<AppUser>>();
        var user = new AppUser
        {
            UserName = email,
            Email = email,
            FullName = "Pricing 007 User",
            EmailConfirmed = true,
            MembershipPoints = membershipPoints
        };
        var created = await userManager.CreateAsync(user, "Test@123");
        Assert.True(created.Succeeded, string.Join("; ", created.Errors.Select(e => e.Description)));
        return user;
    }

    private static Harness BuildHarness(DisposableEnv env, AppUser? user)
    {
        var session = new FakeSession();
        var http = new DefaultHttpContext
        {
            Session = session,
            RequestServices = env.Services,
            User = user is null ? new ClaimsPrincipal(new ClaimsIdentity()) : MakePrincipal(user)
        };
        http.Request.Scheme = "https";
        http.Request.Host = new HostString("tainghe.vn");
        http.RequestAborted = CancellationToken.None;

        var accessor = env.Services.GetRequiredService<IHttpContextAccessor>();
        accessor.HttpContext = http;

        var cartService = new DbCartService(accessor, env.Db);
        var cartController = new CartController(cartService, new ProductRepository(env.Db), env.Db);
        var cartCtx = new ControllerContext { HttpContext = http };
        cartController.ControllerContext = cartCtx;
        cartController.TempData = new TempDataDictionary(http, new DummyTempDataProvider());
        cartController.Url = new SimpleUrlHelper(cartCtx);

        var checkout = new CheckoutController(
            new ProductRepository(env.Db),
            new OrderRepository(env.Db),
            cartService,
            env.Db,
            env.Services.GetRequiredService<UserManager<AppUser>>(),
            new CountingEmailSender(),
            new NoopHubContext<AdminHub>(),
            new StockService(env.Db),
            NullLogger<CheckoutController>.Instance,
            env.Services.GetRequiredService<IWebHostEnvironment>(),
            Options.Create(new VietQrOptions()));
        var checkoutCtx = new ControllerContext { HttpContext = http };
        checkout.ControllerContext = checkoutCtx;
        checkout.TempData = new TempDataDictionary(http, new DummyTempDataProvider());
        checkout.Url = new SimpleUrlHelper(checkoutCtx);

        return new Harness(http, session, cartService, cartController, checkout);
    }

    private static async Task<int> SeedPlainProductAsync(DisposableEnv env, long price, int stock = 10)
    {
        var product = new Product
        {
            Name = "PRICING007 Headphone",
            Price = price,
            Stock = stock
        };
        env.Db.Products.Add(product);
        await env.Db.SaveChangesAsync();
        env.Db.ChangeTracker.Clear();
        return product.Id;
    }

    private static async Task SeedCouponAsync(
        DisposableEnv env, string code, int discountPercent, long minOrderAmount = 0,
        long maxDiscountAmount = 0, int maxUsage = 100)
    {
        env.Db.Coupons.Add(new Coupon
        {
            Code = code,
            DiscountPercent = discountPercent,
            MinOrderAmount = minOrderAmount,
            MaxDiscountAmount = maxDiscountAmount,
            IsActive = true,
            ExpiryDate = DateTime.UtcNow.AddDays(30),
            MaxUsage = maxUsage,
            TimesUsed = 0
        });
        await env.Db.SaveChangesAsync();
        env.Db.ChangeTracker.Clear();
    }

    private static JsonElement ReadJson(IActionResult result)
    {
        var json = Assert.IsType<JsonResult>(result);
        Assert.NotNull(json.Value);
        return JsonSerializer.SerializeToElement(json.Value);
    }

    private static void AssertJsonSuccess(IActionResult result)
    {
        var root = ReadJson(result);
        Assert.True(root.GetProperty("success").GetBoolean(), root.ToString());
    }

    private static void AssertCouponSessionCleared(FakeSession session)
    {
        Assert.Null(session.GetString(CouponCodeKey));
        Assert.Null(session.GetInt32(CouponDiscountKey));
        Assert.Null(session.GetString(CouponMaxDiscountKey));
    }

    private static CheckoutViewModel NewValidCheckoutVm() => new()
    {
        ShippingName = "Pricing 007 User",
        ShippingProvince = "Thành phố Hồ Chí Minh",
        ShippingDistrict = "Quận Tân Phú",
        ShippingAddress = "123 Pricing Street",
        ShippingPhone = "0901234567",
        PaymentMethod = PaymentMethod.COD,
        SaveAddress = false
    };

    [Theory]
    [InlineData(0, 1_000_000, 0, 0)]             // Bronze
    [InlineData(2_000, 1_000_000, 30_000, 3)]     // Silver 3%
    [InlineData(2_000, 12_000_000, 250_000, 3)]   // Silver cap 250k (raw 360k)
    [InlineData(10_000, 2_000_000, 100_000, 5)]   // Gold 5%
    [InlineData(10_000, 12_000_000, 500_000, 5)]  // Gold cap 500k (raw 600k)
    public async Task CartPageAndMiniCartAndCheckout_ApplyMembershipDiscount_WithCap_AndAgree(
        int points, long price, long expectedMembershipDiscount, int expectedMembershipPercent)
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, $"pricing007.tier.{points}.{price}@test.vn", points);
        var productId = await SeedPlainProductAsync(env, price);
        var h = BuildHarness(env, user);
        var expectedGoodsTotal = price - expectedMembershipDiscount;

        AssertJsonSuccess(await h.CartController.AddJson(productId, variantId: 0, quantity: 1));

        var mini = ReadJson(h.CartController.MiniCartJson());
        Assert.Equal(price, mini.GetProperty("subtotal").GetInt64());
        Assert.Equal(expectedMembershipDiscount, mini.GetProperty("membershipDiscountAmount").GetInt64());
        Assert.Equal(expectedMembershipPercent, mini.GetProperty("membershipDiscountPercent").GetInt32());
        Assert.Equal(expectedGoodsTotal, mini.GetProperty("goodsTotal").GetInt64());
        Assert.Equal(expectedGoodsTotal, mini.GetProperty("finalTotal").GetInt64());

        var cartPage = Assert.IsType<ViewResult>(await h.CartController.Index());
        Assert.IsAssignableFrom<IEnumerable<CartItem>>(cartPage.Model);
        Assert.NotNull(h.CartController.ViewData["Summary"]);
        Assert.Equal(price, Convert.ToInt64(h.CartController.ViewData["Total"]));
        Assert.Equal(expectedMembershipDiscount, Convert.ToInt64(h.CartController.ViewData["MembershipDiscountAmount"]));
        Assert.Equal(expectedMembershipPercent, Convert.ToInt32(h.CartController.ViewData["MembershipDiscountPercent"]));
        Assert.Equal(expectedGoodsTotal, Convert.ToInt64(h.CartController.ViewData["FinalTotal"]));

        var summary = ReadJson(await h.CheckoutController.SummaryJson(province: "Thành phố Hồ Chí Minh", district: "Quận Tân Phú"));
        var inner = summary.GetProperty("summary");
        Assert.Equal(price, inner.GetProperty("subtotal").GetInt64());
        Assert.Equal(expectedMembershipDiscount, inner.GetProperty("discountAmount").GetInt64());
        Assert.Equal(expectedMembershipDiscount, inner.GetProperty("membershipDiscountAmount").GetInt64());
        Assert.Equal(expectedMembershipPercent, inner.GetProperty("membershipDiscountPercent").GetInt32());
        Assert.Equal(expectedGoodsTotal, inner.GetProperty("grandTotal").GetInt64());
        Assert.Equal(expectedGoodsTotal, inner.GetProperty("goodsTotal").GetInt64());

        var checkoutVm = Assert.IsType<CheckoutViewModel>(
            Assert.IsType<ViewResult>(await h.CheckoutController.Index()).Model);
        Assert.Equal(price, checkoutVm.Subtotal);
        Assert.Equal(expectedMembershipDiscount, checkoutVm.DiscountAmount);
        Assert.Equal(expectedMembershipPercent, checkoutVm.DiscountPercent);
        Assert.Equal(expectedGoodsTotal, checkoutVm.GrandTotal);
    }

    [Theory]
    [InlineData("expired")]
    [InlineData("disabled")]
    [InlineData("maxusage")]
    [InlineData("minorder")]
    public async Task MiniCartJson_RevalidatesStaleSessionCoupon_ClearsSession_AndKeepsMembershipDiscount(string scenario)
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, $"pricing007.stale.mini.{scenario}@test.vn", membershipPoints: 2_000);
        var productId = await SeedPlainProductAsync(env, 1_000_000);
        await SeedCouponAsync(env, "STALE10", discountPercent: 10);
        var h = BuildHarness(env, user);

        AssertJsonSuccess(await h.CartController.AddJson(productId, variantId: 0, quantity: 1));
        AssertJsonSuccess(await h.CartController.ApplyCouponJson("STALE10"));
        Assert.Equal("STALE10", h.Session.GetString(CouponCodeKey));
        Assert.Equal(10, h.Session.GetInt32(CouponDiscountKey));

        env.Db.ChangeTracker.Clear();
        var coupon = await env.Db.Coupons.SingleAsync(c => c.Code == "STALE10");
        switch (scenario)
        {
            case "expired":
                coupon.ExpiryDate = DateTime.UtcNow.AddDays(-1);
                break;
            case "disabled":
                coupon.IsActive = false;
                break;
            case "maxusage":
                coupon.MaxUsage = 1;
                coupon.TimesUsed = 1;
                break;
            case "minorder":
                coupon.MinOrderAmount = 2_000_000;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(scenario));
        }
        await env.Db.SaveChangesAsync();
        env.Db.ChangeTracker.Clear();

        var mini = ReadJson(h.CartController.MiniCartJson());
        Assert.Equal(JsonValueKind.Null, mini.GetProperty("couponCode").ValueKind);
        Assert.Equal(0, mini.GetProperty("couponDiscountPercent").GetInt32());
        Assert.Equal(0, mini.GetProperty("couponAmount").GetInt64());
        AssertCouponSessionCleared(h.Session);
        // Membership discount (Silver 3%) must remain applied after the stale coupon is removed.
        Assert.Equal(30_000, mini.GetProperty("membershipDiscountAmount").GetInt64());
        Assert.Equal(970_000, mini.GetProperty("finalTotal").GetInt64());
    }

    [Fact]
    public async Task CheckoutSummaryJson_RevalidatesStaleSessionCoupon_ClearsSession_AndKeepsMembershipDiscount()
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, "pricing007.stale.checkout@test.vn", membershipPoints: 2_000);
        var productId = await SeedPlainProductAsync(env, 1_000_000);
        await SeedCouponAsync(env, "STALE10", discountPercent: 10);
        var h = BuildHarness(env, user);

        AssertJsonSuccess(await h.CartController.AddJson(productId, variantId: 0, quantity: 1));
        AssertJsonSuccess(await h.CartController.ApplyCouponJson("STALE10"));
        Assert.Equal("STALE10", h.Session.GetString(CouponCodeKey));

        env.Db.ChangeTracker.Clear();
        var coupon = await env.Db.Coupons.SingleAsync(c => c.Code == "STALE10");
        coupon.IsActive = false;
        await env.Db.SaveChangesAsync();
        env.Db.ChangeTracker.Clear();

        var summary = ReadJson(await h.CheckoutController.SummaryJson(province: "Thành phố Hồ Chí Minh", district: "Quận Tân Phú"));
        var inner = summary.GetProperty("summary");
        Assert.Equal(JsonValueKind.Null, inner.GetProperty("couponCode").ValueKind);
        Assert.Equal(0, inner.GetProperty("couponDiscountAmount").GetInt64());
        Assert.Equal(30_000, inner.GetProperty("discountAmount").GetInt64());
        Assert.Equal(970_000, inner.GetProperty("grandTotal").GetInt64());
        AssertCouponSessionCleared(h.Session);
    }

    [Fact]
    public async Task SilverWithCoupon_NoDoubleDiscount_AllSurfacesAgree_AndPlaceOrderPersistsSnapshots()
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, "pricing007.placeorder@test.vn", membershipPoints: 2_000);
        var productId = await SeedPlainProductAsync(env, 1_000_000);
        await SeedCouponAsync(env, "C10", discountPercent: 10);
        var h = BuildHarness(env, user);

        AssertJsonSuccess(await h.CartController.AddJson(productId, variantId: 0, quantity: 1));
        AssertJsonSuccess(await h.CartController.ApplyCouponJson("C10"));

        // Membership 3% of 1,000,000 = 30,000; coupon 10% of 1,000,000 = 100,000.
        // Both are calculated on the same subtotal (stacked additively, not compounded):
        // goods total = 1,000,000 - 30,000 - 100,000 = 870,000.
        var mini = ReadJson(h.CartController.MiniCartJson());
        Assert.Equal(1_000_000, mini.GetProperty("subtotal").GetInt64());
        Assert.Equal(30_000, mini.GetProperty("membershipDiscountAmount").GetInt64());
        Assert.Equal(100_000, mini.GetProperty("couponAmount").GetInt64());
        Assert.Equal(870_000, mini.GetProperty("finalTotal").GetInt64());

        var cartPage = Assert.IsType<ViewResult>(await h.CartController.Index());
        Assert.IsAssignableFrom<IEnumerable<CartItem>>(cartPage.Model);
        Assert.Equal(870_000, Convert.ToInt64(h.CartController.ViewData["FinalTotal"]));
        Assert.Equal(30_000, Convert.ToInt64(h.CartController.ViewData["MembershipDiscountAmount"]));
        Assert.Equal(100_000, Convert.ToInt64(h.CartController.ViewData["CouponAmount"]));

        var summary = ReadJson(await h.CheckoutController.SummaryJson(province: "Thành phố Hồ Chí Minh", district: "Quận Tân Phú"));
        var inner = summary.GetProperty("summary");
        Assert.Equal(1_000_000, inner.GetProperty("subtotal").GetInt64());
        Assert.Equal(30_000, inner.GetProperty("discountAmount").GetInt64());
        Assert.Equal(100_000, inner.GetProperty("couponDiscountAmount").GetInt64());
        Assert.Equal(870_000, inner.GetProperty("grandTotal").GetInt64());
        Assert.Equal(870_000, summary.GetProperty("grandWithShip").GetInt64());

        var checkoutVm = Assert.IsType<CheckoutViewModel>(
            Assert.IsType<ViewResult>(await h.CheckoutController.Index()).Model);
        Assert.Equal(30_000, checkoutVm.DiscountAmount);
        Assert.Equal(100_000, checkoutVm.CouponDiscountAmount);
        Assert.Equal(870_000, checkoutVm.GrandTotal);

        var placeResult = await h.CheckoutController.PlaceOrder(NewValidCheckoutVm());
        var redirect = Assert.IsType<RedirectToActionResult>(placeResult);
        Assert.Equal("Success", redirect.ActionName);

        env.Db.ChangeTracker.Clear();
        var order = await env.Db.Orders.AsNoTracking().SingleAsync();
        Assert.Equal(1_000_000, order.Total);
        Assert.Equal(3, order.DiscountPercent);
        Assert.Equal(30_000, order.MembershipDiscountAmount);
        Assert.Equal("C10", order.CouponCode);
        Assert.Equal(10, order.CouponDiscountPercent);
        Assert.Equal(100_000, order.CouponDiscountAmount);
        Assert.Equal(0, order.ShippingFee);
        Assert.Equal(870_000, order.DiscountedTotal);
        AssertCouponSessionCleared(h.Session);
        Assert.Empty(h.CartService.GetCart());
    }

    [Fact]
    public void CartViewAndOffcanvas_UseSharedSummary_AndDisplayMembershipDiscount()
    {
        var cartView = File.ReadAllText(ResolveRepoFile(
            "TaiNgheVN.Web", "Views", "Cart", "Index.cshtml"));
        Assert.DoesNotContain("GrandTotal(total, 0", cartView);
        Assert.DoesNotContain("OrderMath.GrandTotal", cartView);
        Assert.Contains("Giảm thành viên", cartView);
        Assert.Contains("MembershipDiscountAmount", cartView);
        Assert.Contains("GoodsTotal", cartView);

        var layout = File.ReadAllText(ResolveRepoFile(
            "TaiNgheVN.Web", "Views", "Shared", "_Layout.cshtml"));
        Assert.Contains("minicartMemberRow", layout);
        Assert.Contains("minicartCouponRow", layout);
        Assert.Contains("minicartTotal", layout);

        var siteJs = File.ReadAllText(ResolveRepoFile(
            "TaiNgheVN.Web", "wwwroot", "js", "site.js"));
        Assert.Contains("membershipDiscountAmount", siteJs);
        Assert.Contains("minicartMemberRow", siteJs);
        Assert.Contains("minicartCouponRow", siteJs);
        Assert.Contains("cart.finalTotalFormatted", siteJs);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("disabled")]
    [InlineData("expired")]
    [InlineData("maxusage")]
    public async Task ApplyCouponJson_InvalidDisabledExpiredOrMaxed_ReturnsUnifiedMessageWithoutLeakingDisabledState(string scenario)
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, $"pricing007.unified.{scenario}@test.vn", membershipPoints: 0);
        var productId = await SeedPlainProductAsync(env, 1_000_000);
        if (scenario != "missing")
        {
            await SeedCouponAsync(env, "UNIFIED10", discountPercent: 10);
            var coupon = await env.Db.Coupons.SingleAsync(c => c.Code == "UNIFIED10");
            if (scenario == "disabled") coupon.IsActive = false;
            else if (scenario == "expired") coupon.ExpiryDate = DateTime.UtcNow.AddDays(-1);
            else if (scenario == "maxusage") { coupon.MaxUsage = 1; coupon.TimesUsed = 1; }
            await env.Db.SaveChangesAsync();
            env.Db.ChangeTracker.Clear();
        }

        var h = BuildHarness(env, user);
        AssertJsonSuccess(await h.CartController.AddJson(productId, variantId: 0, quantity: 1));

        var json = ReadJson(await h.CartController.ApplyCouponJson("UNIFIED10"));
        Assert.False(json.GetProperty("success").GetBoolean());
        var msg = json.GetProperty("message").GetString() ?? string.Empty;
        Assert.Equal(CartSummaryService.InvalidCouponMessage, msg);
        Assert.DoesNotContain("vô hiệu", msg, StringComparison.OrdinalIgnoreCase);
    }

    private static string ResolveRepoFile(params string[] relativePath)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "TaiNgheVN.sln")))
                return Path.Combine(new[] { dir.FullName }.Concat(relativePath).ToArray());
            dir = dir.Parent;
        }
        throw new InvalidOperationException("Could not locate repository root (TaiNgheVN.sln).");
    }
}

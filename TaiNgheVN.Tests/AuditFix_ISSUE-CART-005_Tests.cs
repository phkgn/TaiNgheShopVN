using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.Routing;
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
using TaiNgheVN.Core.Pricing;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Infrastructure.Repositories;
using TaiNgheVN.Infrastructure.Services;
using TaiNgheVN.Web.Controllers;
using TaiNgheVN.Web.Hubs;
using TaiNgheVN.Web.Models;
using TaiNgheVN.Web.Services;

namespace TaiNgheVN.Tests;

/// <summary>
/// Regression tests for ISSUE-CART-005: the anonymous session cart must not display or
/// validate coupons against the UnitPrice snapshot captured when the item was added.
/// Every cart read (GetCart/GetTotal/MiniCartJson/Cart page/ApplyCoupon/Revalidate) and
/// the checkout summary must reflect the current DB price/variant/sale window.
/// </summary>
public class AuditFix_ISSUE_CART_005_Tests
{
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
            return $"/{actionContext.Controller ?? "Cart"}/{actionContext.Action}{qs}";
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

    private sealed class NullPaymentGateway : IPaymentGateway
    {
        public Task<PaymentResult> ProcessPayment(Order order)
            => Task.FromResult(PaymentResult.Success($"MOCK-{order.Id}", "Mock approved."));
    }

    private sealed class UnusedMoMoService : IMoMoPaymentService
    {
        public Task<MoMoCreatePaymentResult> CreatePaymentAsync(
            Order order, string redirectUrl, string ipnUrl, CancellationToken cancellationToken = default)
            => Task.FromResult(MoMoCreatePaymentResult.Failure("Not used in CART-005 tests."));
        public Task<MoMoQueryPaymentResult> QueryPaymentAsync(string momoOrderId, CancellationToken cancellationToken = default)
            => Task.FromResult(MoMoQueryPaymentResult.Failure("Not used in CART-005 tests."));
        public bool VerifyCallbackSignature(MoMoCallbackPayload payload) => false;
        public bool TryParseOrderId(string? momoOrderId, out int orderId) { orderId = 0; return false; }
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
        CartController CartController,
        CheckoutController CheckoutController,
        DbCartService CartService,
        DefaultHttpContext Http,
        FakeSession Session);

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
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());

        var sp = services.BuildServiceProvider();
        var db = sp.GetRequiredService<AppDbContext>();
        // DB-011 guard: build the SQLite schema through the real EF migrations.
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

    private static async Task<AppUser> CreateUserAsync(DisposableEnv env, string email)
    {
        var userManager = env.Services.GetRequiredService<UserManager<AppUser>>();
        var user = new AppUser
        {
            UserName = email,
            Email = email,
            FullName = "Cart Stale User",
            EmailConfirmed = true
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
            new NullPaymentGateway(),
            new UnusedMoMoService(),
            Options.Create(new MoMoOptions()),
            new StockService(env.Db),
            env.Services.GetRequiredService<IConfiguration>(),
            NullLogger<CheckoutController>.Instance,
            env.Services.GetRequiredService<IWebHostEnvironment>(),
            Options.Create(new VietQrOptions()));
        var checkoutCtx = new ControllerContext { HttpContext = http };
        checkout.ControllerContext = checkoutCtx;
        checkout.TempData = new TempDataDictionary(http, new DummyTempDataProvider());
        checkout.Url = new SimpleUrlHelper(checkoutCtx);

        return new Harness(cartController, checkout, cartService, http, session);
    }

    private static async Task<(int ProductId, int VariantId)> SeedVariantProductAsync(
        DisposableEnv env, long price, long? salePrice, DateTime? saleEnd, int stock = 10)
    {
        var product = new Product
        {
            Name = "CART005 Variant Headphone",
            Price = price,
            SalePrice = salePrice,
            SaleEndDate = saleEnd,
            Stock = 0
        };
        var variant = new ProductVariant
        {
            Color = "Đen",
            OptionName = "Có Mic",
            PriceType = "base",
            Stock = stock,
            SKU = $"CART005-V-{Guid.NewGuid():N}"
        };
        product.Variants.Add(variant);
        product.SyncStockFromVariants();
        env.Db.Products.Add(product);
        await env.Db.SaveChangesAsync();
        env.Db.ChangeTracker.Clear();
        return (product.Id, variant.Id);
    }

    private static async Task<int> SeedPlainProductAsync(
        DisposableEnv env, long price, long? salePrice, DateTime? saleEnd, int stock = 10)
    {
        var product = new Product
        {
            Name = "CART005 Plain Headphone",
            Price = price,
            SalePrice = salePrice,
            SaleEndDate = saleEnd,
            Stock = stock
        };
        env.Db.Products.Add(product);
        await env.Db.SaveChangesAsync();
        env.Db.ChangeTracker.Clear();
        return product.Id;
    }

    private static async Task SeedCouponAsync(
        DisposableEnv env, string code, int discountPercent, long minOrderAmount, long maxDiscount = 0)
    {
        env.Db.Coupons.Add(new Coupon
        {
            Code = code,
            DiscountPercent = discountPercent,
            MinOrderAmount = minOrderAmount,
            MaxDiscountAmount = maxDiscount,
            IsActive = true,
            ExpiryDate = DateTime.UtcNow.AddDays(30),
            MaxUsage = 10,
            TimesUsed = 0
        });
        await env.Db.SaveChangesAsync();
        env.Db.ChangeTracker.Clear();
    }

    private static async Task UpdateProductPricesAsync(
        DisposableEnv env, int productId, long price, long? salePrice, DateTime? saleEnd)
    {
        env.Db.ChangeTracker.Clear();
        var product = await env.Db.Products.SingleAsync(p => p.Id == productId);
        product.Price = price;
        product.SalePrice = salePrice;
        product.SaleEndDate = saleEnd;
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

    private static CheckoutController.PlaceOrderJsonDto NewDto() => new()
    {
        ShippingName = "Cart Stale User",
        ShippingProvince = "Thành phố Hồ Chí Minh",
        ShippingDistrict = "Quận Tân Phú",
        ShippingAddress = "123 Cart Stale Street",
        ShippingPhone = "0901234567",
        PaymentMethod = "COD",
        SaveAddress = false
    };

    [Fact]
    public async Task AnonymousSessionCart_PriceAndSaleChanges_ReflectLiveDbPriceInGetCartMiniCartAndCartPage()
    {
        using var env = await CreateEnvAsync();
        var (productId, variantId) = await SeedVariantProductAsync(
            env, price: 10_000_000, salePrice: 8_000_000, saleEnd: DateTime.UtcNow.AddDays(2));
        var h = BuildHarness(env, user: null);

        AssertJsonSuccess(await h.CartController.AddJson(productId, variantId, 2));

        var initial = ReadJson(h.CartController.MiniCartJson());
        Assert.Equal(8_000_000, initial.GetProperty("items")[0].GetProperty("unitPrice").GetInt64());
        Assert.Equal(16_000_000, initial.GetProperty("subtotal").GetInt64());
        Assert.Equal(16_000_000, initial.GetProperty("finalTotal").GetInt64());

        // Sale expires: DB price returns to 10,000,000 even though the session was added while on sale.
        await UpdateProductPricesAsync(env, productId, price: 10_000_000, salePrice: 8_000_000, saleEnd: DateTime.UtcNow.AddDays(-1));

        var live = h.CartService.GetCart();
        var line = Assert.Single(live);
        Assert.Equal(10_000_000, line.UnitPrice);
        Assert.Equal(20_000_000, line.Subtotal);
        Assert.Equal(20_000_000, h.CartService.GetTotal());

        var afterExpiry = ReadJson(h.CartController.MiniCartJson());
        Assert.Equal(10_000_000, afterExpiry.GetProperty("items")[0].GetProperty("unitPrice").GetInt64());
        Assert.Equal(20_000_000, afterExpiry.GetProperty("items")[0].GetProperty("subtotal").GetInt64());
        Assert.Equal(20_000_000, afterExpiry.GetProperty("subtotal").GetInt64());
        Assert.Equal(20_000_000, afterExpiry.GetProperty("finalTotal").GetInt64());

        // New active sale at a different base price must also be reflected.
        await UpdateProductPricesAsync(env, productId, price: 12_000_000, salePrice: 9_000_000, saleEnd: DateTime.UtcNow.AddDays(2));

        var afterNewSale = ReadJson(h.CartController.MiniCartJson());
        Assert.Equal(9_000_000, afterNewSale.GetProperty("items")[0].GetProperty("unitPrice").GetInt64());
        Assert.Equal(18_000_000, afterNewSale.GetProperty("subtotal").GetInt64());

        var cartPage = Assert.IsType<ViewResult>(await h.CartController.Index());
        var model = Assert.IsAssignableFrom<IEnumerable<CartItem>>(cartPage.Model).ToList();
        Assert.Equal(9_000_000, Assert.Single(model).UnitPrice);
        Assert.Equal(18_000_000, Convert.ToInt64(h.CartController.ViewData["Total"]));
        Assert.Equal(0, await env.Db.UserCarts.AsNoTracking().CountAsync());
    }

    [Fact]
    public async Task AnonymousSessionCart_CouponMinOrder_RevalidatedAgainstLivePriceWhenPriceDrops()
    {
        using var env = await CreateEnvAsync();
        var productId = await SeedPlainProductAsync(env, price: 10_000_000, salePrice: null, saleEnd: null);
        await SeedCouponAsync(env, "LIVE9", discountPercent: 10, minOrderAmount: 9_000_000);
        var h = BuildHarness(env, user: null);

        AssertJsonSuccess(await h.CartController.AddJson(productId, variantId: 0, quantity: 1));
        AssertJsonSuccess(await h.CartController.ApplyCouponJson("LIVE9"));

        var beforeDrop = ReadJson(h.CartController.MiniCartJson());
        Assert.Equal("LIVE9", beforeDrop.GetProperty("couponCode").GetString());
        Assert.Equal(10_000_000, beforeDrop.GetProperty("subtotal").GetInt64());
        Assert.Equal(1_000_000, beforeDrop.GetProperty("couponAmount").GetInt64());

        // Price drops below the coupon MinOrderAmount after the coupon was accepted.
        await UpdateProductPricesAsync(env, productId, price: 8_000_000, salePrice: null, saleEnd: null);

        await h.CartController.Index();
        Assert.Null(h.CartController.ViewData["CouponCode"]);

        var afterDrop = ReadJson(h.CartController.MiniCartJson());
        Assert.Equal(JsonValueKind.Null, afterDrop.GetProperty("couponCode").ValueKind);
        Assert.Equal(0, afterDrop.GetProperty("couponAmount").GetInt64());
        Assert.Equal(8_000_000, afterDrop.GetProperty("subtotal").GetInt64());
        Assert.Equal(8_000_000, afterDrop.GetProperty("finalTotal").GetInt64());

        // Applying the coupon at the new live subtotal must also be rejected.
        var reapply = ReadJson(await h.CartController.ApplyCouponJson("LIVE9"));
        Assert.False(reapply.GetProperty("success").GetBoolean());
    }

    [Fact]
    public async Task AnonymousSessionCart_CouponMinOrder_UsesLivePriceWhenPriceIncreases()
    {
        using var env = await CreateEnvAsync();
        var productId = await SeedPlainProductAsync(env, price: 8_000_000, salePrice: null, saleEnd: null);
        await SeedCouponAsync(env, "LIVE9", discountPercent: 10, minOrderAmount: 9_000_000);
        var h = BuildHarness(env, user: null);

        AssertJsonSuccess(await h.CartController.AddJson(productId, variantId: 0, quantity: 1));

        // At add time the session snapshot was 8,000,000 (below min order).
        var rejected = ReadJson(await h.CartController.ApplyCouponJson("LIVE9"));
        Assert.False(rejected.GetProperty("success").GetBoolean());

        // DB price increases to 10,000,000 -> coupon must now be accepted on the live subtotal.
        await UpdateProductPricesAsync(env, productId, price: 10_000_000, salePrice: null, saleEnd: null);

        var accepted = ReadJson(await h.CartController.ApplyCouponJson("LIVE9"));
        Assert.True(accepted.GetProperty("success").GetBoolean(), accepted.ToString());
        Assert.Equal(10_000_000, accepted.GetProperty("cart").GetProperty("subtotal").GetInt64());
        Assert.Equal("LIVE9", accepted.GetProperty("cart").GetProperty("couponCode").GetString());
        Assert.Equal(1_000_000, accepted.GetProperty("cart").GetProperty("couponAmount").GetInt64());
        Assert.Equal(9_000_000, accepted.GetProperty("cart").GetProperty("finalTotal").GetInt64());
    }

    [Fact]
    public async Task AnonymousSessionCart_DeletedProductAndVariant_AreHandledSafelyWithoutStalePrice()
    {
        using var env = await CreateEnvAsync();
        var (variantProductId, variantId) = await SeedVariantProductAsync(
            env, price: 10_000_000, salePrice: 8_000_000, saleEnd: DateTime.UtcNow.AddDays(2), stock: 5);
        var plainProductId = await SeedPlainProductAsync(env, price: 5_000_000, salePrice: null, saleEnd: null, stock: 3);
        var h = BuildHarness(env, user: null);

        AssertJsonSuccess(await h.CartController.AddJson(variantProductId, variantId, 1));
        AssertJsonSuccess(await h.CartController.AddJson(plainProductId, 0, 1));

        env.Db.ChangeTracker.Clear();
        var variantProduct = await env.Db.Products.Include(p => p.Variants).SingleAsync(p => p.Id == variantProductId);
        env.Db.ProductVariants.Remove(variantProduct.Variants.Single());
        var plain = await env.Db.Products.SingleAsync(p => p.Id == plainProductId);
        env.Db.Products.Remove(plain);
        await env.Db.SaveChangesAsync();
        env.Db.ChangeTracker.Clear();

        var cart = h.CartService.GetCart();
        Assert.Equal(2, cart.Count);
        var variantLine = cart.Single(i => i.ProductId == variantProductId);
        var deletedLine = cart.Single(i => i.ProductId == plainProductId);
        Assert.Equal(0, variantLine.UnitPrice);
        Assert.Equal(0, deletedLine.UnitPrice);
        Assert.Equal(0, h.CartService.GetTotal());

        var summary = ReadJson(h.CartController.MiniCartJson());
        Assert.Equal(2, summary.GetProperty("items").GetArrayLength());
        Assert.Equal(0, summary.GetProperty("subtotal").GetInt64());
        Assert.Equal(0, summary.GetProperty("finalTotal").GetInt64());
        foreach (var item in summary.GetProperty("items").EnumerateArray())
            Assert.Equal(0, item.GetProperty("unitPrice").GetInt64());

        var cartPage = Assert.IsType<ViewResult>(await h.CartController.Index());
        var model = Assert.IsAssignableFrom<IEnumerable<CartItem>>(cartPage.Model).ToList();
        Assert.Equal(2, model.Count);
        Assert.All(model, i => Assert.Equal(0, i.UnitPrice));
        Assert.Equal(0, Convert.ToInt64(h.CartController.ViewData["Total"]));

        // Checkout must also fail safely instead of using the stale price.
        var checkoutPage = await h.CheckoutController.Index();
        var checkoutView = Assert.IsType<ViewResult>(checkoutPage);
        var vm = Assert.IsType<CheckoutViewModel>(checkoutView.Model);
        Assert.Equal(0, vm.Subtotal);
    }

    [Fact]
    public async Task AnonymousSessionCart_SummaryJsonAndCheckoutIndex_MatchLiveCartPriceAndOrderUsesLivePrice()
    {
        using var env = await CreateEnvAsync();
        var productId = await SeedPlainProductAsync(
            env, price: 10_000_000, salePrice: 8_000_000, saleEnd: DateTime.UtcNow.AddDays(2), stock: 10);
        var h = BuildHarness(env, user: null);

        AssertJsonSuccess(await h.CartController.AddJson(productId, variantId: 0, quantity: 2));

        var summaryBefore = ReadJson(await h.CheckoutController.SummaryJson(province: "Thành phố Hồ Chí Minh", district: "Quận Tân Phú"));
        Assert.Equal(16_000_000, summaryBefore.GetProperty("summary").GetProperty("subtotal").GetInt64());
        Assert.Equal(16_000_000, summaryBefore.GetProperty("summary").GetProperty("grandTotal").GetInt64());
        var indexBefore = Assert.IsType<CheckoutViewModel>(Assert.IsType<ViewResult>(await h.CheckoutController.Index()).Model);
        Assert.Equal(16_000_000, indexBefore.Subtotal);
        Assert.Equal(8_000_000, Assert.Single(indexBefore.Items).UnitPrice);

        // Sale expires after the guest added the items.
        await UpdateProductPricesAsync(env, productId, price: 10_000_000, salePrice: 8_000_000, saleEnd: DateTime.UtcNow.AddDays(-1));

        var mini = ReadJson(h.CartController.MiniCartJson());
        Assert.Equal(20_000_000, mini.GetProperty("subtotal").GetInt64());
        Assert.Equal(20_000_000, mini.GetProperty("finalTotal").GetInt64());

        var summaryAfter = ReadJson(await h.CheckoutController.SummaryJson(province: "Thành phố Hồ Chí Minh", district: "Quận Tân Phú"));
        Assert.Equal(20_000_000, summaryAfter.GetProperty("summary").GetProperty("subtotal").GetInt64());
        Assert.Equal(20_000_000, summaryAfter.GetProperty("summary").GetProperty("grandTotal").GetInt64());

        var indexAfter = Assert.IsType<CheckoutViewModel>(Assert.IsType<ViewResult>(await h.CheckoutController.Index()).Model);
        Assert.Equal(20_000_000, indexAfter.Subtotal);
        var checkoutLine = Assert.Single(indexAfter.Items);
        Assert.Equal(10_000_000, checkoutLine.UnitPrice);
        Assert.Equal(20_000_000, checkoutLine.Subtotal);

        // After login/merge the DB cart and the created order must use the same live DB price.
        var user = await CreateUserAsync(env, "cart005.order@test.vn");
        h.Http.User = MakePrincipal(user);
        h.CartService.MergeSessionCartIntoDb();
        await UpdateProductPricesAsync(env, productId, price: 12_000_000, salePrice: null, saleEnd: null);
        var authed = BuildHarness(env, user);

        var place = ReadJson(await authed.CheckoutController.PlaceOrderJson(NewDto()));
        Assert.True(place.GetProperty("success").GetBoolean(), place.ToString());

        env.Db.ChangeTracker.Clear();
        var order = await env.Db.Orders.AsNoTracking().Include(o => o.OrderItems).SingleAsync();
        Assert.Equal(24_000_000, order.Total);
        var orderItem = Assert.Single(order.OrderItems);
        Assert.Equal(12_000_000, orderItem.UnitPrice);
        Assert.Equal(2, orderItem.Quantity);
    }
}

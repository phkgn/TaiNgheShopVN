using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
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
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Infrastructure.Repositories;
using TaiNgheVN.Infrastructure.Services;
using TaiNgheVN.Web.Controllers;
using TaiNgheVN.Web.Hubs;
using TaiNgheVN.Web.Models;
using TaiNgheVN.Web.Services;

namespace TaiNgheVN.Tests;

/// <summary>
/// Regression tests for ISSUE-PRICING-009:
/// - Checkout re-price/order creation must validate the effective price actually charged
///   (Product.CurrentPrice / getVariantEffectivePrice) and reject zero/negative totals before
///   any Order/OrderItem/StockLog/Coupon/Points mutation.
/// - Cart add/buy-now/change-variant must reject zero/negative effective prices before adding.
/// - Admin Create/Edit must reject SalePrice &lt;= 0 or &gt;= Price while preserving valid sales.
/// </summary>
public class AuditFix_ISSUE_PRICING_009_Tests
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
            => Task.FromResult(MoMoCreatePaymentResult.Failure("Not used in PRICING-009 tests."));
        public Task<MoMoQueryPaymentResult> QueryPaymentAsync(string momoOrderId, CancellationToken cancellationToken = default)
            => Task.FromResult(MoMoQueryPaymentResult.Failure("Not used in PRICING-009 tests."));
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

    private sealed class FakeFileStorage : IFileStorageService
    {
        public Task<string> SaveFileAsync(FileUploadData file, string folderName)
            => Task.FromResult($"/user-uploads/{folderName}/{Guid.NewGuid():N}.jpg");

        public Task DeleteFileAsync(string filePath) => Task.CompletedTask;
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
            FullName = "Pricing Guard User",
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

    private static ProductsController CreateProductsController(DisposableEnv env)
    {
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.NameIdentifier, "admin-pricing-009"),
                new Claim(ClaimTypes.Name, "admin-pricing-009@test.vn"),
                new Claim(ClaimTypes.Role, "Admin")
            }, "TestAuth")),
            RequestServices = env.Services
        };
        http.Request.ContentType = "application/x-www-form-urlencoded";
        http.Request.Body = new MemoryStream();
        var accessor = new HttpContextAccessor { HttpContext = http };
        var controller = new ProductsController(
            new ProductRepository(env.Db),
            new FakeFileStorage(),
            env.Db,
            env.Services.GetRequiredService<UserManager<AppUser>>(),
            new AuditLogger(env.Db, accessor));
        var actionContext = new ActionContext(http, new RouteData(), new ActionDescriptor());
        controller.ControllerContext = new ControllerContext { HttpContext = http };
        controller.TempData = new TempDataDictionary(http, new DummyTempDataProvider());
        controller.Url = new SimpleUrlHelper(actionContext);
        return controller;
    }

    private static async Task<Product> SeedPlainProductAsync(
        DisposableEnv env, long price, int stock = 10, long? salePrice = null, DateTime? saleEnd = null)
    {
        var product = new Product
        {
            Name = $"PRICING009 Plain {Guid.NewGuid():N}"[..32],
            Price = price,
            SalePrice = salePrice,
            SaleEndDate = saleEnd,
            Stock = stock
        };
        env.Db.Products.Add(product);
        await env.Db.SaveChangesAsync();
        env.Db.ChangeTracker.Clear();
        return product;
    }

    private static async Task<(Product Product, ProductVariant Variant)> SeedVariantProductAsync(
        DisposableEnv env, long productPrice, string priceType, long variantPrice, int stock = 10,
        long? salePrice = null, DateTime? saleEnd = null)
    {
        var product = new Product
        {
            Name = $"PRICING009 Variant {Guid.NewGuid():N}"[..32],
            Price = productPrice,
            SalePrice = salePrice,
            SaleEndDate = saleEnd,
            Stock = 0
        };
        var variant = new ProductVariant
        {
            Color = "Đen",
            OptionName = "Tiêu chuẩn",
            PriceType = priceType,
            Price = variantPrice,
            Stock = stock,
            SKU = $"P009-{Guid.NewGuid():N}"[..20]
        };
        product.Variants.Add(variant);
        product.SyncStockFromVariants();
        env.Db.Products.Add(product);
        await env.Db.SaveChangesAsync();
        env.Db.ChangeTracker.Clear();
        return (product, variant);
    }

    private static async Task<(Product Product, ProductVariant ValidVariant, ProductVariant ZeroVariant)> SeedTwoVariantProductAsync(
        DisposableEnv env, long productPrice, long validPrice, long zeroPrice, int stock = 5)
    {
        var product = new Product
        {
            Name = $"PRICING009 TwoVariant {Guid.NewGuid():N}"[..36],
            Price = productPrice,
            Stock = 0
        };
        var valid = new ProductVariant
        {
            Color = "Đỏ",
            OptionName = "A",
            PriceType = "fixed",
            Price = validPrice,
            Stock = stock,
            SKU = $"P009A-{Guid.NewGuid():N}"[..20]
        };
        var invalid = new ProductVariant
        {
            Color = "Xanh",
            OptionName = "B",
            PriceType = "fixed",
            Price = zeroPrice,
            Stock = stock,
            SKU = $"P009B-{Guid.NewGuid():N}"[..20]
        };
        product.Variants.Add(valid);
        product.Variants.Add(invalid);
        product.SyncStockFromVariants();
        env.Db.Products.Add(product);
        await env.Db.SaveChangesAsync();
        env.Db.ChangeTracker.Clear();
        return (product, valid, invalid);
    }

    private static async Task SeedCouponAsync(DisposableEnv env, string code, int discountPercent)
    {
        env.Db.Coupons.Add(new Coupon
        {
            Code = code,
            DiscountPercent = discountPercent,
            MinOrderAmount = 0,
            MaxDiscountAmount = 0,
            IsActive = true,
            ExpiryDate = DateTime.UtcNow.AddDays(30),
            MaxUsage = 10,
            TimesUsed = 0
        });
        await env.Db.SaveChangesAsync();
        env.Db.ChangeTracker.Clear();
    }

    private static CheckoutViewModel ValidCheckoutVm() => new()
    {
        ShippingName = "Pricing Guard User",
        ShippingProvince = "Thành phố Hồ Chí Minh",
        ShippingDistrict = "Quận 1",
        ShippingAddress = "123 Pricing Street, Quận 1, TP.HCM",
        ShippingPhone = "0901234567",
        PaymentMethod = PaymentMethod.COD,
        SaveAddress = false
    };

    private static CheckoutController.PlaceOrderJsonDto ValidDto() => new()
    {
        ShippingName = "Pricing Guard User",
        ShippingProvince = "Thành phố Hồ Chí Minh",
        ShippingDistrict = "Quận 1",
        ShippingAddress = "123 Pricing Street, Quận 1, TP.HCM",
        ShippingPhone = "0901234567",
        PaymentMethod = "COD",
        SaveAddress = false
    };

    private static JsonElement ReadJson(IActionResult result)
    {
        var json = Assert.IsType<JsonResult>(result);
        Assert.NotNull(json.Value);
        return JsonSerializer.SerializeToElement(json.Value);
    }

    private static void AssertModelStateError(Controller controller, string expectedPart)
    {
        Assert.False(controller.ModelState.IsValid);
        var messages = controller.ModelState.Values.SelectMany(v => v.Errors).Select(e => e.ErrorMessage).ToList();
        Assert.Contains(messages, m => m.Contains(expectedPart, StringComparison.OrdinalIgnoreCase));
    }

    // =========================================================================
    // Checkout: non-variant effective price guard (CurrentPrice, not raw Price)
    // =========================================================================

    [Theory]
    [InlineData(0L)]
    [InlineData(-1_000L)]
    public async Task PlaceOrder_NonVariantZeroOrNegativeCurrentPrice_Rejected_NoOrderStockOrCouponEffects(long price)
    {
        using var env = await CreateEnvAsync();
        var product = await SeedPlainProductAsync(env, price, stock: 7);
        var user = await CreateUserAsync(env, $"p009-place-{price}@test.vn");
        var h = BuildHarness(env, user);
        h.CartService.AddItem(product.Id, product.Name, product.Price, product.ImageUrl, 2);

        var result = await h.CheckoutController.PlaceOrder(ValidCheckoutVm());

        Assert.IsType<ViewResult>(result);
        AssertModelStateError(h.CheckoutController, "không hợp lệ");
        env.Db.ChangeTracker.Clear();
        Assert.Equal(0, await env.Db.Orders.CountAsync());
        Assert.Equal(0, await env.Db.StockLogs.CountAsync());
        Assert.Equal(7, (await env.Db.Products.AsNoTracking().SingleAsync(p => p.Id == product.Id)).Stock);
        Assert.Equal(0, await env.Db.Users.AsNoTracking().Where(u => u.Id == user.Id).Select(u => u.MembershipPoints).SingleAsync());
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(-1_000L)]
    public async Task PlaceOrderJson_NonVariantZeroOrNegativeCurrentPrice_Rejected_NoOrderOrStockChange(long price)
    {
        using var env = await CreateEnvAsync();
        var product = await SeedPlainProductAsync(env, price, stock: 7);
        var user = await CreateUserAsync(env, $"p009-json-{price}@test.vn");
        var h = BuildHarness(env, user);
        h.CartService.AddItem(product.Id, product.Name, product.Price, product.ImageUrl, 2);

        var root = ReadJson(await h.CheckoutController.PlaceOrderJson(ValidDto()));

        Assert.False(root.GetProperty("success").GetBoolean(), root.ToString());
        var message = root.GetProperty("message").GetString() ?? "";
        Assert.Contains("không hợp lệ", message, StringComparison.OrdinalIgnoreCase);
        env.Db.ChangeTracker.Clear();
        Assert.Equal(0, await env.Db.Orders.CountAsync());
        Assert.Equal(0, await env.Db.StockLogs.CountAsync());
        Assert.Equal(7, (await env.Db.Products.AsNoTracking().SingleAsync(p => p.Id == product.Id)).Stock);
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(-500L)]
    public async Task PlaceOrderJson_VariantWithZeroOrNegativeEffectivePrice_Rejected_NoOrderOrStockChange(long variantPrice)
    {
        using var env = await CreateEnvAsync();
        var (product, variant) = await SeedVariantProductAsync(env, productPrice: 1_000_000, priceType: "fixed", variantPrice: variantPrice, stock: 4);
        var user = await CreateUserAsync(env, $"p009-variant-{variantPrice}@test.vn");
        var h = BuildHarness(env, user);
        h.CartService.AddItem(product.Id, product.Name, variantPrice, product.ImageUrl, 1, variant.Id, "Đen - Tiêu chuẩn");

        var root = ReadJson(await h.CheckoutController.PlaceOrderJson(ValidDto()));

        Assert.False(root.GetProperty("success").GetBoolean(), root.ToString());
        env.Db.ChangeTracker.Clear();
        Assert.Equal(0, await env.Db.Orders.CountAsync());
        Assert.Equal(0, await env.Db.StockLogs.CountAsync());
        Assert.Equal(4, (await env.Db.ProductVariants.AsNoTracking().SingleAsync(v => v.Id == variant.Id)).Stock);
    }

    [Fact]
    public async Task PlaceOrderJson_ZeroGoodsTotalAfterFullDiscountCoupon_Rejected_NoOrderStockOrCouponEffects()
    {
        using var env = await CreateEnvAsync();
        var product = await SeedPlainProductAsync(env, 1_000_000, stock: 5);
        await SeedCouponAsync(env, "FREE100", discountPercent: 100);
        var user = await CreateUserAsync(env, "p009-free100@test.vn");
        var h = BuildHarness(env, user);
        h.CartService.AddItem(product.Id, product.Name, product.Price, product.ImageUrl, 1);
        h.Session.SetString("CouponCode", "FREE100");

        var root = ReadJson(await h.CheckoutController.PlaceOrderJson(ValidDto()));

        Assert.False(root.GetProperty("success").GetBoolean(), root.ToString());
        var message = root.GetProperty("message").GetString() ?? "";
        Assert.Contains("lớn hơn 0", message, StringComparison.OrdinalIgnoreCase);
        env.Db.ChangeTracker.Clear();
        Assert.Equal(0, await env.Db.Orders.CountAsync());
        Assert.Equal(0, await env.Db.OrderItems.CountAsync());
        Assert.Equal(0, await env.Db.StockLogs.CountAsync());
        Assert.Equal(5, (await env.Db.Products.AsNoTracking().SingleAsync(p => p.Id == product.Id)).Stock);
        Assert.Equal(0, (await env.Db.Coupons.AsNoTracking().SingleAsync(c => c.Code == "FREE100")).TimesUsed);
        Assert.Equal(0, await env.Db.Users.AsNoTracking().Where(u => u.Id == user.Id).Select(u => u.MembershipPoints).SingleAsync());
    }

    [Fact]
    public async Task PlaceOrder_ZeroGoodsTotalAfterFullDiscountCoupon_Rejected_NoOrderStockOrCouponEffects()
    {
        using var env = await CreateEnvAsync();
        var product = await SeedPlainProductAsync(env, 1_000_000, stock: 5);
        await SeedCouponAsync(env, "FREE100", discountPercent: 100);
        var user = await CreateUserAsync(env, "p009-free100-form@test.vn");
        var h = BuildHarness(env, user);
        h.CartService.AddItem(product.Id, product.Name, product.Price, product.ImageUrl, 1);
        h.Session.SetString("CouponCode", "FREE100");

        var result = await h.CheckoutController.PlaceOrder(ValidCheckoutVm());

        Assert.IsType<ViewResult>(result);
        var error = h.CheckoutController.TempData["Error"]?.ToString() ?? "";
        Assert.Contains("lớn hơn 0", error, StringComparison.OrdinalIgnoreCase);
        env.Db.ChangeTracker.Clear();
        Assert.Equal(0, await env.Db.Orders.CountAsync());
        Assert.Equal(0, await env.Db.StockLogs.CountAsync());
        Assert.Equal(5, (await env.Db.Products.AsNoTracking().SingleAsync(p => p.Id == product.Id)).Stock);
        Assert.Equal(0, (await env.Db.Coupons.AsNoTracking().SingleAsync(c => c.Code == "FREE100")).TimesUsed);
    }

    // =========================================================================
    // Cart add / add-json / buy-now / change-variant price guards
    // =========================================================================

    [Fact]
    public async Task CartAddJson_NonVariantZeroCurrentPrice_Rejected_NoCartItem()
    {
        using var env = await CreateEnvAsync();
        var product = await SeedPlainProductAsync(env, 0, stock: 5);
        var user = await CreateUserAsync(env, "p009-addjson-zero@test.vn");
        var h = BuildHarness(env, user);

        var root = ReadJson(await h.CartController.AddJson(product.Id, 0, 1));

        Assert.False(root.GetProperty("success").GetBoolean(), root.ToString());
        var message = root.GetProperty("message").GetString() ?? "";
        Assert.Contains("không hợp lệ", message, StringComparison.OrdinalIgnoreCase);
        env.Db.ChangeTracker.Clear();
        Assert.Equal(0, await env.Db.UserCartItems.CountAsync());
        Assert.Empty(h.CartService.GetCart());
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(-1_000L)]
    public async Task CartAdd_NonVariantZeroOrNegativeCurrentPrice_Rejected_NoCartItem(long price)
    {
        using var env = await CreateEnvAsync();
        var product = await SeedPlainProductAsync(env, price, stock: 5);
        var user = await CreateUserAsync(env, $"p009-add-{price}@test.vn");
        var h = BuildHarness(env, user);

        var result = await h.CartController.Add(product.Id, 0, 1);

        Assert.IsType<RedirectToActionResult>(result);
        var error = h.CartController.TempData["Error"]?.ToString() ?? "";
        Assert.Contains("không hợp lệ", error, StringComparison.OrdinalIgnoreCase);
        env.Db.ChangeTracker.Clear();
        Assert.Equal(0, await env.Db.UserCarts.CountAsync());
        Assert.Equal(0, await env.Db.UserCartItems.CountAsync());
        Assert.Empty(h.CartService.GetCart());
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(-1_000L)]
    public async Task CartBuyNow_NonVariantZeroOrNegativeCurrentPrice_Rejected_NoSessionCartItem(long price)
    {
        using var env = await CreateEnvAsync();
        var product = await SeedPlainProductAsync(env, price, stock: 5);
        var h = BuildHarness(env, user: null);

        var result = await h.CartController.BuyNow(product.Id, 0, 1);

        Assert.IsType<RedirectToActionResult>(result);
        var error = h.CartController.TempData["Error"]?.ToString() ?? "";
        Assert.Contains("không hợp lệ", error, StringComparison.OrdinalIgnoreCase);
        Assert.Null(h.Session.GetString("ShoppingCart"));
        Assert.Empty(h.CartService.GetCart());
    }

    [Fact]
    public async Task CartAddAndBuyNow_VariantZeroEffectivePrice_Rejected_NoCartItem()
    {
        using var env = await CreateEnvAsync();
        var (product, variant) = await SeedVariantProductAsync(env, productPrice: 2_000_000, priceType: "fixed", variantPrice: 0, stock: 5);
        var user = await CreateUserAsync(env, "p009-add-variant-zero@test.vn");
        var h = BuildHarness(env, user);

        var addResult = await h.CartController.Add(product.Id, variant.Id, 1);
        Assert.IsType<RedirectToActionResult>(addResult);
        Assert.Contains("không hợp lệ", h.CartController.TempData["Error"]?.ToString() ?? "", StringComparison.OrdinalIgnoreCase);
        env.Db.ChangeTracker.Clear();
        Assert.Equal(0, await env.Db.UserCartItems.CountAsync());

        var anon = BuildHarness(env, user: null);
        var buyResult = await anon.CartController.BuyNow(product.Id, variant.Id, 1);
        Assert.IsType<RedirectToActionResult>(buyResult);
        Assert.Contains("không hợp lệ", anon.CartController.TempData["Error"]?.ToString() ?? "", StringComparison.OrdinalIgnoreCase);
        Assert.Null(anon.Session.GetString("ShoppingCart"));
        Assert.Empty(anon.CartService.GetCart());
    }

    [Fact]
    public async Task CartChangeVariant_ToZeroPricedVariant_Rejected_KeepsOldLine()
    {
        using var env = await CreateEnvAsync();
        var (product, valid, zero) = await SeedTwoVariantProductAsync(env, productPrice: 5_000_000, validPrice: 5_000_000, zeroPrice: 0);
        var user = await CreateUserAsync(env, "p009-changevariant@test.vn");
        var h = BuildHarness(env, user);
        h.CartService.AddItem(product.Id, product.Name, 5_000_000, product.ImageUrl, 1, valid.Id, "Đỏ - A");

        var result = await h.CartController.ChangeVariant(product.Id, valid.Id, zero.Id);

        Assert.IsType<RedirectToActionResult>(result);
        Assert.Contains("không hợp lệ", h.CartController.TempData["Error"]?.ToString() ?? "", StringComparison.OrdinalIgnoreCase);
        env.Db.ChangeTracker.Clear();
        var line = Assert.Single(await env.Db.UserCartItems.AsNoTracking().ToListAsync());
        Assert.Equal(valid.Id, line.VariantId);
        var cartLine = Assert.Single(h.CartService.GetCart());
        Assert.Equal(valid.Id, cartLine.VariantId);
        Assert.Equal(5_000_000, cartLine.UnitPrice);
    }

    [Fact]
    public async Task CartChangeVariantJson_ToZeroPricedVariant_Rejected_KeepsOldLine()
    {
        using var env = await CreateEnvAsync();
        var (product, valid, zero) = await SeedTwoVariantProductAsync(env, productPrice: 5_000_000, validPrice: 5_000_000, zeroPrice: -100);
        var h = BuildHarness(env, user: null);
        h.CartService.AddItem(product.Id, product.Name, 5_000_000, product.ImageUrl, 1, valid.Id, "Đỏ - A");

        var root = ReadJson(await h.CartController.ChangeVariantJson(product.Id, valid.Id, zero.Id));

        Assert.False(root.GetProperty("success").GetBoolean(), root.ToString());
        Assert.Contains("không hợp lệ", root.GetProperty("message").GetString() ?? "", StringComparison.OrdinalIgnoreCase);
        var line = Assert.Single(h.CartService.GetCart());
        Assert.Equal(valid.Id, line.VariantId);
        Assert.Equal(5_000_000, line.UnitPrice);
    }

    [Fact]
    public async Task CartChangeVariantJson_ToZeroPricedBaseProduct_Rejected_KeepsOldLine()
    {
        using var env = await CreateEnvAsync();
        var (product, variant) = await SeedVariantProductAsync(env, productPrice: 0, priceType: "fixed", variantPrice: 5_000_000, stock: 5);
        var h = BuildHarness(env, user: null);
        h.CartService.AddItem(product.Id, product.Name, 5_000_000, product.ImageUrl, 1, variant.Id, "Đen - Tiêu chuẩn");

        // Variant removed later; product now has no variants and invalid base price 0.
        var tracked = await env.Db.Products.Include(p => p.Variants).SingleAsync(p => p.Id == product.Id);
        env.Db.ProductVariants.Remove(tracked.Variants.Single());
        await env.Db.SaveChangesAsync();
        env.Db.ChangeTracker.Clear();

        var root = ReadJson(await h.CartController.ChangeVariantJson(product.Id, variant.Id, 0));

        Assert.False(root.GetProperty("success").GetBoolean(), root.ToString());
        Assert.Contains("không hợp lệ", root.GetProperty("message").GetString() ?? "", StringComparison.OrdinalIgnoreCase);
        var line = Assert.Single(h.CartService.GetCart());
        Assert.Equal(variant.Id, line.VariantId);
    }

    // =========================================================================
    // Admin product write validation for SalePrice
    // =========================================================================

    [Theory]
    [InlineData(-1L)]
    [InlineData(0L)]
    [InlineData(1_000_000L)]
    [InlineData(2_000_000L)]
    public async Task ProductsCreate_InvalidSalePrice_ReturnsViewWithModelError_NoPersistedProduct(long salePrice)
    {
        using var env = await CreateEnvAsync();
        var controller = CreateProductsController(env);
        var product = new Product
        {
            Name = $"PRICING009 Invalid Sale {salePrice}",
            Price = 1_000_000,
            SalePrice = salePrice,
            Stock = 1
        };

        var result = await controller.Create(product, null, null);

        Assert.IsType<ViewResult>(result);
        AssertModelStateError(controller, "khuyến mãi");
        env.Db.ChangeTracker.Clear();
        Assert.Equal(0, await env.Db.Products.CountAsync(p => p.Name == product.Name));
    }

    [Theory]
    [InlineData(-1L)]
    [InlineData(0L)]
    [InlineData(1_000_000L)]
    [InlineData(2_000_000L)]
    public async Task ProductsEdit_InvalidSalePrice_ReturnsViewWithModelError_KeepsExistingSale(long salePrice)
    {
        using var env = await CreateEnvAsync();
        var existing = new Product
        {
            Name = "PRICING009 Existing Sale",
            Price = 1_000_000,
            SalePrice = 800_000,
            SaleEndDate = DateTime.UtcNow.AddDays(10),
            Stock = 1
        };
        env.Db.Products.Add(existing);
        await env.Db.SaveChangesAsync();
        var storedStamp = existing.ConcurrencyStamp;
        var storedSale = existing.SalePrice;
        var storedEnd = existing.SaleEndDate;
        env.Db.ChangeTracker.Clear();

        var controller = CreateProductsController(env);
        var edited = new Product
        {
            Id = existing.Id,
            Name = existing.Name,
            Price = 1_000_000,
            SalePrice = salePrice,
            SaleEndDate = new DateTime(2030, 1, 31, 23, 59, 0, DateTimeKind.Unspecified),
            Stock = 1,
            ConcurrencyStamp = storedStamp
        };

        var result = await controller.Edit(existing.Id, edited, null, null);

        Assert.IsType<ViewResult>(result);
        AssertModelStateError(controller, "khuyến mãi");
        env.Db.ChangeTracker.Clear();
        var reloaded = await env.Db.Products.AsNoTracking().SingleAsync(p => p.Id == existing.Id);
        Assert.Equal(storedSale, reloaded.SalePrice);
        Assert.Equal(storedEnd, reloaded.SaleEndDate);
    }

    // =========================================================================
    // Valid sale / variant / legacy fallback regressions
    // =========================================================================

    [Fact]
    public async Task ValidSalePrice_CreateCartAndPlaceOrder_StillUsesEffectiveSalePrice()
    {
        using var env = await CreateEnvAsync();
        var admin = CreateProductsController(env);
        var product = new Product
        {
            Name = "PRICING009 Valid Sale",
            Price = 1_000_000,
            SalePrice = 900_000,
            SaleEndDate = new DateTime(2030, 1, 31, 23, 59, 0, DateTimeKind.Unspecified),
            Stock = 5
        };

        var createResult = await admin.Create(product, null, null);
        Assert.IsType<RedirectToActionResult>(createResult);
        Assert.True(admin.ModelState.IsValid, string.Join("; ", admin.ModelState.Values.SelectMany(v => v.Errors).Select(e => e.ErrorMessage)));

        env.Db.ChangeTracker.Clear();
        var stored = await env.Db.Products.AsNoTracking().SingleAsync(p => p.Name == product.Name);
        Assert.Equal(900_000, stored.CurrentPrice);
        Assert.True(stored.IsSaleApplicable);

        var user = await CreateUserAsync(env, "p009-valid-sale@test.vn");
        var h = BuildHarness(env, user);
        var addRoot = ReadJson(await h.CartController.AddJson(stored.Id, 0, 2));
        Assert.True(addRoot.GetProperty("success").GetBoolean(), addRoot.ToString());
        var cart = addRoot.GetProperty("cart");
        Assert.Equal(900_000, cart.GetProperty("items")[0].GetProperty("unitPrice").GetInt64());
        Assert.Equal(1_800_000, cart.GetProperty("subtotal").GetInt64());

        var orderRoot = ReadJson(await h.CheckoutController.PlaceOrderJson(ValidDto()));
        Assert.True(orderRoot.GetProperty("success").GetBoolean(), orderRoot.ToString());

        env.Db.ChangeTracker.Clear();
        var order = await env.Db.Orders.AsNoTracking().Include(o => o.OrderItems).SingleAsync();
        Assert.Equal(1_800_000, order.Total);
        Assert.Equal(1_800_000, order.DiscountedTotal);
        var item = Assert.Single(order.OrderItems);
        Assert.Equal(900_000, item.UnitPrice);
        Assert.Equal(2, item.Quantity);
        Assert.Equal(3, (await env.Db.Products.AsNoTracking().SingleAsync(p => p.Id == stored.Id)).Stock);
    }

    [Fact]
    public async Task ValidVariantEffectivePrices_AddJsonAndChangeVariantJson_Succeed()
    {
        using var env = await CreateEnvAsync();
        var product = new Product
        {
            Name = "PRICING009 Valid Variant Sale",
            Price = 2_000_000,
            SalePrice = 1_800_000,
            SaleEndDate = DateTime.UtcNow.AddDays(10),
            Stock = 0
        };
        var baseVariant = new ProductVariant
        {
            Color = "Đen",
            OptionName = "Base",
            PriceType = "base",
            Stock = 5,
            SKU = $"P009BASE-{Guid.NewGuid():N}"[..20]
        };
        var fixedVariant = new ProductVariant
        {
            Color = "Trắng",
            OptionName = "Fixed",
            PriceType = "fixed",
            Price = 2_500_000,
            Stock = 5,
            SKU = $"P009FIX-{Guid.NewGuid():N}"[..20]
        };
        product.Variants.Add(baseVariant);
        product.Variants.Add(fixedVariant);
        product.SyncStockFromVariants();
        env.Db.Products.Add(product);
        await env.Db.SaveChangesAsync();
        env.Db.ChangeTracker.Clear();

        var h = BuildHarness(env, user: null);
        var addRoot = ReadJson(await h.CartController.AddJson(product.Id, baseVariant.Id, 1));
        Assert.True(addRoot.GetProperty("success").GetBoolean(), addRoot.ToString());
        Assert.Equal(1_800_000, addRoot.GetProperty("cart").GetProperty("items")[0].GetProperty("unitPrice").GetInt64());

        var changeRoot = ReadJson(await h.CartController.ChangeVariantJson(product.Id, baseVariant.Id, fixedVariant.Id));
        Assert.True(changeRoot.GetProperty("success").GetBoolean(), changeRoot.ToString());
        var line = Assert.Single(h.CartService.GetCart());
        Assert.Equal(fixedVariant.Id, line.VariantId);
        Assert.Equal(2_500_000, line.UnitPrice);
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(-100L)]
    public async Task LegacyInvalidSalePriceInDb_FallsBackToFullPriceOnCheckout(long legacySalePrice)
    {
        using var env = await CreateEnvAsync();
        // Legacy DB rows bypassing Admin validation must not expose 0/negative CurrentPrice;
        // CATALOG-001 fallback charges the base Price instead.
        var product = await SeedPlainProductAsync(env, price: 1_000_000, stock: 5, salePrice: legacySalePrice, saleEnd: null);
        var user = await CreateUserAsync(env, $"p009-legacy-{legacySalePrice}@test.vn");
        var h = BuildHarness(env, user);
        h.CartService.AddItem(product.Id, product.Name, legacySalePrice, product.ImageUrl, 1);

        var root = ReadJson(await h.CheckoutController.PlaceOrderJson(ValidDto()));

        Assert.True(root.GetProperty("success").GetBoolean(), root.ToString());
        env.Db.ChangeTracker.Clear();
        var order = await env.Db.Orders.AsNoTracking().Include(o => o.OrderItems).SingleAsync();
        Assert.Equal(1_000_000, order.Total);
        var item = Assert.Single(order.OrderItems);
        Assert.Equal(1_000_000, item.UnitPrice);
        Assert.True(item.UnitPrice > 0);
    }
}

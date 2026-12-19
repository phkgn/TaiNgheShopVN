using System.Reflection;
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
using Microsoft.Extensions.Logging;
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
/// Regression tests for ISSUE-PAYMENT-008: checkout UI/controller must derive payment-method
/// availability from real configuration (VietQrOptions) instead of hard-coding
/// COD + BankTransfer, and PlaceOrder/PlaceOrderJson must reject unsupported MoMo and fail closed BEFORE creating
/// an order, deducting stock, consuming a coupon, clearing the cart or sending notifications
/// when the selected method is not configured. Configured flows (COD, VietQR, Development
/// bank simulator) must keep working.
/// </summary>
public class AuditFix_ISSUE_PAYMENT_008_Tests
{
    // ---------------------------------------------------------------------
    // Test infrastructure (real EF migrations, no mocks replacing EF logic)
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

    private sealed class TestUrlHelper : IUrlHelper
    {
        public ActionContext ActionContext { get; }
        public TestUrlHelper(ActionContext ctx) => ActionContext = ctx;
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

    private sealed class FakeCartService : ICartService
    {
        public List<CartItem> Items { get; set; } = new();
        public List<CartItem> GetCart() => Items;
        public void AddItem(int productId, string productName, long unitPrice, string? imageUrl, int quantity = 1, int variantId = 0, string? variantInfo = null)
            => Items.Add(new CartItem { ProductId = productId, ProductName = productName, UnitPrice = unitPrice, Quantity = quantity, VariantId = variantId, VariantInfo = variantInfo, ImageUrl = imageUrl });
        public void RemoveItem(int productId, int variantId = 0) => Items.RemoveAll(i => i.ProductId == productId && i.VariantId == variantId);
        public void UpdateQuantity(int productId, int quantity, int variantId = 0) { }
        public void ClearCart() => Items.Clear();
        public int GetItemCount() => Items.Sum(i => i.Quantity);
        public long GetTotal() => Items.Sum(i => i.Subtotal);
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

    private sealed class TestEnv : IDisposable
    {
        public required SqliteConnection Connection { get; init; }
        public required ServiceProvider RootServices { get; init; }
        public required IServiceScope Scope { get; init; }
        public required AppDbContext Db { get; init; }
        public required FakeCartService Cart { get; init; }
        public required IServiceProvider Services { get; init; }

        public void Dispose()
        {
            Scope.Dispose();
            RootServices.Dispose();
            Connection.Dispose();
        }
    }

    private static async Task<TestEnv> CreateEnvAsync()
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();

        var cart = new FakeCartService();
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
        services.AddSingleton<ICartService>(cart);
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddScoped<IProductRepository, ProductRepository>();
        services.AddScoped<IOrderRepository, OrderRepository>();
        services.AddScoped<StockService>();
        services.AddScoped<IEmailSender, CountingEmailSender>();
        services.AddSingleton<IHubContext<AdminHub>, NoopHubContext<AdminHub>>();

        var root = services.BuildServiceProvider();
        var scope = root.CreateScope();
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<AppDbContext>();
        // DB-011 guard: build the SQLite schema through real EF migrations (MigrateAsync).
        await db.Database.MigrateAsync();

        return new TestEnv
        {
            Connection = connection,
            RootServices = root,
            Scope = scope,
            Db = db,
            Cart = cart,
            Services = sp
        };
    }

    private static DefaultHttpContext CreateHttp(AppUser user)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, user.Id),
            new(ClaimTypes.Name, user.UserName ?? user.Email ?? "user"),
            new(ClaimTypes.Email, user.Email ?? "")
        };
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(claims, "TestAuth")),
            Session = new FakeSession()
        };
        http.RequestAborted = CancellationToken.None;
        http.Request.Scheme = "https";
        http.Request.Host = new HostString("localhost");
        return http;
    }

    private static async Task<AppUser> CreateUserAsync(TestEnv env, string email)
    {
        var userManager = env.Services.GetRequiredService<UserManager<AppUser>>();
        var user = new AppUser
        {
            UserName = email,
            Email = email,
            FullName = "Payment 008 User",
            EmailConfirmed = true
        };
        var result = await userManager.CreateAsync(user, "Test@123");
        Assert.True(result.Succeeded, string.Join("; ", result.Errors.Select(e => e.Description)));
        return user;
    }

    private static async Task<Product> SeedProductAsync(TestEnv env, int stock = 5, long price = 200_000)
    {
        var product = new Product { Name = "Payment008 Headphone", Price = price, Stock = stock };
        env.Db.Products.Add(product);
        await env.Db.SaveChangesAsync();
        env.Db.ChangeTracker.Clear();
        return product;
    }

    private static async Task<Coupon> SeedCouponAsync(TestEnv env, string code = "SAVE10")
    {
        var coupon = new Coupon
        {
            Code = code,
            DiscountPercent = 10,
            MaxDiscountAmount = 0,
            MinOrderAmount = 0,
            MaxUsage = 10,
            TimesUsed = 0,
            IsActive = true
        };
        env.Db.Coupons.Add(coupon);
        await env.Db.SaveChangesAsync();
        env.Db.ChangeTracker.Clear();
        return coupon;
    }

    private static void AddProductToCart(TestEnv env, Product product, int quantity = 1)
    {
        env.Cart.Items.Add(new CartItem
        {
            ProductId = product.Id,
            ProductName = product.Name,
            UnitPrice = product.Price,
            Quantity = quantity,
            VariantId = 0
        });
    }


    private static VietQrOptions ConfiguredVietQrOptions() => new()
    {
        BankId = "MB",
        BankName = "MBBank",
        AccountNo = "0123456789",
        AccountName = "TAINGHEVN"
    };

    private static CheckoutViewModel NewVm(PaymentMethod method) => new()
    {
        ShippingName = "Payment 008 User",
        ShippingProvince = "Thành phố Hồ Chí Minh",
        ShippingDistrict = "Quận Tân Phú",
        ShippingAddress = "123 Payment 008 Street",
        ShippingPhone = "0901234567",
        PaymentMethod = method,
        SaveAddress = false
    };

    private static CheckoutController BuildCheckoutController(
        TestEnv env,
        DefaultHttpContext http,
        VietQrOptions vietQrOptions,
        string environmentName = "Production",
        CountingEmailSender? emailSender = null)
    {
        env.Services.GetRequiredService<IHttpContextAccessor>().HttpContext = http;
        var sp = env.Services;
        var controller = new CheckoutController(
            new ProductRepository(env.Db),
            new OrderRepository(env.Db),
            env.Cart,
            env.Db,
            sp.GetRequiredService<UserManager<AppUser>>(),
            emailSender ?? new CountingEmailSender(),
            new NoopHubContext<AdminHub>(),
            new StockService(env.Db),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<CheckoutController>.Instance,
            new FakeWebHostEnvironment(environmentName),
            Options.Create(vietQrOptions));
        controller.ControllerContext = new ControllerContext { HttpContext = http };
        controller.TempData = new TempDataDictionary(http, new DummyTempDataProvider());
        controller.Url = new TestUrlHelper(new ActionContext { HttpContext = http, RouteData = new RouteData() });
        return controller;
    }

    private static bool? ReadBoolProperty(object instance, string propertyName)
    {
        var prop = instance.GetType().GetProperty(propertyName, BindingFlags.Public | BindingFlags.Instance);
        if (prop is null) return null;
        var raw = prop.GetValue(instance);
        return raw is bool b ? b : null;
    }

    private static string? ReadStringProperty(object instance, string propertyName)
    {
        var prop = instance.GetType().GetProperty(propertyName, BindingFlags.Public | BindingFlags.Instance);
        return prop?.GetValue(instance) as string;
    }

    private static string ResolveRepoFile(params string[] relativePath)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(new[] { dir.FullName }.Concat(relativePath).ToArray());
            if (File.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        throw new FileNotFoundException("Repo file not found for test: " + string.Join('/', relativePath));
    }

    private static string ReadCheckoutIndexView()
        => File.ReadAllText(ResolveRepoFile("TaiNgheVN.Web", "Views", "Checkout", "Index.cshtml"))
            .Replace("\r\n", "\n");

    // ---------------------------------------------------------------------
    // 2. CheckoutViewModel/controller expose availability from real options
    // ---------------------------------------------------------------------

    [Theory]
    [InlineData("Production", false, false)]
    [InlineData("Development", false, true)]
    [InlineData("Production", true, true)]
    public async Task CheckoutIndex_ExposesAvailabilityFlags_FromOptionsAndEnvironment(
        string environmentName,
        bool vietQrConfigured,
        bool expectedVietQr)
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, $"p8-idx-{environmentName}-{vietQrConfigured}@pay008.test");
        var product = await SeedProductAsync(env);
        AddProductToCart(env, product);
        var http = CreateHttp(user);
        var controller = BuildCheckoutController(
            env,
            http,
            vietQrConfigured ? ConfiguredVietQrOptions() : new VietQrOptions(),
            environmentName);

        var result = await controller.Index();

        var view = Assert.IsType<ViewResult>(result);
        var vm = Assert.IsType<CheckoutViewModel>(view.Model);
        Assert.Null(typeof(CheckoutViewModel).GetProperty("MoMoAvailable"));
        var vietQrAvailable = ReadBoolProperty(vm, "VietQrAvailable");
        Assert.True(vietQrAvailable.HasValue, "CheckoutViewModel must expose a boolean VietQrAvailable flag.");
        Assert.Equal(expectedVietQr, vietQrAvailable!.Value);

        if (!expectedVietQr)
            Assert.False(string.IsNullOrWhiteSpace(ReadStringProperty(vm, "VietQrUnavailableMessage")));
    }

    // ---------------------------------------------------------------------
    // 3. Razor view must conditionally render methods + clear unavailable msg
    // ---------------------------------------------------------------------

    [Fact]
    public void CheckoutIndexView_ConditionallyRendersAvailableMethods_AndExplainsUnavailableOnes()
    {
        var view = ReadCheckoutIndexView();
        var sectionStart = view.IndexOf("aria-labelledby=\"checkoutPaymentTitle\"", StringComparison.Ordinal);
        Assert.True(sectionStart >= 0, "Payment section must exist in Checkout/Index.cshtml.");
        var sectionEnd = view.IndexOf("</section>", sectionStart, StringComparison.Ordinal);
        Assert.True(sectionEnd > sectionStart, "Payment section must be closed.");
        var section = view.Substring(sectionStart, sectionEnd - sectionStart);

        Assert.Contains("value=\"COD\"", section);
        Assert.DoesNotContain("MoMo", section, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("value=\"MoMo\"", section, StringComparison.Ordinal);
        Assert.DoesNotContain("MoMoAvailable", section);
        Assert.DoesNotContain("MoMoUnavailableMessage", section);

        var vietQrGuard = section.IndexOf("Model.VietQrAvailable", StringComparison.Ordinal);
        var bankRadio = section.IndexOf("value=\"BankTransfer\"", StringComparison.Ordinal);
        Assert.True(vietQrGuard >= 0, "BankTransfer/VietQR option must be guarded by Model.VietQrAvailable.");
        Assert.True(bankRadio > vietQrGuard, "BankTransfer radio must render inside the Model.VietQrAvailable condition.");
        Assert.Contains("VietQrUnavailableMessage", section);
        Assert.Contains("!Model.VietQrAvailable", section);
    }

    // ---------------------------------------------------------------------
    // 4. Server fail-closed: MoMo is no longer supported and must be rejected
    //    BEFORE side effects in both form and JSON checkout.
    // ---------------------------------------------------------------------

    [Theory]
    [InlineData("Production")]
    [InlineData("Development")]
    public async Task PlaceOrder_MoMoRejectedBeforeOrderStockCouponCartEmailOrGateway(string environmentName)
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, $"p8-momo-{environmentName}@pay008.test");
        var product = await SeedProductAsync(env, stock: 5);
        var coupon = await SeedCouponAsync(env);
        AddProductToCart(env, product);
        var http = CreateHttp(user);
        http.Session.SetString("CouponCode", coupon.Code);
        http.Session.SetInt32("CouponDiscount", coupon.DiscountPercent);
        http.Session.SetString("CouponMaxDiscount", coupon.MaxDiscountAmount.ToString());
        var email = new CountingEmailSender();
        var controller = BuildCheckoutController(
            env, http, new VietQrOptions(), environmentName, email);

        var result = await controller.PlaceOrder(NewVm(PaymentMethod.MoMo));

        Assert.IsType<ViewResult>(result);
        Assert.False(controller.ModelState.IsValid);
        var pmErrors = controller.ModelState[nameof(CheckoutViewModel.PaymentMethod)]?.Errors
            .Select(e => e.ErrorMessage).ToList() ?? new List<string>();
        Assert.Contains(pmErrors, m => m.Contains("ngừng hỗ trợ", StringComparison.OrdinalIgnoreCase));

        env.Db.ChangeTracker.Clear();
        Assert.Equal(0, await env.Db.Orders.AsNoTracking().CountAsync());
        Assert.Equal(0, await env.Db.OrderItems.AsNoTracking().CountAsync());
        Assert.Equal(0, await env.Db.StockLogs.AsNoTracking().CountAsync());
        Assert.Equal(5, (await env.Db.Products.AsNoTracking().SingleAsync(p => p.Id == product.Id)).Stock);
        Assert.Equal(0, (await env.Db.Coupons.AsNoTracking().SingleAsync(c => c.Id == coupon.Id)).TimesUsed);
        Assert.Equal(1, env.Cart.GetItemCount());
        Assert.Equal(0, email.SendCount);
    }

    [Theory]
    [InlineData("Production")]
    [InlineData("Development")]
    public async Task PlaceOrderJson_MoMoRejectedBeforeOrderStockCartOrEmail(string environmentName)
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, $"p8-momo-json-{environmentName}@pay008.test");
        var product = await SeedProductAsync(env, stock: 5);
        AddProductToCart(env, product);
        var http = CreateHttp(user);
        var email = new CountingEmailSender();
        var controller = BuildCheckoutController(
            env, http, new VietQrOptions(), environmentName, email);

        var result = await controller.PlaceOrderJson(new CheckoutController.PlaceOrderJsonDto
        {
            ShippingName = "Payment 008 User",
            ShippingProvince = "Thành phố Hồ Chí Minh",
            ShippingDistrict = "Quận Tân Phú",
            ShippingAddress = "123 Payment 008 Street",
            ShippingPhone = "0901234567",
            PaymentMethod = "MoMo",
            SaveAddress = false
        });

        var json = Assert.IsType<JsonResult>(result);
        var element = JsonSerializer.SerializeToElement(json.Value);
        Assert.False(element.GetProperty("success").GetBoolean());
        var message = element.GetProperty("message").GetString() ?? "";
        Assert.Contains("ngừng hỗ trợ", message, StringComparison.OrdinalIgnoreCase);

        env.Db.ChangeTracker.Clear();
        Assert.Equal(0, await env.Db.Orders.AsNoTracking().CountAsync());
        Assert.Equal(0, await env.Db.StockLogs.AsNoTracking().CountAsync());
        Assert.Equal(5, (await env.Db.Products.AsNoTracking().SingleAsync(p => p.Id == product.Id)).Stock);
        Assert.Equal(1, env.Cart.GetItemCount());
        Assert.Equal(0, email.SendCount);
    }

    // ---------------------------------------------------------------------
    // 5. Configured / always-available flows remain intact (COD + VietQR)
    // ---------------------------------------------------------------------

    [Fact]
    public async Task PlaceOrder_ConfiguredVietQr_ProductionBankTransfer_StillCreatesOrder()
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, "p8-vietqr-ok@pay008.test");
        var product = await SeedProductAsync(env, stock: 5);
        AddProductToCart(env, product);
        var http = CreateHttp(user);
        var controller = BuildCheckoutController(
            env, http, ConfiguredVietQrOptions(), "Production");

        var result = await controller.PlaceOrder(NewVm(PaymentMethod.BankTransfer));

        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal(nameof(CheckoutController.Success), redirect.ActionName);
        env.Db.ChangeTracker.Clear();
        Assert.Equal(1, await env.Db.Orders.AsNoTracking().CountAsync());
        Assert.Equal(4, (await env.Db.Products.AsNoTracking().SingleAsync(p => p.Id == product.Id)).Stock);
        Assert.Equal(0, env.Cart.GetItemCount());
    }

    [Fact]
    public async Task PlaceOrder_Production_COD_StillWorksWhenOnlineMethodsUnconfigured()
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, "p8-cod@pay008.test");
        var product = await SeedProductAsync(env, stock: 5);
        AddProductToCart(env, product);
        var http = CreateHttp(user);
        var controller = BuildCheckoutController(
            env, http, new VietQrOptions(), "Production");

        var result = await controller.PlaceOrder(NewVm(PaymentMethod.COD));

        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal(nameof(CheckoutController.Success), redirect.ActionName);
        env.Db.ChangeTracker.Clear();
        Assert.Equal(1, await env.Db.Orders.AsNoTracking().CountAsync());
        Assert.Equal(4, (await env.Db.Products.AsNoTracking().SingleAsync(p => p.Id == product.Id)).Stock);
    }

    [Fact]
    public async Task Index_DevelopmentBankSimulator_KeepsBankTransferAvailableWithoutVietQr()
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, "p8-dev-sim@pay008.test");
        var product = await SeedProductAsync(env);
        AddProductToCart(env, product);
        var http = CreateHttp(user);
        var controller = BuildCheckoutController(
            env, http, new VietQrOptions(), "Development");

        var result = await controller.Index();

        var vm = Assert.IsType<CheckoutViewModel>(Assert.IsType<ViewResult>(result).Model);
        Assert.Null(typeof(CheckoutViewModel).GetProperty("MoMoAvailable"));
        Assert.Equal(true, ReadBoolProperty(vm, "VietQrAvailable"));
    }

    // ---------------------------------------------------------------------
    // 6. Regression (MoMo removal): COD + VietQR flows remain fully functional
    //    (place order, VietQR payment display, transfer notice, cancel, expiry)
    // ---------------------------------------------------------------------

    [Fact]
    public async Task CodFlow_PlaceOrder_SetsNoExpiry_AndExpiryCleanupNeverCancelsIt()
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, "p8-reg-cod@pay008.test");
        var product = await SeedProductAsync(env, stock: 5);
        AddProductToCart(env, product);
        var http = CreateHttp(user);
        var controller = BuildCheckoutController(env, http, ConfiguredVietQrOptions(), "Production");

        var result = await controller.PlaceOrder(NewVm(PaymentMethod.COD), idempotencyKey: "p8-reg-cod");

        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal(nameof(CheckoutController.Success), redirect.ActionName);
        env.Db.ChangeTracker.Clear();
        var order = await env.Db.Orders.AsNoTracking().SingleAsync(o => o.UserId == user.Id);
        Assert.Equal(PaymentMethod.COD, order.PaymentMethod);
        Assert.Equal(OrderStatus.Pending, order.Status);
        Assert.Equal(PaymentStatus.Unpaid, order.PaymentStatus);
        Assert.Null(order.PaymentExpiresAtUtc);
        Assert.Equal(4, (await env.Db.Products.AsNoTracking().SingleAsync(p => p.Id == product.Id)).Stock);
        Assert.Equal(0, env.Cart.GetItemCount());

        var expiry = new PendingOrderExpiryService(
            env.Db,
            new StockService(env.Db),
            TimeProvider.System,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<PendingOrderExpiryService>.Instance);
        Assert.Equal(0, await expiry.ExpireOverdueOrdersAsync(DateTime.UtcNow.AddDays(30)));
        env.Db.ChangeTracker.Clear();
        var reloaded = await env.Db.Orders.AsNoTracking().SingleAsync(o => o.Id == order.Id);
        Assert.Equal(OrderStatus.Pending, reloaded.Status);
        Assert.Equal(PaymentStatus.Unpaid, reloaded.PaymentStatus);
        Assert.Equal(4, (await env.Db.Products.AsNoTracking().SingleAsync(p => p.Id == product.Id)).Stock);
    }

    [Fact]
    public async Task VietQrFlow_PlaceOrder_ShowsQr_PersistsNotice_AndOnlyUnpaidOrdersExpire()
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, "p8-reg-vietqr@pay008.test");
        var product = await SeedProductAsync(env, stock: 10);
        var coupon = await SeedCouponAsync(env, "QR10");
        var http = CreateHttp(user);
        var controller = BuildCheckoutController(env, http, ConfiguredVietQrOptions(), "Production");

        // 1) Place a BankTransfer order: QR payment is generated and expiry deadline is persisted.
        AddProductToCart(env, product);
        http.Session.SetString("CouponCode", coupon.Code);
        http.Session.SetInt32("CouponDiscount", coupon.DiscountPercent);
        http.Session.SetString("CouponMaxDiscount", coupon.MaxDiscountAmount.ToString());
        var firstResult = await controller.PlaceOrder(NewVm(PaymentMethod.BankTransfer), idempotencyKey: "p8-reg-bank-1");
        var firstRedirect = Assert.IsType<RedirectToActionResult>(firstResult);
        Assert.Equal(nameof(CheckoutController.Success), firstRedirect.ActionName);

        env.Db.ChangeTracker.Clear();
        var confirmedOrder = await env.Db.Orders.AsNoTracking().SingleAsync(o => o.UserId == user.Id);
        Assert.Equal(PaymentMethod.BankTransfer, confirmedOrder.PaymentMethod);
        Assert.Equal(OrderStatus.Pending, confirmedOrder.Status);
        Assert.Equal(PaymentStatus.Pending, confirmedOrder.PaymentStatus);
        Assert.NotNull(confirmedOrder.PaymentExpiresAtUtc);
        Assert.True(confirmedOrder.PaymentExpiresAtUtc > DateTime.UtcNow);
        Assert.Equal(9, (await env.Db.Products.AsNoTracking().SingleAsync(p => p.Id == product.Id)).Stock);
        Assert.Equal(1, (await env.Db.Coupons.AsNoTracking().SingleAsync(c => c.Id == coupon.Id)).TimesUsed);
        Assert.Equal(0, env.Cart.GetItemCount());

        // Success page must expose the VietQR image URL/content for the pending order.
        var successResult = await controller.Success(confirmedOrder.Id);
        var successView = Assert.IsType<ViewResult>(successResult);
        var successModel = Assert.IsType<Order>(successView.Model);
        Assert.Equal(confirmedOrder.Id, successModel.Id);
        var qrUrl = controller.ViewBag.VietQrImageUrl as string;
        Assert.False(string.IsNullOrWhiteSpace(qrUrl));
        Assert.Contains("img.vietqr.io", qrUrl!, StringComparison.OrdinalIgnoreCase);
        Assert.Contains($"TAINGHEVN", controller.ViewBag.VietQrTransferContent as string ?? "");
        Assert.Contains(confirmedOrder.Id.ToString(), controller.ViewBag.VietQrTransferContent as string ?? "");

        // Customer reports bank transfer: state becomes PendingConfirmation and is protected from auto-expiry.
        var noticeResult = await controller.ConfirmBankTransferNotice(confirmedOrder.Id);
        Assert.IsType<RedirectToActionResult>(noticeResult);
        env.Db.ChangeTracker.Clear();
        var notified = await env.Db.Orders.AsNoTracking().SingleAsync(o => o.Id == confirmedOrder.Id);
        Assert.Equal(PaymentStatus.PendingConfirmation, notified.PaymentStatus);
        Assert.NotNull(notified.TransferNotifiedAtUtc);

        // 2) Place a second BankTransfer order and seed a pending payment transaction.
        http = CreateHttp(user);
        controller = BuildCheckoutController(env, http, ConfiguredVietQrOptions(), "Production");
        AddProductToCart(env, product);
        http.Session.SetString("CouponCode", coupon.Code);
        http.Session.SetInt32("CouponDiscount", coupon.DiscountPercent);
        http.Session.SetString("CouponMaxDiscount", coupon.MaxDiscountAmount.ToString());
        var secondResult = await controller.PlaceOrder(NewVm(PaymentMethod.BankTransfer), idempotencyKey: "p8-reg-bank-2");
        Assert.IsType<RedirectToActionResult>(secondResult);
        env.Db.ChangeTracker.Clear();
        var expiringOrder = await env.Db.Orders.AsNoTracking()
            .Where(o => o.UserId == user.Id && o.Id != confirmedOrder.Id)
            .SingleAsync();
        Assert.Equal(PaymentStatus.Pending, expiringOrder.PaymentStatus);
        env.Db.PaymentTransactions.Add(new PaymentTransaction
        {
            OrderId = expiringOrder.Id,
            Provider = PaymentMethod.BankTransfer.ToString(),
            ProviderOrderId = $"BANK_{expiringOrder.Id}_REG",
            RequestId = $"REQ-{expiringOrder.Id}-REG",
            Amount = expiringOrder.DiscountedTotal,
            Status = PaymentTransactionStatus.Pending,
            CreatedAt = DateTime.UtcNow.AddMinutes(-5)
        });
        await env.Db.SaveChangesAsync();

        // 3) Overdue cleanup cancels only the unpaid pending order, restores stock/coupon, retires tx.
        var expiry = new PendingOrderExpiryService(
            env.Db,
            new StockService(env.Db),
            TimeProvider.System,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<PendingOrderExpiryService>.Instance);
        Assert.Equal(1, await expiry.ExpireOverdueOrdersAsync(DateTime.UtcNow.AddDays(1)));

        env.Db.ChangeTracker.Clear();
        var stillWaiting = await env.Db.Orders.AsNoTracking().SingleAsync(o => o.Id == confirmedOrder.Id);
        Assert.Equal(OrderStatus.Pending, stillWaiting.Status);
        Assert.Equal(PaymentStatus.PendingConfirmation, stillWaiting.PaymentStatus);

        var expired = await env.Db.Orders.AsNoTracking().SingleAsync(o => o.Id == expiringOrder.Id);
        Assert.Equal(OrderStatus.Cancelled, expired.Status);
        Assert.Equal(PaymentStatus.Failed, expired.PaymentStatus);
        // Only the expired order's stock/coupon reservation is restored; the PendingConfirmation order keeps its hold.
        Assert.Equal(9, (await env.Db.Products.AsNoTracking().SingleAsync(p => p.Id == product.Id)).Stock);
        Assert.Equal(1, (await env.Db.Coupons.AsNoTracking().SingleAsync(c => c.Id == coupon.Id)).TimesUsed);
        var retiredTx = await env.Db.PaymentTransactions.AsNoTracking()
            .SingleAsync(t => t.ProviderOrderId == $"BANK_{expiringOrder.Id}_REG");
        Assert.Equal(PaymentTransactionStatus.Failed, retiredTx.Status);
    }

    [Fact]
    public async Task LegacyMoMoOrders_RemainReadable_InAdminOrdersAndCustomerMyOrders()
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, "p8-reg-legacy-momo@pay008.test");
        var product = await SeedProductAsync(env, stock: 3);
        var order = new Order
        {
            UserId = user.Id,
            Status = OrderStatus.Confirmed,
            PaymentMethod = PaymentMethod.MoMo,
            PaymentStatus = PaymentStatus.Paid,
            PaidAtUtc = DateTime.UtcNow.AddMinutes(-10),
            PaidAmount = 200_000,
            ProviderTransactionId = "LEGACY-MOMO-TX",
            ProviderOrderId = "TNV_LEGACY_1",
            Total = 200_000,
            DiscountedTotal = 200_000,
            ShippingName = user.FullName ?? "Legacy Customer",
            ShippingAddress = "123 Legacy Street",
            ShippingPhone = "0901234567",
            OrderDate = DateTime.UtcNow.AddHours(-1),
            OrderItems = new List<OrderItem>
            {
                new() { ProductId = product.Id, VariantId = null, Quantity = 1, UnitPrice = 200_000 }
            }
        };
        env.Db.Orders.Add(order);
        await env.Db.SaveChangesAsync();
        env.Db.PaymentTransactions.Add(new PaymentTransaction
        {
            OrderId = order.Id,
            Provider = "MoMo",
            ProviderOrderId = "TNV_LEGACY_1",
            RequestId = "REQ-LEGACY-1",
            Amount = 200_000,
            Status = PaymentTransactionStatus.Paid,
            TransId = "LEGACY-MOMO-TX",
            CreatedAt = DateTime.UtcNow.AddHours(-1),
            CompletedAt = DateTime.UtcNow.AddMinutes(-10)
        });
        await env.Db.SaveChangesAsync();

        var http = CreateHttp(user);
        var accessor = env.Services.GetRequiredService<IHttpContextAccessor>();
        accessor.HttpContext = http;

        // Admin /Admin/Orders (Index + Details) must not crash reading legacy MoMo rows.
        var admin = new TaiNgheVN.Web.Areas.Admin.Controllers.OrdersController(
            env.Db, null!, new StockService(env.Db), new AuditLogger(env.Db, accessor));
        admin.ControllerContext = new ControllerContext { HttpContext = http };
        admin.TempData = new TempDataDictionary(http, new DummyTempDataProvider());
        admin.Url = new TestUrlHelper(new ActionContext { HttpContext = http, RouteData = new RouteData() });
        var adminIndex = Assert.IsType<ViewResult>(await admin.Index());
        var adminVm = Assert.IsType<TaiNgheVN.Web.Areas.Admin.Models.AdminOrderListViewModel>(adminIndex.Model);
        Assert.Contains(adminVm.Orders, o => o.Id == order.Id && o.PaymentMethod == PaymentMethod.MoMo);
        var adminDetails = Assert.IsType<ViewResult>(await admin.Details(order.Id));
        var adminDetailsOrder = Assert.IsType<Order>(adminDetails.Model);
        Assert.Equal(PaymentMethod.MoMo, adminDetailsOrder.PaymentMethod);

        // Account /Account/MyOrders + OrderDetails must not crash and must show legacy label.
        var account = new AccountController(
            env.Services.GetRequiredService<UserManager<AppUser>>(),
            env.Services.GetRequiredService<SignInManager<AppUser>>(),
            env.Db,
            new DbCartService(accessor, env.Db),
            new StockService(env.Db),
            new CountingEmailSender(),
            new ConfigurationBuilder().Build(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<AccountController>.Instance);
        account.ControllerContext = new ControllerContext { HttpContext = http };
        account.TempData = new TempDataDictionary(http, new DummyTempDataProvider());
        account.Url = new TestUrlHelper(new ActionContext { HttpContext = http, RouteData = new RouteData() });
        var myOrders = Assert.IsType<ViewResult>(await account.MyOrders());
        var myOrdersModel = Assert.IsType<List<Order>>(myOrders.Model);
        var listed = Assert.Single(myOrdersModel, o => o.Id == order.Id);
        Assert.Equal(PaymentMethod.MoMo, listed.PaymentMethod);
        var orderDetails = Assert.IsType<ViewResult>(await account.OrderDetails(order.Id));
        var detailsOrder = Assert.IsType<Order>(orderDetails.Model);
        Assert.Equal(PaymentMethod.MoMo, detailsOrder.PaymentMethod);
        Assert.Contains("ngừng hỗ trợ", PaymentMethodHelper.GetDisplayName(detailsOrder.PaymentMethod));
    }
}

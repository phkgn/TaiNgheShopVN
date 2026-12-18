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
/// availability from real configuration (MoMoOptions / VietQrOptions) instead of hard-coding
/// COD + MoMo + BankTransfer, and PlaceOrder/PlaceOrderJson must fail closed BEFORE creating
/// an order, deducting stock, consuming a coupon, clearing the cart or sending notifications
/// when the selected method is not configured. Configured flows (COD, MoMo, VietQR, Development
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

    private sealed class NullPaymentGateway : IPaymentGateway
    {
        public int CallCount { get; private set; }
        public Task<PaymentResult> ProcessPayment(Order order)
        {
            CallCount++;
            return Task.FromResult(PaymentResult.Success($"MOCK-{order.Id}", "Mock approved."));
        }
    }

    private sealed class FakeMoMoPaymentService : IMoMoPaymentService
    {
        public int CreateCallCount { get; private set; }
        public Task<MoMoCreatePaymentResult> CreatePaymentAsync(
            Order order, string redirectUrl, string ipnUrl, CancellationToken cancellationToken = default)
        {
            CreateCallCount++;
            var momoOrderId = $"TNV_{order.Id}_{800000 + CreateCallCount}";
            return Task.FromResult(MoMoCreatePaymentResult.Success(
                momoOrderId,
                $"REQ-{order.Id}-{CreateCallCount}",
                "https://pay.momo.test/checkout",
                "https://pay.momo.test/qr",
                "momo://pay"));
        }
        public Task<MoMoQueryPaymentResult> QueryPaymentAsync(string momoOrderId, CancellationToken cancellationToken = default)
            => Task.FromResult(MoMoQueryPaymentResult.Failure("Not used in PAYMENT-008 tests."));
        public bool VerifyCallbackSignature(MoMoCallbackPayload payload) => false;
        public bool TryParseOrderId(string? momoOrderId, out int orderId)
        {
            orderId = 0;
            return false;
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
        services.AddScoped<IPaymentGateway, NullPaymentGateway>();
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

    private static MoMoOptions ConfiguredMoMoOptions() => new()
    {
        Endpoint = "https://test-payment.momo.vn/v2/gateway/api/create",
        PartnerCode = "MOMOTEST",
        AccessKey = "momo-access-key",
        SecretKey = "momo-secret-key"
    };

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
        MoMoOptions momoOptions,
        VietQrOptions vietQrOptions,
        string environmentName = "Production",
        FakeMoMoPaymentService? momoService = null,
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
            new NullPaymentGateway(),
            momoService ?? new FakeMoMoPaymentService(),
            Options.Create(momoOptions),
            new StockService(env.Db),
            new ConfigurationBuilder().Build(),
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
    // 1. SSOT: MoMoOptions exposes IsConfigured like VietQrOptions
    // ---------------------------------------------------------------------

    [Fact]
    public void MoMoOptions_ExposesPublicIsConfigured_ReflectingRequiredCredentials()
    {
        var prop = typeof(MoMoOptions).GetProperty("IsConfigured", BindingFlags.Public | BindingFlags.Instance);
        Assert.NotNull(prop);
        Assert.Equal(typeof(bool), prop!.PropertyType);

        Assert.Equal(false, prop.GetValue(new MoMoOptions()));
        Assert.Equal(false, prop.GetValue(new MoMoOptions
        {
            Endpoint = "https://test-payment.momo.vn/v2/gateway/api/create",
            PartnerCode = "P",
            AccessKey = "A",
            SecretKey = "   "
        }));
        Assert.Equal(true, prop.GetValue(ConfiguredMoMoOptions()));
    }

    // ---------------------------------------------------------------------
    // 2. CheckoutViewModel/controller expose availability from real options
    // ---------------------------------------------------------------------

    [Theory]
    [InlineData("Production", false, false, false, false)]
    [InlineData("Development", false, false, false, true)]
    [InlineData("Production", true, true, true, true)]
    [InlineData("Production", false, true, false, true)]
    [InlineData("Production", true, false, true, false)]
    public async Task CheckoutIndex_ExposesAvailabilityFlags_FromOptionsAndEnvironment(
        string environmentName,
        bool momoConfigured,
        bool vietQrConfigured,
        bool expectedMoMo,
        bool expectedVietQr)
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, $"p8-idx-{environmentName}-{momoConfigured}-{vietQrConfigured}@pay008.test");
        var product = await SeedProductAsync(env);
        AddProductToCart(env, product);
        var http = CreateHttp(user);
        var controller = BuildCheckoutController(
            env,
            http,
            momoConfigured ? ConfiguredMoMoOptions() : new MoMoOptions(),
            vietQrConfigured ? ConfiguredVietQrOptions() : new VietQrOptions(),
            environmentName);

        var result = await controller.Index();

        var view = Assert.IsType<ViewResult>(result);
        var vm = Assert.IsType<CheckoutViewModel>(view.Model);
        var momoAvailable = ReadBoolProperty(vm, "MoMoAvailable");
        var vietQrAvailable = ReadBoolProperty(vm, "VietQrAvailable");
        Assert.True(momoAvailable.HasValue, "CheckoutViewModel must expose a boolean MoMoAvailable flag.");
        Assert.True(vietQrAvailable.HasValue, "CheckoutViewModel must expose a boolean VietQrAvailable flag.");
        Assert.Equal(expectedMoMo, momoAvailable!.Value);
        Assert.Equal(expectedVietQr, vietQrAvailable!.Value);

        if (!expectedMoMo)
            Assert.False(string.IsNullOrWhiteSpace(ReadStringProperty(vm, "MoMoUnavailableMessage")));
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

        var momoGuard = section.IndexOf("Model.MoMoAvailable", StringComparison.Ordinal);
        var momoRadio = section.IndexOf("value=\"MoMo\"", StringComparison.Ordinal);
        var vietQrGuard = section.IndexOf("Model.VietQrAvailable", StringComparison.Ordinal);
        var bankRadio = section.IndexOf("value=\"BankTransfer\"", StringComparison.Ordinal);
        Assert.True(momoGuard >= 0, "MoMo option must be guarded by Model.MoMoAvailable.");
        Assert.True(vietQrGuard >= 0, "BankTransfer/VietQR option must be guarded by Model.VietQrAvailable.");
        Assert.True(momoRadio > momoGuard, "MoMo radio must render inside the Model.MoMoAvailable condition.");
        Assert.True(vietQrGuard > momoRadio, "VietQR guard must follow the guarded MoMo block.");
        Assert.True(bankRadio > vietQrGuard, "BankTransfer radio must render inside the Model.VietQrAvailable condition.");

        Assert.Contains("MoMoUnavailableMessage", section);
        Assert.Contains("VietQrUnavailableMessage", section);
        Assert.Contains("!Model.MoMoAvailable", section);
        Assert.Contains("!Model.VietQrAvailable", section);
    }

    // ---------------------------------------------------------------------
    // 4. Server fail-closed: unconfigured MoMo must be rejected BEFORE side effects
    // ---------------------------------------------------------------------

    [Theory]
    [InlineData("Production")]
    [InlineData("Development")]
    public async Task PlaceOrder_UnconfiguredMoMo_RejectedBeforeOrderStockCouponCartEmailOrGateway(string environmentName)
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
        var momo = new FakeMoMoPaymentService();
        var email = new CountingEmailSender();
        var controller = BuildCheckoutController(
            env, http, new MoMoOptions(), new VietQrOptions(), environmentName, momo, email);

        var result = await controller.PlaceOrder(NewVm(PaymentMethod.MoMo));

        Assert.IsType<ViewResult>(result);
        Assert.False(controller.ModelState.IsValid);
        var pmErrors = controller.ModelState[nameof(CheckoutViewModel.PaymentMethod)]?.Errors
            .Select(e => e.ErrorMessage).ToList() ?? new List<string>();
        Assert.Contains(pmErrors, m => m.Contains("MoMo", StringComparison.OrdinalIgnoreCase)
            && m.Contains("cấu hình", StringComparison.OrdinalIgnoreCase));

        env.Db.ChangeTracker.Clear();
        Assert.Equal(0, await env.Db.Orders.AsNoTracking().CountAsync());
        Assert.Equal(0, await env.Db.OrderItems.AsNoTracking().CountAsync());
        Assert.Equal(0, await env.Db.StockLogs.AsNoTracking().CountAsync());
        Assert.Equal(5, (await env.Db.Products.AsNoTracking().SingleAsync(p => p.Id == product.Id)).Stock);
        Assert.Equal(0, (await env.Db.Coupons.AsNoTracking().SingleAsync(c => c.Id == coupon.Id)).TimesUsed);
        Assert.Equal(1, env.Cart.GetItemCount());
        Assert.Equal(0, momo.CreateCallCount);
        Assert.Equal(0, email.SendCount);
    }

    [Theory]
    [InlineData("Production")]
    [InlineData("Development")]
    public async Task PlaceOrderJson_UnconfiguredMoMo_RejectedBeforeOrderStockOrGateway(string environmentName)
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, $"p8-momo-json-{environmentName}@pay008.test");
        var product = await SeedProductAsync(env, stock: 5);
        AddProductToCart(env, product);
        var http = CreateHttp(user);
        var momo = new FakeMoMoPaymentService();
        var email = new CountingEmailSender();
        var controller = BuildCheckoutController(
            env, http, new MoMoOptions(), new VietQrOptions(), environmentName, momo, email);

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
        Assert.Contains("MoMo", message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("cấu hình", message, StringComparison.OrdinalIgnoreCase);

        env.Db.ChangeTracker.Clear();
        Assert.Equal(0, await env.Db.Orders.AsNoTracking().CountAsync());
        Assert.Equal(0, await env.Db.StockLogs.AsNoTracking().CountAsync());
        Assert.Equal(5, (await env.Db.Products.AsNoTracking().SingleAsync(p => p.Id == product.Id)).Stock);
        Assert.Equal(1, env.Cart.GetItemCount());
        Assert.Equal(0, momo.CreateCallCount);
        Assert.Equal(0, email.SendCount);
    }

    // ---------------------------------------------------------------------
    // 5. Configured / always-available flows remain intact
    // ---------------------------------------------------------------------

    [Theory]
    [InlineData("Production")]
    [InlineData("Development")]
    public async Task PlaceOrder_ConfiguredMoMo_StillCreatesOrderDeductsStockAndStartsPayment(string environmentName)
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, $"p8-momo-ok-{environmentName}@pay008.test");
        var product = await SeedProductAsync(env, stock: 5);
        AddProductToCart(env, product);
        var http = CreateHttp(user);
        var momo = new FakeMoMoPaymentService();
        var email = new CountingEmailSender();
        var controller = BuildCheckoutController(
            env, http, ConfiguredMoMoOptions(), new VietQrOptions(), environmentName, momo, email);

        var result = await controller.PlaceOrder(NewVm(PaymentMethod.MoMo));

        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal(nameof(CheckoutController.Success), redirect.ActionName);
        env.Db.ChangeTracker.Clear();
        Assert.Equal(1, await env.Db.Orders.AsNoTracking().CountAsync());
        Assert.Equal(4, (await env.Db.Products.AsNoTracking().SingleAsync(p => p.Id == product.Id)).Stock);
        Assert.Equal(0, env.Cart.GetItemCount());
        Assert.Equal(1, momo.CreateCallCount);
        Assert.Equal(1, email.SendCount);
    }

    [Fact]
    public async Task PlaceOrderJson_ConfiguredMoMo_StillWorks()
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, "p8-momo-json-ok@pay008.test");
        var product = await SeedProductAsync(env, stock: 5);
        AddProductToCart(env, product);
        var http = CreateHttp(user);
        var momo = new FakeMoMoPaymentService();
        var controller = BuildCheckoutController(
            env, http, ConfiguredMoMoOptions(), new VietQrOptions(), "Production", momo);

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
        Assert.True(element.GetProperty("success").GetBoolean());
        env.Db.ChangeTracker.Clear();
        Assert.Equal(1, await env.Db.Orders.AsNoTracking().CountAsync());
        Assert.Equal(4, (await env.Db.Products.AsNoTracking().SingleAsync(p => p.Id == product.Id)).Stock);
        Assert.Equal(1, momo.CreateCallCount);
    }

    [Fact]
    public async Task PlaceOrder_ConfiguredVietQr_ProductionBankTransfer_StillCreatesOrder()
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, "p8-vietqr-ok@pay008.test");
        var product = await SeedProductAsync(env, stock: 5);
        AddProductToCart(env, product);
        var http = CreateHttp(user);
        var controller = BuildCheckoutController(
            env, http, new MoMoOptions(), ConfiguredVietQrOptions(), "Production");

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
            env, http, new MoMoOptions(), new VietQrOptions(), "Production");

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
            env, http, new MoMoOptions(), new VietQrOptions(), "Development");

        var result = await controller.Index();

        var vm = Assert.IsType<CheckoutViewModel>(Assert.IsType<ViewResult>(result).Model);
        Assert.Equal(false, ReadBoolProperty(vm, "MoMoAvailable"));
        Assert.Equal(true, ReadBoolProperty(vm, "VietQrAvailable"));
    }
}

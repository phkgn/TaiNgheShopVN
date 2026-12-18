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
using Microsoft.Extensions.Hosting;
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
/// Regression tests for ISSUE-PAYMENT-001: PaymentSimulator/PaymentCallback must be
/// Development-only, unconfigured BankTransfer must fail fast before creating an order
/// outside Development, and the simulator callback must never claim payment success
/// while the order is still Pending.
/// </summary>
public class AuditFix_ISSUE_PAYMENT_001_Tests
{
    private const string VietQrMissingMessage = "VietQR";

    // ---------------------------------------------------------------------
    // Test infrastructure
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

    private sealed class NullEmailSender : IEmailSender
    {
        public Task SendEmailAsync(string toEmail, string subject, string htmlBody) => Task.CompletedTask;
    }

    private sealed class UnusedMoMoService : IMoMoPaymentService
    {
        public Task<MoMoCreatePaymentResult> CreatePaymentAsync(Order order, string redirectUrl, string ipnUrl, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("MoMo should not be called in these tests.");
        public Task<MoMoQueryPaymentResult> QueryPaymentAsync(string momoOrderId, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("MoMo should not be called in these tests.");
        public bool VerifyCallbackSignature(MoMoCallbackPayload payload) => false;
        public bool TryParseOrderId(string? momoOrderId, out int orderId) { orderId = 0; return false; }
    }

    private sealed class NoopClientProxy : IClientProxy
    {
        public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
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

    private static TestEnv CreateEnv(string environmentName)
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();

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
        services.AddSingleton<IWebHostEnvironment>(new FakeWebHostEnvironment(environmentName));
        services.AddSingleton<ICartService>(cart);
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.Configure<MoMoOptions>(_ => { });
        // Default appsettings.json has empty VietQR AccountNo/AccountName -> unconfigured.
        services.Configure<VietQrOptions>(_ => { });
        services.AddScoped<IProductRepository, ProductRepository>();
        services.AddScoped<IOrderRepository, OrderRepository>();
        services.AddScoped<StockService>();
        services.AddScoped<IEmailSender, NullEmailSender>();
        services.AddScoped<IMoMoPaymentService, UnusedMoMoService>();
        services.AddSingleton<IHubContext<AdminHub>, NoopHubContext<AdminHub>>();
        services.AddScoped<CheckoutController>();
        services.AddScoped<PaymentSimulatorController>();

        var root = services.BuildServiceProvider();
        var scope = root.CreateScope();
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<AppDbContext>();
        db.Database.Migrate();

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

    private static AppUser NewUser(string email, string userId)
    {
        return new AppUser
        {
            Id = userId,
            UserName = email,
            NormalizedUserName = email.ToUpperInvariant(),
            Email = email,
            NormalizedEmail = email.ToUpperInvariant(),
            EmailConfirmed = true,
            FullName = "Payment Test User",
            SecurityStamp = Guid.NewGuid().ToString("N"),
            ConcurrencyStamp = Guid.NewGuid().ToString("N")
        };
    }

    private static DefaultHttpContext CreateHttp(AppUser user, int orderIdForUrl = 0)
    {
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.NameIdentifier, user.Id),
                new Claim(ClaimTypes.Name, user.UserName ?? user.Email ?? "user"),
                new Claim(ClaimTypes.Email, user.Email ?? "")
            }, "TestAuth")),
            Session = new FakeSession()
        };
        http.RequestAborted = CancellationToken.None;
        http.Request.Scheme = "https";
        http.Request.Host = new HostString("localhost");
        return http;
    }

    private static T Attach<T>(T controller, DefaultHttpContext http) where T : Controller
    {
        controller.ControllerContext = new ControllerContext { HttpContext = http };
        controller.TempData = new TempDataDictionary(http, new DummyTempDataProvider());
        controller.Url = new TestUrlHelper(new ActionContext { HttpContext = http, RouteData = new Microsoft.AspNetCore.Routing.RouteData() });
        return controller;
    }

    private static async Task<(AppUser User, Product Product)> SeedUserAndProductAsync(TestEnv env, int productStock = 5)
    {
        var user = NewUser("payment001@test.vn", Guid.NewGuid().ToString("N"));
        env.Db.Users.Add(user);
        var product = new Product
        {
            Name = "Payment001 Headphone",
            Price = 100_000,
            Stock = productStock
        };
        env.Db.Products.Add(product);
        await env.Db.SaveChangesAsync();
        return (user, product);
    }

    private static async Task<Order> SeedOrderAsync(TestEnv env, AppUser user, PaymentMethod method = PaymentMethod.BankTransfer, OrderStatus status = OrderStatus.Pending)
    {
        var order = new Order
        {
            UserId = user.Id,
            Status = status,
            PaymentMethod = method,
            Total = 100_000,
            DiscountedTotal = 100_000,
            ShippingName = "Payment Test User",
            ShippingAddress = "123 Test Street",
            ShippingPhone = "0901234567",
            OrderDate = DateTime.UtcNow
        };
        env.Db.Orders.Add(order);
        await env.Db.SaveChangesAsync();
        return order;
    }

    private static T? GetJsonProp<T>(IActionResult result, string name)
    {
        var json = Assert.IsType<JsonResult>(result);
        Assert.NotNull(json.Value);
        var prop = json.Value!.GetType().GetProperty(name);
        Assert.NotNull(prop);
        var value = prop!.GetValue(json.Value);
        return value is null ? default : (T)Convert.ChangeType(value, typeof(T));
    }

    // ---------------------------------------------------------------------
    // 1. Simulator must be Development-only (404 in every other environment)
    // ---------------------------------------------------------------------

    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    public async Task BankGateway_OutsideDevelopment_ReturnsNotFound(string environmentName)
    {
        using var env = CreateEnv(environmentName);
        var (user, _) = await SeedUserAndProductAsync(env);
        var order = await SeedOrderAsync(env, user);

        var http = CreateHttp(user);
        var controller = Attach(env.Services.GetRequiredService<PaymentSimulatorController>(), http);

        var result = await controller.BankGateway(order.Id, order.DiscountedTotal, "/Checkout/PaymentCallback?orderId=" + order.Id);

        Assert.IsType<NotFoundResult>(result);
    }

    [Fact]
    public async Task BankGateway_InDevelopment_StillServesSimulatorForConfiguredOwner()
    {
        using var env = CreateEnv("Development");
        var (user, _) = await SeedUserAndProductAsync(env);
        var order = await SeedOrderAsync(env, user);

        var http = CreateHttp(user);
        var controller = Attach(env.Services.GetRequiredService<PaymentSimulatorController>(), http);

        var result = await controller.BankGateway(order.Id, order.DiscountedTotal, null);

        Assert.IsType<ViewResult>(result);
    }

    // ---------------------------------------------------------------------
    // 2. PaymentCallback must be blocked outside Development
    // ---------------------------------------------------------------------

    [Fact]
    public async Task PaymentCallback_InProduction_ReturnsNotFound()
    {
        using var env = CreateEnv("Production");
        var (user, _) = await SeedUserAndProductAsync(env);
        var order = await SeedOrderAsync(env, user);

        var http = CreateHttp(user);
        var controller = Attach(env.Services.GetRequiredService<CheckoutController>(), http);

        var result = controller.PaymentCallback(order.Id, "Success", "TXN-001");

        Assert.IsType<NotFoundResult>(result);
    }

    // ---------------------------------------------------------------------
    // 3. Simulator success callback must not claim payment success while Pending
    // ---------------------------------------------------------------------

    [Fact]
    public async Task PaymentCallback_SuccessInDevelopment_DoesNotClaimPaidWhileOrderStaysPending()
    {
        using var env = CreateEnv("Development");
        var (user, _) = await SeedUserAndProductAsync(env);
        var order = await SeedOrderAsync(env, user, PaymentMethod.BankTransfer, OrderStatus.Pending);

        var http = CreateHttp(user);
        var controller = Attach(env.Services.GetRequiredService<CheckoutController>(), http);

        var result = controller.PaymentCallback(order.Id, "Success", "TXN-123");

        Assert.IsType<RedirectToActionResult>(result);

        // Order status is unchanged (Pending) - so the callback must NOT flash a paid success message.
        env.Db.ChangeTracker.Clear();
        var reloaded = await env.Db.Orders.AsNoTracking().FirstAsync(o => o.Id == order.Id);
        Assert.Equal(OrderStatus.Pending, reloaded.Status);

        var successFlash = controller.TempData["Success"] as string;
        Assert.True(string.IsNullOrEmpty(successFlash),
            $"Simulator callback must not flash payment success while order is Pending. Actual TempData[Success]='{successFlash}'");
    }

    // ---------------------------------------------------------------------
    // 4. Production + unconfigured VietQR: BankTransfer must fail fast BEFORE order/stock mutation
    // ---------------------------------------------------------------------

    private static CheckoutViewModel BuildCheckoutVm(PaymentMethod method) => new()
    {
        ShippingName = "Payment Test User",
        ShippingAddress = "123 Test Street",
        ShippingPhone = "0901234567",
        PaymentMethod = method,
        SaveAddress = false
    };

    [Fact]
    public async Task PlaceOrder_Production_BankTransferWithoutVietQr_RejectsBeforeCreatingOrderOrDeductingStock()
    {
        using var env = CreateEnv("Production");
        var (user, product) = await SeedUserAndProductAsync(env, productStock: 5);
        env.Cart.Items.Add(new CartItem
        {
            ProductId = product.Id,
            ProductName = product.Name,
            UnitPrice = product.Price,
            Quantity = 1,
            VariantId = 0
        });

        var http = CreateHttp(user);
        var controller = Attach(env.Services.GetRequiredService<CheckoutController>(), http);

        var result = await controller.PlaceOrder(BuildCheckoutVm(PaymentMethod.BankTransfer));

        // Must be rejected in the checkout view, not redirected to the simulator.
        Assert.IsType<ViewResult>(result);
        env.Db.ChangeTracker.Clear();
        Assert.Equal(0, await env.Db.Orders.AsNoTracking().CountAsync());
        Assert.Equal(5, (await env.Db.Products.AsNoTracking().FirstAsync(p => p.Id == product.Id)).Stock);
        Assert.Equal(1, env.Cart.GetItemCount());

        var hasError = controller.ModelState.ErrorCount > 0
            || (controller.TempData["Error"] as string)?.Contains(VietQrMissingMessage, StringComparison.OrdinalIgnoreCase) == true;
        Assert.True(hasError, "Expected a VietQR configuration validation error when BankTransfer is unconfigured in Production.");
    }

    [Fact]
    public async Task PlaceOrderJson_Production_BankTransferWithoutVietQr_RejectsBeforeCreatingOrderOrDeductingStock()
    {
        using var env = CreateEnv("Production");
        var (user, product) = await SeedUserAndProductAsync(env, productStock: 5);
        env.Cart.Items.Add(new CartItem
        {
            ProductId = product.Id,
            ProductName = product.Name,
            UnitPrice = product.Price,
            Quantity = 1,
            VariantId = 0
        });

        var http = CreateHttp(user);
        var controller = Attach(env.Services.GetRequiredService<CheckoutController>(), http);

        var result = await controller.PlaceOrderJson(new CheckoutController.PlaceOrderJsonDto
        {
            ShippingName = "Payment Test User",
            ShippingAddress = "123 Test Street",
            ShippingPhone = "0901234567",
            PaymentMethod = "BankTransfer",
            SaveAddress = false
        });

        Assert.False(GetJsonProp<bool>(result, "success"));
        var message = GetJsonProp<string>(result, "message") ?? "";
        Assert.Contains(VietQrMissingMessage, message, StringComparison.OrdinalIgnoreCase);

        env.Db.ChangeTracker.Clear();
        Assert.Equal(0, await env.Db.Orders.AsNoTracking().CountAsync());
        Assert.Equal(5, (await env.Db.Products.AsNoTracking().FirstAsync(p => p.Id == product.Id)).Stock);
    }

    // ---------------------------------------------------------------------
    // 5. The legacy mock CreatePayment endpoint is removed (ISSUE-PAYMENT-011);
    //    simulator URLs are only reachable through the Development-only BankGateway flow.
    // ---------------------------------------------------------------------

    [Fact]
    public async Task LegacyCreatePayment_AndSimulatorRedirectElsewhereAreRemoved()
    {
        Assert.Null(typeof(CheckoutController).GetMethod(
            "CreatePayment",
            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic
            | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Static));

        using var env = CreateEnv("Production");
        var (user, _) = await SeedUserAndProductAsync(env);
        var order = await SeedOrderAsync(env, user, PaymentMethod.BankTransfer, OrderStatus.Pending);

        var http = CreateHttp(user);
        var simulator = Attach(env.Services.GetRequiredService<PaymentSimulatorController>(), http);
        var result = await simulator.BankGateway(order.Id, order.DiscountedTotal, null);
        Assert.IsType<NotFoundResult>(result);
    }
}

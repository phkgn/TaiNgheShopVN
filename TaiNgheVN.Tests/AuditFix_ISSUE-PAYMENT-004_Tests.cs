using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.RateLimiting;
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
/// Regression tests for ISSUE-PAYMENT-004 (retargeted after ISSUE-PAYMENT-011 removed the
/// unused legacy Checkout/CreatePayment endpoint): all active online payment entrypoints must
/// enforce the same server-side state guard (OrderStatus.Pending + unresolved PaymentStatus +
/// no paid PaymentTransaction), reject non-pending / already-paid / awaiting-reconciliation orders
/// BEFORE any gateway call, session creation or DB transaction, and keep valid MoMo/BankTransfer
/// flows working. The Development bank simulator shares the same state guard.
/// </summary>
public class AuditFix_ISSUE_PAYMENT_004_Tests
{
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

    private sealed class FakeMoMoPaymentService : IMoMoPaymentService
    {
        public int CreateCallCount { get; private set; }
        public int QueryCallCount { get; private set; }
        public string? LastCreatedOrderId { get; private set; }

        public Task<MoMoCreatePaymentResult> CreatePaymentAsync(
            Order order,
            string redirectUrl,
            string ipnUrl,
            CancellationToken cancellationToken = default)
        {
            CreateCallCount++;
            var seq = CreateCallCount;
            var momoOrderId = $"TNV_{order.Id}_{900000 + seq}";
            var requestId = $"REQ-{order.Id}-{seq}";
            LastCreatedOrderId = momoOrderId;
            return Task.FromResult(MoMoCreatePaymentResult.Success(
                $"https://pay.momo.test/{order.Id}/{seq}",
                momoOrderId,
                requestId,
                $"https://qr.momo.test/{order.Id}/{seq}",
                $"momo://deep/{order.Id}/{seq}"));
        }

        public Task<MoMoQueryPaymentResult> QueryPaymentAsync(string momoOrderId, CancellationToken cancellationToken = default)
        {
            QueryCallCount++;
            return Task.FromResult(MoMoQueryPaymentResult.FromResponse(1000, 0, 0, "pending"));
        }

        public bool VerifyCallbackSignature(MoMoCallbackPayload payload) => true;

        public bool TryParseOrderId(string? momoOrderId, out int orderId)
        {
            orderId = 0;
            if (string.IsNullOrWhiteSpace(momoOrderId) || !momoOrderId.StartsWith("TNV_", StringComparison.Ordinal))
                return false;
            var parts = momoOrderId.Split('_');
            if (parts.Length < 3) return false;
            if (!int.TryParse(parts[1], out orderId) || orderId <= 0) return false;
            return !string.IsNullOrWhiteSpace(parts[2]) && parts[2].All(char.IsDigit);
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

    private static TestEnv CreateEnv(string environmentName = "Development")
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
        services.AddScoped<IMoMoPaymentService, FakeMoMoPaymentService>();
        services.AddSingleton<IHubContext<AdminHub>, NoopHubContext<AdminHub>>();
        services.AddScoped<PaymentSimulatorController>();

        var root = services.BuildServiceProvider();
        var scope = root.CreateScope();
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<AppDbContext>();
        // DB-011 guard: always use the real EF migration pipeline, never EnsureCreated.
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
            FullName = "Payment 004 User",
            EmailConfirmed = true
        };
        var result = await userManager.CreateAsync(user, "Test@123");
        Assert.True(result.Succeeded, string.Join("; ", result.Errors.Select(e => e.Description)));
        return user;
    }

    private static async Task<Order> SeedOrderAsync(
        TestEnv env,
        AppUser user,
        PaymentMethod method,
        OrderStatus status,
        PaymentStatus paymentStatus,
        long total = 350_000)
    {
        var order = new Order
        {
            UserId = user.Id,
            Status = status,
            PaymentMethod = method,
            PaymentStatus = paymentStatus,
            Total = total,
            DiscountedTotal = total,
            ShippingName = "Payment 004 User",
            ShippingAddress = "123 Guard Street",
            ShippingPhone = "0901234567",
            OrderDate = DateTime.UtcNow
        };
        env.Db.Orders.Add(order);
        await env.Db.SaveChangesAsync();
        env.Db.ChangeTracker.Clear();
        return order;
    }

    private static async Task SeedPaidTransactionAsync(TestEnv env, Order order, string provider = "MoMo")
    {
        env.Db.PaymentTransactions.Add(new PaymentTransaction
        {
            OrderId = order.Id,
            Provider = provider,
            ProviderOrderId = $"TNV_{order.Id}_PAID_GUARD",
            RequestId = $"REQ-PAID-{order.Id}",
            Amount = order.DiscountedTotal,
            Status = PaymentTransactionStatus.Paid,
            TransId = $"PAID-{order.Id}-GUARD",
            ResultCode = 0,
            PayUrl = "https://pay.momo.test/paid",
            CreatedAt = DateTime.UtcNow.AddMinutes(-5),
            CompletedAt = DateTime.UtcNow.AddMinutes(-4),
            Note = "Paid guard fixture"
        });
        await env.Db.SaveChangesAsync();
        env.Db.ChangeTracker.Clear();
    }

    private static CheckoutController BuildCheckoutController(
        TestEnv env,
        AppUser user,
        DefaultHttpContext http,
        FakeMoMoPaymentService momo,
        string environmentName = "Development")
    {
        env.Services.GetRequiredService<IHttpContextAccessor>().HttpContext = http;
        var sp = env.Services;
        var controller = new CheckoutController(
            new ProductRepository(env.Db),
            new OrderRepository(env.Db),
            env.Cart,
            env.Db,
            sp.GetRequiredService<UserManager<AppUser>>(),
            new NullEmailSender(),
            new NoopHubContext<AdminHub>(),
            momo,
            Options.Create(new MoMoOptions()),
            new StockService(env.Db),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<CheckoutController>.Instance,
            new FakeWebHostEnvironment(environmentName),
            Options.Create(new VietQrOptions()));
        controller.ControllerContext = new ControllerContext { HttpContext = http };
        controller.TempData = new TempDataDictionary(http, new DummyTempDataProvider());
        controller.Url = new TestUrlHelper(new ActionContext { HttpContext = http, RouteData = new RouteData() });
        return controller;
    }

    private static T Attach<T>(T controller, DefaultHttpContext http) where T : Controller
    {
        controller.ControllerContext = new ControllerContext { HttpContext = http };
        controller.TempData = new TempDataDictionary(http, new DummyTempDataProvider());
        controller.Url = new TestUrlHelper(new ActionContext { HttpContext = http, RouteData = new RouteData() });
        return controller;
    }

    private static void AssertBlockedRedirect(IActionResult result, object controller, string tempDataKey, bool expectNonEmpty)
    {
        Assert.IsType<RedirectToActionResult>(result);
        var tempData = ((Controller)controller).TempData;
        var message = tempData[tempDataKey] as string;
        if (expectNonEmpty)
            Assert.False(string.IsNullOrWhiteSpace(message), $"Expected TempData[{tempDataKey}] to explain the blocked payment attempt.");
        else
            Assert.True(string.IsNullOrWhiteSpace(message), $"Did not expect TempData[{tempDataKey}]='{message}'.");
        Assert.True(string.IsNullOrWhiteSpace(tempData["Success"] as string), "Blocked payment must not flash success.");
    }

    // ---------------------------------------------------------------------
    // 1. Development simulator must reject non-Pending orders BEFORE any gateway call
    // ---------------------------------------------------------------------

    [Theory]
    [InlineData(OrderStatus.Confirmed)]
    [InlineData(OrderStatus.Processing)]
    [InlineData(OrderStatus.Shipped)]
    [InlineData(OrderStatus.Delivered)]
    [InlineData(OrderStatus.Cancelled)]
    public async Task BankGateway_NonPendingOrder_RejectedBeforeAnyPaymentSideEffect(OrderStatus status)
    {
        using var env = CreateEnv();
        var user = await CreateUserAsync(env, $"p4-status-{status}@pay004.test");
        var http = CreateHttp(user);
        var order = await SeedOrderAsync(env, user, PaymentMethod.BankTransfer, status, PaymentStatus.Unpaid);
        var momo = new FakeMoMoPaymentService();

        var simulator = Attach(env.Services.GetRequiredService<PaymentSimulatorController>(), http);
        var result = await simulator.BankGateway(order.Id, order.DiscountedTotal, null);

        Assert.IsType<NotFoundResult>(result);
        Assert.Equal(0, momo.CreateCallCount);
        Assert.Equal(0, await env.Db.PaymentTransactions.AsNoTracking().CountAsync(t => t.OrderId == order.Id));

        var reloaded = await env.Db.Orders.AsNoTracking().SingleAsync(o => o.Id == order.Id);
        Assert.Equal(status, reloaded.Status);
        Assert.Equal(PaymentStatus.Unpaid, reloaded.PaymentStatus);
    }

    // ---------------------------------------------------------------------
    // 2. Simulator must reject paid / refunded / awaiting-reconciliation
    //    payment states even when Order.Status is still Pending
    // ---------------------------------------------------------------------

    [Theory]
    [InlineData(PaymentStatus.Paid)]
    [InlineData(PaymentStatus.Refunded)]
    [InlineData(PaymentStatus.PendingConfirmation)]
    public async Task BankGateway_UnpayablePaymentStatus_RejectedBeforeAnyPaymentSideEffect(PaymentStatus paymentStatus)
    {
        using var env = CreateEnv();
        var user = await CreateUserAsync(env, $"p4-pay-{paymentStatus}@pay004.test");
        var http = CreateHttp(user);
        var order = await SeedOrderAsync(env, user, PaymentMethod.BankTransfer, OrderStatus.Pending, paymentStatus);
        var momo = new FakeMoMoPaymentService();

        var simulator = Attach(env.Services.GetRequiredService<PaymentSimulatorController>(), http);
        var result = await simulator.BankGateway(order.Id, order.DiscountedTotal, null);

        Assert.IsType<NotFoundResult>(result);
        Assert.Equal(0, momo.CreateCallCount);
        Assert.Equal(0, await env.Db.PaymentTransactions.AsNoTracking().CountAsync(t => t.OrderId == order.Id));

        var reloaded = await env.Db.Orders.AsNoTracking().SingleAsync(o => o.Id == order.Id);
        Assert.Equal(OrderStatus.Pending, reloaded.Status);
        Assert.Equal(paymentStatus, reloaded.PaymentStatus);
    }

    // ---------------------------------------------------------------------
    // 3. A persisted Paid PaymentTransaction blocks new sessions even if
    //    Order.Status/PaymentStatus lag behind (SSOT cross-check)
    // ---------------------------------------------------------------------

    [Fact]
    public async Task BankGateway_PaidTransactionBlocksStaleUnpaidOrder()
    {
        using var env = CreateEnv();
        var user = await CreateUserAsync(env, "p4-bank-paid-tx@pay004.test");
        var http = CreateHttp(user);
        var order = await SeedOrderAsync(env, user, PaymentMethod.BankTransfer, OrderStatus.Pending, PaymentStatus.Pending);
        await SeedPaidTransactionAsync(env, order, "MoMo");
        var momo = new FakeMoMoPaymentService();

        var simulator = Attach(env.Services.GetRequiredService<PaymentSimulatorController>(), http);
        var result = await simulator.BankGateway(order.Id, order.DiscountedTotal, null);

        Assert.IsType<NotFoundResult>(result);
        Assert.Equal(0, momo.CreateCallCount);
        Assert.Equal(1, await env.Db.PaymentTransactions.AsNoTracking().CountAsync(t => t.OrderId == order.Id));
    }

    [Fact]
    public async Task PayWithMoMo_PaidTransactionBlocksStaleUnpaidOrder_BeforeGatewayOrNewTransaction()
    {
        using var env = CreateEnv();
        var user = await CreateUserAsync(env, "p4-momo-paid-tx@pay004.test");
        var http = CreateHttp(user);
        var order = await SeedOrderAsync(env, user, PaymentMethod.MoMo, OrderStatus.Pending, PaymentStatus.Pending);
        await SeedPaidTransactionAsync(env, order, "MoMo");
        var momo = new FakeMoMoPaymentService();
        var controller = BuildCheckoutController(env, user, http, momo);

        var result = await controller.PayWithMoMo(order.Id);

        AssertBlockedRedirect(result, controller, "Info", expectNonEmpty: true);
        Assert.Equal(0, momo.CreateCallCount);
        var txCount = await env.Db.PaymentTransactions.AsNoTracking().CountAsync(t => t.OrderId == order.Id);
        Assert.Equal(1, txCount);
    }

    // ---------------------------------------------------------------------
    // 4. MoMo path: invalid order/payment states rejected before gateway call
    // ---------------------------------------------------------------------

    [Theory]
    [InlineData(OrderStatus.Confirmed, PaymentStatus.Pending)]
    [InlineData(OrderStatus.Delivered, PaymentStatus.Paid)]
    [InlineData(OrderStatus.Cancelled, PaymentStatus.Pending)]
    [InlineData(OrderStatus.Pending, PaymentStatus.Paid)]
    [InlineData(OrderStatus.Pending, PaymentStatus.Refunded)]
    [InlineData(OrderStatus.Pending, PaymentStatus.PendingConfirmation)]
    public async Task PayWithMoMo_InvalidState_RejectedBeforeGatewayOrTransaction(OrderStatus status, PaymentStatus paymentStatus)
    {
        using var env = CreateEnv();
        var user = await CreateUserAsync(env, $"p4-momo-{status}-{paymentStatus}@pay004.test");
        var http = CreateHttp(user);
        var order = await SeedOrderAsync(env, user, PaymentMethod.MoMo, status, paymentStatus);
        var momo = new FakeMoMoPaymentService();
        var controller = BuildCheckoutController(env, user, http, momo);

        var result = await controller.PayWithMoMo(order.Id);

        AssertBlockedRedirect(result, controller, "Info", expectNonEmpty: true);
        Assert.Equal(0, momo.CreateCallCount);
        var txCount = await env.Db.PaymentTransactions.AsNoTracking().CountAsync(t => t.OrderId == order.Id);
        Assert.Equal(0, txCount);

        var reloaded = await env.Db.Orders.AsNoTracking().SingleAsync(o => o.Id == order.Id);
        Assert.Equal(status, reloaded.Status);
        Assert.Equal(paymentStatus, reloaded.PaymentStatus);
    }

    // ---------------------------------------------------------------------
    // 5. Valid flows preserved: pending MoMo and pending BankTransfer simulator
    // ---------------------------------------------------------------------

    [Fact]
    public async Task PayWithMoMo_PendingOrder_StillCreatesAndPersistsTransaction()
    {
        using var env = CreateEnv();
        var user = await CreateUserAsync(env, "p4-momo-valid@pay004.test");
        var http = CreateHttp(user);
        var order = await SeedOrderAsync(env, user, PaymentMethod.MoMo, OrderStatus.Pending, PaymentStatus.Pending);
        var momo = new FakeMoMoPaymentService();
        var controller = BuildCheckoutController(env, user, http, momo);

        var result = await controller.PayWithMoMo(order.Id);

        Assert.IsType<RedirectToActionResult>(result);
        Assert.True(string.IsNullOrWhiteSpace(controller.TempData["Error"] as string));
        Assert.Equal(1, momo.CreateCallCount);

        var tx = await env.Db.PaymentTransactions.AsNoTracking().SingleAsync(t => t.OrderId == order.Id);
        Assert.Equal("MoMo", tx.Provider);
        Assert.Equal(PaymentTransactionStatus.Pending, tx.Status);
        Assert.Equal(momo.LastCreatedOrderId, tx.ProviderOrderId);

        var reloaded = await env.Db.Orders.AsNoTracking().SingleAsync(o => o.Id == order.Id);
        Assert.Equal(OrderStatus.Pending, reloaded.Status);
        Assert.Equal(PaymentStatus.Pending, reloaded.PaymentStatus);
    }

    [Theory]
    [InlineData(PaymentStatus.Unpaid)]
    [InlineData(PaymentStatus.Pending)]
    [InlineData(PaymentStatus.Failed)]
    public async Task BankGateway_PayablePendingOrder_StillServesSimulatorInDevelopment(PaymentStatus paymentStatus)
    {
        using var env = CreateEnv("Development");
        var user = await CreateUserAsync(env, $"p4-bank-valid-{paymentStatus}@pay004.test");
        var http = CreateHttp(user);
        var order = await SeedOrderAsync(env, user, PaymentMethod.BankTransfer, OrderStatus.Pending, paymentStatus);
        var momo = new FakeMoMoPaymentService();

        var simulator = Attach(env.Services.GetRequiredService<PaymentSimulatorController>(), http);
        var result = await simulator.BankGateway(order.Id, order.DiscountedTotal, null);

        Assert.IsType<ViewResult>(result);
        Assert.Equal(0, momo.CreateCallCount);
        Assert.Equal(0, await env.Db.PaymentTransactions.AsNoTracking().CountAsync(t => t.OrderId == order.Id));
    }

    [Fact]
    public async Task UnsupportedMethod_AndRemovedLegacyEndpoint_RejectedWithoutMockGateway()
    {
        using var env = CreateEnv();
        var user = await CreateUserAsync(env, "p4-cod@pay004.test");
        var http = CreateHttp(user);
        var order = await SeedOrderAsync(env, user, PaymentMethod.COD, OrderStatus.Pending, PaymentStatus.Unpaid);
        var momo = new FakeMoMoPaymentService();
        var controller = BuildCheckoutController(env, user, http, momo);

        var result = await controller.PayWithMoMo(order.Id);

        AssertBlockedRedirect(result, controller, "Error", expectNonEmpty: true);
        Assert.Equal(0, momo.CreateCallCount);
        Assert.Equal(0, await env.Db.PaymentTransactions.AsNoTracking().CountAsync(t => t.OrderId == order.Id));

        var simulator = Attach(env.Services.GetRequiredService<PaymentSimulatorController>(), http);
        Assert.IsType<NotFoundResult>(await simulator.BankGateway(order.Id, order.DiscountedTotal, null));

        const BindingFlags anyMethod = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
        Assert.Null(typeof(CheckoutController).GetMethod("CreatePayment", anyMethod));
        Assert.Null(typeof(CheckoutController).GetMethod("PaymentWebhook", anyMethod));
    }

    // ---------------------------------------------------------------------
    // 6. Contract: active payment endpoints keep their rate-limiting attributes
    // ---------------------------------------------------------------------

    [Fact]
    public void ActivePaymentEndpoints_HaveExpectedRateLimitingAttributes()
    {
        const BindingFlags publicInstance = BindingFlags.Public | BindingFlags.Instance;
        foreach (var (name, expectedPolicy) in new[]
        {
            ("PayWithMoMo", "checkout"),
            ("PaymentStatus", "payment-poll"),
            ("SyncPaymentStatus", "payment-sync"),
            ("PlaceOrder", "checkout"),
            ("PlaceOrderJson", "checkout")
        })
        {
            var method = typeof(CheckoutController).GetMethod(name, publicInstance);
            Assert.NotNull(method);
            var attribute = method!.GetCustomAttributes(typeof(EnableRateLimitingAttribute), inherit: false)
                .OfType<EnableRateLimitingAttribute>()
                .SingleOrDefault();
            Assert.NotNull(attribute);
            Assert.Equal(expectedPolicy, attribute!.PolicyName);
        }
    }

    // ---------------------------------------------------------------------
    // 7. Sibling: Development bank simulator must share the same state guard
    // ---------------------------------------------------------------------

    [Theory]
    [InlineData(OrderStatus.Cancelled, PaymentStatus.Unpaid)]
    [InlineData(OrderStatus.Delivered, PaymentStatus.Paid)]
    [InlineData(OrderStatus.Pending, PaymentStatus.Paid)]
    [InlineData(OrderStatus.Pending, PaymentStatus.PendingConfirmation)]
    public async Task BankGateway_Development_NonPayableOrder_ReturnsNotFound(OrderStatus status, PaymentStatus paymentStatus)
    {
        using var env = CreateEnv("Development");
        var user = await CreateUserAsync(env, $"p4-sim-{status}-{paymentStatus}@pay004.test");
        var http = CreateHttp(user);
        var order = await SeedOrderAsync(env, user, PaymentMethod.BankTransfer, status, paymentStatus);

        var controller = Attach(env.Services.GetRequiredService<PaymentSimulatorController>(), http);
        var result = await controller.BankGateway(order.Id, order.DiscountedTotal, null);

        Assert.IsType<NotFoundResult>(result);
    }

    [Fact]
    public async Task BankGateway_Development_PendingPayableOrder_StillServesSimulator()
    {
        using var env = CreateEnv("Development");
        var user = await CreateUserAsync(env, "p4-sim-valid@pay004.test");
        var http = CreateHttp(user);
        var order = await SeedOrderAsync(env, user, PaymentMethod.BankTransfer, OrderStatus.Pending, PaymentStatus.Pending);

        var controller = Attach(env.Services.GetRequiredService<PaymentSimulatorController>(), http);
        var result = await controller.BankGateway(order.Id, order.DiscountedTotal, null);

        Assert.IsType<ViewResult>(result);
    }
}

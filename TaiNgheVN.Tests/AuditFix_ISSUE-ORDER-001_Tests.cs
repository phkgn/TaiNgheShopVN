using System.Security.Claims;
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
using TaiNgheVN.Web.Services;
using AdminOrdersController = TaiNgheVN.Web.Areas.Admin.Controllers.OrdersController;

namespace TaiNgheVN.Tests;

/// <summary>
/// Regression tests for ISSUE-ORDER-001:
/// - Customer + Admin must not cancel a Pending online-payment order (MoMo/BankTransfer) because
///   a payment transaction may already be in flight; stock/coupon must not be restored blindly.
/// - COD Pending cancellation must keep working.
/// - A late MoMo success callback for a Cancelled order must be recorded explicitly (warning log,
///   no resurrection, no false "paid success" flash) and must not duplicate on IPN retries.
/// </summary>
public class AuditFix_ISSUE_ORDER_001_Tests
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
        public bool SignatureValid { get; set; } = true;
        public MoMoQueryPaymentResult QueryResult { get; set; } = MoMoQueryPaymentResult.Failure("Not used in order-cancel tests.");
        public string? LastQueryOrderId { get; private set; }

        public Task<MoMoCreatePaymentResult> CreatePaymentAsync(Order order, string redirectUrl, string ipnUrl, CancellationToken cancellationToken = default)
            => Task.FromResult(MoMoCreatePaymentResult.Failure("Not used in order-cancel tests."));

        public Task<MoMoQueryPaymentResult> QueryPaymentAsync(string momoOrderId, CancellationToken cancellationToken = default)
        {
            LastQueryOrderId = momoOrderId;
            return Task.FromResult(QueryResult);
        }

        public bool VerifyCallbackSignature(MoMoCallbackPayload payload) => SignatureValid;

        public bool TryParseOrderId(string? momoOrderId, out int orderId)
        {
            orderId = 0;
            if (string.IsNullOrWhiteSpace(momoOrderId) || !momoOrderId.StartsWith("TNV_", StringComparison.Ordinal))
                return false;
            var parts = momoOrderId.Split('_');
            return parts.Length >= 2 && int.TryParse(parts[1], out orderId);
        }
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public sealed record Entry(LogLevel Level, string Message);
        public List<Entry> Entries { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Entries.Add(new Entry(logLevel, formatter(state, exception)));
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
        public required IHttpContextAccessor HttpAccessor { get; init; }

        public void Dispose()
        {
            Scope.Dispose();
            RootServices.Dispose();
            Connection.Dispose();
        }
    }

    private static TestEnv CreateEnv()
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
        services.AddSingleton<ICartService>(cart);
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<IWebHostEnvironment>(new FakeWebHostEnvironment("Development"));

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
            Services = sp,
            HttpAccessor = sp.GetRequiredService<IHttpContextAccessor>()
        };
    }

    private static DefaultHttpContext CreateHttp(AppUser user, params string[] roles)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, user.Id),
            new(ClaimTypes.Name, user.UserName ?? user.Email ?? "user"),
            new(ClaimTypes.Email, user.Email ?? "")
        };
        foreach (var role in roles) claims.Add(new Claim(ClaimTypes.Role, role));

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

    private static async Task<AppUser> CreateUserAsync(TestEnv env, string email, string fullName = "Order 001 User")
    {
        var userManager = env.Services.GetRequiredService<UserManager<AppUser>>();
        var user = new AppUser
        {
            UserName = email,
            Email = email,
            FullName = fullName,
            EmailConfirmed = true
        };
        var result = await userManager.CreateAsync(user, "Test@123");
        Assert.True(result.Succeeded, string.Join("; ", result.Errors.Select(e => e.Description)));
        return user;
    }

    private static async Task<(Product Product, Order Order)> SeedPendingOrderAsync(
        TestEnv env,
        AppUser user,
        PaymentMethod method,
        int stockAfterSale = 3,
        int orderedQty = 2,
        string? couponCode = null)
    {
        var product = new Product
        {
            Name = "Order001 Headphone",
            Price = 100_000,
            Stock = stockAfterSale
        };
        env.Db.Products.Add(product);
        if (couponCode is not null)
        {
            env.Db.Coupons.Add(new Coupon
            {
                Code = couponCode,
                DiscountPercent = 10,
                MaxUsage = 5,
                TimesUsed = 1,
                IsActive = true
            });
        }
        await env.Db.SaveChangesAsync();

        var order = new Order
        {
            UserId = user.Id,
            Status = OrderStatus.Pending,
            PaymentMethod = method,
            Total = orderedQty * 100_000,
            DiscountedTotal = orderedQty * 100_000,
            CouponCode = couponCode,
            ShippingName = user.FullName ?? "Test User",
            ShippingAddress = "123 Test Street",
            ShippingPhone = "0901234567",
            OrderDate = DateTime.UtcNow,
            OrderItems = new List<OrderItem>
            {
                new() { ProductId = product.Id, VariantId = null, Quantity = orderedQty, UnitPrice = 100_000 }
            }
        };
        env.Db.Orders.Add(order);
        await env.Db.SaveChangesAsync();
        return (product, order);
    }

    private static async Task<Order> SeedMoMoOrderAsync(TestEnv env, AppUser user, OrderStatus status)
    {
        var order = new Order
        {
            UserId = user.Id,
            Status = status,
            PaymentMethod = PaymentMethod.MoMo,
            Total = 200_000,
            DiscountedTotal = 200_000,
            ShippingName = user.FullName ?? "Test User",
            ShippingAddress = "123 Test Street",
            ShippingPhone = "0901234567",
            OrderDate = DateTime.UtcNow
        };
        env.Db.Orders.Add(order);
        await env.Db.SaveChangesAsync();
        return order;
    }

    private static AccountController BuildAccountController(TestEnv env, AppUser user, DefaultHttpContext http)
    {
        env.HttpAccessor.HttpContext = http;
        var sp = env.Services;
        var controller = new AccountController(
            sp.GetRequiredService<UserManager<AppUser>>(),
            sp.GetRequiredService<SignInManager<AppUser>>(),
            env.Db,
            new DbCartService(env.HttpAccessor, env.Db),
            new StockService(env.Db),
            new NullEmailSender(),
            new ConfigurationBuilder().Build(),
            NullLogger<AccountController>.Instance);
        var ctx = new ControllerContext { HttpContext = http };
        controller.ControllerContext = ctx;
        controller.TempData = new TempDataDictionary(http, new DummyTempDataProvider());
        controller.Url = new TestUrlHelper(new ActionContext { HttpContext = http, RouteData = new RouteData() });
        return controller;
    }

    private static AdminOrdersController BuildAdminOrdersController(TestEnv env, AppUser admin, DefaultHttpContext http)
    {
        env.HttpAccessor.HttpContext = http;
        var controller = new AdminOrdersController(
            env.Db,
            null!,
            new StockService(env.Db),
            new AuditLogger(env.Db, env.HttpAccessor));
        var ctx = new ControllerContext { HttpContext = http };
        controller.ControllerContext = ctx;
        controller.TempData = new TempDataDictionary(http, new DummyTempDataProvider());
        controller.Url = new TestUrlHelper(new ActionContext { HttpContext = http, RouteData = new RouteData() });
        return controller;
    }

    private static CheckoutController BuildCheckoutController(
        TestEnv env,
        AppUser user,
        DefaultHttpContext http,
        IMoMoPaymentService momo,
        ILogger<CheckoutController> logger)
    {
        env.HttpAccessor.HttpContext = http;
        var sp = env.Services;
        var controller = new CheckoutController(
            new ProductRepository(env.Db),
            new OrderRepository(env.Db),
            env.Cart,
            env.Db,
            sp.GetRequiredService<UserManager<AppUser>>(),
            new NullEmailSender(),
            new NoopHubContext<AdminHub>(),
            new MockPaymentService(),
            momo,
            Options.Create(new MoMoOptions()),
            new StockService(env.Db),
            new ConfigurationBuilder().Build(),
            logger,
            new FakeWebHostEnvironment("Development"),
            Options.Create(new VietQrOptions()));
        var ctx = new ControllerContext { HttpContext = http };
        controller.ControllerContext = ctx;
        controller.TempData = new TempDataDictionary(http, new DummyTempDataProvider());
        controller.Url = new TestUrlHelper(new ActionContext { HttpContext = http, RouteData = new RouteData() });
        return controller;
    }

    // ---------------------------------------------------------------------
    // 1. Customer cancel must be blocked for Pending online payment orders
    // ---------------------------------------------------------------------

    [Theory]
    [InlineData(PaymentMethod.MoMo)]
    [InlineData(PaymentMethod.BankTransfer)]
    public async Task CustomerCancel_PendingOnlinePayment_IsBlockedWithoutStockCouponOrLogMutation(PaymentMethod method)
    {
        using var env = CreateEnv();
        var user = await CreateUserAsync(env, "customer-cancel-block@test.vn");
        var (product, order) = await SeedPendingOrderAsync(env, user, method, stockAfterSale: 3, orderedQty: 2, couponCode: "BLOCK10");
        var http = CreateHttp(user);
        var controller = BuildAccountController(env, user, http);

        var result = await controller.CancelOrder(order.Id);

        Assert.IsType<RedirectToActionResult>(result);
        Assert.False(string.IsNullOrWhiteSpace(controller.TempData["Error"] as string),
            "Cancelling a Pending online-payment order must surface an explicit error message.");

        env.Db.ChangeTracker.Clear();
        var reloaded = await env.Db.Orders.AsNoTracking().FirstAsync(o => o.Id == order.Id);
        Assert.Equal(OrderStatus.Pending, reloaded.Status);
        Assert.Equal(3, (await env.Db.Products.AsNoTracking().FirstAsync(p => p.Id == product.Id)).Stock);
        Assert.Equal(1, (await env.Db.Coupons.AsNoTracking().FirstAsync(c => c.Code == "BLOCK10")).TimesUsed);
        Assert.False(await env.Db.OrderLogs.AsNoTracking().AnyAsync(l => l.OrderId == order.Id));
        Assert.False(await env.Db.StockLogs.AsNoTracking().AnyAsync(l => l.ReferenceId == $"Order#{order.Id}"));
    }

    [Fact]
    public async Task CustomerCancel_PendingCOD_StillCancelsRestoresStockCouponAndLogs()
    {
        using var env = CreateEnv();
        var user = await CreateUserAsync(env, "customer-cancel-cod@test.vn");
        var (product, order) = await SeedPendingOrderAsync(env, user, PaymentMethod.COD, stockAfterSale: 3, orderedQty: 2, couponCode: "COD10");
        var http = CreateHttp(user);
        var controller = BuildAccountController(env, user, http);

        var result = await controller.CancelOrder(order.Id);

        Assert.IsType<RedirectToActionResult>(result);
        Assert.Null(controller.TempData["Error"]);
        Assert.False(string.IsNullOrWhiteSpace(controller.TempData["Success"] as string));

        env.Db.ChangeTracker.Clear();
        var reloaded = await env.Db.Orders.AsNoTracking().FirstAsync(o => o.Id == order.Id);
        Assert.Equal(OrderStatus.Cancelled, reloaded.Status);
        Assert.Equal(5, (await env.Db.Products.AsNoTracking().FirstAsync(p => p.Id == product.Id)).Stock);
        Assert.Equal(0, (await env.Db.Coupons.AsNoTracking().FirstAsync(c => c.Code == "COD10")).TimesUsed);
        var log = await env.Db.OrderLogs.AsNoTracking().SingleAsync(l => l.OrderId == order.Id);
        Assert.Equal(OrderStatus.Pending, log.OldStatus);
        Assert.Equal(OrderStatus.Cancelled, log.NewStatus);
        Assert.True(await env.Db.StockLogs.AsNoTracking().AnyAsync(l => l.ReferenceId == $"Order#{order.Id}" && l.Type == StockChangeType.CancelReturn));
    }

    // ---------------------------------------------------------------------
    // 2. Admin cancel must be blocked for Pending online payment orders
    // ---------------------------------------------------------------------

    [Theory]
    [InlineData(PaymentMethod.MoMo)]
    [InlineData(PaymentMethod.BankTransfer)]
    public async Task AdminUpdateStatus_PendingOnlinePaymentToCancelled_IsRejectedWithoutSideEffects(PaymentMethod method)
    {
        using var env = CreateEnv();
        var admin = await CreateUserAsync(env, "admin-order001@test.vn", "Admin User");
        var customer = await CreateUserAsync(env, $"buyer-{method}@test.vn");
        var (product, order) = await SeedPendingOrderAsync(env, customer, method, stockAfterSale: 3, orderedQty: 2, couponCode: "ADMIN10");
        var http = CreateHttp(admin, "Admin");
        var controller = BuildAdminOrdersController(env, admin, http);

        var result = await controller.UpdateStatus(order.Id, OrderStatus.Cancelled);

        Assert.IsType<RedirectToActionResult>(result);
        Assert.False(string.IsNullOrWhiteSpace(controller.TempData["Error"] as string),
            "Admin cancelling a Pending online-payment order must be rejected with an explicit error.");

        env.Db.ChangeTracker.Clear();
        var reloaded = await env.Db.Orders.AsNoTracking().FirstAsync(o => o.Id == order.Id);
        Assert.Equal(OrderStatus.Pending, reloaded.Status);
        Assert.Equal(3, (await env.Db.Products.AsNoTracking().FirstAsync(p => p.Id == product.Id)).Stock);
        Assert.Equal(1, (await env.Db.Coupons.AsNoTracking().FirstAsync(c => c.Code == "ADMIN10")).TimesUsed);
        Assert.False(await env.Db.OrderLogs.AsNoTracking().AnyAsync(l => l.OrderId == order.Id));
        Assert.False(await env.Db.StockLogs.AsNoTracking().AnyAsync(l => l.ReferenceId == $"Order#{order.Id}"));
    }

    [Fact]
    public async Task AdminUpdateStatus_PendingCODToCancelled_StillCancelsAndRestoresStockCoupon()
    {
        using var env = CreateEnv();
        var admin = await CreateUserAsync(env, "admin-order001-cod@test.vn", "Admin User");
        var customer = await CreateUserAsync(env, "buyer-cod-admin@test.vn");
        var (product, order) = await SeedPendingOrderAsync(env, customer, PaymentMethod.COD, stockAfterSale: 3, orderedQty: 2, couponCode: "ADMINCOD10");
        var http = CreateHttp(admin, "Admin");
        var controller = BuildAdminOrdersController(env, admin, http);

        var result = await controller.UpdateStatus(order.Id, OrderStatus.Cancelled);

        Assert.IsType<RedirectToActionResult>(result);
        Assert.Null(controller.TempData["Error"]);
        env.Db.ChangeTracker.Clear();
        var reloaded = await env.Db.Orders.AsNoTracking().FirstAsync(o => o.Id == order.Id);
        Assert.Equal(OrderStatus.Cancelled, reloaded.Status);
        Assert.Equal(5, (await env.Db.Products.AsNoTracking().FirstAsync(p => p.Id == product.Id)).Stock);
        Assert.Equal(0, (await env.Db.Coupons.AsNoTracking().FirstAsync(c => c.Code == "ADMINCOD10")).TimesUsed);
    }

    // ---------------------------------------------------------------------
    // 3. Late MoMo success callback for a Cancelled order is recorded explicitly
    // ---------------------------------------------------------------------

    [Fact]
    public async Task MoMoIpn_SuccessForCancelledOrder_RecordsOrphanWarningLogIdempotentlyAndDoesNotResurrect()
    {
        using var env = CreateEnv();
        var user = await CreateUserAsync(env, "momo-orphan-ipn@test.vn");
        var order = await SeedMoMoOrderAsync(env, user, OrderStatus.Cancelled);
        var http = CreateHttp(user);
        var momo = new FakeMoMoPaymentService();
        var logger = new CapturingLogger<CheckoutController>();
        var controller = BuildCheckoutController(env, user, http, momo, logger);

        var payload = new MoMoCallbackPayload
        {
            OrderId = $"TNV_{order.Id}_1",
            Amount = order.DiscountedTotal,
            TransId = 999111,
            ResultCode = 0,
            Message = "Successful"
        };

        var first = await controller.MoMoIpn(payload);
        var second = await controller.MoMoIpn(payload);

        Assert.IsType<NoContentResult>(first);
        Assert.IsType<NoContentResult>(second);

        env.Db.ChangeTracker.Clear();
        var reloaded = await env.Db.Orders.AsNoTracking().FirstAsync(o => o.Id == order.Id);
        Assert.Equal(OrderStatus.Cancelled, reloaded.Status);

        var logs = await env.Db.OrderLogs.AsNoTracking().Where(l => l.OrderId == order.Id).ToListAsync();
        Assert.Single(logs);
        var orphan = logs[0];
        Assert.Contains("MoMo IPN", orphan.PerformedBy);
        Assert.Contains("orphan", orphan.PerformedBy, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("999111", orphan.Note ?? "");
        Assert.Contains("hoàn tiền", orphan.Note ?? "", StringComparison.OrdinalIgnoreCase);
        Assert.Equal(OrderStatus.Cancelled, orphan.OldStatus);
        Assert.Equal(OrderStatus.Cancelled, orphan.NewStatus);

        Assert.True(logger.Entries.Any(e => e.Level == LogLevel.Warning && e.Message.Contains("999111")),
            "Late MoMo payment for a cancelled order must also emit a warning log.");
    }

    [Fact]
    public async Task MoMoReturn_SuccessForCancelledOrder_DoesNotFlashPaidSuccessAndRecordsOrphanLog()
    {
        using var env = CreateEnv();
        var user = await CreateUserAsync(env, "momo-orphan-return@test.vn");
        var order = await SeedMoMoOrderAsync(env, user, OrderStatus.Cancelled);
        var http = CreateHttp(user);
        var momo = new FakeMoMoPaymentService();
        var logger = new CapturingLogger<CheckoutController>();
        var controller = BuildCheckoutController(env, user, http, momo, logger);

        var payload = new MoMoCallbackPayload
        {
            OrderId = $"TNV_{order.Id}_2",
            Amount = order.DiscountedTotal,
            TransId = 777222,
            ResultCode = 0,
            Message = "Successful"
        };

        var result = await controller.MoMoReturn(payload);

        Assert.IsType<RedirectToActionResult>(result);
        Assert.Null(controller.TempData["Success"]);
        var error = controller.TempData["Error"] as string;
        Assert.False(string.IsNullOrWhiteSpace(error), "Cancelled order must not show a paid-success message.");
        Assert.Contains("hủy", error!, StringComparison.OrdinalIgnoreCase);

        env.Db.ChangeTracker.Clear();
        var reloaded = await env.Db.Orders.AsNoTracking().FirstAsync(o => o.Id == order.Id);
        Assert.Equal(OrderStatus.Cancelled, reloaded.Status);

        var orphan = await env.Db.OrderLogs.AsNoTracking().SingleAsync(l => l.OrderId == order.Id);
        Assert.Contains("MoMo Return", orphan.PerformedBy);
        Assert.Contains("orphan", orphan.PerformedBy, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("777222", orphan.Note ?? "");
        Assert.Contains("hoàn tiền", orphan.Note ?? "", StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task MoMoIpn_SuccessForPendingOrder_StillConfirmsNormallyWithoutOrphanLog()
    {
        using var env = CreateEnv();
        var user = await CreateUserAsync(env, "momo-normal-ipn@test.vn");
        var order = await SeedMoMoOrderAsync(env, user, OrderStatus.Pending);
        var http = CreateHttp(user);
        var momo = new FakeMoMoPaymentService();
        var logger = new CapturingLogger<CheckoutController>();
        var controller = BuildCheckoutController(env, user, http, momo, logger);

        var payload = new MoMoCallbackPayload
        {
            OrderId = $"TNV_{order.Id}_3",
            Amount = order.DiscountedTotal,
            TransId = 123456,
            ResultCode = 0,
            Message = "Successful"
        };

        var result = await controller.MoMoIpn(payload);

        Assert.IsType<NoContentResult>(result);
        env.Db.ChangeTracker.Clear();
        var reloaded = await env.Db.Orders.AsNoTracking().FirstAsync(o => o.Id == order.Id);
        Assert.Equal(OrderStatus.Confirmed, reloaded.Status);

        var log = await env.Db.OrderLogs.AsNoTracking().SingleAsync(l => l.OrderId == order.Id);
        Assert.Equal("MoMo IPN", log.PerformedBy);
        Assert.DoesNotContain("orphan", log.PerformedBy, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("123456", log.Note ?? "");
        Assert.Equal(OrderStatus.Confirmed, log.NewStatus);
    }

    // ---------------------------------------------------------------------
    // 4. Follow-up: cancellation policy must only allow Pending + COD, and
    //    the MoMo query/poll path must reconcile a paid Cancelled order.
    // ---------------------------------------------------------------------

    public static IEnumerable<object[]> CancellationPolicyMatrix()
    {
        foreach (var status in Enum.GetValues<OrderStatus>())
        {
            foreach (var method in Enum.GetValues<PaymentMethod>())
            {
                var expected = status == OrderStatus.Pending && method == PaymentMethod.COD;
                yield return new object[] { status, method, expected };
            }
        }
    }

    [Theory]
    [MemberData(nameof(CancellationPolicyMatrix))]
    public void OrderCancellationPolicy_AllowsOnlyPendingCOD(OrderStatus status, PaymentMethod method, bool expectedCanCancel)
    {
        Assert.Equal(expectedCanCancel, OrderCancellationPolicy.CanCancelPending(status, method));
        Assert.Equal(expectedCanCancel, OrderCancellationPolicy.CanCancelPending(new Order { Status = status, PaymentMethod = method }));
        Assert.Equal(status == OrderStatus.Pending && method != PaymentMethod.COD,
            OrderCancellationPolicy.IsPendingOnlinePayment(status, method));
        Assert.Equal(status == OrderStatus.Pending && method != PaymentMethod.COD,
            OrderCancellationPolicy.IsPendingOnlinePayment(new Order { Status = status, PaymentMethod = method }));
    }

    [Fact]
    public async Task PaymentStatus_QueryPaidForCancelledMoMoOrder_RecordsOrphanLogAndDoesNotResurrect()
    {
        using var env = CreateEnv();
        var user = await CreateUserAsync(env, "momo-orphan-query@test.vn");
        var order = await SeedMoMoOrderAsync(env, user, OrderStatus.Cancelled);
        var http = CreateHttp(user);
        var momoOrderId = $"TNV_{order.Id}_999";
        http.Session.SetString($"MoMoPay_{order.Id}", System.Text.Json.JsonSerializer.Serialize(new
        {
            PayUrl = "https://pay.momo.test/abc",
            QrCodeUrl = "",
            Deeplink = "",
            MoMoOrderId = momoOrderId
        }));
        var momo = new FakeMoMoPaymentService
        {
            QueryResult = MoMoQueryPaymentResult.FromResponse(0, order.DiscountedTotal, 333444, "Successful")
        };
        var logger = new CapturingLogger<CheckoutController>();
        var controller = BuildCheckoutController(env, user, http, momo, logger);

        var result = await controller.SyncPaymentStatus(order.Id);

        Assert.IsType<JsonResult>(result);
        Assert.Equal(momoOrderId, momo.LastQueryOrderId);

        env.Db.ChangeTracker.Clear();
        var reloaded = await env.Db.Orders.AsNoTracking().FirstAsync(o => o.Id == order.Id);
        Assert.Equal(OrderStatus.Cancelled, reloaded.Status);

        var orphan = await env.Db.OrderLogs.AsNoTracking().SingleAsync(l => l.OrderId == order.Id);
        Assert.Contains("MoMo Query", orphan.PerformedBy);
        Assert.Contains("orphan", orphan.PerformedBy, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("333444", orphan.Note ?? "");
        Assert.Contains("hoàn tiền", orphan.Note ?? "", StringComparison.OrdinalIgnoreCase);
        Assert.Equal(OrderStatus.Cancelled, orphan.OldStatus);
        Assert.Equal(OrderStatus.Cancelled, orphan.NewStatus);
        Assert.True(logger.Entries.Any(e => e.Level == LogLevel.Warning && e.Message.Contains("333444")),
            "MoMo Query late payment for a cancelled order must emit a warning log.");
    }
}

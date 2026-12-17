using System.Reflection;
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
using TaiNgheVN.Web.Models;
using TaiNgheVN.Web.Services;

namespace TaiNgheVN.Tests;

/// <summary>
/// Regression tests for ISSUE-ORDER-002: MoMo payment confirmation must be an atomic,
/// idempotent compare-and-set inside a serializable write transaction. Concurrent
/// IPN/Return/Query callbacks for the same transaction must produce exactly one state
/// transition and one OrderLog, concurrent different transactions must elect one winner
/// and persist the loser as a duplicate, and a stale Pending entity must never resurrect
/// a Cancelled order.
/// </summary>
public class AuditFix_ISSUE_ORDER_002_Tests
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
        public MoMoQueryPaymentResult QueryResult { get; set; } = MoMoQueryPaymentResult.Failure("Not configured in this test.");
        public string? LastQueryOrderId { get; private set; }

        public Task<MoMoCreatePaymentResult> CreatePaymentAsync(Order order, string redirectUrl, string ipnUrl, CancellationToken cancellationToken = default)
            => Task.FromResult(MoMoCreatePaymentResult.Failure("Not used in ORDER-002 concurrency tests."));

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
            return parts.Length >= 3 && int.TryParse(parts[1], out orderId);
        }
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        private readonly object _gate = new();
        public sealed record Entry(LogLevel Level, string Message);
        private readonly List<Entry> _entries = new();
        public IReadOnlyList<Entry> Entries
        {
            get { lock (_gate) return _entries.ToList(); }
        }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (_gate) _entries.Add(new Entry(logLevel, formatter(state, exception)));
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

    private sealed class TestWorker : IDisposable
    {
        public required IServiceScope Scope { get; init; }
        public required CheckoutController Controller { get; init; }
        public required DefaultHttpContext Http { get; init; }
        public required IMoMoPaymentService Momo { get; init; }
        public void Dispose() => Scope.Dispose();
    }

    private static string NewDbPath()
        => Path.Combine(Path.GetTempPath(), $"tainghevn-order002-{Guid.NewGuid():N}.db");

    private static string BuildConnectionString(string dbPath)
        => $"Data Source={dbPath};Default Timeout=30";

    private static void CleanupDb(string dbPath)
    {
        SqliteConnection.ClearAllPools();
        try
        {
            if (File.Exists(dbPath)) File.Delete(dbPath);
        }
        catch
        {
            // Best-effort temp cleanup only; never mask test assertions.
        }
    }

    private static ServiceProvider BuildRoot(string dbPath)
    {
        var cart = new FakeCartService();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<AppDbContext>(o => o.UseSqlite(BuildConnectionString(dbPath)));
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
        return services.BuildServiceProvider();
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

    private static async Task<AppUser> CreateUserAsync(IServiceProvider services, string email)
    {
        var userManager = services.GetRequiredService<UserManager<AppUser>>();
        var user = new AppUser
        {
            UserName = email,
            Email = email,
            FullName = "Order 002 User",
            EmailConfirmed = true
        };
        var result = await userManager.CreateAsync(user, "Test@123");
        Assert.True(result.Succeeded, string.Join("; ", result.Errors.Select(e => e.Description)));
        return user;
    }

    private static CheckoutController BuildCheckoutController(
        IServiceProvider services,
        AppDbContext db,
        AppUser user,
        DefaultHttpContext http,
        IMoMoPaymentService momo,
        ILogger<CheckoutController>? logger = null)
    {
        var controller = new CheckoutController(
            new ProductRepository(db),
            new OrderRepository(db),
            new FakeCartService(),
            db,
            services.GetRequiredService<UserManager<AppUser>>(),
            new NullEmailSender(),
            new NoopHubContext<AdminHub>(),
            new MockPaymentService(),
            momo,
            Options.Create(new MoMoOptions()),
            new StockService(db),
            new ConfigurationBuilder().Build(),
            logger ?? NullLogger<CheckoutController>.Instance,
            new FakeWebHostEnvironment("Development"),
            Options.Create(new VietQrOptions()));
        var ctx = new ControllerContext { HttpContext = http };
        controller.ControllerContext = ctx;
        controller.TempData = new TempDataDictionary(http, new DummyTempDataProvider());
        controller.Url = new TestUrlHelper(new ActionContext { HttpContext = http, RouteData = new RouteData() });
        return controller;
    }

    private static TestWorker CreateWorker(
        ServiceProvider root,
        AppUser user,
        IMoMoPaymentService momo,
        ILogger<CheckoutController>? logger = null)
    {
        var scope = root.CreateScope();
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<AppDbContext>();
        var http = CreateHttp(user);
        var controller = BuildCheckoutController(sp, db, user, http, momo, logger);
        return new TestWorker
        {
            Scope = scope,
            Controller = controller,
            Http = http,
            Momo = momo
        };
    }

    private sealed record SeededOrder(Order Order, PaymentTransaction Transaction);

    private static async Task<SeededOrder> SeedPendingMoMoOrderAsync(
        AppDbContext db,
        AppUser user,
        long total = 200_000,
        string providerSuffix = "100")
    {
        var order = new Order
        {
            UserId = user.Id,
            Status = OrderStatus.Pending,
            PaymentMethod = PaymentMethod.MoMo,
            PaymentStatus = PaymentStatus.Pending,
            Total = total,
            DiscountedTotal = total,
            ShippingName = user.FullName ?? "Order 002 User",
            ShippingAddress = "123 Order 002 Street",
            ShippingPhone = "0901234567",
            OrderDate = DateTime.UtcNow
        };
        db.Orders.Add(order);
        await db.SaveChangesAsync();

        var tx = new PaymentTransaction
        {
            OrderId = order.Id,
            Provider = "MoMo",
            ProviderOrderId = $"TNV_{order.Id}_{providerSuffix}",
            RequestId = $"REQ-{order.Id}-{providerSuffix}",
            Amount = total,
            Status = PaymentTransactionStatus.Pending,
            PayUrl = $"https://pay.momo.test/{order.Id}/{providerSuffix}",
            QrCodeUrl = $"https://qr.momo.test/{order.Id}/{providerSuffix}",
            DeepLink = $"momo://deep/{order.Id}/{providerSuffix}",
            CreatedAt = DateTime.UtcNow
        };
        db.PaymentTransactions.Add(tx);
        await db.SaveChangesAsync();
        return new SeededOrder(order, tx);
    }

    private static MoMoCallbackPayload BuildPayload(
        string providerOrderId,
        long amount,
        long transId,
        string requestId = "REQ-CALLBACK",
        string message = "Successful.")
        => new()
        {
            PartnerCode = "MOMO_TEST",
            OrderId = providerOrderId,
            RequestId = requestId,
            Amount = amount,
            TransId = transId,
            ResultCode = 0,
            Message = message
        };

    private static async Task<string> InvokeProcessMoMoPaidEventAsync(
        CheckoutController controller,
        Order order,
        PaymentTransaction? tx,
        string providerOrderId,
        long amount,
        long transId,
        int resultCode,
        string requestId,
        string message,
        string source)
    {
        var evType = typeof(CheckoutController).GetNestedType("MoMoPaymentEvent", BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("MoMoPaymentEvent nested type not found.");
        var ctor = evType.GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .Single(c => c.GetParameters().Length == 7);
        var ev = ctor.Invoke(new object?[] { providerOrderId, transId, amount, resultCode, requestId, message, source });
        var method = typeof(CheckoutController).GetMethod(
            "ProcessMoMoPaidEventAsync",
            BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("ProcessMoMoPaidEventAsync not found.");
        var taskObj = method.Invoke(controller, new object?[] { order, tx, ev, CancellationToken.None });
        var task = (Task)(taskObj ?? throw new InvalidOperationException("ProcessMoMoPaidEventAsync returned null."));
        await task;
        var result = task.GetType().GetProperty("Result")!.GetValue(task);
        return result?.ToString() ?? string.Empty;
    }

    // ---------------------------------------------------------------------
    // 1. Concurrent IPN + Return + Query + IPN for the SAME transId:
    //    exactly one state transition and exactly one OrderLog.
    // ---------------------------------------------------------------------

    [Fact]
    public async Task Concurrent_IpnReturnAndQuery_SameTransId_ConfirmsOnceWithSingleLog()
    {
        var dbPath = NewDbPath();
        try
        {
            using var root = BuildRoot(dbPath);
            AppUser user;
            SeededOrder seeded;
            using (var seed = root.CreateScope())
            {
                var db = seed.ServiceProvider.GetRequiredService<AppDbContext>();
                await db.Database.MigrateAsync();
                user = await CreateUserAsync(seed.ServiceProvider, "order002-concurrent@test.vn");
                seeded = await SeedPendingMoMoOrderAsync(db, user);
            }

            const long transId = 910001;
            var payload = BuildPayload(seeded.Transaction.ProviderOrderId, seeded.Order.DiscountedTotal, transId);

            var queryMomo = new FakeMoMoPaymentService
            {
                QueryResult = MoMoQueryPaymentResult.FromResponse(0, seeded.Order.DiscountedTotal, transId, "Successful.")
            };

            using var ipnWorker1 = CreateWorker(root, user, new FakeMoMoPaymentService());
            using var returnWorker = CreateWorker(root, user, new FakeMoMoPaymentService());
            using var queryWorker = CreateWorker(root, user, queryMomo);
            using var ipnWorker2 = CreateWorker(root, user, new FakeMoMoPaymentService());
            using var ipnWorker3 = CreateWorker(root, user, new FakeMoMoPaymentService());

            var tasks = new[]
            {
                Task.Run(async () => (IActionResult)await ipnWorker1.Controller.MoMoIpn(payload)),
                Task.Run(async () => (IActionResult)await returnWorker.Controller.MoMoReturn(payload)),
                Task.Run(async () => (IActionResult)await queryWorker.Controller.PaymentStatus(seeded.Order.Id)),
                Task.Run(async () => (IActionResult)await ipnWorker2.Controller.MoMoIpn(payload)),
                Task.Run(async () => (IActionResult)await ipnWorker3.Controller.MoMoIpn(payload))
            };
            var results = await Task.WhenAll(tasks);

            Assert.IsType<NoContentResult>(results[0]);
            Assert.IsType<RedirectToActionResult>(results[1]);
            Assert.IsType<JsonResult>(results[2]);
            Assert.IsType<NoContentResult>(results[3]);
            Assert.IsType<NoContentResult>(results[4]);

            using var verify = root.CreateScope();
            var verifyDb = verify.ServiceProvider.GetRequiredService<AppDbContext>();

            var reloaded = await verifyDb.Orders.AsNoTracking().SingleAsync(o => o.Id == seeded.Order.Id);
            Assert.Equal(OrderStatus.Confirmed, reloaded.Status);
            Assert.Equal(PaymentStatus.Paid, reloaded.PaymentStatus);
            Assert.Equal(transId.ToString(), reloaded.ProviderTransactionId);
            Assert.Equal(seeded.Order.DiscountedTotal, reloaded.PaidAmount);
            Assert.NotNull(reloaded.PaidAtUtc);

            var logs = await verifyDb.OrderLogs.AsNoTracking()
                .Where(l => l.OrderId == seeded.Order.Id)
                .OrderBy(l => l.Id)
                .ToListAsync();
            var log = Assert.Single(logs);
            Assert.Equal(OrderStatus.Pending, log.OldStatus);
            Assert.Equal(OrderStatus.Confirmed, log.NewStatus);
            Assert.Contains(transId.ToString(), log.Note ?? "");

            var txs = await verifyDb.PaymentTransactions.AsNoTracking()
                .Where(t => t.OrderId == seeded.Order.Id)
                .ToListAsync();
            var paid = Assert.Single(txs);
            Assert.Equal(PaymentTransactionStatus.Paid, paid.Status);
            Assert.Equal(transId.ToString(), paid.TransId);
            Assert.NotNull(paid.CompletedAt);
        }
        finally
        {
            CleanupDb(dbPath);
        }
    }

    // ---------------------------------------------------------------------
    // 1b. Two requests that both loaded the order as Pending before either
    //     entered the confirmation path (gated with TaskCompletionSource, no
    //     sleeps) must yield one Confirmed transition and one Replay, one log.
    // ---------------------------------------------------------------------

    [Fact]
    public async Task Concurrent_SameTransId_FromTwoStalePendingRequests_ConfirmsOnceWithSingleLog()
    {
        var dbPath = NewDbPath();
        try
        {
            using var root = BuildRoot(dbPath);
            AppUser user;
            SeededOrder seeded;
            using (var seed = root.CreateScope())
            {
                var db = seed.ServiceProvider.GetRequiredService<AppDbContext>();
                await db.Database.MigrateAsync();
                user = await CreateUserAsync(seed.ServiceProvider, "order002-gated@test.vn");
                seeded = await SeedPendingMoMoOrderAsync(db, user, providerSuffix: "200");
            }

            const long transId = 910002;
            var worker1 = CreateWorker(root, user, new FakeMoMoPaymentService());
            var worker2 = CreateWorker(root, user, new FakeMoMoPaymentService());
            using var _w1 = worker1;
            using var _w2 = worker2;

            var db1 = worker1.Scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var db2 = worker2.Scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var order1 = await db1.Orders.SingleAsync(o => o.Id == seeded.Order.Id);
            var tx1 = await db1.PaymentTransactions.SingleAsync(t => t.Id == seeded.Transaction.Id);
            var order2 = await db2.Orders.SingleAsync(o => o.Id == seeded.Order.Id);
            var tx2 = await db2.PaymentTransactions.SingleAsync(t => t.Id == seeded.Transaction.Id);
            Assert.Equal(OrderStatus.Pending, order1.Status);
            Assert.Equal(OrderStatus.Pending, order2.Status);

            var readyCount = 0;
            var bothReady = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            void SignalReady()
            {
                if (Interlocked.Increment(ref readyCount) == 2)
                    bothReady.TrySetResult(true);
            }

            var first = Task.Run(async () =>
            {
                SignalReady();
                await bothReady.Task;
                return await InvokeProcessMoMoPaidEventAsync(
                    worker1.Controller, order1, tx1,
                    seeded.Transaction.ProviderOrderId, seeded.Order.DiscountedTotal, transId,
                    resultCode: 0, requestId: "REQ-GATED-1", message: "Successful.", source: "MoMo IPN");
            });
            var second = Task.Run(async () =>
            {
                SignalReady();
                await bothReady.Task;
                return await InvokeProcessMoMoPaidEventAsync(
                    worker2.Controller, order2, tx2,
                    seeded.Transaction.ProviderOrderId, seeded.Order.DiscountedTotal, transId,
                    resultCode: 0, requestId: "REQ-GATED-2", message: "Successful.", source: "MoMo Return");
            });

            var outcomes = await Task.WhenAll(first, second);
            Assert.Equal(1, outcomes.Count(o => o == "Confirmed"));
            Assert.Equal(1, outcomes.Count(o => o == "Replay"));

            using var verify = root.CreateScope();
            var verifyDb = verify.ServiceProvider.GetRequiredService<AppDbContext>();
            var reloaded = await verifyDb.Orders.AsNoTracking().SingleAsync(o => o.Id == seeded.Order.Id);
            Assert.Equal(OrderStatus.Confirmed, reloaded.Status);
            Assert.Equal(PaymentStatus.Paid, reloaded.PaymentStatus);
            Assert.Equal(transId.ToString(), reloaded.ProviderTransactionId);
            Assert.Equal(seeded.Order.DiscountedTotal, reloaded.PaidAmount);
            Assert.NotNull(reloaded.PaidAtUtc);

            var logs = await verifyDb.OrderLogs.AsNoTracking()
                .Where(l => l.OrderId == seeded.Order.Id)
                .ToListAsync();
            var log = Assert.Single(logs);
            Assert.Equal(OrderStatus.Pending, log.OldStatus);
            Assert.Equal(OrderStatus.Confirmed, log.NewStatus);
            Assert.Contains(transId.ToString(), log.Note ?? "");

            var txRow = await verifyDb.PaymentTransactions.AsNoTracking().SingleAsync(t => t.Id == seeded.Transaction.Id);
            Assert.Equal(PaymentTransactionStatus.Paid, txRow.Status);
            Assert.Equal(transId.ToString(), txRow.TransId);
        }
        finally
        {
            CleanupDb(dbPath);
        }
    }

    // ---------------------------------------------------------------------
    // 2. Concurrent callbacks for two different transactions (old Superseded QR
    //    + current Pending QR) with different transIds: exactly one winner
    //    transitions the order, the other is persisted as Duplicate + warning.
    // ---------------------------------------------------------------------

    [Fact]
    public async Task Concurrent_DifferentTransIds_YieldsOnePaidWinnerAndOneDuplicateWarning()
    {
        var dbPath = NewDbPath();
        try
        {
            using var root = BuildRoot(dbPath);
            AppUser user;
            Order order;
            PaymentTransaction oldTx;
            PaymentTransaction currentTx;
            using (var seed = root.CreateScope())
            {
                var db = seed.ServiceProvider.GetRequiredService<AppDbContext>();
                await db.Database.MigrateAsync();
                user = await CreateUserAsync(seed.ServiceProvider, "order002-difftx@test.vn");
                var seeded = await SeedPendingMoMoOrderAsync(db, user, providerSuffix: "500");
                order = seeded.Order;
                oldTx = seeded.Transaction;

                // Old QR was superseded by a newer pending QR (expired payment attempt).
                oldTx.Status = PaymentTransactionStatus.Superseded;
                oldTx.CompletedAt = DateTime.UtcNow.AddMinutes(-1);
                oldTx.Note = "Hết hạn chờ thanh toán; đã bị thay thế khi tạo giao dịch mới.";
                currentTx = new PaymentTransaction
                {
                    OrderId = order.Id,
                    Provider = "MoMo",
                    ProviderOrderId = $"TNV_{order.Id}_501",
                    RequestId = $"REQ-{order.Id}-501",
                    Amount = order.DiscountedTotal,
                    Status = PaymentTransactionStatus.Pending,
                    PayUrl = $"https://pay.momo.test/{order.Id}/501",
                    QrCodeUrl = $"https://qr.momo.test/{order.Id}/501",
                    DeepLink = $"momo://deep/{order.Id}/501",
                    CreatedAt = DateTime.UtcNow
                };
                db.PaymentTransactions.Add(currentTx);
                await db.SaveChangesAsync();
            }

            const long oldTransId = 920001;
            const long currentTransId = 920002;
            var oldPayload = BuildPayload(oldTx.ProviderOrderId, order.DiscountedTotal, oldTransId, requestId: "REQ-OLD");
            var currentPayload = BuildPayload(currentTx.ProviderOrderId, order.DiscountedTotal, currentTransId, requestId: "REQ-NEW");

            var logger1 = new CapturingLogger<CheckoutController>();
            var logger2 = new CapturingLogger<CheckoutController>();
            var logger3 = new CapturingLogger<CheckoutController>();
            var logger4 = new CapturingLogger<CheckoutController>();
            using var oldWorker1 = CreateWorker(root, user, new FakeMoMoPaymentService(), logger1);
            using var currentWorker1 = CreateWorker(root, user, new FakeMoMoPaymentService(), logger2);
            using var oldWorker2 = CreateWorker(root, user, new FakeMoMoPaymentService(), logger3);
            using var currentWorker2 = CreateWorker(root, user, new FakeMoMoPaymentService(), logger4);

            var tasks = new[]
            {
                Task.Run(async () => (IActionResult)await oldWorker1.Controller.MoMoIpn(oldPayload)),
                Task.Run(async () => (IActionResult)await currentWorker1.Controller.MoMoIpn(currentPayload)),
                Task.Run(async () => (IActionResult)await oldWorker2.Controller.MoMoIpn(oldPayload)),
                Task.Run(async () => (IActionResult)await currentWorker2.Controller.MoMoIpn(currentPayload))
            };
            var results = await Task.WhenAll(tasks);
            foreach (var result in results)
                Assert.IsType<NoContentResult>(result);

            using var verify = root.CreateScope();
            var verifyDb = verify.ServiceProvider.GetRequiredService<AppDbContext>();

            var reloaded = await verifyDb.Orders.AsNoTracking().SingleAsync(o => o.Id == order.Id);
            Assert.Equal(OrderStatus.Confirmed, reloaded.Status);
            Assert.Equal(PaymentStatus.Paid, reloaded.PaymentStatus);
            Assert.Equal(order.DiscountedTotal, reloaded.PaidAmount);
            Assert.NotNull(reloaded.PaidAtUtc);

            var txs = await verifyDb.PaymentTransactions.AsNoTracking()
                .Where(t => t.OrderId == order.Id)
                .OrderBy(t => t.Id)
                .ToListAsync();
            Assert.Equal(2, txs.Count);
            var paid = Assert.Single(txs, t => t.Status == PaymentTransactionStatus.Paid);
            var duplicate = Assert.Single(txs, t => t.Status == PaymentTransactionStatus.Duplicate);

            Assert.Equal(paid.TransId, reloaded.ProviderTransactionId);
            Assert.Equal(paid.ProviderOrderId, reloaded.ProviderOrderId);

            var winnerTransId = paid.TransId;
            var loserTransId = duplicate.TransId;
            Assert.NotNull(winnerTransId);
            Assert.NotNull(loserTransId);
            Assert.NotEqual(winnerTransId, loserTransId);
            Assert.True(winnerTransId == oldTransId.ToString() || winnerTransId == currentTransId.ToString());
            Assert.True(loserTransId == oldTransId.ToString() || loserTransId == currentTransId.ToString());

            var logs = await verifyDb.OrderLogs.AsNoTracking()
                .Where(l => l.OrderId == order.Id)
                .OrderBy(l => l.Id)
                .ToListAsync();
            Assert.Equal(2, logs.Count);

            var transitionLogs = logs.Where(l => !(l.PerformedBy ?? "").Contains("(duplicate)", StringComparison.Ordinal)).ToList();
            var duplicateLogs = logs.Where(l => (l.PerformedBy ?? "").Contains("(duplicate)", StringComparison.Ordinal)).ToList();
            var transitionLog = Assert.Single(transitionLogs);
            Assert.Equal(OrderStatus.Pending, transitionLog.OldStatus);
            Assert.Equal(OrderStatus.Confirmed, transitionLog.NewStatus);
            Assert.Contains(winnerTransId!, transitionLog.Note ?? "");

            var duplicateLog = Assert.Single(duplicateLogs);
            Assert.Equal(OrderStatus.Confirmed, duplicateLog.OldStatus);
            Assert.Equal(OrderStatus.Confirmed, duplicateLog.NewStatus);
            Assert.Contains(loserTransId!, duplicateLog.Note ?? "");
            Assert.Contains("đã thanh toán", duplicateLog.Note ?? "", StringComparison.OrdinalIgnoreCase);
            Assert.Contains("hoàn tiền", duplicateLog.Note ?? "", StringComparison.OrdinalIgnoreCase);

            var allLogEntries = logger1.Entries
                .Concat(logger2.Entries)
                .Concat(logger3.Entries)
                .Concat(logger4.Entries)
                .ToList();
            Assert.True(allLogEntries.Any(e => e.Level == LogLevel.Warning
                    && e.Message.Contains("duplicate", StringComparison.OrdinalIgnoreCase)
                    && e.Message.Contains(loserTransId!, StringComparison.Ordinal)),
                "The losing duplicate MoMo transaction must emit a warning log for reconciliation.");
        }
        finally
        {
            CleanupDb(dbPath);
        }
    }

    // ---------------------------------------------------------------------
    // 3. Deterministic stale-entity race: a request loaded the order while it
    //    was Pending, the order is then Cancelled/committed by another writer,
    //    and the stale confirmation must NOT overwrite Cancelled -> Confirmed.
    //    It must be recorded as an orphan payment + warning log idempotently.
    // ---------------------------------------------------------------------

    [Fact]
    public async Task StalePendingEntity_ConfirmAfterCancel_NeverOverwritesCancelledAndRecordsOrphan()
    {
        var dbPath = NewDbPath();
        try
        {
            using var root = BuildRoot(dbPath);
            AppUser user;
            SeededOrder seeded;
            using (var seed = root.CreateScope())
            {
                var db = seed.ServiceProvider.GetRequiredService<AppDbContext>();
                await db.Database.MigrateAsync();
                user = await CreateUserAsync(seed.ServiceProvider, "order002-stale-cancel@test.vn");
                seeded = await SeedPendingMoMoOrderAsync(db, user, providerSuffix: "777");
            }

            using var worker = CreateWorker(root, user, new FakeMoMoPaymentService());
            var requestDb = worker.Scope.ServiceProvider.GetRequiredService<AppDbContext>();

            // Request loaded Order + PaymentTransaction while the order was still Pending.
            var staleOrder = await requestDb.Orders.SingleAsync(o => o.Id == seeded.Order.Id);
            var staleTx = await requestDb.PaymentTransactions.SingleAsync(t => t.Id == seeded.Transaction.Id);
            Assert.Equal(OrderStatus.Pending, staleOrder.Status);

            // Competing writer commits Cancelled (the exact state a cancel transaction produces)
            // using a separate connection while the request still holds its stale Pending entity.
            await using (var cancelConn = new SqliteConnection(BuildConnectionString(dbPath)))
            {
                await cancelConn.OpenAsync();
                await using var cmd = cancelConn.CreateCommand();
                cmd.CommandText = "UPDATE \"Orders\" SET \"Status\" = $status WHERE \"Id\" = $id;";
                cmd.Parameters.AddWithValue("$status", "Cancelled");
                cmd.Parameters.AddWithValue("$id", seeded.Order.Id);
                Assert.Equal(1, await cmd.ExecuteNonQueryAsync());
            }

            const long transId = 930001;
            var outcome = await InvokeProcessMoMoPaidEventAsync(
                worker.Controller,
                staleOrder,
                staleTx,
                seeded.Transaction.ProviderOrderId,
                seeded.Order.DiscountedTotal,
                transId,
                resultCode: 911,
                requestId: "REQ-STALE",
                message: "Successful.",
                source: "MoMo IPN");

            Assert.Equal("Orphan", outcome);

            using var verify = root.CreateScope();
            var verifyDb = verify.ServiceProvider.GetRequiredService<AppDbContext>();

            var reloaded = await verifyDb.Orders.AsNoTracking().SingleAsync(o => o.Id == seeded.Order.Id);
            Assert.Equal(OrderStatus.Cancelled, reloaded.Status);
            Assert.Equal(PaymentStatus.Pending, reloaded.PaymentStatus);
            Assert.Null(reloaded.ProviderTransactionId);

            var logs = await verifyDb.OrderLogs.AsNoTracking()
                .Where(l => l.OrderId == seeded.Order.Id)
                .OrderBy(l => l.Id)
                .ToListAsync();
            var orphan = Assert.Single(logs);
            Assert.Contains("MoMo IPN", orphan.PerformedBy);
            Assert.Contains("orphan", orphan.PerformedBy, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(OrderStatus.Cancelled, orphan.OldStatus);
            Assert.Equal(OrderStatus.Cancelled, orphan.NewStatus);
            Assert.Contains(transId.ToString(), orphan.Note ?? "");
            Assert.Contains("hoàn tiền", orphan.Note ?? "", StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(logs, l => l.NewStatus == OrderStatus.Confirmed);

            var txRow = await verifyDb.PaymentTransactions.AsNoTracking().SingleAsync(t => t.Id == seeded.Transaction.Id);
            Assert.Equal(PaymentTransactionStatus.Paid, txRow.Status);
            Assert.Equal(transId.ToString(), txRow.TransId);
            Assert.NotNull(txRow.CompletedAt);
        }
        finally
        {
            CleanupDb(dbPath);
        }
    }
}

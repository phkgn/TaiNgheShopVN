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
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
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
using AdminOrdersController = TaiNgheVN.Web.Areas.Admin.Controllers.OrdersController;

namespace TaiNgheVN.Tests;

/// <summary>
/// Regression tests for ISSUE-PAYMENT-009: active MoMo transaction state must live in the
/// database (PaymentTransactions) instead of Session/static dictionaries, Success must render
/// the QR/status after restart or on another node, query throttling must be bounded, expired
/// attempts must be retired idempotently, and failure/cancel flows must clean up state.
/// Harnesses use real MigrateAsync (DB-011) and file-backed SQLite DBs to simulate restarts.
/// </summary>
public class AuditFix_ISSUE_PAYMENT_009_Tests
{
    private static readonly TimeSpan ExpectedThrottle = TimeSpan.FromMinutes(10);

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
        public int CreateCallCount { get; private set; }
        public int QueryCallCount { get; private set; }
        public string? LastCreatedOrderId { get; private set; }
        public string? LastCreatedRequestId { get; private set; }
        public MoMoQueryPaymentResult QueryResult { get; set; } =
            MoMoQueryPaymentResult.FromResponse(1000, 0, 0, "Giao dịch đang chờ người dùng xác nhận.");
        public string? LastQueryOrderId { get; private set; }

        public Task<MoMoCreatePaymentResult> CreatePaymentAsync(
            Order order, string redirectUrl, string ipnUrl, CancellationToken cancellationToken = default)
        {
            CreateCallCount++;
            var seq = CreateCallCount;
            var momoOrderId = $"TNV_{order.Id}_{810000 + seq}";
            var requestId = $"REQ-{order.Id}-{seq}";
            LastCreatedOrderId = momoOrderId;
            LastCreatedRequestId = requestId;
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

    /// <summary>
    /// Minimal deterministic IMemoryCache spy: records keys/values and the entry options
    /// passed by the controller so tests can assert a bounded absolute TTL without sleeps.
    /// </summary>
    private sealed class RecordingMemoryCache : IMemoryCache
    {
        public sealed record CapturedEntry(object Key, TimeSpan? AbsoluteTtl, TimeSpan? SlidingTtl, DateTimeOffset? AbsoluteExpiration, long? Size);

        private readonly Dictionary<object, object?> _values = new();
        public Dictionary<object, CapturedEntry> Captured { get; } = new();

        public bool TryGetValue(object key, out object? value) => _values.TryGetValue(key, out value);
        public ICacheEntry CreateEntry(object key) => new RecordingEntry(this, key);
        public void Remove(object key)
        {
            _values.Remove(key);
            Captured.Remove(key);
        }
        public void Dispose() { }

        private sealed class RecordingEntry : ICacheEntry
        {
            private readonly RecordingMemoryCache _owner;
            public RecordingEntry(RecordingMemoryCache owner, object key)
            {
                _owner = owner;
                Key = key;
            }
            public object Key { get; }
            public object? Value { get; set; }
            public DateTimeOffset? AbsoluteExpiration { get; set; }
            public TimeSpan? AbsoluteExpirationRelativeToNow { get; set; }
            public TimeSpan? SlidingExpiration { get; set; }
            public IList<IChangeToken> ExpirationTokens { get; } = new List<IChangeToken>();
            public IList<PostEvictionCallbackRegistration> PostEvictionCallbacks { get; } = new List<PostEvictionCallbackRegistration>();
            public CacheItemPriority Priority { get; set; }
            public long? Size { get; set; }
            public void Dispose()
            {
                _owner._values[Key] = Value;
                _owner.Captured[Key] = new CapturedEntry(Key, AbsoluteExpirationRelativeToNow, SlidingExpiration, AbsoluteExpiration, Size);
            }
        }
    }

    private sealed class NodeContext : IDisposable
    {
        public required ServiceProvider Root { get; init; }
        public required IServiceScope Scope { get; init; }
        public required AppDbContext Db { get; init; }
        public required FakeCartService Cart { get; init; }
        public required IServiceProvider Services { get; init; }
        public required IHttpContextAccessor HttpAccessor { get; init; }

        public void Dispose()
        {
            Scope.Dispose();
            Root.Dispose();
        }
    }

    private static string NewDbPath()
        => Path.Combine(Path.GetTempPath(), $"tainghevn-pay009-{Guid.NewGuid():N}.db");

    private static void CleanupDb(string dbPath)
    {
        foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" })
        {
            try
            {
                var path = dbPath + suffix;
                if (File.Exists(path)) File.Delete(path);
            }
            catch
            {
                // Best-effort temp cleanup; never mask test results.
            }
        }
    }

    private static ServiceProvider BuildRoot(string dbPath, FakeCartService cart)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<AppDbContext>(o => o.UseSqlite($"Data Source={dbPath};Pooling=False"));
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

    private static async Task<NodeContext> OpenNodeAsync(string dbPath, bool migrate)
    {
        var cart = new FakeCartService();
        var root = BuildRoot(dbPath, cart);
        var scope = root.CreateScope();
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<AppDbContext>();
        if (migrate)
            await db.Database.MigrateAsync();
        return new NodeContext
        {
            Root = root,
            Scope = scope,
            Db = db,
            Cart = cart,
            Services = sp,
            HttpAccessor = sp.GetRequiredService<IHttpContextAccessor>()
        };
    }

    private static DefaultHttpContext CreateHttp(AppUser user)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, user.Id),
            new(ClaimTypes.Name, user.UserName ?? user.Email ?? "user"),
            new(ClaimTypes.Email, user.Email ?? ""),
            new("sub", user.Id)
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
            FullName = "Payment 009 User",
            EmailConfirmed = true
        };
        var result = await userManager.CreateAsync(user, "Test@123");
        Assert.True(result.Succeeded, string.Join("; ", result.Errors.Select(e => e.Description)));
        return user;
    }

    private static CheckoutController BuildCheckoutController(
        NodeContext node,
        AppUser user,
        DefaultHttpContext http,
        IMoMoPaymentService momo,
        ILogger<CheckoutController>? logger = null)
    {
        node.HttpAccessor.HttpContext = http;
        var sp = node.Services;
        var controller = new CheckoutController(
            new ProductRepository(node.Db),
            new OrderRepository(node.Db),
            node.Cart,
            node.Db,
            sp.GetRequiredService<UserManager<AppUser>>(),
            new NullEmailSender(),
            new NoopHubContext<AdminHub>(),
            new MockPaymentService(),
            momo,
            Options.Create(new MoMoOptions
            {
                PartnerCode = "MOMOTEST",
                AccessKey = "test-access-key",
                SecretKey = "test-secret-key"
            }),
            new StockService(node.Db),
            new ConfigurationBuilder().Build(),
            logger ?? NullLogger<CheckoutController>.Instance,
            new FakeWebHostEnvironment("Development"),
            Options.Create(new VietQrOptions()));
        controller.ControllerContext = new ControllerContext { HttpContext = http };
        controller.TempData = new TempDataDictionary(http, new DummyTempDataProvider());
        controller.Url = new TestUrlHelper(new ActionContext { HttpContext = http, RouteData = new RouteData() });
        return controller;
    }

    private static AdminOrdersController BuildAdminOrdersController(NodeContext node, DefaultHttpContext http)
    {
        node.HttpAccessor.HttpContext = http;
        var controller = new AdminOrdersController(
            node.Db,
            new NoopHubContext<AdminHub>(),
            new StockService(node.Db),
            new AuditLogger(node.Db, node.HttpAccessor));
        controller.ControllerContext = new ControllerContext { HttpContext = http };
        controller.TempData = new TempDataDictionary(http, new DummyTempDataProvider());
        controller.Url = new TestUrlHelper(new ActionContext { HttpContext = http, RouteData = new RouteData() });
        return controller;
    }

    private static async Task<Order> PlaceMoMoOrderAsync(NodeContext node, AppUser user, DefaultHttpContext http, FakeMoMoPaymentService momo)
    {
        var product = new Product { Name = "MoMo 009 Headphone", Price = 450_000, Stock = 20 };
        node.Db.Products.Add(product);
        await node.Db.SaveChangesAsync();
        node.Cart.Items.Add(new CartItem
        {
            ProductId = product.Id,
            ProductName = product.Name,
            UnitPrice = product.Price,
            Quantity = 1,
            VariantId = 0
        });

        var controller = BuildCheckoutController(node, user, http, momo);
        var vm = new CheckoutViewModel
        {
            ShippingName = "Payment 009 User",
            ShippingProvince = "Thành phố Hồ Chí Minh",
            ShippingDistrict = "Quận Tân Phú",
            ShippingAddress = "123 MoMo Street",
            ShippingPhone = "0901234567",
            PaymentMethod = PaymentMethod.MoMo,
            SaveAddress = false
        };
        var result = await controller.PlaceOrder(vm);
        Assert.IsType<RedirectToActionResult>(result);

        node.Db.ChangeTracker.Clear();
        return await node.Db.Orders.AsNoTracking().SingleAsync(o => o.UserId == user.Id);
    }

    private static MoMoCallbackPayload BuildPayload(
        string providerOrderId,
        long amount,
        long transId,
        int resultCode = 0,
        string requestId = "REQ-CALLBACK",
        string message = "Successful.")
        => new()
        {
            PartnerCode = "MOMO_TEST",
            OrderId = providerOrderId,
            RequestId = requestId,
            Amount = amount,
            TransId = transId,
            ResultCode = resultCode,
            Message = message
        };

    private static async Task<Order> ReloadOrderAsync(NodeContext node, int orderId)
    {
        node.Db.ChangeTracker.Clear();
        return await node.Db.Orders.AsNoTracking().SingleAsync(o => o.Id == orderId);
    }

    private static async Task<PaymentTransaction> ReloadTransactionAsync(NodeContext node, int transactionId)
    {
        node.Db.ChangeTracker.Clear();
        return await node.Db.PaymentTransactions.AsNoTracking().SingleAsync(t => t.Id == transactionId);
    }

    // ---------------------------------------------------------------------
    // 1. Restart / new DI scope + empty Session: Success still renders QR/status
    //    from the persisted PaymentTransaction, and PaymentStatus can confirm it.
    // ---------------------------------------------------------------------

    [Fact]
    public async Task Success_AfterRestartWithEmptySession_RendersPersistedMoMoQrAndConfirmsFromDb()
    {
        var dbPath = NewDbPath();
        try
        {
            AppUser user;
            Order order;
            int txId;
            string providerOrderId;
            string payUrl;
            string qrUrl;
            string deepLink;

            using (var node1 = await OpenNodeAsync(dbPath, migrate: true))
            {
                user = await CreateUserAsync(node1.Services, "pay009-restart@test.vn");
                var http = CreateHttp(user);
                var momo = new FakeMoMoPaymentService();
                order = await PlaceMoMoOrderAsync(node1, user, http, momo);
                var tx = await node1.Db.PaymentTransactions.AsNoTracking().SingleAsync(t => t.OrderId == order.Id);
                txId = tx.Id;
                providerOrderId = tx.ProviderOrderId;
                payUrl = tx.PayUrl!;
                qrUrl = tx.QrCodeUrl!;
                deepLink = tx.DeepLink!;
                Assert.False(string.IsNullOrWhiteSpace(payUrl));
                Assert.False(string.IsNullOrWhiteSpace(qrUrl));
            }

            // Simulated process restart: brand-new DI root/scope, fresh empty Session.
            using var node2 = await OpenNodeAsync(dbPath, migrate: false);
            var freshHttp = CreateHttp(user);
            Assert.Empty(freshHttp.Session.Keys);

            var momoAfterRestart = new FakeMoMoPaymentService();
            var controller = BuildCheckoutController(node2, user, freshHttp, momoAfterRestart);

            var success = await controller.Success(order.Id);

            var view = Assert.IsType<ViewResult>(success);
            Assert.Equal(order.Id, Assert.IsType<Order>(view.Model).Id);
            Assert.Equal(payUrl, controller.ViewData["MoMoPayUrl"] as string);
            Assert.Equal(deepLink, controller.ViewData["MoMoDeeplink"] as string);
            Assert.StartsWith("data:image/png;base64,", controller.ViewData["MoMoQrDataUri"] as string);
            // ISSUE-PAYMENT-010: Success GET is read-only; it must not query MoMo.
            Assert.Equal(0, momoAfterRestart.QueryCallCount);
            Assert.Null(momoAfterRestart.LastQueryOrderId);
            Assert.Empty(freshHttp.Session.Keys);

            // Explicit bounded sync after restart resolves the same persisted transaction and confirms.
            var queryMomo = new FakeMoMoPaymentService
            {
                QueryResult = MoMoQueryPaymentResult.FromResponse(0, order.DiscountedTotal, 991009, "Successful.")
            };
            var statusController = BuildCheckoutController(node2, user, CreateHttp(user), queryMomo);
            var statusResult = await statusController.SyncPaymentStatus(order.Id);

            Assert.IsType<JsonResult>(statusResult);
            Assert.Equal(providerOrderId, queryMomo.LastQueryOrderId);

            var reloaded = await ReloadOrderAsync(node2, order.Id);
            Assert.Equal(OrderStatus.Confirmed, reloaded.Status);
            Assert.Equal(PaymentStatus.Paid, reloaded.PaymentStatus);
            Assert.Equal("991009", reloaded.ProviderTransactionId);

            var txAfter = await ReloadTransactionAsync(node2, txId);
            Assert.Equal(PaymentTransactionStatus.Paid, txAfter.Status);
            Assert.Equal("991009", txAfter.TransId);
        }
        finally
        {
            CleanupDb(dbPath);
        }
    }

    // ---------------------------------------------------------------------
    // 2. Two scopes / nodes: second node renders Success and reuses the
    //    persisted transaction without creating a second MoMo payment.
    // ---------------------------------------------------------------------

    [Fact]
    public async Task TwoScopes_CrossNodeSuccessAndRetry_UsePersistedTransactionWithoutNewGatewayCall()
    {
        var dbPath = NewDbPath();
        try
        {
            using var nodeA = await OpenNodeAsync(dbPath, migrate: true);
            var user = await CreateUserAsync(nodeA.Services, "pay009-crossnode@test.vn");
            var momoA = new FakeMoMoPaymentService();
            var order = await PlaceMoMoOrderAsync(nodeA, user, CreateHttp(user), momoA);
            var tx = await nodeA.Db.PaymentTransactions.AsNoTracking().SingleAsync(t => t.OrderId == order.Id);
            Assert.Equal(1, momoA.CreateCallCount);

            using var nodeB = await OpenNodeAsync(dbPath, migrate: false);
            var momoB = new FakeMoMoPaymentService();
            var httpB = CreateHttp(user);
            var controllerB = BuildCheckoutController(nodeB, user, httpB, momoB);

            var success = await controllerB.Success(order.Id);
            Assert.IsType<ViewResult>(success);
            Assert.Equal(tx.PayUrl, controllerB.ViewData["MoMoPayUrl"] as string);
            Assert.StartsWith("data:image/png;base64,", controllerB.ViewData["MoMoQrDataUri"] as string);
            // ISSUE-PAYMENT-010: Success GET is read-only; no MoMo query happens on render.
            Assert.Equal(0, momoB.QueryCallCount);
            Assert.Null(momoB.LastQueryOrderId);

            var pay = await controllerB.PayWithMoMo(order.Id);
            Assert.IsType<RedirectToActionResult>(pay);
            Assert.Equal(0, momoB.CreateCallCount);

            var txRows = await nodeB.Db.PaymentTransactions.AsNoTracking().Where(t => t.OrderId == order.Id).ToListAsync();
            var persisted = Assert.Single(txRows);
            Assert.Equal(tx.ProviderOrderId, persisted.ProviderOrderId);
            Assert.Equal(PaymentTransactionStatus.Pending, persisted.Status);

            // Node B can confirm the shared transaction from DB; node A observes the committed state.
            momoB.QueryResult = MoMoQueryPaymentResult.FromResponse(0, order.DiscountedTotal, 991010, "Successful.");
            var statusController = BuildCheckoutController(nodeB, user, CreateHttp(user), momoB);
            var status = await statusController.SyncPaymentStatus(order.Id);
            Assert.IsType<JsonResult>(status);
            Assert.Equal(tx.ProviderOrderId, momoB.LastQueryOrderId);
            Assert.Equal(1, momoB.QueryCallCount);

            var onNodeA = await ReloadOrderAsync(nodeA, order.Id);
            Assert.Equal(OrderStatus.Confirmed, onNodeA.Status);
            Assert.Equal(PaymentStatus.Paid, onNodeA.PaymentStatus);
            Assert.Equal("991010", onNodeA.ProviderTransactionId);
            var paidTx = await nodeA.Db.PaymentTransactions.AsNoTracking().SingleAsync(t => t.OrderId == order.Id);
            Assert.Equal(PaymentTransactionStatus.Paid, paidTx.Status);
        }
        finally
        {
            CleanupDb(dbPath);
        }
    }

    // ---------------------------------------------------------------------
    // 3. Rapid polling is throttled per order by a bounded IMemoryCache entry
    //    with absolute TTL (no static ConcurrentDictionary, no unbounded state).
    // ---------------------------------------------------------------------

    [Fact]
    public async Task PaymentStatus_RapidPollAcrossControllers_IsThrottledByBoundedCacheEntry()
    {
        var dbPath = NewDbPath();
        try
        {
            using var node = await OpenNodeAsync(dbPath, migrate: true);
            var user = await CreateUserAsync(node.Services, "pay009-throttle@test.vn");
            var order = await PlaceMoMoOrderAsync(node, user, CreateHttp(user), new FakeMoMoPaymentService());

            var cache = new RecordingMemoryCache();
            using var requestServices = new ServiceCollection()
                .AddSingleton<IMemoryCache>(cache)
                .BuildServiceProvider();

            var http1 = CreateHttp(user);
            http1.RequestServices = requestServices;
            var momo1 = new FakeMoMoPaymentService();
            var controller1 = BuildCheckoutController(node, user, http1, momo1);
            var first = await controller1.SyncPaymentStatus(order.Id);
            Assert.IsType<JsonResult>(first);
            Assert.Equal(1, momo1.QueryCallCount);

            var http2 = CreateHttp(user);
            http2.RequestServices = requestServices;
            var momo2 = new FakeMoMoPaymentService();
            var controller2 = BuildCheckoutController(node, user, http2, momo2);
            var second = await controller2.SyncPaymentStatus(order.Id);
            Assert.IsType<JsonResult>(second);
            Assert.Equal(0, momo2.QueryCallCount);

            var captured = Assert.Single(cache.Captured.Values);
            Assert.Contains(order.Id.ToString(), captured.Key.ToString());
            Assert.NotNull(captured.AbsoluteTtl);
            Assert.True(captured.AbsoluteTtl > TimeSpan.Zero && captured.AbsoluteTtl <= ExpectedThrottle,
                $"MoMo query guard entry must be a bounded absolute TTL <= {ExpectedThrottle}, got {captured.AbsoluteTtl}.");
            Assert.Equal(1, captured.Size);
        }
        finally
        {
            CleanupDb(dbPath);
        }
    }

    // ---------------------------------------------------------------------
    // 4. Expired Pending transaction is retired idempotently when a query
    //    confirms it is still unpaid, and is never queried again.
    // ---------------------------------------------------------------------

    [Fact]
    public async Task PaymentStatus_ExpiredPendingNotPaid_MarksFailedIdempotentlyAndStopsQuerying()
    {
        var dbPath = NewDbPath();
        try
        {
            using var node = await OpenNodeAsync(dbPath, migrate: true);
            var user = await CreateUserAsync(node.Services, "pay009-expired@test.vn");
            var order = await PlaceMoMoOrderAsync(node, user, CreateHttp(user), new FakeMoMoPaymentService());
            var tx = await node.Db.PaymentTransactions.AsNoTracking().SingleAsync(t => t.OrderId == order.Id);

            await node.Db.PaymentTransactions
                .Where(t => t.Id == tx.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.CreatedAt, DateTime.UtcNow.AddMinutes(-30)));
            node.Db.ChangeTracker.Clear();

            var momo = new FakeMoMoPaymentService();
            var controller = BuildCheckoutController(node, user, CreateHttp(user), momo);
            var result = await controller.SyncPaymentStatus(order.Id);
            Assert.IsType<JsonResult>(result);
            Assert.Equal(1, momo.QueryCallCount);

            var after = await ReloadTransactionAsync(node, tx.Id);
            Assert.Equal(PaymentTransactionStatus.Failed, after.Status);
            Assert.NotNull(after.CompletedAt);
            Assert.Contains("hết hạn", after.Note ?? "", StringComparison.OrdinalIgnoreCase);
            var completedAt = after.CompletedAt;

            // Second poll: the retired attempt is no longer Pending, so no second gateway query
            // and no mutation/duplicate row occurs (idempotent cleanup).
            var momo2 = new FakeMoMoPaymentService();
            var controller2 = BuildCheckoutController(node, user, CreateHttp(user), momo2);
            var second = await controller2.SyncPaymentStatus(order.Id);
            Assert.IsType<JsonResult>(second);
            Assert.Equal(0, momo2.QueryCallCount);

            var after2 = await ReloadTransactionAsync(node, tx.Id);
            Assert.Equal(PaymentTransactionStatus.Failed, after2.Status);
            Assert.Equal(completedAt, after2.CompletedAt);
            Assert.Equal(1, await node.Db.PaymentTransactions.AsNoTracking().CountAsync(t => t.OrderId == order.Id));
        }
        finally
        {
            CleanupDb(dbPath);
        }
    }

    [Fact]
    public async Task PaymentStatus_ExpiredPendingButQueryPaid_StillConfirmsInsteadOfExpiring()
    {
        var dbPath = NewDbPath();
        try
        {
            using var node = await OpenNodeAsync(dbPath, migrate: true);
            var user = await CreateUserAsync(node.Services, "pay009-expired-paid@test.vn");
            var order = await PlaceMoMoOrderAsync(node, user, CreateHttp(user), new FakeMoMoPaymentService());
            var tx = await node.Db.PaymentTransactions.AsNoTracking().SingleAsync(t => t.OrderId == order.Id);

            await node.Db.PaymentTransactions
                .Where(t => t.Id == tx.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.CreatedAt, DateTime.UtcNow.AddMinutes(-30)));
            node.Db.ChangeTracker.Clear();

            var momo = new FakeMoMoPaymentService
            {
                QueryResult = MoMoQueryPaymentResult.FromResponse(0, order.DiscountedTotal, 991011, "Successful.")
            };
            var controller = BuildCheckoutController(node, user, CreateHttp(user), momo);
            await controller.SyncPaymentStatus(order.Id);

            Assert.Equal(1, momo.QueryCallCount);
            var reloaded = await ReloadOrderAsync(node, order.Id);
            Assert.Equal(OrderStatus.Confirmed, reloaded.Status);
            Assert.Equal(PaymentStatus.Paid, reloaded.PaymentStatus);
            var after = await ReloadTransactionAsync(node, tx.Id);
            Assert.Equal(PaymentTransactionStatus.Paid, after.Status);
            Assert.Equal("991011", after.TransId);
        }
        finally
        {
            CleanupDb(dbPath);
        }
    }

    // ---------------------------------------------------------------------
    // 5. Failed Return callback marks the attempt Failed, clears the legacy
    //    MoMoPay_{id} session key, and repeated callbacks are idempotent.
    // ---------------------------------------------------------------------

    [Fact]
    public async Task MoMoReturn_FailedResult_MarksTransactionFailedClearsLegacySessionAndIsIdempotent()
    {
        var dbPath = NewDbPath();
        try
        {
            using var node = await OpenNodeAsync(dbPath, migrate: true);
            var user = await CreateUserAsync(node.Services, "pay009-return-fail@test.vn");
            var http = CreateHttp(user);
            var order = await PlaceMoMoOrderAsync(node, user, http, new FakeMoMoPaymentService());
            var tx = await node.Db.PaymentTransactions.AsNoTracking().SingleAsync(t => t.OrderId == order.Id);

            http.Session.SetString($"MoMoPay_{order.Id}", JsonSerializer.Serialize(new
            {
                PayUrl = "https://legacy.momo.test/old",
                QrCodeUrl = "",
                Deeplink = "",
                MoMoOrderId = tx.ProviderOrderId
            }));

            var momo = new FakeMoMoPaymentService();
            var controller = BuildCheckoutController(node, user, http, momo);
            var payload = BuildPayload(tx.ProviderOrderId, order.DiscountedTotal, 0, resultCode: 1006, message: "Khách hủy thanh toán.");
            var result = await controller.MoMoReturn(payload);
            Assert.IsType<RedirectToActionResult>(result);

            var afterFailure = await ReloadTransactionAsync(node, tx.Id);
            Assert.Equal(PaymentTransactionStatus.Failed, afterFailure.Status);
            Assert.Equal(1006, afterFailure.ResultCode);
            Assert.NotNull(afterFailure.CompletedAt);
            Assert.DoesNotContain($"MoMoPay_{order.Id}", http.Session.Keys);

            var completedAt = afterFailure.CompletedAt;
            Assert.IsType<RedirectToActionResult>(await controller.MoMoReturn(payload));
            var afterReplay = await ReloadTransactionAsync(node, tx.Id);
            Assert.Equal(PaymentTransactionStatus.Failed, afterReplay.Status);
            Assert.Equal(completedAt, afterReplay.CompletedAt);
        }
        finally
        {
            CleanupDb(dbPath);
        }
    }

    // ---------------------------------------------------------------------
    // 6. Cancelling an order retires any still-Pending MoMo transaction.
    // ---------------------------------------------------------------------

    [Fact]
    public async Task AdminCancel_ConfirmedMoMoUnpaid_RetiresPendingTransaction()
    {
        var dbPath = NewDbPath();
        try
        {
            using var node = await OpenNodeAsync(dbPath, migrate: true);
            var user = await CreateUserAsync(node.Services, "pay009-cancel@test.vn");
            var product = new Product { Name = "Cancel 009 Headphone", Price = 300_000, Stock = 5 };
            node.Db.Products.Add(product);
            await node.Db.SaveChangesAsync();

            var order = new Order
            {
                UserId = user.Id,
                Status = OrderStatus.Confirmed,
                PaymentMethod = PaymentMethod.MoMo,
                PaymentStatus = PaymentStatus.Unpaid,
                Total = 300_000,
                DiscountedTotal = 300_000,
                ShippingName = user.FullName ?? "Payment 009 User",
                ShippingAddress = "123 Cancel Street",
                ShippingPhone = "0901234567",
                OrderDate = DateTime.UtcNow,
                OrderItems = new List<OrderItem>
                {
                    new() { ProductId = product.Id, VariantId = null, Quantity = 1, UnitPrice = 300_000 }
                }
            };
            node.Db.Orders.Add(order);
            await node.Db.SaveChangesAsync();

            var tx = new PaymentTransaction
            {
                OrderId = order.Id,
                Provider = "MoMo",
                ProviderOrderId = $"TNV_{order.Id}_990009",
                RequestId = $"REQ-{order.Id}-CANCEL",
                Amount = order.DiscountedTotal,
                Status = PaymentTransactionStatus.Pending,
                PayUrl = "https://pay.momo.test/legacy-pending",
                QrCodeUrl = "https://qr.momo.test/legacy-pending",
                CreatedAt = DateTime.UtcNow
            };
            node.Db.PaymentTransactions.Add(tx);
            await node.Db.SaveChangesAsync();
            node.Db.ChangeTracker.Clear();

            var http = CreateHttp(user);
            var controller = BuildAdminOrdersController(node, http);
            var result = await controller.UpdateStatus(order.Id, OrderStatus.Cancelled);
            Assert.IsType<RedirectToActionResult>(result);

            var reloadedOrder = await ReloadOrderAsync(node, order.Id);
            Assert.Equal(OrderStatus.Cancelled, reloadedOrder.Status);

            var reloadedTx = await ReloadTransactionAsync(node, tx.Id);
            Assert.Equal(PaymentTransactionStatus.Failed, reloadedTx.Status);
            Assert.NotNull(reloadedTx.CompletedAt);
            Assert.Contains("hủy", reloadedTx.Note ?? "", StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            CleanupDb(dbPath);
        }
    }
}

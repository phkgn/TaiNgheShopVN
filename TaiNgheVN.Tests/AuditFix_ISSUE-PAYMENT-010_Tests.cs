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
using Microsoft.Extensions.Caching.Memory;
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
/// Regression tests for ISSUE-PAYMENT-010: GET Success/PaymentStatus must be read-only
/// (no MoMo QueryPaymentAsync, no DB state writes). MoMo reconciliation is an explicit,
/// bounded POST SyncPaymentStatus guarded per order by a minimum interval and a maximum
/// query count per window. Success page polling has an in-flight guard, exponential
/// backoff 3s -> 5s -> 10s -> 30s, and stops at a time cap or on terminal/error states.
/// Harnesses use real MigrateAsync (DB-011).
/// </summary>
public class AuditFix_ISSUE_PAYMENT_010_Tests
{
    private static readonly TimeSpan DefaultMinInterval = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan DefaultWindow = TimeSpan.FromMinutes(10);
    private const int DefaultMaxPerWindow = 8;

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
        public int QueryCallCount { get; private set; }
        public string? LastQueryOrderId { get; private set; }
        public MoMoQueryPaymentResult QueryResult { get; set; } =
            MoMoQueryPaymentResult.FromResponse(1000, 0, 0, "Giao dịch đang chờ người dùng xác nhận.");

        public Task<MoMoCreatePaymentResult> CreatePaymentAsync(
            Order order, string redirectUrl, string ipnUrl, CancellationToken cancellationToken = default)
            => Task.FromResult(MoMoCreatePaymentResult.Failure("Not used in payment-poll tests."));

        public Task<MoMoQueryPaymentResult> QueryPaymentAsync(string momoOrderId, CancellationToken cancellationToken = default)
        {
            QueryCallCount++;
            LastQueryOrderId = momoOrderId;
            return Task.FromResult(QueryResult);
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

    private sealed class FakeTimeProvider : TimeProvider
    {
        private DateTimeOffset _now;
        public FakeTimeProvider(DateTimeOffset start) => _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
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
        services.AddSingleton<ICartService>(cart);
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<IWebHostEnvironment>(new FakeWebHostEnvironment("Development"));

        var root = services.BuildServiceProvider();
        var scope = root.CreateScope();
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<AppDbContext>();
        await db.Database.MigrateAsync();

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

    private static DefaultHttpContext CreateHttp(AppUser user, IMemoryCache? cache = null)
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
        if (cache is not null)
        {
            http.RequestServices = new ServiceCollection()
                .AddSingleton(cache)
                .BuildServiceProvider();
        }
        return http;
    }

    private static async Task<AppUser> CreateUserAsync(TestEnv env, string email)
    {
        var userManager = env.Services.GetRequiredService<UserManager<AppUser>>();
        var user = new AppUser
        {
            UserName = email,
            Email = email,
            FullName = "Payment 010 User",
            EmailConfirmed = true
        };
        var result = await userManager.CreateAsync(user, "Test@123");
        Assert.True(result.Succeeded, string.Join("; ", result.Errors.Select(e => e.Description)));
        return user;
    }

    private static CheckoutController BuildCheckoutController(
        TestEnv env,
        DefaultHttpContext http,
        IMoMoPaymentService momo,
        IOptions<PaymentOptions>? paymentOptions = null,
        TimeProvider? timeProvider = null)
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
            Options.Create(new MoMoOptions
            {
                PartnerCode = "MOMOTEST",
                AccessKey = "test-access-key",
                SecretKey = "test-secret-key"
            }),
            new StockService(env.Db),
            new ConfigurationBuilder().Build(),
            NullLogger<CheckoutController>.Instance,
            new FakeWebHostEnvironment("Development"),
            Options.Create(new VietQrOptions()),
            paymentOptions: paymentOptions,
            timeProvider: timeProvider);
        controller.ControllerContext = new ControllerContext { HttpContext = http };
        controller.TempData = new TempDataDictionary(http, new DummyTempDataProvider());
        controller.Url = new TestUrlHelper(new ActionContext { HttpContext = http, RouteData = new RouteData() });
        return controller;
    }

    private static async Task<Order> SeedOrderAsync(
        TestEnv env,
        AppUser user,
        PaymentMethod method,
        OrderStatus status,
        PaymentStatus paymentStatus)
    {
        var now = DateTime.UtcNow;
        var order = new Order
        {
            UserId = user.Id,
            Status = status,
            PaymentMethod = method,
            PaymentStatus = paymentStatus,
            Total = 450_000,
            DiscountedTotal = 450_000,
            ShippingFee = 0,
            ShippingName = "Payment 010 User",
            ShippingAddress = "123 MoMo Street",
            ShippingPhone = "0901234567",
            OrderDate = now,
            PaidAmount = paymentStatus is PaymentStatus.Paid or PaymentStatus.Refunded ? 450_000 : null,
            PaidAtUtc = paymentStatus is PaymentStatus.Paid or PaymentStatus.Refunded ? now : null
        };
        env.Db.Orders.Add(order);
        await env.Db.SaveChangesAsync();
        return order;
    }

    private static async Task<PaymentTransaction> SeedTransactionAsync(
        TestEnv env,
        Order order,
        string providerOrderId,
        PaymentTransactionStatus status = PaymentTransactionStatus.Pending)
    {
        var tx = new PaymentTransaction
        {
            OrderId = order.Id,
            Provider = "MoMo",
            ProviderOrderId = providerOrderId,
            RequestId = "REQ-POLL",
            Amount = order.DiscountedTotal,
            Status = status,
            PayUrl = "https://pay.momo.test/poll",
            QrCodeUrl = "https://qr.momo.test/poll",
            DeepLink = "momo://deep/poll",
            CreatedAt = DateTime.UtcNow,
            Note = "Seeded poll transaction."
        };
        env.Db.PaymentTransactions.Add(tx);
        await env.Db.SaveChangesAsync();
        return tx;
    }

    private static async Task<Order> ReloadOrderAsync(TestEnv env, int orderId)
    {
        env.Db.ChangeTracker.Clear();
        return await env.Db.Orders.AsNoTracking().SingleAsync(o => o.Id == orderId);
    }

    private static async Task<string> SnapshotOrderAndPaymentAsync(TestEnv env, int orderId)
    {
        env.Db.ChangeTracker.Clear();
        var o = await env.Db.Orders.AsNoTracking().SingleAsync(x => x.Id == orderId);
        var txs = await env.Db.PaymentTransactions.AsNoTracking()
            .Where(t => t.OrderId == orderId)
            .OrderBy(t => t.Id)
            .Select(t => new
            {
                t.Id,
                t.Provider,
                t.ProviderOrderId,
                t.Status,
                t.TransId,
                t.ResultCode,
                t.CompletedAt,
                t.Note
            })
            .ToListAsync();
        var logs = await env.Db.OrderLogs.AsNoTracking()
            .Where(l => l.OrderId == orderId)
            .OrderBy(l => l.Id)
            .Select(l => new { l.Id, l.OldStatus, l.NewStatus, l.PerformedBy, l.Note })
            .ToListAsync();
        return JsonSerializer.Serialize(new
        {
            o.Status,
            o.PaymentStatus,
            o.PaidAtUtc,
            o.PaidAmount,
            o.ProviderTransactionId,
            o.ProviderOrderId,
            txs,
            logs
        });
    }

    private static JsonElement JsonRoot(IActionResult result)
    {
        var json = Assert.IsType<JsonResult>(result);
        Assert.NotNull(json.Value);
        return JsonDocument.Parse(JsonSerializer.Serialize(json.Value)).RootElement.Clone();
    }

    private static async Task<IActionResult> InvokeSyncAsync(CheckoutController controller, int orderId)
    {
        var method = typeof(CheckoutController).GetMethod(
            "SyncPaymentStatus",
            BindingFlags.Public | BindingFlags.Instance,
            binder: null,
            types: new[] { typeof(int) },
            modifiers: null);
        Assert.True(method is not null,
            "CheckoutController must expose an explicit POST SyncPaymentStatus(int orderId) action for bounded MoMo reconciliation.");
        var invoked = method!.Invoke(controller, new object[] { orderId });
        return await Assert.IsAssignableFrom<Task<IActionResult>>(invoked);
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

    private static string ExtractBetween(string text, string startMarker, string endMarker)
    {
        var start = text.IndexOf(startMarker, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Start marker not found: {startMarker}");
        var end = text.IndexOf(endMarker, start + startMarker.Length, StringComparison.Ordinal);
        Assert.True(end > start, $"End marker not found after {startMarker}: {endMarker}");
        return text.Substring(start, end - start);
    }

    // ---------------------------------------------------------------------
    // 1. GET Success/PaymentStatus are read-only for Pending/Cancelled MoMo:
    //    zero QueryPaymentAsync calls and zero DB state writes even when
    //    MoMo would report the payment as successful.
    // ---------------------------------------------------------------------

    [Fact]
    public async Task GetSuccessAndPaymentStatus_ForPendingMoMo_AreReadOnly_ZeroMoMoQueriesAndZeroDbWrites()
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, "pay010-get-readonly@test.vn");
        var order = await SeedOrderAsync(env, user, PaymentMethod.MoMo, OrderStatus.Pending, PaymentStatus.Pending);
        var providerOrderId = $"TNV_{order.Id}_510001";
        await SeedTransactionAsync(env, order, providerOrderId);

        using var cache = new MemoryCache(new MemoryCacheOptions { SizeLimit = 256 });
        var before = await SnapshotOrderAndPaymentAsync(env, order.Id);

        var momo = new FakeMoMoPaymentService
        {
            QueryResult = MoMoQueryPaymentResult.FromResponse(0, order.DiscountedTotal, 660010, "Successful.")
        };
        var http = CreateHttp(user, cache);
        var controller = BuildCheckoutController(env, http, momo,
            Options.Create(new PaymentOptions()), new FakeTimeProvider(DateTimeOffset.Parse("2026-01-01T00:00:00Z")));

        var success = await controller.Success(order.Id);
        Assert.IsType<ViewResult>(success);
        Assert.Equal(0, momo.QueryCallCount);
        Assert.Null(momo.LastQueryOrderId);

        for (var i = 0; i < 3; i++)
        {
            var statusResult = await controller.PaymentStatus(order.Id);
            var root = JsonRoot(statusResult);
            Assert.True(root.GetProperty("success").GetBoolean());
            Assert.Equal(order.Id, root.GetProperty("orderId").GetInt32());
            Assert.Equal("Pending", root.GetProperty("status").GetString());
            Assert.Equal("Pending", root.GetProperty("paymentStatus").GetString());
            Assert.False(root.GetProperty("isPaid").GetBoolean());
            Assert.Equal("Pending", root.GetProperty("paymentStatus").GetString());
        }

        Assert.Equal(0, momo.QueryCallCount);
        Assert.Equal(before, await SnapshotOrderAndPaymentAsync(env, order.Id));

        // Read-only GET must not consume or create the MoMo query throttle entry.
        Assert.False(cache.TryGetValue($"MoMoQueryThrottle:{order.Id}", out _));
    }

    [Fact]
    public async Task GetSuccessAndPaymentStatus_ForCancelledMoMo_DoNotQueryOrRecordOrphan()
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, "pay010-get-cancelled@test.vn");
        var order = await SeedOrderAsync(env, user, PaymentMethod.MoMo, OrderStatus.Cancelled, PaymentStatus.Pending);
        var legacyProviderOrderId = $"TNV_{order.Id}_510002";
        var http = CreateHttp(user);
        http.Session.SetString($"MoMoPay_{order.Id}", JsonSerializer.Serialize(new
        {
            PayUrl = "https://legacy.momo.test/old",
            QrCodeUrl = "",
            Deeplink = "",
            MoMoOrderId = legacyProviderOrderId
        }));

        var before = await SnapshotOrderAndPaymentAsync(env, order.Id);
        var momo = new FakeMoMoPaymentService
        {
            QueryResult = MoMoQueryPaymentResult.FromResponse(0, order.DiscountedTotal, 660011, "Successful.")
        };
        var controller = BuildCheckoutController(env, http, momo);

        var success = await controller.Success(order.Id);
        Assert.IsType<ViewResult>(success);
        var statusResult = await controller.PaymentStatus(order.Id);
        var root = JsonRoot(statusResult);
        Assert.Equal("Cancelled", root.GetProperty("status").GetString());
        Assert.Equal("Pending", root.GetProperty("paymentStatus").GetString());

        Assert.Equal(0, momo.QueryCallCount);
        Assert.Null(momo.LastQueryOrderId);
        Assert.Equal(before, await SnapshotOrderAndPaymentAsync(env, order.Id));
        Assert.Contains($"MoMoPay_{order.Id}", http.Session.Keys);
    }

    // ---------------------------------------------------------------------
    // 2. Explicit SyncPaymentStatus performs one MoMo query + confirm, then
    //    is throttled by the server-side interval; response reflects DB state.
    // ---------------------------------------------------------------------

    [Fact]
    public async Task SyncPaymentStatus_QueriesAndConfirmsOnce_ThenThrottlesWithinInterval()
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, "pay010-sync-once@test.vn");
        var order = await SeedOrderAsync(env, user, PaymentMethod.MoMo, OrderStatus.Pending, PaymentStatus.Pending);
        var providerOrderId = $"TNV_{order.Id}_520001";
        var tx = await SeedTransactionAsync(env, order, providerOrderId);

        using var cache = new MemoryCache(new MemoryCacheOptions { SizeLimit = 256 });
        var time = new FakeTimeProvider(DateTimeOffset.Parse("2026-01-01T00:00:00Z"));
        var momo = new FakeMoMoPaymentService
        {
            QueryResult = MoMoQueryPaymentResult.FromResponse(0, order.DiscountedTotal, 660020, "Successful.")
        };
        var controller = BuildCheckoutController(env, CreateHttp(user, cache), momo,
            Options.Create(new PaymentOptions()), time);

        var first = await InvokeSyncAsync(controller, order.Id);
        var firstRoot = JsonRoot(first);
        Assert.True(firstRoot.GetProperty("success").GetBoolean());
        Assert.Equal("Confirmed", firstRoot.GetProperty("status").GetString());
        Assert.Equal("Paid", firstRoot.GetProperty("paymentStatus").GetString());
        Assert.True(firstRoot.GetProperty("isPaid").GetBoolean());
        Assert.True(firstRoot.GetProperty("syncAttempted").GetBoolean());
        Assert.False(firstRoot.GetProperty("throttled").GetBoolean());
        Assert.Equal(1, momo.QueryCallCount);
        Assert.Equal(providerOrderId, momo.LastQueryOrderId);

        var reloaded = await ReloadOrderAsync(env, order.Id);
        Assert.Equal(OrderStatus.Confirmed, reloaded.Status);
        Assert.Equal(PaymentStatus.Paid, reloaded.PaymentStatus);
        Assert.Equal("660020", reloaded.ProviderTransactionId);
        env.Db.ChangeTracker.Clear();
        var paidTx = await env.Db.PaymentTransactions.AsNoTracking().SingleAsync(t => t.Id == tx.Id);
        Assert.Equal(PaymentTransactionStatus.Paid, paidTx.Status);
        Assert.Equal("660020", paidTx.TransId);

        // Immediate second call on the now-Confirmed order is a no-op: no additional MoMo call
        // and the response stays DB-truthful.
        var second = await InvokeSyncAsync(controller, order.Id);
        var secondRoot = JsonRoot(second);
        Assert.True(secondRoot.GetProperty("success").GetBoolean());
        Assert.Equal("Confirmed", secondRoot.GetProperty("status").GetString());
        Assert.Equal("Paid", secondRoot.GetProperty("paymentStatus").GetString());
        Assert.True(secondRoot.GetProperty("isPaid").GetBoolean());
        Assert.False(secondRoot.GetProperty("syncAttempted").GetBoolean());
        Assert.False(secondRoot.GetProperty("throttled").GetBoolean());
        Assert.Equal(0, secondRoot.GetProperty("retryAfterMs").GetInt64());
        Assert.Equal(1, momo.QueryCallCount);
    }

    [Fact]
    public async Task SyncPaymentStatus_EnforcesMinIntervalPerOrder_WithFakeClock_AndThrottledCallDoesNotWrite()
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, "pay010-interval@test.vn");
        var order = await SeedOrderAsync(env, user, PaymentMethod.MoMo, OrderStatus.Pending, PaymentStatus.Pending);
        await SeedTransactionAsync(env, order, $"TNV_{order.Id}_530001");

        using var cache = new MemoryCache(new MemoryCacheOptions { SizeLimit = 256 });
        var time = new FakeTimeProvider(DateTimeOffset.Parse("2026-01-01T00:00:00Z"));
        var http = CreateHttp(user, cache);
        var momo = new FakeMoMoPaymentService
        {
            QueryResult = MoMoQueryPaymentResult.FromResponse(1000, 0, 0, "Pending.")
        };
        var controller = BuildCheckoutController(env, http, momo,
            Options.Create(new PaymentOptions()), time);

        var first = await InvokeSyncAsync(controller, order.Id);
        var firstRoot = JsonRoot(first);
        Assert.True(firstRoot.GetProperty("syncAttempted").GetBoolean());
        Assert.False(firstRoot.GetProperty("throttled").GetBoolean());
        Assert.Equal(1, momo.QueryCallCount);

        // Read-only GET between syncs must not query or consume the guard.
        var poll = await controller.PaymentStatus(order.Id);
        Assert.Equal("Pending", JsonRoot(poll).GetProperty("status").GetString());
        Assert.Equal(1, momo.QueryCallCount);

        var beforeThrottled = await SnapshotOrderAndPaymentAsync(env, order.Id);

        var immediate = await InvokeSyncAsync(controller, order.Id);
        var immediateRoot = JsonRoot(immediate);
        Assert.False(immediateRoot.GetProperty("syncAttempted").GetBoolean());
        Assert.True(immediateRoot.GetProperty("throttled").GetBoolean());
        var retryAfter = immediateRoot.GetProperty("retryAfterMs").GetInt64();
        Assert.InRange(retryAfter, 1, (long)DefaultMinInterval.TotalMilliseconds);
        Assert.Equal(1, momo.QueryCallCount);
        Assert.Equal(beforeThrottled, await SnapshotOrderAndPaymentAsync(env, order.Id));

        time.Advance(TimeSpan.FromSeconds(14));
        var stillThrottled = await InvokeSyncAsync(controller, order.Id);
        Assert.True(JsonRoot(stillThrottled).GetProperty("throttled").GetBoolean());
        Assert.False(JsonRoot(stillThrottled).GetProperty("syncAttempted").GetBoolean());
        Assert.Equal(1, momo.QueryCallCount);
        Assert.Equal(beforeThrottled, await SnapshotOrderAndPaymentAsync(env, order.Id));

        time.Advance(TimeSpan.FromSeconds(1));
        var allowed = await InvokeSyncAsync(controller, order.Id);
        Assert.True(JsonRoot(allowed).GetProperty("syncAttempted").GetBoolean());
        Assert.False(JsonRoot(allowed).GetProperty("throttled").GetBoolean());
        Assert.Equal(2, momo.QueryCallCount);
    }

    [Fact]
    public async Task SyncPaymentStatus_EnforcesMaxQueriesPerWindow_ResetsAfterWindow_AndIsolatesOrders()
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, "pay010-cap@test.vn");
        var order1 = await SeedOrderAsync(env, user, PaymentMethod.MoMo, OrderStatus.Pending, PaymentStatus.Pending);
        await SeedTransactionAsync(env, order1, $"TNV_{order1.Id}_540001");
        var order2 = await SeedOrderAsync(env, user, PaymentMethod.MoMo, OrderStatus.Pending, PaymentStatus.Pending);
        await SeedTransactionAsync(env, order2, $"TNV_{order2.Id}_540002");

        using var cache = new MemoryCache(new MemoryCacheOptions { SizeLimit = 256 });
        var time = new FakeTimeProvider(DateTimeOffset.Parse("2026-01-01T00:00:00Z"));
        var momo = new FakeMoMoPaymentService
        {
            QueryResult = MoMoQueryPaymentResult.FromResponse(1000, 0, 0, "Pending.")
        };
        var controller = BuildCheckoutController(env, CreateHttp(user, cache), momo,
            Options.Create(new PaymentOptions()), time);

        var totalQueries = 0;
        for (var i = 1; i <= DefaultMaxPerWindow; i++)
        {
            var result = await InvokeSyncAsync(controller, order1.Id);
            var root = JsonRoot(result);
            Assert.True(root.GetProperty("syncAttempted").GetBoolean(), $"Query #{i} for order1 must be allowed.");
            Assert.False(root.GetProperty("throttled").GetBoolean());
            totalQueries++;
            Assert.Equal(totalQueries, momo.QueryCallCount);
            time.Advance(DefaultMinInterval);
        }

        // Max cap reached even though the min interval has elapsed.
        var capped = await InvokeSyncAsync(controller, order1.Id);
        var cappedRoot = JsonRoot(capped);
        Assert.False(cappedRoot.GetProperty("syncAttempted").GetBoolean());
        Assert.True(cappedRoot.GetProperty("throttled").GetBoolean());
        Assert.True(cappedRoot.GetProperty("retryAfterMs").GetInt64() > 0);
        Assert.Equal(totalQueries, momo.QueryCallCount);

        // Per-order guard: order2 is not affected by order1's cap.
        var other = await InvokeSyncAsync(controller, order2.Id);
        Assert.True(JsonRoot(other).GetProperty("syncAttempted").GetBoolean());
        totalQueries++;
        Assert.Equal(totalQueries, momo.QueryCallCount);

        // order1 remains capped within the same window.
        var cappedAgain = await InvokeSyncAsync(controller, order1.Id);
        Assert.True(JsonRoot(cappedAgain).GetProperty("throttled").GetBoolean());
        Assert.Equal(totalQueries, momo.QueryCallCount);

        // A new window resets the per-order cap.
        time.Advance(DefaultWindow);
        var afterWindow = await InvokeSyncAsync(controller, order1.Id);
        var afterWindowRoot = JsonRoot(afterWindow);
        Assert.True(afterWindowRoot.GetProperty("syncAttempted").GetBoolean());
        Assert.False(afterWindowRoot.GetProperty("throttled").GetBoolean());
        totalQueries++;
        Assert.Equal(totalQueries, momo.QueryCallCount);
    }

    // ---------------------------------------------------------------------
    // 3. Ownership/result codes and endpoint contract (POST + CSRF + rate limit)
    // ---------------------------------------------------------------------

    [Fact]
    public async Task SyncPaymentStatus_AndPaymentStatus_EnforceOwnership_With403AndNoSideEffects()
    {
        using var env = await CreateEnvAsync();
        var owner = await CreateUserAsync(env, "pay010-owner@test.vn");
        var other = await CreateUserAsync(env, "pay010-other@test.vn");
        var order = await SeedOrderAsync(env, owner, PaymentMethod.MoMo, OrderStatus.Pending, PaymentStatus.Pending);
        await SeedTransactionAsync(env, order, $"TNV_{order.Id}_550001");
        var before = await SnapshotOrderAndPaymentAsync(env, order.Id);

        using var cache = new MemoryCache(new MemoryCacheOptions { SizeLimit = 256 });
        var momo = new FakeMoMoPaymentService
        {
            QueryResult = MoMoQueryPaymentResult.FromResponse(0, order.DiscountedTotal, 660050, "Successful.")
        };
        var controller = BuildCheckoutController(env, CreateHttp(other, cache), momo,
            Options.Create(new PaymentOptions()), new FakeTimeProvider(DateTimeOffset.Parse("2026-01-01T00:00:00Z")));

        var getResult = await controller.PaymentStatus(order.Id);
        var getObject = Assert.IsType<ObjectResult>(getResult);
        Assert.Equal(403, getObject.StatusCode);

        var syncResult = await InvokeSyncAsync(controller, order.Id);
        var syncObject = Assert.IsType<ObjectResult>(syncResult);
        Assert.Equal(403, syncObject.StatusCode);

        Assert.Equal(0, momo.QueryCallCount);
        Assert.Equal(before, await SnapshotOrderAndPaymentAsync(env, order.Id));

        // Missing order stays a JSON success:false result for both endpoints, no query.
        var missingGet = await controller.PaymentStatus(999_999);
        Assert.False(JsonRoot(missingGet).GetProperty("success").GetBoolean());
        var missingSync = await InvokeSyncAsync(controller, 999_999);
        Assert.False(JsonRoot(missingSync).GetProperty("success").GetBoolean());
        Assert.Equal(0, momo.QueryCallCount);
    }

    [Fact]
    public void SyncPaymentStatus_HasPostCsrfRateLimitContract_AndPaymentStatusHasPollRateLimit()
    {
        var syncMethod = typeof(CheckoutController).GetMethod(
            "SyncPaymentStatus",
            BindingFlags.Public | BindingFlags.Instance,
            binder: null,
            types: new[] { typeof(int) },
            modifiers: null);
        Assert.NotNull(syncMethod);
        Assert.NotNull(syncMethod!.GetCustomAttribute<HttpPostAttribute>());
        Assert.NotNull(syncMethod.GetCustomAttribute<ValidateAntiForgeryTokenAttribute>());
        var syncLimit = syncMethod.GetCustomAttribute<EnableRateLimitingAttribute>();
        Assert.NotNull(syncLimit);
        Assert.Equal("payment-sync", syncLimit!.PolicyName);

        var getMethod = typeof(CheckoutController).GetMethod("PaymentStatus", new[] { typeof(int) });
        Assert.NotNull(getMethod);
        Assert.NotNull(getMethod!.GetCustomAttribute<HttpGetAttribute>());
        var pollLimit = getMethod.GetCustomAttribute<EnableRateLimitingAttribute>();
        Assert.NotNull(pollLimit);
        Assert.Equal("payment-poll", pollLimit!.PolicyName);

        // GET must not be a POST action and Sync must not be a GET action.
        Assert.Null(syncMethod.GetCustomAttribute<HttpGetAttribute>());
        Assert.Null(getMethod.GetCustomAttribute<HttpPostAttribute>());
    }

    // ---------------------------------------------------------------------
    // 4. Legacy non-MoMo orders are unaffected by reconciliation bounds
    // ---------------------------------------------------------------------

    [Fact]
    public async Task LegacyNonMoMoOrders_AreReadOnlyAndNeverCallMoMoQuery()
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, "pay010-legacy@test.vn");
        var cod = await SeedOrderAsync(env, user, PaymentMethod.COD, OrderStatus.Pending, PaymentStatus.Unpaid);
        var bank = await SeedOrderAsync(env, user, PaymentMethod.BankTransfer, OrderStatus.Pending, PaymentStatus.Pending);
        var codBefore = await SnapshotOrderAndPaymentAsync(env, cod.Id);
        var bankBefore = await SnapshotOrderAndPaymentAsync(env, bank.Id);

        using var cache = new MemoryCache(new MemoryCacheOptions { SizeLimit = 256 });
        var momo = new FakeMoMoPaymentService
        {
            QueryResult = MoMoQueryPaymentResult.FromResponse(0, 450_000, 660060, "Successful.")
        };
        var controller = BuildCheckoutController(env, CreateHttp(user, cache), momo,
            Options.Create(new PaymentOptions()), new FakeTimeProvider(DateTimeOffset.Parse("2026-01-01T00:00:00Z")));

        foreach (var order in new[] { cod, bank })
        {
            var success = await controller.Success(order.Id);
            Assert.IsType<ViewResult>(success);
            var status = JsonRoot(await controller.PaymentStatus(order.Id));
            Assert.Equal("Pending", status.GetProperty("status").GetString());
            Assert.Equal(order.PaymentMethod.ToString(), status.GetProperty("paymentMethod").GetString());
            var sync = JsonRoot(await InvokeSyncAsync(controller, order.Id));
            Assert.True(sync.GetProperty("success").GetBoolean());
            Assert.False(sync.GetProperty("syncAttempted").GetBoolean());
            Assert.False(sync.GetProperty("throttled").GetBoolean());
        }

        Assert.Equal(0, momo.QueryCallCount);
        Assert.Equal(codBefore, await SnapshotOrderAndPaymentAsync(env, cod.Id));
        Assert.Equal(bankBefore, await SnapshotOrderAndPaymentAsync(env, bank.Id));
    }

    // ---------------------------------------------------------------------
    // 5. PaymentOptions expose bounded MoMo query defaults (clamped)
    // ---------------------------------------------------------------------

    [Fact]
    public void PaymentOptions_ExposeBoundedMoMoQueryDefaults_AndClampInvalidConfig()
    {
        var options = new PaymentOptions();
        var type = typeof(PaymentOptions);

        var minProp = type.GetProperty("MoMoQueryMinIntervalSeconds");
        var maxProp = type.GetProperty("MoMoQueryMaxPerWindow");
        var windowProp = type.GetProperty("MoMoQueryWindowMinutes");
        Assert.True(minProp is not null, "PaymentOptions must configure MoMoQueryMinIntervalSeconds.");
        Assert.True(maxProp is not null, "PaymentOptions must configure MoMoQueryMaxPerWindow.");
        Assert.True(windowProp is not null, "PaymentOptions must configure MoMoQueryWindowMinutes.");

        Assert.True((int)minProp!.GetValue(options)! >= 10,
            "Default MoMo query min interval must be at least 10 seconds.");
        Assert.InRange((int)maxProp!.GetValue(options)!, 1, 20);
        Assert.InRange((int)windowProp!.GetValue(options)!, 1, 60);

        var getMin = type.GetMethod("GetMoMoQueryMinInterval");
        var getMax = type.GetMethod("GetMoMoQueryMaxPerWindow");
        var getWindow = type.GetMethod("GetMoMoQueryWindow");
        Assert.NotNull(getMin);
        Assert.NotNull(getMax);
        Assert.NotNull(getWindow);

        var min = (TimeSpan)getMin!.Invoke(options, null)!;
        var window = (TimeSpan)getWindow!.Invoke(options, null)!;
        var max = (int)getMax!.Invoke(options, null)!;
        Assert.True(min >= TimeSpan.FromSeconds(10), $"Min interval must be >= 10s, got {min}.");
        Assert.True(window > TimeSpan.Zero, $"Window must be positive, got {window}.");
        Assert.True(max >= 1 && max <= 20, $"Max per window must be bounded 1..20, got {max}.");

        // Invalid configuration falls back to bounded defaults instead of disabling the guard.
        minProp.SetValue(options, -5);
        maxProp.SetValue(options, 0);
        windowProp.SetValue(options, -1);
        Assert.True((TimeSpan)getMin.Invoke(options, null)! >= TimeSpan.FromSeconds(10));
        Assert.True((int)getMax.Invoke(options, null)! >= 1);
        Assert.True((TimeSpan)getWindow.Invoke(options, null)! > TimeSpan.Zero);
    }

    // ---------------------------------------------------------------------
    // 6. Success page polling contract: read-only GET poll + bounded sync POST,
    //    in-flight guard, backoff 3s->5s->10s->30s, stop cap/terminal/error
    // ---------------------------------------------------------------------

    [Fact]
    public void SuccessView_PollingContract_HasInFlightGuardBackoffCapAndReadOnlyDefaultPoll()
    {
        var view = File.ReadAllText(ResolveRepoFile("TaiNgheVN.Web", "Views", "Checkout", "Success.cshtml"))
            .Replace("\r\n", "\n");
        var script = ExtractBetween(view, "<script nonce=", "</script>");

        // Read-only GET is the default poll; explicit bounded sync is a POST with CSRF.
        Assert.Contains("const statusUrl = '@Url.Action(\"PaymentStatus\", \"Checkout\")?orderId=' + orderId;", script);
        Assert.Contains("const syncUrl = '@Url.Action(\"SyncPaymentStatus\", \"Checkout\")?orderId=' + orderId;", script);
        Assert.Contains("fetch(statusUrl", script);
        Assert.Contains("fetch(syncUrl", script);
        Assert.Contains("method: 'POST'", script);
        Assert.Contains("RequestVerificationToken", script);
        Assert.Contains("X-Requested-With", script);

        // In-flight guard prevents overlapping interval/focus/manual requests.
        var checkStatus = ExtractBetween(script, "async function checkStatus(", "if (btnCheck)");
        Assert.Contains("if (inFlight) return;", checkStatus);
        Assert.Contains("inFlight = true;", checkStatus);
        Assert.Contains("finally", checkStatus);
        Assert.Contains("inFlight = false;", checkStatus);
        Assert.Contains("if (stopped) return;", checkStatus);
        Assert.Contains("res.ok", checkStatus);
        Assert.Contains("data.success", checkStatus);
        Assert.Contains("data.status === 'Cancelled'", checkStatus);
        Assert.Contains("data.paymentStatus === 'Refunded'", checkStatus);
        Assert.Contains("data.paymentStatus === 'Paid' || data.isPaid === true", checkStatus);
        Assert.Contains("markCancelled(data)", checkStatus);
        Assert.Contains("markRefunded(data)", checkStatus);
        Assert.Contains("markPaid(data)", checkStatus);
        Assert.Contains("markUnpaid(data)", checkStatus);
        Assert.Contains("stopAutoPolling()", checkStatus);

        // No unlimited setInterval: recursive setTimeout with exponential backoff and a hard cap.
        Assert.DoesNotContain("setInterval", script);
        Assert.Contains("setTimeout", script);
        Assert.Contains("3000", script);
        Assert.Contains("5000", script);
        Assert.Contains("10000", script);
        Assert.Contains("30000", script);
        Assert.Contains("pollBackoffMs", script);
        Assert.Contains("pollMaxDurationMs", script);
        Assert.Contains("5 * 60 * 1000", script);
        Assert.Contains("Date.now() - pollStartedAt >= pollMaxDurationMs", script);
        Assert.Contains("stopAutoPolling", script);
        Assert.Contains("clearTimeout(timer)", script);

        // Terminal states stop polling and manual click can resume after auto stop.
        var stopPolling = ExtractBetween(script, "function stopPolling()", "function stopAutoPolling()");
        Assert.Contains("stopped = true", stopPolling);
        Assert.Contains("clearTimeout(timer)", stopPolling);
        var markPaid = ExtractBetween(script, "function markPaid(", "function markCancelled(");
        Assert.Contains("stopPolling();", markPaid);
        var markUnpaid = ExtractBetween(script, "function markUnpaid(", "async function checkStatus(");
        Assert.Contains("stopPolling();", markUnpaid);
        Assert.Contains("window.addEventListener('focus', checkStatus)", script);
        Assert.Contains("visibilitychange", script);
        Assert.Contains("document.hidden", script);
        Assert.Contains("btnCheck.addEventListener('click', checkStatus)", script);
    }
}

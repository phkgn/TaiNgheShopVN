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
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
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
/// Regression tests for ISSUE-PAYMENT-003: MoMo transactions must be persisted per order
/// (PaymentTransactions) instead of a single Session/static slot, retries must reuse or explicitly
/// supersede the old transaction, callbacks/IPN/Return/Query must resolve the persisted transaction
/// by providerOrderId, and late duplicate payments must be recorded + warned instead of silently
/// acknowledged while overwriting payment state.
/// </summary>
public class AuditFix_ISSUE_PAYMENT_003_Tests
{
    private const string PreviousMigration = "20261217150433_AddOrderPaymentState";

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
        public string? LastCreatedOrderId { get; private set; }
        public string? LastCreatedRequestId { get; private set; }
        public MoMoQueryPaymentResult QueryResult { get; set; } =
            MoMoQueryPaymentResult.FromResponse(1000, 0, 0, "Giao dịch đang chờ người dùng xác nhận.");
        public string? LastQueryOrderId { get; private set; }

        public Task<MoMoCreatePaymentResult> CreatePaymentAsync(
            Order order,
            string redirectUrl,
            string ipnUrl,
            CancellationToken cancellationToken = default)
        {
            CreateCallCount++;
            var seq = CreateCallCount;
            var momoOrderId = $"TNV_{order.Id}_{800000 + seq}";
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

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Entries.Add((logLevel, formatter(state, exception)));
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

    private static async Task<AppUser> CreateUserAsync(TestEnv env, string email)
    {
        var userManager = env.Services.GetRequiredService<UserManager<AppUser>>();
        var user = new AppUser
        {
            UserName = email,
            Email = email,
            FullName = "Payment 003 User",
            EmailConfirmed = true
        };
        var result = await userManager.CreateAsync(user, "Test@123");
        Assert.True(result.Succeeded, string.Join("; ", result.Errors.Select(e => e.Description)));
        return user;
    }

    private static CheckoutController BuildCheckoutController(
        TestEnv env,
        AppUser user,
        DefaultHttpContext http,
        IMoMoPaymentService momo,
        ILogger<CheckoutController>? logger = null)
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
            momo,
            // MoMo flow tests exercise configured MoMo credentials; unconfigured MoMo is now
            // rejected before order creation (ISSUE-PAYMENT-008).
            Options.Create(new MoMoOptions
            {
                PartnerCode = "MOMOTEST",
                AccessKey = "test-access-key",
                SecretKey = "test-secret-key"
            }),
            new StockService(env.Db),
            logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<CheckoutController>.Instance,
            new FakeWebHostEnvironment("Development"),
            Options.Create(new VietQrOptions()));
        var ctx = new ControllerContext { HttpContext = http };
        controller.ControllerContext = ctx;
        controller.TempData = new TempDataDictionary(http, new DummyTempDataProvider());
        controller.Url = new TestUrlHelper(new ActionContext { HttpContext = http, RouteData = new RouteData() });
        return controller;
    }

    private static async Task<Order> PlaceMoMoOrderAsync(TestEnv env, AppUser user, DefaultHttpContext http, FakeMoMoPaymentService momo)
    {
        var product = new Product { Name = "MoMo003 Headphone", Price = 450_000, Stock = 20 };
        env.Db.Products.Add(product);
        await env.Db.SaveChangesAsync();
        env.Cart.Items.Add(new CartItem
        {
            ProductId = product.Id,
            ProductName = product.Name,
            UnitPrice = product.Price,
            Quantity = 1,
            VariantId = 0
        });

        var controller = BuildCheckoutController(env, user, http, momo);
        var vm = new CheckoutViewModel
        {
            ShippingName = "Payment 003 User",
            ShippingProvince = "Thành phố Hồ Chí Minh",
            ShippingDistrict = "Quận Tân Phú",
            ShippingAddress = "123 MoMo Street",
            ShippingPhone = "0901234567",
            PaymentMethod = PaymentMethod.MoMo,
            SaveAddress = false
        };
        var result = await controller.PlaceOrder(vm);
        Assert.IsType<RedirectToActionResult>(result);

        env.Db.ChangeTracker.Clear();
        var order = await env.Db.Orders.AsNoTracking().SingleAsync(o => o.UserId == user.Id);
        return order;
    }

    private sealed record TxRow(
        long Id,
        int OrderId,
        string Provider,
        string ProviderOrderId,
        string? RequestId,
        long Amount,
        string Status,
        string? TransId,
        string? PayUrl,
        string? QrCodeUrl,
        string? DeepLink,
        long? ResultCode,
        string? Note,
        string CreatedAt,
        string? CompletedAt);

    private static async Task<List<TxRow>> ReadTransactionsAsync(TestEnv env, int orderId)
    {
        var rows = new List<TxRow>();
        await using var cmd = env.Connection.CreateCommand();
        cmd.CommandText = """
            SELECT "Id","OrderId","Provider","ProviderOrderId","RequestId","Amount","Status","TransId",
                   "PayUrl","QrCodeUrl","DeepLink","ResultCode","Note","CreatedAt","CompletedAt"
            FROM "PaymentTransactions"
            WHERE "OrderId" = $oid
            ORDER BY "Id";
            """;
        cmd.Parameters.AddWithValue("$oid", orderId);
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add(new TxRow(
                reader.GetInt64(0),
                reader.GetInt32(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.GetInt64(5),
                reader.GetString(6),
                reader.IsDBNull(7) ? null : reader.GetString(7),
                reader.IsDBNull(8) ? null : reader.GetString(8),
                reader.IsDBNull(9) ? null : reader.GetString(9),
                reader.IsDBNull(10) ? null : reader.GetString(10),
                reader.IsDBNull(11) ? null : reader.GetInt64(11),
                reader.IsDBNull(12) ? null : reader.GetString(12),
                reader.GetString(13),
                reader.IsDBNull(14) ? null : reader.GetString(14)));
        }
        return rows;
    }

    private static async Task BackdateTransactionsAsync(TestEnv env, int orderId, DateTime createdAtUtc)
    {
        await using var cmd = env.Connection.CreateCommand();
        cmd.CommandText = "UPDATE \"PaymentTransactions\" SET \"CreatedAt\" = $c WHERE \"OrderId\" = $oid;";
        cmd.Parameters.AddWithValue("$c", createdAtUtc);
        cmd.Parameters.AddWithValue("$oid", orderId);
        await cmd.ExecuteNonQueryAsync();
        env.Db.ChangeTracker.Clear();
    }

    private static async Task<Order> ReloadOrderAsync(TestEnv env, int orderId)
    {
        env.Db.ChangeTracker.Clear();
        return await env.Db.Orders.AsNoTracking().SingleAsync(o => o.Id == orderId);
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

    // ---------------------------------------------------------------------
    // 1. Creating a MoMo payment persists a PaymentTransaction row
    // ---------------------------------------------------------------------

    [Fact]
    public async Task PlaceOrderMoMo_PersistsPendingTransaction_WithProviderOrderIdRequestIdAndPayInfo()
    {
        using var env = CreateEnv();
        var user = await CreateUserAsync(env, "p3-create@pay003.test");
        var http = CreateHttp(user);
        var momo = new FakeMoMoPaymentService();

        var order = await PlaceMoMoOrderAsync(env, user, http, momo);

        Assert.Equal(1, momo.CreateCallCount);
        var txs = await ReadTransactionsAsync(env, order.Id);
        Assert.Single(txs);
        var tx = txs[0];
        Assert.Equal(order.Id, tx.OrderId);
        Assert.Equal("MoMo", tx.Provider);
        Assert.Equal(momo.LastCreatedOrderId, tx.ProviderOrderId);
        Assert.Equal(momo.LastCreatedRequestId, tx.RequestId);
        Assert.Equal(order.DiscountedTotal, tx.Amount);
        Assert.Equal("Pending", tx.Status);
        Assert.Null(tx.TransId);
        Assert.False(string.IsNullOrWhiteSpace(tx.PayUrl));
        Assert.False(string.IsNullOrWhiteSpace(tx.QrCodeUrl));
        Assert.False(string.IsNullOrWhiteSpace(tx.DeepLink));
        Assert.Null(tx.CompletedAt);

        Assert.Equal(tx.ProviderOrderId, order.ProviderOrderId);
        Assert.Equal("Pending", order.PaymentStatus.ToString());
        Assert.Equal(OrderStatus.Pending, order.Status);
    }

    // ---------------------------------------------------------------------
    // 2. Second create/pay request reuses existing valid pending transaction
    // ---------------------------------------------------------------------

    [Fact]
    public async Task SecondPayRequest_WithinValidity_ReusesPendingTransaction_WithoutNewGatewayCall()
    {
        using var env = CreateEnv();
        var user = await CreateUserAsync(env, "p3-reuse@pay003.test");
        var http = CreateHttp(user);
        var momo = new FakeMoMoPaymentService();
        var order = await PlaceMoMoOrderAsync(env, user, http, momo);
        var original = Assert.Single(await ReadTransactionsAsync(env, order.Id));

        var controller = BuildCheckoutController(env, user, http, momo);
        var payResult = await controller.PayWithMoMo(order.Id);
        Assert.IsType<RedirectToActionResult>(payResult);

        Assert.Equal(1, momo.CreateCallCount);
        var afterPay = Assert.Single(await ReadTransactionsAsync(env, order.Id));
        Assert.Equal(original.Id, afterPay.Id);
        Assert.Equal(original.ProviderOrderId, afterPay.ProviderOrderId);
        Assert.Equal(original.PayUrl, afterPay.PayUrl);
        Assert.Equal(original.QrCodeUrl, afterPay.QrCodeUrl);
        Assert.Equal("Pending", afterPay.Status);

        // A third pay request must also reuse the same persisted transaction and PayUrl
        // (the legacy CreatePayment JSON endpoint was removed by ISSUE-PAYMENT-011).
        var secondPay = await controller.PayWithMoMo(order.Id);
        Assert.IsType<RedirectToActionResult>(secondPay);
        Assert.Equal(1, momo.CreateCallCount);
        var afterSecondPay = Assert.Single(await ReadTransactionsAsync(env, order.Id));
        Assert.Equal(original.Id, afterSecondPay.Id);
        Assert.Equal(original.ProviderOrderId, afterSecondPay.ProviderOrderId);
        Assert.Equal(original.PayUrl, afterSecondPay.PayUrl);
        Assert.Equal(original.QrCodeUrl, afterSecondPay.QrCodeUrl);
        Assert.Equal("Pending", afterSecondPay.Status);

        Assert.Null(typeof(CheckoutController).GetMethod(
            "CreatePayment",
            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic
            | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Static));

        var reloaded = await ReloadOrderAsync(env, order.Id);
        Assert.Equal(original.ProviderOrderId, reloaded.ProviderOrderId);
    }

    // ---------------------------------------------------------------------
    // 3. Expired pending transaction is explicitly superseded, never lost
    // ---------------------------------------------------------------------

    [Fact]
    public async Task ExpiredPending_SecondPayRequest_SupersedesOldAndCreatesNew_PreservingOldReference()
    {
        using var env = CreateEnv();
        var user = await CreateUserAsync(env, "p3-supersede@pay003.test");
        var http = CreateHttp(user);
        var momo = new FakeMoMoPaymentService();
        var order = await PlaceMoMoOrderAsync(env, user, http, momo);
        var oldTx = Assert.Single(await ReadTransactionsAsync(env, order.Id));

        await BackdateTransactionsAsync(env, order.Id, DateTime.UtcNow.AddMinutes(-30));

        var controller = BuildCheckoutController(env, user, http, momo);
        var result = await controller.PayWithMoMo(order.Id);
        Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal(2, momo.CreateCallCount);

        var txs = await ReadTransactionsAsync(env, order.Id);
        Assert.Equal(2, txs.Count);

        var superseded = txs.Single(t => t.Id == oldTx.Id);
        Assert.Equal("Superseded", superseded.Status);
        Assert.Equal(oldTx.ProviderOrderId, superseded.ProviderOrderId);
        Assert.Equal(oldTx.PayUrl, superseded.PayUrl);
        Assert.False(string.IsNullOrWhiteSpace(superseded.CompletedAt));

        var active = txs.Single(t => t.Status == "Pending");
        Assert.NotEqual(oldTx.Id, active.Id);
        Assert.NotEqual(oldTx.ProviderOrderId, active.ProviderOrderId);
        Assert.False(string.IsNullOrWhiteSpace(active.PayUrl));
        Assert.Equal(order.DiscountedTotal, active.Amount);

        var reloaded = await ReloadOrderAsync(env, order.Id);
        Assert.Equal(active.ProviderOrderId, reloaded.ProviderOrderId);
        Assert.Equal(OrderStatus.Pending, reloaded.Status);
    }

    // ---------------------------------------------------------------------
    // 4. Old (superseded) transaction callback is still resolvable while order Pending
    // ---------------------------------------------------------------------

    [Fact]
    public async Task OldSupersededTransaction_PaidWhileOrderPending_ResolvesTransactionAndConfirmsConsistently()
    {
        using var env = CreateEnv();
        var user = await CreateUserAsync(env, "p3-oldcb@pay003.test");
        var http = CreateHttp(user);
        var momo = new FakeMoMoPaymentService();
        var order = await PlaceMoMoOrderAsync(env, user, http, momo);
        var oldTx = Assert.Single(await ReadTransactionsAsync(env, order.Id));
        await BackdateTransactionsAsync(env, order.Id, DateTime.UtcNow.AddMinutes(-30));

        var controller = BuildCheckoutController(env, user, http, momo);
        await controller.PayWithMoMo(order.Id);
        var txs = await ReadTransactionsAsync(env, order.Id);
        var current = txs.Single(t => t.Status == "Pending");
        Assert.NotEqual(oldTx.ProviderOrderId, current.ProviderOrderId);

        // The old QR still gets paid after being superseded. It must resolve by persisted
        // providerOrderId, confirm the still-pending order once, and not leave another QR active.
        var oldPayload = BuildPayload(oldTx.ProviderOrderId, order.DiscountedTotal, 770001);
        var ipn = await controller.MoMoIpn(oldPayload);
        Assert.IsType<NoContentResult>(ipn);

        var after = await ReloadOrderAsync(env, order.Id);
        Assert.Equal(OrderStatus.Confirmed, after.Status);
        Assert.Equal("Paid", after.PaymentStatus.ToString());
        Assert.Equal("770001", after.ProviderTransactionId);
        Assert.Equal(order.DiscountedTotal, after.PaidAmount);
        Assert.False(after.PaidAtUtc is null);
        Assert.Equal(oldTx.ProviderOrderId, after.ProviderOrderId);

        var afterTxs = await ReadTransactionsAsync(env, order.Id);
        var paidOld = afterTxs.Single(t => t.Id == oldTx.Id);
        Assert.Equal("Paid", paidOld.Status);
        Assert.Equal("770001", paidOld.TransId);
        Assert.False(string.IsNullOrWhiteSpace(paidOld.CompletedAt));
        var other = afterTxs.Single(t => t.Id == current.Id);
        Assert.Equal("Superseded", other.Status);

        var logs = await env.Db.OrderLogs.AsNoTracking().Where(l => l.OrderId == order.Id).OrderBy(l => l.Id).ToListAsync();
        Assert.Equal(2, logs.Count);
        var initialLog = Assert.Single(logs, l => l.OldStatus is null && l.NewStatus == OrderStatus.Pending);
        Assert.Equal("Đơn hàng được tạo.", initialLog.Note);
        var paymentLog = Assert.Single(logs, l => l.OldStatus == OrderStatus.Pending && l.NewStatus == OrderStatus.Confirmed);
        Assert.Contains("770001", paymentLog.Note ?? "");
        Assert.NotEqual(initialLog.Id, paymentLog.Id);
    }

    // ---------------------------------------------------------------------
    // 5. IPN1 success then IPN2 different transId persists duplicate + warning, no overwrite
    // ---------------------------------------------------------------------

    [Fact]
    public async Task Ipn2_DifferentTransIdForAlreadyPaidOrder_PersistsDuplicateRecordWarningLogAndKeepsPaidState()
    {
        using var env = CreateEnv();
        var user = await CreateUserAsync(env, "p3-dup@pay003.test");
        var http = CreateHttp(user);
        var momo = new FakeMoMoPaymentService();
        var order = await PlaceMoMoOrderAsync(env, user, http, momo);
        var firstTx = Assert.Single(await ReadTransactionsAsync(env, order.Id));
        await BackdateTransactionsAsync(env, order.Id, DateTime.UtcNow.AddMinutes(-30));

        var controller = BuildCheckoutController(env, user, http, momo);
        await controller.PayWithMoMo(order.Id);
        var txs = await ReadTransactionsAsync(env, order.Id);
        var secondTx = txs.Single(t => t.Status == "Pending");
        Assert.NotEqual(firstTx.ProviderOrderId, secondTx.ProviderOrderId);

        // Payment #1 on the current transaction.
        var ipn1 = await controller.MoMoIpn(BuildPayload(secondTx.ProviderOrderId, order.DiscountedTotal, 880001));
        Assert.IsType<NoContentResult>(ipn1);
        var paidOnce = await ReloadOrderAsync(env, order.Id);
        Assert.Equal("Paid", paidOnce.PaymentStatus.ToString());
        Assert.Equal("880001", paidOnce.ProviderTransactionId);
        var paidAt = paidOnce.PaidAtUtc;
        Assert.NotNull(paidAt);

        // Payment #2 on the old QR with a different transId must NOT be silently dropped and
        // must NOT overwrite the paid order, but must be persisted as a duplicate record + warning.
        var logger = new CapturingLogger<CheckoutController>();
        var controller2 = BuildCheckoutController(env, user, http, momo, logger);
        var ipn2 = await controller2.MoMoIpn(BuildPayload(firstTx.ProviderOrderId, order.DiscountedTotal, 880002));
        Assert.IsType<NoContentResult>(ipn2);

        var afterPaid = await ReloadOrderAsync(env, order.Id);
        Assert.Equal("Paid", afterPaid.PaymentStatus.ToString());
        Assert.Equal(OrderStatus.Confirmed, afterPaid.Status);
        Assert.Equal("880001", afterPaid.ProviderTransactionId);
        Assert.Equal(paidAt, afterPaid.PaidAtUtc);
        Assert.Equal(paidOnce.PaidAmount, afterPaid.PaidAmount);

        var finalTxs = await ReadTransactionsAsync(env, order.Id);
        var duplicate = finalTxs.Single(t => t.Id == firstTx.Id);
        Assert.Equal("Duplicate", duplicate.Status);
        Assert.Equal("880002", duplicate.TransId);
        Assert.Equal(order.DiscountedTotal, duplicate.Amount);
        Assert.False(string.IsNullOrWhiteSpace(duplicate.CompletedAt));
        var paidTx = finalTxs.Single(t => t.Id == secondTx.Id);
        Assert.Equal("Paid", paidTx.Status);
        Assert.Equal("880001", paidTx.TransId);

        var logs = await env.Db.OrderLogs.AsNoTracking().Where(l => l.OrderId == order.Id).OrderBy(l => l.Id).ToListAsync();
        Assert.Equal(3, logs.Count);
        var initialLog = Assert.Single(logs, l => l.OldStatus is null && l.NewStatus == OrderStatus.Pending);
        Assert.Equal("Đơn hàng được tạo.", initialLog.Note);
        var confirmLog = Assert.Single(logs, l => l.OldStatus == OrderStatus.Pending && l.NewStatus == OrderStatus.Confirmed);
        Assert.Contains("880001", confirmLog.Note ?? "");
        var dupLog = logs.Last();
        Assert.NotEqual(confirmLog.Id, dupLog.Id);
        Assert.Contains("880002", dupLog.Note ?? "");
        Assert.Contains("đã thanh toán", dupLog.Note ?? "", StringComparison.OrdinalIgnoreCase);
        Assert.Contains("hoàn tiền", dupLog.Note ?? "", StringComparison.OrdinalIgnoreCase);
        Assert.True(logger.Entries.Any(e => e.Level == LogLevel.Warning
            && e.Message.Contains("880002", StringComparison.Ordinal)
            && e.Message.Contains("duplicate", StringComparison.OrdinalIgnoreCase)),
            "Late duplicate MoMo payment must emit a warning log for reconciliation.");

        // Replaying the duplicate IPN with the same transId must be idempotent.
        var replay = await controller2.MoMoIpn(BuildPayload(firstTx.ProviderOrderId, order.DiscountedTotal, 880002));
        Assert.IsType<NoContentResult>(replay);
        var logsAfterReplay = await env.Db.OrderLogs.AsNoTracking().Where(l => l.OrderId == order.Id).ToListAsync();
        Assert.Equal(3, logsAfterReplay.Count);
        Assert.Single(logsAfterReplay, l => l.OldStatus is null && l.NewStatus == OrderStatus.Pending);
        Assert.Single(logsAfterReplay, l => l.OldStatus == OrderStatus.Pending && l.NewStatus == OrderStatus.Confirmed);
        Assert.Single(logsAfterReplay, l => l.Note != null && l.Note.Contains("880002"));
        var dupAfterReplay = (await ReadTransactionsAsync(env, order.Id)).Single(t => t.Id == firstTx.Id);
        Assert.Equal("Duplicate", dupAfterReplay.Status);
        Assert.Equal(duplicate.CompletedAt, dupAfterReplay.CompletedAt);
    }

    // ---------------------------------------------------------------------
    // 6. Replaying the same successful transId is idempotent
    // ---------------------------------------------------------------------

    [Fact]
    public async Task ReplaySameTransId_IsIdempotent_NoExtraLogOrPaymentMutation()
    {
        using var env = CreateEnv();
        var user = await CreateUserAsync(env, "p3-replay@pay003.test");
        var http = CreateHttp(user);
        var momo = new FakeMoMoPaymentService();
        var order = await PlaceMoMoOrderAsync(env, user, http, momo);
        var tx = Assert.Single(await ReadTransactionsAsync(env, order.Id));

        var controller = BuildCheckoutController(env, user, http, momo);
        var payload = BuildPayload(tx.ProviderOrderId, order.DiscountedTotal, 990001);

        Assert.IsType<NoContentResult>(await controller.MoMoIpn(payload));
        var first = await ReloadOrderAsync(env, order.Id);
        var firstTx = Assert.Single(await ReadTransactionsAsync(env, order.Id));
        Assert.Equal("Paid", firstTx.Status);
        Assert.Equal("990001", firstTx.TransId);

        Assert.IsType<NoContentResult>(await controller.MoMoIpn(payload));

        var second = await ReloadOrderAsync(env, order.Id);
        Assert.Equal(first.PaidAtUtc, second.PaidAtUtc);
        Assert.Equal(first.ProviderTransactionId, second.ProviderTransactionId);
        Assert.Equal(first.PaidAmount, second.PaidAmount);
        var secondTx = Assert.Single(await ReadTransactionsAsync(env, order.Id));
        Assert.Equal("Paid", secondTx.Status);
        Assert.Equal(firstTx.CompletedAt, secondTx.CompletedAt);
        Assert.Equal(firstTx.Note, secondTx.Note);
        var logs = await env.Db.OrderLogs.AsNoTracking().Where(l => l.OrderId == order.Id).OrderBy(l => l.Id).ToListAsync();
        Assert.Equal(2, logs.Count);
        var initialLog = Assert.Single(logs, l => l.OldStatus is null && l.NewStatus == OrderStatus.Pending);
        Assert.Equal("Đơn hàng được tạo.", initialLog.Note);
        var confirmLog = Assert.Single(logs, l => l.OldStatus == OrderStatus.Pending && l.NewStatus == OrderStatus.Confirmed);
        Assert.Contains("990001", confirmLog.Note ?? "");
        Assert.NotEqual(initialLog.Id, confirmLog.Id);
    }

    // ---------------------------------------------------------------------
    // 7. Legacy Session state is not the source of truth once a persisted tx exists
    // ---------------------------------------------------------------------

    [Fact]
    public async Task StaleSessionMoMoState_IsIgnored_WhenPersistedTransactionExists()
    {
        using var env = CreateEnv();
        var user = await CreateUserAsync(env, "p3-session@pay003.test");
        var http = CreateHttp(user);
        var momo = new FakeMoMoPaymentService();
        var order = await PlaceMoMoOrderAsync(env, user, http, momo);
        var tx = Assert.Single(await ReadTransactionsAsync(env, order.Id));

        // Put a conflicting legacy session reference in the browser session.
        http.Session.SetString($"MoMoPay_{order.Id}", JsonSerializer.Serialize(new
        {
            PayUrl = "https://evil.example/old",
            QrCodeUrl = "",
            Deeplink = "",
            MoMoOrderId = $"TNV_{order.Id}_444444"
        }));

        var controller = BuildCheckoutController(env, user, http, momo);
        var result = await controller.SyncPaymentStatus(order.Id);
        Assert.IsType<JsonResult>(result);

        Assert.Equal(tx.ProviderOrderId, momo.LastQueryOrderId);
        Assert.NotEqual($"TNV_{order.Id}_444444", momo.LastQueryOrderId);
    }

    // ---------------------------------------------------------------------
    // 8. Query uses persisted transaction id and confirms + marks transaction Paid
    // ---------------------------------------------------------------------

    [Fact]
    public async Task PaymentStatusQuery_MatchesPersistedTransaction_AndPersistsPaidTransaction()
    {
        using var env = CreateEnv();
        var user = await CreateUserAsync(env, "p3-query@pay003.test");
        var http = CreateHttp(user);
        var momo = new FakeMoMoPaymentService();
        var order = await PlaceMoMoOrderAsync(env, user, http, momo);
        var tx = Assert.Single(await ReadTransactionsAsync(env, order.Id));

        momo.QueryResult = MoMoQueryPaymentResult.FromResponse(0, order.DiscountedTotal, 660001, "Successful");
        // Use a fresh HTTP session to prove query resolution does not depend on Session state.
        var freshHttp = CreateHttp(user);
        var controller = BuildCheckoutController(env, user, freshHttp, momo);

        var result = await controller.SyncPaymentStatus(order.Id);
        Assert.IsType<JsonResult>(result);
        Assert.Equal(tx.ProviderOrderId, momo.LastQueryOrderId);

        var reloaded = await ReloadOrderAsync(env, order.Id);
        Assert.Equal(OrderStatus.Confirmed, reloaded.Status);
        Assert.Equal("Paid", reloaded.PaymentStatus.ToString());
        Assert.Equal("660001", reloaded.ProviderTransactionId);
        Assert.Equal(order.DiscountedTotal, reloaded.PaidAmount);
        Assert.False(reloaded.PaidAtUtc is null);

        var afterTx = Assert.Single(await ReadTransactionsAsync(env, order.Id));
        Assert.Equal("Paid", afterTx.Status);
        Assert.Equal("660001", afterTx.TransId);
        Assert.False(string.IsNullOrWhiteSpace(afterTx.CompletedAt));
    }

    // ---------------------------------------------------------------------
    // 9. Amount mismatch is rejected (Query and IPN)
    // ---------------------------------------------------------------------

    [Fact]
    public async Task QueryAmountMismatch_IsRejected_WithoutConfirmingOrMarkingTransactionPaid()
    {
        using var env = CreateEnv();
        var user = await CreateUserAsync(env, "p3-qamt@pay003.test");
        var http = CreateHttp(user);
        var momo = new FakeMoMoPaymentService();
        var order = await PlaceMoMoOrderAsync(env, user, http, momo);
        var tx = Assert.Single(await ReadTransactionsAsync(env, order.Id));

        momo.QueryResult = MoMoQueryPaymentResult.FromResponse(0, order.DiscountedTotal - 1, 660002, "Successful");
        var controller = BuildCheckoutController(env, user, CreateHttp(user), momo);
        var result = await controller.SyncPaymentStatus(order.Id);
        Assert.IsType<JsonResult>(result);

        var reloaded = await ReloadOrderAsync(env, order.Id);
        Assert.Equal(OrderStatus.Pending, reloaded.Status);
        Assert.Equal("Pending", reloaded.PaymentStatus.ToString());
        Assert.Null(reloaded.ProviderTransactionId);

        var afterTx = Assert.Single(await ReadTransactionsAsync(env, order.Id));
        Assert.Equal(tx.ProviderOrderId, afterTx.ProviderOrderId);
        Assert.Equal("Pending", afterTx.Status);
        Assert.Null(afterTx.TransId);
    }

    [Fact]
    public async Task IpnAmountMismatch_IsRejected_WithoutConfirmingOrMarkingTransactionPaid()
    {
        using var env = CreateEnv();
        var user = await CreateUserAsync(env, "p3-iamt@pay003.test");
        var http = CreateHttp(user);
        var momo = new FakeMoMoPaymentService();
        var order = await PlaceMoMoOrderAsync(env, user, http, momo);
        var tx = Assert.Single(await ReadTransactionsAsync(env, order.Id));

        var controller = BuildCheckoutController(env, user, http, momo);
        var result = await controller.MoMoIpn(BuildPayload(tx.ProviderOrderId, order.DiscountedTotal - 1, 660003));
        Assert.IsType<BadRequestObjectResult>(result);

        var reloaded = await ReloadOrderAsync(env, order.Id);
        Assert.Equal(OrderStatus.Pending, reloaded.Status);
        Assert.Equal("Pending", reloaded.PaymentStatus.ToString());
        Assert.Null(reloaded.ProviderTransactionId);

        var afterTx = Assert.Single(await ReadTransactionsAsync(env, order.Id));
        Assert.Equal("Pending", afterTx.Status);
        Assert.Null(afterTx.TransId);
        var logs = await env.Db.OrderLogs.AsNoTracking().Where(l => l.OrderId == order.Id).ToListAsync();
        var initialLog = Assert.Single(logs);
        Assert.Null(initialLog.OldStatus);
        Assert.Equal(OrderStatus.Pending, initialLog.NewStatus);
        Assert.Equal("Đơn hàng được tạo.", initialLog.Note);
        Assert.DoesNotContain(logs, l => l.PerformedBy.Contains("MoMo", StringComparison.OrdinalIgnoreCase)
            || (l.Note ?? "").Contains("660003"));
    }

    // ---------------------------------------------------------------------
    // 10. MoMoReturn must not flash "success" for a duplicate late payment
    // ---------------------------------------------------------------------

    [Fact]
    public async Task MoMoReturn_LateDuplicatePayment_DoesNotShowFalseSuccess_AndRecordsDuplicate()
    {
        using var env = CreateEnv();
        var user = await CreateUserAsync(env, "p3-return-dup@pay003.test");
        var http = CreateHttp(user);
        var momo = new FakeMoMoPaymentService();
        var order = await PlaceMoMoOrderAsync(env, user, http, momo);
        var tx = Assert.Single(await ReadTransactionsAsync(env, order.Id));

        var controller = BuildCheckoutController(env, user, http, momo);
        Assert.IsType<NoContentResult>(
            await controller.MoMoIpn(BuildPayload(tx.ProviderOrderId, order.DiscountedTotal, 550001)));
        var paidOrder = await ReloadOrderAsync(env, order.Id);
        Assert.Equal("Paid", paidOrder.PaymentStatus.ToString());

        // Return callback for another valid transaction on the already-paid order.
        var otherProviderOrderId = $"TNV_{order.Id}_777777";
        var returnResult = await controller.MoMoReturn(BuildPayload(otherProviderOrderId, order.DiscountedTotal, 550002));
        Assert.IsType<RedirectToActionResult>(returnResult);

        Assert.Null(controller.TempData["Success"]);
        var error = controller.TempData["Error"] as string;
        Assert.False(string.IsNullOrWhiteSpace(error), "Duplicate late payment on Return must not flash success.");
        Assert.Contains("đã thanh toán", error!, StringComparison.OrdinalIgnoreCase);

        var reloaded = await ReloadOrderAsync(env, order.Id);
        Assert.Equal("Paid", reloaded.PaymentStatus.ToString());
        Assert.Equal("550001", reloaded.ProviderTransactionId);

        var txs = await ReadTransactionsAsync(env, order.Id);
        Assert.Equal(2, txs.Count);
        var duplicate = txs.Single(t => t.ProviderOrderId == otherProviderOrderId);
        Assert.Equal("Duplicate", duplicate.Status);
        Assert.Equal("550002", duplicate.TransId);
    }

    // ---------------------------------------------------------------------
    // 11. Migration: fresh + upgrade backfill + Down + re-Up
    // ---------------------------------------------------------------------

    [Fact]
    public async Task Migration_FreshDatabase_CreatesPaymentTransactionsTableAndUniqueProviderOrderIdIndex()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"tainghevn-pay003-fresh-{Guid.NewGuid():N}.db");
        try
        {
            var options = new DbContextOptionsBuilder<AppDbContext>()
                .UseSqlite($"Data Source={dbPath};Default Timeout=30")
                .Options;
            await using var db = new AppDbContext(options);
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync();

            await using var conn = new SqliteConnection($"Data Source={dbPath}");
            await conn.OpenAsync();
            Assert.True(await TableExistsAsync(conn, "PaymentTransactions"));
            var indexSql = await GetIndexSqlAsync(conn, "PaymentTransactions", "IX_PaymentTransactions_ProviderOrderId");
            Assert.False(string.IsNullOrWhiteSpace(indexSql));
            Assert.Contains("UNIQUE", indexSql!, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(dbPath)) File.Delete(dbPath);
        }
    }

    [Fact]
    public async Task Migration_BackfillsLegacyMoMoTransactions_AndDownReUpIsSafe()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"tainghevn-pay003-mig-{Guid.NewGuid():N}.db");
        try
        {
            var options = new DbContextOptionsBuilder<AppDbContext>()
                .UseSqlite($"Data Source={dbPath};Default Timeout=30")
                .Options;
            await using var db = new AppDbContext(options);
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync(PreviousMigration);

            long paidMomoId, pendingMomoWithRefId, pendingMomoNoRefId, codId;
            var baseDate = new DateTime(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);
            await using (var conn = new SqliteConnection($"Data Source={dbPath}"))
            {
                await conn.OpenAsync();
                paidMomoId = await InsertLegacyOrderAsync(conn, "MoMo", "Confirmed", "Paid", baseDate, settled: true,
                    providerOrderId: "TNV_101_111", providerTransactionId: "987654");
                pendingMomoWithRefId = await InsertLegacyOrderAsync(conn, "MoMo", "Pending", "Pending", baseDate.AddMinutes(1), settled: false,
                    providerOrderId: "TNV_102_222", providerTransactionId: null);
                pendingMomoNoRefId = await InsertLegacyOrderAsync(conn, "MoMo", "Pending", "Pending", baseDate.AddMinutes(2), settled: false,
                    providerOrderId: null, providerTransactionId: null);
                codId = await InsertLegacyOrderAsync(conn, "COD", "Pending", "Unpaid", baseDate.AddMinutes(3), settled: false,
                    providerOrderId: null, providerTransactionId: null);
            }

            await migrator.MigrateAsync();

            await using (var conn = new SqliteConnection($"Data Source={dbPath}"))
            {
                await conn.OpenAsync();
                Assert.True(await TableExistsAsync(conn, "PaymentTransactions"));

                var paid = await ReadTransactionRawAsync(conn, paidMomoId);
                Assert.NotNull(paid);
                Assert.Equal("Paid", paid!.Status);
                Assert.Equal("987654", paid.TransId);
                Assert.Equal(500_000, paid.Amount);
                Assert.Equal("MoMo", paid.Provider);

                var pendingRef = await ReadTransactionRawAsync(conn, pendingMomoWithRefId);
                Assert.NotNull(pendingRef);
                Assert.Equal("Pending", pendingRef!.Status);
                Assert.Equal("TNV_102_222", pendingRef.ProviderOrderId);
                Assert.Null(pendingRef.TransId);

                Assert.Null(await ReadTransactionRawAsync(conn, pendingMomoNoRefId));
                Assert.Null(await ReadTransactionRawAsync(conn, codId));
            }

            // Down must drop the table/only new schema and keep Orders intact.
            await migrator.MigrateAsync(PreviousMigration);
            await using (var conn = new SqliteConnection($"Data Source={dbPath}"))
            {
                await conn.OpenAsync();
                Assert.False(await TableExistsAsync(conn, "PaymentTransactions"));
                await using var countCmd = conn.CreateCommand();
                countCmd.CommandText = "SELECT COUNT(*) FROM \"Orders\";";
                Assert.Equal(4L, Convert.ToInt64(await countCmd.ExecuteScalarAsync()));
            }

            // Re-applying Up must succeed and backfill again.
            await migrator.MigrateAsync();
            await using (var conn = new SqliteConnection($"Data Source={dbPath}"))
            {
                await conn.OpenAsync();
                Assert.True(await TableExistsAsync(conn, "PaymentTransactions"));
                var paidAgain = await ReadTransactionRawAsync(conn, paidMomoId);
                Assert.NotNull(paidAgain);
                Assert.Equal("Paid", paidAgain!.Status);
                Assert.Equal("987654", paidAgain.TransId);
                var pendingAgain = await ReadTransactionRawAsync(conn, pendingMomoWithRefId);
                Assert.NotNull(pendingAgain);
                Assert.Equal("Pending", pendingAgain!.Status);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(dbPath)) File.Delete(dbPath);
        }
    }

    private sealed record RawTxRow(string Status, string? TransId, long Amount, string? ProviderOrderId, string Provider);

    private static async Task<bool> TableExistsAsync(SqliteConnection conn, string tableName)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = $n;";
        cmd.Parameters.AddWithValue("$n", tableName);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync()) > 0;
    }

    private static async Task<string?> GetIndexSqlAsync(SqliteConnection conn, string tableName, string indexName)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT sql FROM sqlite_master WHERE type = 'index' AND tbl_name = $t AND name = $n;";
        cmd.Parameters.AddWithValue("$t", tableName);
        cmd.Parameters.AddWithValue("$n", indexName);
        return await cmd.ExecuteScalarAsync() as string;
    }

    private static async Task<long> InsertLegacyOrderAsync(
        SqliteConnection conn,
        string paymentMethod,
        string status,
        string paymentStatus,
        DateTime orderDate,
        bool settled,
        string? providerOrderId,
        string? providerTransactionId)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO "Orders"
                ("OrderDate","Total","DiscountedTotal","DiscountPercent","MembershipDiscountAmount",
                 "CouponDiscountPercent","CouponDiscountAmount","ShippingFee","PointsEarned",
                 "Status","IsReadByAdmin","ShippingName","ShippingAddress","ShippingPhone","PaymentMethod",
                 "PaymentStatus","PaidAtUtc","PaidAmount","ProviderTransactionId","ProviderOrderId")
            VALUES
                ($d, 500000, 500000, 0, 0, 0, 0, 0, 0, $s, 0, 'Legacy MoMo', '123 Legacy St', '0901234567', $m,
                 $ps, $paidAt, $paidAmt, $tx, $po);
            SELECT last_insert_rowid();
            """;
        cmd.Parameters.AddWithValue("$d", orderDate);
        cmd.Parameters.AddWithValue("$s", status);
        cmd.Parameters.AddWithValue("$m", paymentMethod);
        cmd.Parameters.AddWithValue("$ps", paymentStatus);
        cmd.Parameters.AddWithValue("$paidAt", (object?)(settled ? orderDate.AddMinutes(5) : null) ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$paidAmt", (object?)(settled ? 500_000L : null) ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$tx", (object?)providerTransactionId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$po", (object?)providerOrderId ?? DBNull.Value);
        var id = await cmd.ExecuteScalarAsync();
        return Convert.ToInt64(id);
    }

    private static async Task<RawTxRow?> ReadTransactionRawAsync(SqliteConnection conn, long orderId)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT "Status","TransId","Amount","ProviderOrderId","Provider"
            FROM "PaymentTransactions" WHERE "OrderId" = $oid ORDER BY "Id" LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$oid", orderId);
        await using var reader = await cmd.ExecuteReaderAsync();
        if (!await reader.ReadAsync()) return null;
        return new RawTxRow(
            reader.GetString(0),
            reader.IsDBNull(1) ? null : reader.GetString(1),
            reader.GetInt64(2),
            reader.IsDBNull(3) ? null : reader.GetString(3),
            reader.GetString(4));
    }
}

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
/// Regression tests for ISSUE-PAYMENT-014: MoMo Return/IPN callbacks must never flash a paid
/// success when the order cannot accept payment (cancelled/refunded), every failed callback
/// (with or without an existing PaymentTransaction row) must persist a trace carrying
/// resultCode/message/transId/source and clear the legacy MoMoPay_{id} session entry, and the
/// Success view must render TempData feedback plus the latest failed attempt status with encoding
/// while keeping the retry MoMo action available. Harnesses use real MigrateAsync (DB-011).
/// </summary>
public class AuditFix_ISSUE_PAYMENT_014_Tests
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

        public Task<MoMoCreatePaymentResult> CreatePaymentAsync(
            Order order, string redirectUrl, string ipnUrl, CancellationToken cancellationToken = default)
            => Task.FromResult(MoMoCreatePaymentResult.Success(
                $"https://pay.momo.test/{order.Id}", $"TNV_{order.Id}_900001", $"REQ-{order.Id}",
                $"https://qr.momo.test/{order.Id}", $"momo://deep/{order.Id}"));

        public Task<MoMoQueryPaymentResult> QueryPaymentAsync(string momoOrderId, CancellationToken cancellationToken = default)
            => Task.FromResult(MoMoQueryPaymentResult.FromResponse(1000, 0, 0, "Giao dịch đang chờ người dùng xác nhận."));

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
            FullName = "Payment 014 User",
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
        IMoMoPaymentService momo)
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
            Microsoft.Extensions.Logging.Abstractions.NullLogger<CheckoutController>.Instance,
            new FakeWebHostEnvironment("Development"),
            Options.Create(new VietQrOptions()));
        controller.ControllerContext = new ControllerContext { HttpContext = http };
        controller.TempData = new TempDataDictionary(http, new DummyTempDataProvider());
        controller.Url = new TestUrlHelper(new ActionContext { HttpContext = http, RouteData = new RouteData() });
        return controller;
    }

    private static async Task<Order> SeedMoMoOrderAsync(
        TestEnv env,
        AppUser user,
        OrderStatus status,
        PaymentStatus paymentStatus,
        string? providerTransactionId = null,
        string? providerOrderId = null)
    {
        var now = DateTime.UtcNow;
        var order = new Order
        {
            UserId = user.Id,
            Status = status,
            PaymentMethod = PaymentMethod.MoMo,
            PaymentStatus = paymentStatus,
            Total = 450_000,
            DiscountedTotal = 450_000,
            ShippingFee = 0,
            ShippingName = "Payment 014 User",
            ShippingAddress = "123 MoMo Street",
            ShippingPhone = "0901234567",
            OrderDate = now,
            ProviderTransactionId = providerTransactionId,
            ProviderOrderId = providerOrderId,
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
        PaymentTransactionStatus status,
        string? transId = null,
        int? resultCode = null)
    {
        var tx = new PaymentTransaction
        {
            OrderId = order.Id,
            Provider = "MoMo",
            ProviderOrderId = providerOrderId,
            RequestId = "REQ-SEED",
            Amount = order.DiscountedTotal,
            Status = status,
            TransId = transId,
            ResultCode = resultCode,
            PayUrl = "https://pay.momo.test/seed",
            QrCodeUrl = "https://qr.momo.test/seed",
            DeepLink = "momo://deep/seed",
            CreatedAt = DateTime.UtcNow,
            Note = "Seeded transaction."
        };
        env.Db.PaymentTransactions.Add(tx);
        await env.Db.SaveChangesAsync();
        return tx;
    }

    private static void AddLegacyMoMoSession(DefaultHttpContext http, int orderId, string providerOrderId)
    {
        http.Session.SetString($"MoMoPay_{orderId}", JsonSerializer.Serialize(new
        {
            PayUrl = "https://legacy.momo.test/old",
            QrCodeUrl = "https://legacy.momo.test/old-qr",
            Deeplink = "momo://legacy/old",
            MoMoOrderId = providerOrderId
        }));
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

    private static async Task<Order> ReloadOrderAsync(TestEnv env, int orderId)
    {
        env.Db.ChangeTracker.Clear();
        return await env.Db.Orders.AsNoTracking().SingleAsync(o => o.Id == orderId);
    }

    private static async Task<List<PaymentTransaction>> ReadTransactionsAsync(TestEnv env, int orderId)
    {
        env.Db.ChangeTracker.Clear();
        return await env.Db.PaymentTransactions.AsNoTracking()
            .Where(t => t.OrderId == orderId)
            .OrderBy(t => t.Id)
            .ToListAsync();
    }

    private static async Task<List<OrderLog>> ReadLogsAsync(TestEnv env, int orderId)
    {
        env.Db.ChangeTracker.Clear();
        return await env.Db.OrderLogs.AsNoTracking()
            .Where(l => l.OrderId == orderId)
            .OrderBy(l => l.Id)
            .ToListAsync();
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

    // ---------------------------------------------------------------------
    // 1. Return failure without a persisted transaction (legacy order/session):
    //    must persist a Failed attempt with resultCode/message/transId/source,
    //    clear the legacy QR session, show an error (not success), and expose
    //    the failure to the Success page.
    // ---------------------------------------------------------------------

    [Fact]
    public async Task MoMoReturn_FailureWithoutPersistedTransaction_PersistsFailedAttemptClearsLegacySessionAndShowsError()
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, "pay014-return-fail-legacy@test.vn");
        var http = CreateHttp(user);
        var order = await SeedMoMoOrderAsync(env, user, OrderStatus.Pending, PaymentStatus.Pending);
        var providerOrderId = $"TNV_{order.Id}_1";
        AddLegacyMoMoSession(http, order.Id, providerOrderId);

        var controller = BuildCheckoutController(env, user, http, new FakeMoMoPaymentService());
        var payload = BuildPayload(
            providerOrderId,
            order.DiscountedTotal,
            445566,
            resultCode: 1006,
            message: "Khách hủy thanh toán trên MoMo.");

        var result = await controller.MoMoReturn(payload);

        Assert.IsType<RedirectToActionResult>(result);
        Assert.Null(controller.TempData["Success"]);
        var error = controller.TempData["Error"] as string;
        Assert.False(string.IsNullOrWhiteSpace(error), "Failed MoMo Return must show an error message.");
        Assert.Contains("chưa hoàn tất", error!, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain($"MoMoPay_{order.Id}", http.Session.Keys);

        var reloaded = await ReloadOrderAsync(env, order.Id);
        Assert.Equal(OrderStatus.Pending, reloaded.Status);
        Assert.Equal(PaymentStatus.Pending, reloaded.PaymentStatus);
        Assert.Null(reloaded.ProviderTransactionId);

        var tx = Assert.Single(await ReadTransactionsAsync(env, order.Id));
        Assert.Equal(PaymentTransactionStatus.Failed, tx.Status);
        Assert.Equal(1006, tx.ResultCode);
        Assert.Equal("445566", tx.TransId);
        Assert.Contains("MoMo Return", tx.Note ?? "");
        Assert.Contains("Khách hủy thanh toán", tx.Note ?? "", StringComparison.OrdinalIgnoreCase);
        Assert.Contains("445566", tx.Note ?? "");
        Assert.NotNull(tx.CompletedAt);

        var completedAt = tx.CompletedAt;
        Assert.IsType<RedirectToActionResult>(await controller.MoMoReturn(payload));
        var afterReplay = Assert.Single(await ReadTransactionsAsync(env, order.Id));
        Assert.Equal(PaymentTransactionStatus.Failed, afterReplay.Status);
        Assert.Equal(completedAt, afterReplay.CompletedAt);
        Assert.Equal(tx.Note, afterReplay.Note);

        // Success page must reflect the persisted failed attempt and offer no stale QR.
        var success = await controller.Success(order.Id);
        Assert.IsType<ViewResult>(success);
        Assert.Null(controller.ViewData["MoMoPayUrl"]);
        Assert.Equal(1006, controller.ViewData["MoMoLastFailureCode"]);
        Assert.Equal("445566", controller.ViewData["MoMoLastFailureTransId"]);
        Assert.Contains("Khách hủy thanh toán",
            controller.ViewData["MoMoLastFailureNote"] as string ?? "",
            StringComparison.OrdinalIgnoreCase);
    }

    // ---------------------------------------------------------------------
    // 2. IPN failure without a persisted transaction must persist the trace and
    //    still acknowledge MoMo with HTTP 204 while clearing the legacy session key.
    // ---------------------------------------------------------------------

    [Fact]
    public async Task MoMoIpn_FailureWithoutPersistedTransaction_PersistsFailedAttemptAndKeeps204()
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, "pay014-ipn-fail-legacy@test.vn");
        var http = CreateHttp(user);
        var order = await SeedMoMoOrderAsync(env, user, OrderStatus.Pending, PaymentStatus.Pending);
        var providerOrderId = $"TNV_{order.Id}_2";
        AddLegacyMoMoSession(http, order.Id, providerOrderId);

        var controller = BuildCheckoutController(env, user, http, new FakeMoMoPaymentService());
        var payload = BuildPayload(
            providerOrderId,
            order.DiscountedTotal,
            778899,
            resultCode: 1005,
            message: "Số dư ví MoMo không đủ.");

        var result = await controller.MoMoIpn(payload);

        Assert.IsType<NoContentResult>(result);
        Assert.DoesNotContain($"MoMoPay_{order.Id}", http.Session.Keys);
        var reloaded = await ReloadOrderAsync(env, order.Id);
        Assert.Equal(OrderStatus.Pending, reloaded.Status);
        Assert.Equal(PaymentStatus.Pending, reloaded.PaymentStatus);
        Assert.Empty(await ReadLogsAsync(env, order.Id));

        var tx = Assert.Single(await ReadTransactionsAsync(env, order.Id));
        Assert.Equal(PaymentTransactionStatus.Failed, tx.Status);
        Assert.Equal(1005, tx.ResultCode);
        Assert.Equal("778899", tx.TransId);
        Assert.Contains("MoMo IPN", tx.Note ?? "");
        Assert.Contains("Số dư ví MoMo không đủ", tx.Note ?? "", StringComparison.OrdinalIgnoreCase);
        Assert.Contains("778899", tx.Note ?? "");
        Assert.NotNull(tx.CompletedAt);

        var completedAt = tx.CompletedAt;
        Assert.IsType<NoContentResult>(await controller.MoMoIpn(payload));
        var replay = Assert.Single(await ReadTransactionsAsync(env, order.Id));
        Assert.Equal(completedAt, replay.CompletedAt);
        Assert.Equal(tx.Note, replay.Note);
    }

    // ---------------------------------------------------------------------
    // 3. Return failure on an existing Pending transaction must record transId
    //    and source in addition to resultCode/message, idempotently.
    // ---------------------------------------------------------------------

    [Fact]
    public async Task MoMoReturn_FailureWithExistingPendingTransaction_PersistsTransIdAndSourceIdempotently()
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, "pay014-return-fail-tx@test.vn");
        var http = CreateHttp(user);
        var order = await SeedMoMoOrderAsync(env, user, OrderStatus.Pending, PaymentStatus.Pending);
        var providerOrderId = $"TNV_{order.Id}_3";
        await SeedTransactionAsync(env, order, providerOrderId, PaymentTransactionStatus.Pending);
        AddLegacyMoMoSession(http, order.Id, providerOrderId);

        var controller = BuildCheckoutController(env, user, http, new FakeMoMoPaymentService());
        var payload = BuildPayload(
            providerOrderId,
            order.DiscountedTotal,
            889900,
            resultCode: 1006,
            message: "Khách hủy thanh toán.");

        Assert.IsType<RedirectToActionResult>(await controller.MoMoReturn(payload));
        Assert.Null(controller.TempData["Success"]);
        Assert.False(string.IsNullOrWhiteSpace(controller.TempData["Error"] as string));
        Assert.DoesNotContain($"MoMoPay_{order.Id}", http.Session.Keys);

        var tx = Assert.Single(await ReadTransactionsAsync(env, order.Id));
        Assert.Equal(PaymentTransactionStatus.Failed, tx.Status);
        Assert.Equal(1006, tx.ResultCode);
        Assert.Equal("889900", tx.TransId);
        Assert.Contains("MoMo Return", tx.Note ?? "");
        Assert.Contains("889900", tx.Note ?? "");
        Assert.Contains("Khách hủy thanh toán", tx.Note ?? "", StringComparison.OrdinalIgnoreCase);
        Assert.NotNull(tx.CompletedAt);

        var completedAt = tx.CompletedAt;
        Assert.IsType<RedirectToActionResult>(await controller.MoMoReturn(payload));
        var replay = Assert.Single(await ReadTransactionsAsync(env, order.Id));
        Assert.Equal(completedAt, replay.CompletedAt);
        Assert.Equal(tx.Note, replay.Note);
        Assert.Equal(tx.TransId, replay.TransId);
    }

    // ---------------------------------------------------------------------
    // 4. IPN failure on an existing Pending transaction must record transId
    //    and IPN source as well, preserving 204/idempotency.
    // ---------------------------------------------------------------------

    [Fact]
    public async Task MoMoIpn_FailureWithExistingPendingTransaction_PersistsTransIdAndSource_True204()
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, "pay014-ipn-fail-tx@test.vn");
        var http = CreateHttp(user);
        var order = await SeedMoMoOrderAsync(env, user, OrderStatus.Pending, PaymentStatus.Pending);
        var providerOrderId = $"TNV_{order.Id}_4";
        await SeedTransactionAsync(env, order, providerOrderId, PaymentTransactionStatus.Pending);
        AddLegacyMoMoSession(http, order.Id, providerOrderId);

        var controller = BuildCheckoutController(env, user, http, new FakeMoMoPaymentService());
        var payload = BuildPayload(
            providerOrderId,
            order.DiscountedTotal,
            990011,
            resultCode: 1006,
            message: "Khách hủy thanh toán.");

        Assert.IsType<NoContentResult>(await controller.MoMoIpn(payload));
        Assert.DoesNotContain($"MoMoPay_{order.Id}", http.Session.Keys);

        var tx = Assert.Single(await ReadTransactionsAsync(env, order.Id));
        Assert.Equal(PaymentTransactionStatus.Failed, tx.Status);
        Assert.Equal(1006, tx.ResultCode);
        Assert.Equal("990011", tx.TransId);
        Assert.Contains("MoMo IPN", tx.Note ?? "");
        Assert.Contains("990011", tx.Note ?? "");
        Assert.Contains("Khách hủy thanh toán", tx.Note ?? "", StringComparison.OrdinalIgnoreCase);

        var completedAt = tx.CompletedAt;
        Assert.IsType<NoContentResult>(await controller.MoMoIpn(payload));
        var replay = Assert.Single(await ReadTransactionsAsync(env, order.Id));
        Assert.Equal(completedAt, replay.CompletedAt);
        Assert.Equal(tx.Note, replay.Note);
    }

    // ---------------------------------------------------------------------
    // 5. resultCode=0 for a Cancelled order must never flash success; it must
    //    persist an orphan Paid trace + warning log and return an error message.
    // ---------------------------------------------------------------------

    [Fact]
    public async Task MoMoReturn_SuccessForCancelledOrder_DoesNotFlashSuccessAndRecordsOrphanTrace()
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, "pay014-cancelled@test.vn");
        var http = CreateHttp(user);
        var order = await SeedMoMoOrderAsync(env, user, OrderStatus.Cancelled, PaymentStatus.Pending);
        var providerOrderId = $"TNV_{order.Id}_5";
        AddLegacyMoMoSession(http, order.Id, providerOrderId);

        var controller = BuildCheckoutController(env, user, http, new FakeMoMoPaymentService());
        var payload = BuildPayload(providerOrderId, order.DiscountedTotal, 112233);

        Assert.IsType<RedirectToActionResult>(await controller.MoMoReturn(payload));
        Assert.Null(controller.TempData["Success"]);
        var error = controller.TempData["Error"] as string;
        Assert.False(string.IsNullOrWhiteSpace(error));
        Assert.Contains("hủy", error!, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("hoàn tiền", error!, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain($"MoMoPay_{order.Id}", http.Session.Keys);

        var reloaded = await ReloadOrderAsync(env, order.Id);
        Assert.Equal(OrderStatus.Cancelled, reloaded.Status);
        Assert.Equal(PaymentStatus.Pending, reloaded.PaymentStatus);
        Assert.Null(reloaded.ProviderTransactionId);

        var tx = Assert.Single(await ReadTransactionsAsync(env, order.Id));
        Assert.Equal(PaymentTransactionStatus.Paid, tx.Status);
        Assert.Equal("112233", tx.TransId);
        Assert.Equal(0, tx.ResultCode);
        Assert.Contains("112233", tx.Note ?? "");
        Assert.Contains("hoàn tiền", tx.Note ?? "", StringComparison.OrdinalIgnoreCase);

        var log = Assert.Single(await ReadLogsAsync(env, order.Id));
        Assert.Contains("MoMo Return", log.PerformedBy);
        Assert.Contains("orphan", log.PerformedBy, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("112233", log.Note ?? "");
        Assert.Contains("hoàn tiền", log.Note ?? "", StringComparison.OrdinalIgnoreCase);

        // Replaying the same late success callback remains idempotent.
        Assert.IsType<RedirectToActionResult>(await controller.MoMoReturn(payload));
        Assert.Null(controller.TempData["Success"]);
        Assert.Single(await ReadTransactionsAsync(env, order.Id));
        Assert.Single(await ReadLogsAsync(env, order.Id));
    }

    // ---------------------------------------------------------------------
    // 6. resultCode=0 for a Pending order confirms + flashes success; replaying
    //    the same transId is idempotent (no extra log, same PaidAtUtc).
    // ---------------------------------------------------------------------

    [Fact]
    public async Task MoMoReturn_SuccessForPendingOrder_ConfirmsAndIdempotentReplayFlashesSuccessOnce()
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, "pay014-pending-success@test.vn");
        var http = CreateHttp(user);
        var order = await SeedMoMoOrderAsync(env, user, OrderStatus.Pending, PaymentStatus.Pending);
        var providerOrderId = $"TNV_{order.Id}_6";
        await SeedTransactionAsync(env, order, providerOrderId, PaymentTransactionStatus.Pending);
        AddLegacyMoMoSession(http, order.Id, providerOrderId);

        var controller = BuildCheckoutController(env, user, http, new FakeMoMoPaymentService());
        var payload = BuildPayload(providerOrderId, order.DiscountedTotal, 334455);

        Assert.IsType<RedirectToActionResult>(await controller.MoMoReturn(payload));
        var success = controller.TempData["Success"] as string;
        Assert.False(string.IsNullOrWhiteSpace(success));
        Assert.Contains("thành công", success!, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("334455", success!);
        Assert.Null(controller.TempData["Error"]);
        Assert.DoesNotContain($"MoMoPay_{order.Id}", http.Session.Keys);

        var reloaded = await ReloadOrderAsync(env, order.Id);
        Assert.Equal(OrderStatus.Confirmed, reloaded.Status);
        Assert.Equal(PaymentStatus.Paid, reloaded.PaymentStatus);
        Assert.Equal("334455", reloaded.ProviderTransactionId);
        Assert.Equal(order.DiscountedTotal, reloaded.PaidAmount);
        Assert.NotNull(reloaded.PaidAtUtc);

        var tx = Assert.Single(await ReadTransactionsAsync(env, order.Id));
        Assert.Equal(PaymentTransactionStatus.Paid, tx.Status);
        Assert.Equal("334455", tx.TransId);
        Assert.Equal(0, tx.ResultCode);
        Assert.Single(await ReadLogsAsync(env, order.Id));

        var paidAt = reloaded.PaidAtUtc;
        Assert.IsType<RedirectToActionResult>(await controller.MoMoReturn(payload));
        Assert.False(string.IsNullOrWhiteSpace(controller.TempData["Success"] as string));
        Assert.Null(controller.TempData["Error"]);
        var afterReplay = await ReloadOrderAsync(env, order.Id);
        Assert.Equal(paidAt, afterReplay.PaidAtUtc);
        Assert.Equal(PaymentStatus.Paid, afterReplay.PaymentStatus);
        Assert.Single(await ReadTransactionsAsync(env, order.Id));
        Assert.Single(await ReadLogsAsync(env, order.Id));
    }

    // ---------------------------------------------------------------------
    // 7. resultCode=0 for a Refunded (terminal non-Pending) order must not
    //    resurrect Refunded -> Paid or flash success; persist duplicate warning.
    // ---------------------------------------------------------------------

    [Fact]
    public async Task MoMoReturn_SuccessForRefundedOrder_DoesNotOverwriteRefundedState_RecordsWarningAndError()
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, "pay014-refunded@test.vn");
        var http = CreateHttp(user);
        var order = await SeedMoMoOrderAsync(
            env, user, OrderStatus.Delivered, PaymentStatus.Refunded,
            providerTransactionId: "555001");
        var providerOrderId = $"TNV_{order.Id}_7";

        var controller = BuildCheckoutController(env, user, http, new FakeMoMoPaymentService());
        var payload = BuildPayload(providerOrderId, order.DiscountedTotal, 667788);

        Assert.IsType<RedirectToActionResult>(await controller.MoMoReturn(payload));
        Assert.Null(controller.TempData["Success"]);
        var error = controller.TempData["Error"] as string;
        Assert.False(string.IsNullOrWhiteSpace(error), "Refunded order must not flash payment success.");
        Assert.Contains("hoàn tiền", error!, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("hỗ trợ", error!, StringComparison.OrdinalIgnoreCase);

        var reloaded = await ReloadOrderAsync(env, order.Id);
        Assert.Equal(OrderStatus.Delivered, reloaded.Status);
        Assert.Equal(PaymentStatus.Refunded, reloaded.PaymentStatus);
        Assert.Equal("555001", reloaded.ProviderTransactionId);
        Assert.Equal(450_000, reloaded.PaidAmount);

        var tx = Assert.Single(await ReadTransactionsAsync(env, order.Id));
        Assert.Equal(PaymentTransactionStatus.Duplicate, tx.Status);
        Assert.Equal("667788", tx.TransId);
        Assert.Equal(0, tx.ResultCode);
        Assert.Contains("hoàn tiền", tx.Note ?? "", StringComparison.OrdinalIgnoreCase);
        Assert.NotNull(tx.CompletedAt);

        var log = Assert.Single(await ReadLogsAsync(env, order.Id));
        Assert.Contains("667788", log.Note ?? "");
        Assert.Contains("hoàn tiền", log.Note ?? "", StringComparison.OrdinalIgnoreCase);
        Assert.Equal(OrderStatus.Delivered, log.OldStatus);
        Assert.Equal(OrderStatus.Delivered, log.NewStatus);
    }

    // ---------------------------------------------------------------------
    // 8. Legacy idempotent replay of a Cancelled + Paid order must not flash
    //    success; it must keep Cancelled/Paid and record orphan warning.
    // ---------------------------------------------------------------------

    [Fact]
    public async Task MoMoReturn_ReplaySuccessForCancelledPaidOrder_DoesNotFlashSuccess_RecordsWarning()
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, "pay014-cancelled-paid@test.vn");
        var http = CreateHttp(user);
        var order = await SeedMoMoOrderAsync(
            env, user, OrderStatus.Cancelled, PaymentStatus.Paid,
            providerTransactionId: "999001");
        var providerOrderId = $"TNV_{order.Id}_8";

        var controller = BuildCheckoutController(env, user, http, new FakeMoMoPaymentService());
        var payload = BuildPayload(providerOrderId, order.DiscountedTotal, 999001);

        Assert.IsType<RedirectToActionResult>(await controller.MoMoReturn(payload));
        Assert.Null(controller.TempData["Success"]);
        var error = controller.TempData["Error"] as string;
        Assert.False(string.IsNullOrWhiteSpace(error), "Cancelled order replay must not flash payment success.");
        Assert.Contains("hủy", error!, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("hoàn tiền", error!, StringComparison.OrdinalIgnoreCase);

        var reloaded = await ReloadOrderAsync(env, order.Id);
        Assert.Equal(OrderStatus.Cancelled, reloaded.Status);
        Assert.Equal(PaymentStatus.Paid, reloaded.PaymentStatus);
        Assert.Equal("999001", reloaded.ProviderTransactionId);

        var tx = Assert.Single(await ReadTransactionsAsync(env, order.Id));
        Assert.Equal(PaymentTransactionStatus.Paid, tx.Status);
        Assert.Equal("999001", tx.TransId);
        Assert.Contains("hoàn tiền", tx.Note ?? "", StringComparison.OrdinalIgnoreCase);

        var log = Assert.Single(await ReadLogsAsync(env, order.Id));
        Assert.Contains("999001", log.Note ?? "");
        Assert.Contains("hoàn tiền", log.Note ?? "", StringComparison.OrdinalIgnoreCase);

        // Replay remains idempotent (no duplicate payment row or order log).
        Assert.IsType<RedirectToActionResult>(await controller.MoMoReturn(payload));
        Assert.Null(controller.TempData["Success"]);
        Assert.Single(await ReadTransactionsAsync(env, order.Id));
        Assert.Single(await ReadLogsAsync(env, order.Id));
    }

    // ---------------------------------------------------------------------
    // 9. Success view must render TempData Success/Error plus the latest failed
    //    MoMo attempt status with Razor encoding and keep the retry action.
    // ---------------------------------------------------------------------

    [Fact]
    public void SuccessView_RendersTempDataFeedbackAndLatestFailureStatusEncoded_WithRetryButton()
    {
        var view = File.ReadAllText(ResolveRepoFile("TaiNgheVN.Web", "Views", "Checkout", "Success.cshtml"))
            .Replace("\r\n", "\n");

        // TempData Success/Error must be rendered on the Success page itself (not silently lost).
        Assert.Contains("TempData[\"Success\"]", view);
        Assert.Contains("TempData[\"Error\"]", view);
        Assert.Contains("@successMessage", view);
        Assert.Contains("@errorMessage", view);
        Assert.Matches("role=\"status\"[^>]*id=\"checkoutSuccessFeedback\"|id=\"checkoutSuccessFeedback\"[^>]*role=\"status\"", view);
        Assert.Matches("role=\"alert\"[^>]*id=\"checkoutErrorFeedback\"|id=\"checkoutErrorFeedback\"[^>]*role=\"alert\"", view);

        // Latest failed attempt status (code/transId/note) must be rendered with Razor encoding.
        Assert.Contains("ViewBag.MoMoLastFailureNote", view);
        Assert.Contains("ViewBag.MoMoLastFailureCode", view);
        Assert.Contains("ViewBag.MoMoLastFailureTransId", view);
        Assert.Contains("@momoLastFailureNote", view);
        Assert.Contains("@momoLastFailureCode", view);
        Assert.Contains("@momoLastFailureTransId", view);
        Assert.DoesNotContain("Html.Raw(TempData", view);
        Assert.DoesNotContain("Html.Raw(successMessage", view);
        Assert.DoesNotContain("Html.Raw(errorMessage", view);
        Assert.DoesNotContain("Html.Raw(momoLastFailure", view);

        // Policy-preserving retry MoMo action must remain available.
        Assert.Contains("asp-action=\"PayWithMoMo\"", view);
        Assert.Contains("isPendingMoMo", view);
    }
}

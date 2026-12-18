using System.Net;
using System.Security.Claims;
using System.Text;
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
/// Regression tests for ISSUE-PAYMENT-013: MoMo confirmation/payment recording must not depend
/// on HttpContext.RequestAborted, the MoMo HTTP client must check IsSuccessStatusCode and require
/// an explicit resultCode (missing field / error JSON can never be treated as success or IsPaid),
/// canceled tokens must return a controlled failure, post-commit create failures must preserve
/// the committed Pending order with a graceful response, and failure logs must stay sanitized.
/// Harnesses use real MigrateAsync (DB-011).
/// </summary>
public class AuditFix_ISSUE_PAYMENT_013_Tests
{
    // ---------------------------------------------------------------------
    // Shared test infrastructure
    // ---------------------------------------------------------------------

    private sealed class DelegateHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _responder;
        public DelegateHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder)
            => _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => _responder(request, cancellationToken);
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<string> Messages { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Messages)
            {
                var line = formatter(state, exception);
                if (exception is not null)
                    line += " | " + exception.GetType().Name + ": " + exception.Message;
                Messages.Add(line);
            }
        }
    }

    private static MoMoOptions ValidMoMoOptions() => new()
    {
        Endpoint = "https://test-payment.momo.vn/v2/gateway/api/create",
        PartnerCode = "MOMO_TEST",
        AccessKey = "TEST_ACCESS_KEY",
        SecretKey = "TEST_SECRET_KEY_1234567890",
        RequestType = "payWithMethod",
        Language = "vi"
    };

    private static MoMoPaymentService CreateMoMoService(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder,
        ILogger<MoMoPaymentService>? logger = null,
        MoMoOptions? options = null)
    {
        var http = new HttpClient(new DelegateHttpMessageHandler(responder));
        return new MoMoPaymentService(
            http,
            Options.Create(options ?? ValidMoMoOptions()),
            logger ?? NullLogger<MoMoPaymentService>.Instance);
    }

    private static HttpResponseMessage JsonResponse(HttpStatusCode status, string json)
        => new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage HtmlResponse(HttpStatusCode status, string html)
        => new(status) { Content = new StringContent(html, Encoding.UTF8, "text/html") };

    private static readonly MoMoOptions ConfiguredMoMoOptions = new()
    {
        Endpoint = "https://test-payment.momo.vn/v2/gateway/api/create",
        PartnerCode = "MOMOTEST",
        AccessKey = "test-access-key",
        SecretKey = "test-secret-key"
    };

    // ---------------------------------------------------------------------
    // Controller test harness mirrors (real SQLite + MigrateAsync)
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
                    .Where(p => p.Name is "orderId" or "action")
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
        public CancellationToken LastCreateCancellationToken { get; private set; }
        public CancellationToken LastQueryCancellationToken { get; private set; }
        public string? LastQueryOrderId { get; private set; }
        public Exception? CreateException { get; set; }
        public Func<Order, MoMoCreatePaymentResult>? CreateFactory { get; set; }
        public MoMoQueryPaymentResult QueryResult { get; set; } =
            MoMoQueryPaymentResult.FromResponse(1000, 0, 0, "Giao dịch đang chờ người dùng xác nhận.");

        public Task<MoMoCreatePaymentResult> CreatePaymentAsync(
            Order order, string redirectUrl, string ipnUrl, CancellationToken cancellationToken = default)
        {
            CreateCallCount++;
            LastCreateCancellationToken = cancellationToken;
            if (CreateException is not null)
                throw CreateException;
            if (CreateFactory is not null)
                return Task.FromResult(CreateFactory(order));
            var seq = CreateCallCount;
            return Task.FromResult(MoMoCreatePaymentResult.Success(
                $"https://pay.momo.test/{order.Id}/{seq}",
                $"TNV_{order.Id}_{810000 + seq}",
                $"REQ-{order.Id}-{seq}",
                $"https://qr.momo.test/{order.Id}/{seq}",
                $"momo://deep/{order.Id}/{seq}"));
        }

        public Task<MoMoQueryPaymentResult> QueryPaymentAsync(string momoOrderId, CancellationToken cancellationToken = default)
        {
            QueryCallCount++;
            LastQueryOrderId = momoOrderId;
            LastQueryCancellationToken = cancellationToken;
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

    private static DefaultHttpContext CreateHttp(
        AppUser user,
        CancellationToken? requestAborted = null,
        IMemoryCache? cache = null)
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
        http.RequestAborted = requestAborted ?? CancellationToken.None;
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
            FullName = "Payment 013 User",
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
        ILogger<CheckoutController>? logger = null,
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
            momo,
            Options.Create(ConfiguredMoMoOptions),
            new StockService(env.Db),
            logger ?? NullLogger<CheckoutController>.Instance,
            new FakeWebHostEnvironment("Development"),
            Options.Create(new VietQrOptions()),
            paymentOptions: paymentOptions,
            timeProvider: timeProvider);
        controller.ControllerContext = new ControllerContext { HttpContext = http };
        controller.TempData = new TempDataDictionary(http, new DummyTempDataProvider());
        controller.Url = new TestUrlHelper(new ActionContext { HttpContext = http, RouteData = new RouteData() });
        return controller;
    }

    private static async Task<Order> SeedMoMoOrderAsync(
        TestEnv env,
        AppUser user,
        OrderStatus status = OrderStatus.Pending,
        PaymentStatus paymentStatus = PaymentStatus.Pending)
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
            ShippingName = "Payment 013 User",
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
            RequestId = "REQ-SEED",
            Amount = order.DiscountedTotal,
            Status = status,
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

    private static async Task<Product> SeedCartForPlaceOrderAsync(TestEnv env, long price = 450_000, int stock = 20)
    {
        var product = new Product { Name = "MoMo 013 Headphone", Price = price, Stock = stock };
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
        return product;
    }

    private static CheckoutViewModel ValidCheckoutVm() => new()
    {
        ShippingName = "Payment 013 User",
        ShippingProvince = "Thành phố Hồ Chí Minh",
        ShippingDistrict = "Quận Tân Phú",
        ShippingAddress = "123 MoMo Street",
        ShippingPhone = "0901234567",
        PaymentMethod = PaymentMethod.MoMo,
        SaveAddress = false
    };

    private static CheckoutController.PlaceOrderJsonDto ValidCheckoutDto() => new()
    {
        ShippingName = "Payment 013 User",
        ShippingProvince = "Thành phố Hồ Chí Minh",
        ShippingDistrict = "Quận Tân Phú",
        ShippingAddress = "123 MoMo Street",
        ShippingPhone = "0901234567",
        PaymentMethod = "MoMo",
        SaveAddress = false
    };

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

    private static JsonElement JsonRoot(IActionResult result)
    {
        var json = Assert.IsType<JsonResult>(result);
        Assert.NotNull(json.Value);
        return JsonDocument.Parse(JsonSerializer.Serialize(json.Value)).RootElement.Clone();
    }

    // ---------------------------------------------------------------------
    // 1. MoMoPaymentService HTTP status / resultCode presence tests
    // ---------------------------------------------------------------------

    [Fact]
    public async Task CreatePaymentAsync_Http500JsonBody_ReturnsFailureAndNoPayUrl()
    {
        var svc = CreateMoMoService((_, _) => Task.FromResult(JsonResponse(
            HttpStatusCode.InternalServerError,
            """{"resultCode":0,"message":"proxy page","payUrl":"https://pay.momo.test/from-error"}""")));
        var order = new Order { Id = 42, DiscountedTotal = 250_000, PaymentMethod = PaymentMethod.MoMo };

        var result = await svc.CreatePaymentAsync(order, "https://shop.local/r", "https://shop.local/i");

        Assert.False(result.IsSuccess);
        Assert.True(string.IsNullOrEmpty(result.PayUrl));
        Assert.Contains("không hợp lệ", result.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task QueryPaymentAsync_Http500JsonBody_ReturnsFailureAndNotPaid()
    {
        var svc = CreateMoMoService((_, _) => Task.FromResult(JsonResponse(
            HttpStatusCode.InternalServerError,
            """{"resultCode":0,"message":"proxy page","amount":2500000,"transId":4123456789}""")));

        var result = await svc.QueryPaymentAsync("TNV_42_1734000000000");

        Assert.False(result.IsQuerySuccess);
        Assert.False(result.IsPaid);
        Assert.Contains("không hợp lệ", result.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CreatePaymentAsync_MissingResultCode_ReturnsFailureNotSuccess()
    {
        var svc = CreateMoMoService((_, _) => Task.FromResult(JsonResponse(
            HttpStatusCode.OK,
            """{"message":"ok without code","payUrl":"https://pay.momo.test/missing-code"}""")));
        var order = new Order { Id = 42, DiscountedTotal = 250_000, PaymentMethod = PaymentMethod.MoMo };

        var result = await svc.CreatePaymentAsync(order, "https://shop.local/r", "https://shop.local/i");

        Assert.False(result.IsSuccess);
        Assert.Contains("resultCode", result.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"message":"ok","amount":2500000,"transId":123}""")]
    public async Task QueryPaymentAsync_MissingResultCode_ReturnsFailureAndNotPaid(string body)
    {
        var svc = CreateMoMoService((_, _) => Task.FromResult(JsonResponse(HttpStatusCode.OK, body)));

        var result = await svc.QueryPaymentAsync("TNV_42_1734000000000");

        Assert.False(result.IsQuerySuccess);
        Assert.False(result.IsPaid);
        Assert.Contains("resultCode", result.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CreatePaymentAsync_Http500Html_ReturnsFailure()
    {
        var svc = CreateMoMoService((_, _) => Task.FromResult(HtmlResponse(HttpStatusCode.InternalServerError, "<html>bad gateway</html>")));
        var order = new Order { Id = 42, DiscountedTotal = 250_000, PaymentMethod = PaymentMethod.MoMo };

        var result = await svc.CreatePaymentAsync(order, "https://shop.local/r", "https://shop.local/i");

        Assert.False(result.IsSuccess);
        Assert.Contains("không hợp lệ", result.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task QueryPaymentAsync_Http500Html_ReturnsFailureAndNotPaid()
    {
        var svc = CreateMoMoService((_, _) => Task.FromResult(HtmlResponse(HttpStatusCode.InternalServerError, "<html>bad gateway</html>")));

        var result = await svc.QueryPaymentAsync("TNV_42_1734000000000");

        Assert.False(result.IsQuerySuccess);
        Assert.False(result.IsPaid);
        Assert.Contains("không hợp lệ", result.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CreatePaymentAsync_CanceledToken_ReturnsControlledFailure()
    {
        var svc = CreateMoMoService((_, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(JsonResponse(HttpStatusCode.OK, """{"resultCode":0,"payUrl":"https://pay.momo.test/never"}"""));
        });
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var order = new Order { Id = 42, DiscountedTotal = 250_000, PaymentMethod = PaymentMethod.MoMo };

        var result = await svc.CreatePaymentAsync(order, "https://shop.local/r", "https://shop.local/i", cts.Token);

        Assert.False(result.IsSuccess);
        Assert.Contains("hủy", result.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task QueryPaymentAsync_CanceledToken_ReturnsControlledFailure()
    {
        var svc = CreateMoMoService((_, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(JsonResponse(HttpStatusCode.OK, """{"resultCode":0,"amount":2500000,"transId":123}"""));
        });
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var result = await svc.QueryPaymentAsync("TNV_42_1734000000000", cts.Token);

        Assert.False(result.IsQuerySuccess);
        Assert.False(result.IsPaid);
        Assert.Contains("hủy", result.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CreatePaymentAsync_AndQueryPaymentAsync_TimeoutMessagesPreserved()
    {
        var createSvc = CreateMoMoService((_, _) => Task.FromException<HttpResponseMessage>(new TaskCanceledException("timeout")));
        var create = await createSvc.CreatePaymentAsync(
            new Order { Id = 42, DiscountedTotal = 250_000, PaymentMethod = PaymentMethod.MoMo },
            "https://shop.local/r", "https://shop.local/i");
        Assert.False(create.IsSuccess);
        Assert.Contains("quá thời gian chờ", create.Message, StringComparison.OrdinalIgnoreCase);

        var querySvc = CreateMoMoService((_, _) => Task.FromException<HttpResponseMessage>(new TaskCanceledException("timeout")));
        var query = await querySvc.QueryPaymentAsync("TNV_42_1734000000000");
        Assert.False(query.IsQuerySuccess);
        Assert.Contains("quá thời gian chờ", query.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ValidSuccessResponses_PreservedForCreateAndQuery()
    {
        var svc = CreateMoMoService((req, _) =>
        {
            var path = req.RequestUri?.AbsolutePath ?? "";
            return Task.FromResult(path.EndsWith("/create", StringComparison.OrdinalIgnoreCase)
                ? JsonResponse(HttpStatusCode.OK, """{"resultCode":0,"message":"Successful.","payUrl":"https://pay.momo.test/ok"}""")
                : JsonResponse(HttpStatusCode.OK, """{"resultCode":0,"message":"Successful.","amount":2500000,"transId":4123456789}"""));
        });

        var create = await svc.CreatePaymentAsync(
            new Order { Id = 42, DiscountedTotal = 2_500_000, PaymentMethod = PaymentMethod.MoMo },
            "https://shop.local/r", "https://shop.local/i");
        Assert.True(create.IsSuccess);
        Assert.Equal("https://pay.momo.test/ok", create.PayUrl);

        var query = await svc.QueryPaymentAsync("TNV_42_1734000000000");
        Assert.True(query.IsQuerySuccess);
        Assert.True(query.IsPaid);
        Assert.Equal(2_500_000, query.Amount);
        Assert.Equal(4123456789, query.TransId);
    }

    [Fact]
    public async Task HttpFailureLogs_StatusAndSanitizedTruncatedBody_WithoutSecrets()
    {
        const string secretSignature = "SIGNATURE_SECRET_ABC123";
        const string secretAccessKey = "ACCESS_SECRET_XYZ789";
        const string secretPayToken = "PAYURL_SECRET_TOKEN_456";
        var body = "{\"resultCode\":5,\"message\":\"Bad sign\",\"signature\":\"" + secretSignature +
                   "\",\"accessKey\":\"" + secretAccessKey +
                   "\",\"payUrl\":\"https://pay.momo.test/?token=" + secretPayToken +
                   "\",\"padding\":\"" + new string('z', 4000) + "\"}";

        var logger = new CapturingLogger<MoMoPaymentService>();
        var svc = CreateMoMoService(
            (_, _) => Task.FromResult(JsonResponse(HttpStatusCode.InternalServerError, body)),
            logger);

        var create = await svc.CreatePaymentAsync(
            new Order { Id = 42, DiscountedTotal = 250_000, PaymentMethod = PaymentMethod.MoMo },
            "https://shop.local/r", "https://shop.local/i");
        Assert.False(create.IsSuccess);

        var query = await svc.QueryPaymentAsync("TNV_42_1734000000000");
        Assert.False(query.IsQuerySuccess);
        Assert.False(query.IsPaid);

        var joined = string.Join("\n", logger.Messages);
        Assert.Contains("500", joined);
        Assert.DoesNotContain(secretSignature, joined);
        Assert.DoesNotContain(secretAccessKey, joined);
        Assert.DoesNotContain(secretPayToken, joined);
        Assert.All(logger.Messages, m => Assert.True(m.Length <= 1500,
            $"Sanitized failure log must be truncated/bounded, got {m.Length} chars."));
    }

    // ---------------------------------------------------------------------
    // 2. Confirmation paths must complete even when HttpContext.RequestAborted
    //    is already canceled (client/MoMo disconnected).
    // ---------------------------------------------------------------------

    [Fact]
    public async Task MoMoIpn_WithCanceledRequestAborted_StillConfirmsOrderPersistsPaymentAndLog()
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, "pay013-ipn-abort@test.vn");
        var order = await SeedMoMoOrderAsync(env, user);
        var providerOrderId = $"TNV_{order.Id}_701001";
        await SeedTransactionAsync(env, order, providerOrderId);

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var http = CreateHttp(user, cts.Token);
        var momo = new FakeMoMoPaymentService();
        var controller = BuildCheckoutController(env, http, momo);
        var payload = BuildPayload(providerOrderId, order.DiscountedTotal, 701001);

        var result = await controller.MoMoIpn(payload);

        Assert.IsType<NoContentResult>(result);
        var reloaded = await ReloadOrderAsync(env, order.Id);
        Assert.Equal(OrderStatus.Confirmed, reloaded.Status);
        Assert.Equal(PaymentStatus.Paid, reloaded.PaymentStatus);
        Assert.Equal("701001", reloaded.ProviderTransactionId);
        Assert.NotNull(reloaded.PaidAtUtc);
        var tx = Assert.Single(await ReadTransactionsAsync(env, order.Id));
        Assert.Equal(PaymentTransactionStatus.Paid, tx.Status);
        Assert.Equal("701001", tx.TransId);
        var log = Assert.Single(await ReadLogsAsync(env, order.Id));
        Assert.Contains("MoMo IPN", log.PerformedBy);
        Assert.Contains("701001", log.Note ?? "");
    }

    [Fact]
    public async Task MoMoReturn_WithCanceledRequestAborted_StillConfirmsOrderPersistsPaymentAndLog()
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, "pay013-return-abort@test.vn");
        var order = await SeedMoMoOrderAsync(env, user);
        var providerOrderId = $"TNV_{order.Id}_701002";
        await SeedTransactionAsync(env, order, providerOrderId);

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var http = CreateHttp(user, cts.Token);
        var momo = new FakeMoMoPaymentService();
        var controller = BuildCheckoutController(env, http, momo);
        var payload = BuildPayload(providerOrderId, order.DiscountedTotal, 701002);

        var result = await controller.MoMoReturn(payload);

        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal("Success", redirect.ActionName);
        Assert.False(string.IsNullOrWhiteSpace(controller.TempData["Success"] as string));
        Assert.Null(controller.TempData["Error"]);
        var reloaded = await ReloadOrderAsync(env, order.Id);
        Assert.Equal(OrderStatus.Confirmed, reloaded.Status);
        Assert.Equal(PaymentStatus.Paid, reloaded.PaymentStatus);
        Assert.Equal("701002", reloaded.ProviderTransactionId);
        var tx = Assert.Single(await ReadTransactionsAsync(env, order.Id));
        Assert.Equal(PaymentTransactionStatus.Paid, tx.Status);
        Assert.Equal("701002", tx.TransId);
        var log = Assert.Single(await ReadLogsAsync(env, order.Id));
        Assert.Contains("MoMo Return", log.PerformedBy);
        Assert.Contains("701002", log.Note ?? "");
    }

    [Fact]
    public async Task MoMoIpn_WithCanceledRequestAborted_FailurePathStillPersistsFailedTraceAnd204()
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, "pay013-ipn-fail-abort@test.vn");
        var order = await SeedMoMoOrderAsync(env, user);
        var providerOrderId = $"TNV_{order.Id}_701003";
        await SeedTransactionAsync(env, order, providerOrderId);

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var http = CreateHttp(user, cts.Token);
        var controller = BuildCheckoutController(env, http, new FakeMoMoPaymentService());
        var payload = BuildPayload(providerOrderId, order.DiscountedTotal, 701003, resultCode: 1006, message: "Khách hủy thanh toán.");

        var result = await controller.MoMoIpn(payload);

        Assert.IsType<NoContentResult>(result);
        var reloaded = await ReloadOrderAsync(env, order.Id);
        Assert.Equal(OrderStatus.Pending, reloaded.Status);
        Assert.Equal(PaymentStatus.Pending, reloaded.PaymentStatus);
        var tx = Assert.Single(await ReadTransactionsAsync(env, order.Id));
        Assert.Equal(PaymentTransactionStatus.Failed, tx.Status);
        Assert.Equal(1006, tx.ResultCode);
        Assert.Equal("701003", tx.TransId);
        Assert.Contains("MoMo IPN", tx.Note ?? "");
    }

    [Fact]
    public async Task MoMoReturn_WithCanceledRequestAborted_FailurePathStillPersistsFailedTrace()
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, "pay013-return-fail-abort@test.vn");
        var order = await SeedMoMoOrderAsync(env, user);
        var providerOrderId = $"TNV_{order.Id}_701004";
        await SeedTransactionAsync(env, order, providerOrderId);

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var http = CreateHttp(user, cts.Token);
        var controller = BuildCheckoutController(env, http, new FakeMoMoPaymentService());
        var payload = BuildPayload(providerOrderId, order.DiscountedTotal, 701004, resultCode: 1006, message: "Khách hủy thanh toán.");

        var result = await controller.MoMoReturn(payload);

        Assert.IsType<RedirectToActionResult>(result);
        Assert.Null(controller.TempData["Success"]);
        Assert.False(string.IsNullOrWhiteSpace(controller.TempData["Error"] as string));
        var tx = Assert.Single(await ReadTransactionsAsync(env, order.Id));
        Assert.Equal(PaymentTransactionStatus.Failed, tx.Status);
        Assert.Equal(1006, tx.ResultCode);
        Assert.Equal("701004", tx.TransId);
        Assert.Contains("MoMo Return", tx.Note ?? "");
    }

    [Fact]
    public async Task SyncPaymentStatus_WithCanceledRequestAborted_StillQueriesMoMoAndConfirms()
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, "pay013-sync-abort@test.vn");
        var order = await SeedMoMoOrderAsync(env, user);
        var providerOrderId = $"TNV_{order.Id}_701005";
        await SeedTransactionAsync(env, order, providerOrderId);

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        using var cache = new MemoryCache(new MemoryCacheOptions { SizeLimit = 256 });
        var http = CreateHttp(user, cts.Token, cache);
        var momo = new FakeMoMoPaymentService
        {
            QueryResult = MoMoQueryPaymentResult.FromResponse(0, order.DiscountedTotal, 701005, "Successful.")
        };
        var controller = BuildCheckoutController(
            env, http, momo, paymentOptions: Options.Create(new PaymentOptions()));

        var result = await controller.SyncPaymentStatus(order.Id);

        var root = JsonRoot(result);
        Assert.True(root.GetProperty("success").GetBoolean());
        Assert.True(root.GetProperty("isPaid").GetBoolean());
        Assert.Equal("Confirmed", root.GetProperty("status").GetString());
        Assert.Equal(1, momo.QueryCallCount);
        Assert.Equal(providerOrderId, momo.LastQueryOrderId);
        Assert.False(momo.LastQueryCancellationToken.IsCancellationRequested);

        var reloaded = await ReloadOrderAsync(env, order.Id);
        Assert.Equal(OrderStatus.Confirmed, reloaded.Status);
        Assert.Equal(PaymentStatus.Paid, reloaded.PaymentStatus);
        Assert.Equal("701005", reloaded.ProviderTransactionId);
        var tx = Assert.Single(await ReadTransactionsAsync(env, order.Id));
        Assert.Equal(PaymentTransactionStatus.Paid, tx.Status);
        Assert.Equal("701005", tx.TransId);
        var log = Assert.Single(await ReadLogsAsync(env, order.Id));
        Assert.Contains("MoMo Query", log.PerformedBy);
        Assert.Contains("701005", log.Note ?? "");
    }

    [Fact]
    public async Task PayWithMoMo_WithCanceledRequestAborted_ReusesPendingTransactionGracefully()
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, "pay013-pay-abort@test.vn");
        var order = await SeedMoMoOrderAsync(env, user);
        var providerOrderId = $"TNV_{order.Id}_701006";
        var seeded = await SeedTransactionAsync(env, order, providerOrderId);

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var http = CreateHttp(user, cts.Token);
        var momo = new FakeMoMoPaymentService();
        var controller = BuildCheckoutController(env, http, momo);

        var result = await controller.PayWithMoMo(order.Id);

        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal("Success", redirect.ActionName);
        Assert.Null(controller.TempData["Error"]);
        Assert.Equal(0, momo.CreateCallCount);
        var tx = Assert.Single(await ReadTransactionsAsync(env, order.Id));
        Assert.Equal(seeded.Id, tx.Id);
        Assert.Equal(providerOrderId, tx.ProviderOrderId);
        Assert.Equal(PaymentTransactionStatus.Pending, tx.Status);
    }

    [Fact]
    public async Task MoMoReturn_ValidNormalRequest_StillConfirmsAndRedirectsSuccess()
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, "pay013-valid-return@test.vn");
        var order = await SeedMoMoOrderAsync(env, user);
        var providerOrderId = $"TNV_{order.Id}_701007";
        await SeedTransactionAsync(env, order, providerOrderId);

        var http = CreateHttp(user);
        var controller = BuildCheckoutController(env, http, new FakeMoMoPaymentService());
        var result = await controller.MoMoReturn(BuildPayload(providerOrderId, order.DiscountedTotal, 701007));

        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal("Success", redirect.ActionName);
        Assert.False(string.IsNullOrWhiteSpace(controller.TempData["Success"] as string));
        var reloaded = await ReloadOrderAsync(env, order.Id);
        Assert.Equal(OrderStatus.Confirmed, reloaded.Status);
        Assert.Equal(PaymentStatus.Paid, reloaded.PaymentStatus);
        Assert.Equal("701007", reloaded.ProviderTransactionId);
    }

    // ---------------------------------------------------------------------
    // 3. Post-commit MoMo create failures preserve the Pending order and
    //    return a graceful response (never unhandled 500/exception).
    // ---------------------------------------------------------------------

    [Fact]
    public async Task PlaceOrder_WithCanceledRequestAbortedAndCreateThrowing_PreservesOrderAndRedirectsGracefully()
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, "pay013-place-abort@test.vn");
        var product = await SeedCartForPlaceOrderAsync(env);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var http = CreateHttp(user, cts.Token);
        var momo = new FakeMoMoPaymentService
        {
            CreateException = new OperationCanceledException("client disconnected")
        };
        var controller = BuildCheckoutController(env, http, momo);

        var result = await controller.PlaceOrder(ValidCheckoutVm());

        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal("Success", redirect.ActionName);
        var error = controller.TempData["Error"] as string;
        Assert.False(string.IsNullOrWhiteSpace(error));
        Assert.Contains("thử thanh toán lại", error!, StringComparison.OrdinalIgnoreCase);

        env.Db.ChangeTracker.Clear();
        var order = await env.Db.Orders.AsNoTracking().SingleAsync(o => o.UserId == user.Id);
        Assert.Equal(OrderStatus.Pending, order.Status);
        Assert.Equal(PaymentStatus.Pending, order.PaymentStatus);
        Assert.Equal(PaymentMethod.MoMo, order.PaymentMethod);
        Assert.Equal(450_000, order.Total);
        Assert.True(order.DiscountedTotal >= 450_000);
        var savedProduct = await env.Db.Products.AsNoTracking().SingleAsync(p => p.Id == product.Id);
        Assert.Equal(19, savedProduct.Stock);
        var tx = Assert.Single(await ReadTransactionsAsync(env, order.Id));
        Assert.Equal(PaymentTransactionStatus.Failed, tx.Status);
        Assert.Equal(1, momo.CreateCallCount);
        Assert.False(momo.LastCreateCancellationToken.IsCancellationRequested);
    }

    [Fact]
    public async Task PlaceOrderJson_WithCanceledRequestAbortedAndCreateThrowing_PreservesOrderAndReturnsGracefulJson()
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, "pay013-placejson-abort@test.vn");
        var product = await SeedCartForPlaceOrderAsync(env);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var http = CreateHttp(user, cts.Token);
        var momo = new FakeMoMoPaymentService
        {
            CreateException = new OperationCanceledException("client disconnected")
        };
        var controller = BuildCheckoutController(env, http, momo);

        var result = await controller.PlaceOrderJson(ValidCheckoutDto());

        var root = JsonRoot(result);
        Assert.True(root.GetProperty("success").GetBoolean());
        var orderId = root.GetProperty("orderId").GetInt32();
        Assert.True(orderId > 0);
        Assert.Equal(JsonValueKind.Null, root.GetProperty("momoPayUrl").ValueKind);
        Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("paymentError").GetString()));
        Assert.Contains("Success", root.GetProperty("redirectUrl").GetString() ?? "");

        env.Db.ChangeTracker.Clear();
        var order = await env.Db.Orders.AsNoTracking().SingleAsync(o => o.Id == orderId);
        Assert.Equal(OrderStatus.Pending, order.Status);
        Assert.Equal(PaymentStatus.Pending, order.PaymentStatus);
        Assert.Equal(PaymentMethod.MoMo, order.PaymentMethod);
        var savedProduct = await env.Db.Products.AsNoTracking().SingleAsync(p => p.Id == product.Id);
        Assert.Equal(19, savedProduct.Stock);
        var tx = Assert.Single(await ReadTransactionsAsync(env, order.Id));
        Assert.Equal(PaymentTransactionStatus.Failed, tx.Status);
        Assert.Equal(1, momo.CreateCallCount);
        Assert.False(momo.LastCreateCancellationToken.IsCancellationRequested);
    }

    [Fact]
    public async Task PlaceOrder_MoMoTimeoutFailure_PreservesPendingOrderAndAllowsRetry()
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, "pay013-timeout-retry@test.vn");
        var product = await SeedCartForPlaceOrderAsync(env);
        var http = CreateHttp(user);
        var momo = new FakeMoMoPaymentService
        {
            CreateFactory = _ => MoMoCreatePaymentResult.Failure("Kết nối tới cổng MoMo quá thời gian chờ. Vui lòng thử lại.")
        };
        var controller = BuildCheckoutController(env, http, momo);

        var result = await controller.PlaceOrder(ValidCheckoutVm());

        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal("Success", redirect.ActionName);
        var error = controller.TempData["Error"] as string;
        Assert.Contains("quá thời gian chờ", error!, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("thử thanh toán lại", error!, StringComparison.OrdinalIgnoreCase);

        env.Db.ChangeTracker.Clear();
        var order = await env.Db.Orders.AsNoTracking().SingleAsync(o => o.UserId == user.Id);
        Assert.Equal(OrderStatus.Pending, order.Status);
        Assert.Equal(PaymentStatus.Pending, order.PaymentStatus);
        var savedProduct = await env.Db.Products.AsNoTracking().SingleAsync(p => p.Id == product.Id);
        Assert.Equal(19, savedProduct.Stock);
        var failedTx = Assert.Single(await ReadTransactionsAsync(env, order.Id));
        Assert.Equal(PaymentTransactionStatus.Failed, failedTx.Status);
        Assert.Equal(-1, failedTx.ResultCode);

        // Retry from Success/details is still available and creates a fresh usable transaction.
        momo.CreateFactory = o => MoMoCreatePaymentResult.Success(
            $"https://pay.momo.test/retry/{o.Id}", $"TNV_{o.Id}_701099", $"REQ-{o.Id}-retry");
        var retryController = BuildCheckoutController(env, http, momo);
        var retryResult = await retryController.PayWithMoMo(order.Id);
        var retryRedirect = Assert.IsType<RedirectToActionResult>(retryResult);
        Assert.Equal("Success", retryRedirect.ActionName);
        Assert.Null(retryController.TempData["Error"]);
        Assert.Equal(2, momo.CreateCallCount);

        var txs = await ReadTransactionsAsync(env, order.Id);
        var usable = Assert.Single(txs, t => t.Status == PaymentTransactionStatus.Pending);
        Assert.Equal($"TNV_{order.Id}_701099", usable.ProviderOrderId);
        Assert.Equal($"https://pay.momo.test/retry/{order.Id}", usable.PayUrl);
        var reloaded = await ReloadOrderAsync(env, order.Id);
        Assert.Equal(OrderStatus.Pending, reloaded.Status);
        Assert.Equal(PaymentStatus.Pending, reloaded.PaymentStatus);
    }
}

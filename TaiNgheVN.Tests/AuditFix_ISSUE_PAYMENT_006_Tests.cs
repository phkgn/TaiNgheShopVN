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

namespace TaiNgheVN.Tests;

/// <summary>
/// Regression tests for ISSUE-PAYMENT-006:
/// The Checkout/Success page must derive paid/success state strictly from the payment
/// SSOT (PaymentStatus / OrderStatus), never from "OrderStatus is not Pending".
/// Cancelled, refunded, confirmed-but-unpaid and other non-paid states must stop
/// polling and render their real state instead of "Thanh toán thành công".
/// </summary>
public class AuditFix_ISSUE_PAYMENT_006_Tests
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

    private sealed class FakePaymentGateway : IPaymentGateway
    {
        public Task<PaymentResult> ProcessPayment(Order order)
            => Task.FromResult(PaymentResult.Success($"MOCK-{order.Id}", "Mock approved."));
    }

    private sealed class FakeMoMoPaymentService : IMoMoPaymentService
    {
        public Task<MoMoCreatePaymentResult> CreatePaymentAsync(Order order, string redirectUrl, string ipnUrl, CancellationToken cancellationToken = default)
            => Task.FromResult(MoMoCreatePaymentResult.Success($"https://pay.momo.test/{order.Id}", $"TNV_{order.Id}_700001", $"REQ-{order.Id}"));

        public Task<MoMoQueryPaymentResult> QueryPaymentAsync(string momoOrderId, CancellationToken cancellationToken = default)
            => Task.FromResult(MoMoQueryPaymentResult.Failure("No pending gateway result in payment-poll tests."));

        public bool VerifyCallbackSignature(MoMoCallbackPayload payload) => true;

        public bool TryParseOrderId(string? momoOrderId, out int orderId)
        {
            orderId = 0;
            if (string.IsNullOrWhiteSpace(momoOrderId) || !momoOrderId.StartsWith("TNV_", StringComparison.Ordinal))
                return false;
            var parts = momoOrderId.Split('_');
            return parts.Length >= 3 && int.TryParse(parts[1], out orderId) && orderId > 0;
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
        services.Configure<MoMoOptions>(_ => { });
        services.Configure<VietQrOptions>(_ => { });
        services.AddScoped<IProductRepository, ProductRepository>();
        services.AddScoped<IOrderRepository, OrderRepository>();
        services.AddScoped<StockService>();
        services.AddScoped<IEmailSender, NullEmailSender>();
        services.AddScoped<IMoMoPaymentService, FakeMoMoPaymentService>();
        services.AddScoped<IPaymentGateway, FakePaymentGateway>();
        services.AddSingleton<IHubContext<AdminHub>, NoopHubContext<AdminHub>>();

        var root = services.BuildServiceProvider();
        var scope = root.CreateScope();
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<AppDbContext>();
        // DB-011 guard: always use the real EF migration pipeline, never EnsureCreated.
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
            FullName = "Payment Poll User",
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
            ShippingName = "Payment Poll User",
            ShippingAddress = "123 Poll Street",
            ShippingPhone = "0901234567",
            OrderDate = DateTime.UtcNow,
            PaidAtUtc = paymentStatus == PaymentStatus.Paid ? DateTime.UtcNow.AddMinutes(-2) : null,
            PaidAmount = paymentStatus == PaymentStatus.Paid ? total : null,
            ProviderTransactionId = paymentStatus == PaymentStatus.Paid ? $"TX-{Guid.NewGuid():N}" : null,
            ProviderOrderId = paymentStatus == PaymentStatus.Paid ? $"TNV_{Guid.NewGuid():N}" : null
        };
        env.Db.Orders.Add(order);
        await env.Db.SaveChangesAsync();
        env.Db.ChangeTracker.Clear();
        return order;
    }

    private static CheckoutController BuildCheckoutController(TestEnv env, DefaultHttpContext http)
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
            new FakePaymentGateway(),
            new FakeMoMoPaymentService(),
            Options.Create(new MoMoOptions()),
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

    private static string ReadSuccessView()
        => File.ReadAllText(ResolveRepoFile("TaiNgheVN.Web", "Views", "Checkout", "Success.cshtml"))
            .Replace("\r\n", "\n");

    private static string ExtractBetween(string text, string startMarker, string endMarker)
    {
        var start = text.IndexOf(startMarker, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Missing expected marker in source: {startMarker}");
        var end = text.IndexOf(endMarker, start + startMarker.Length, StringComparison.Ordinal);
        Assert.True(end > start, $"Missing expected end marker after {startMarker}: {endMarker}");
        return text.Substring(start, end - start);
    }

    private static string ExtractTopRazorBlock(string view)
    {
        var start = view.IndexOf("@{", StringComparison.Ordinal);
        Assert.True(start >= 0, "Success view must declare its display-state Razor block.");
        var end = view.IndexOf("\n}", start, StringComparison.Ordinal);
        Assert.True(end > start, "Success view Razor block must be closed.");
        return view.Substring(start, end - start);
    }

    private static string ExtractVarBlock(string topRazor, string variableName, string nextVariableName)
    {
        var start = topRazor.IndexOf("var " + variableName, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Missing Razor variable: {variableName}");
        var end = topRazor.IndexOf("var " + nextVariableName, start, StringComparison.Ordinal);
        Assert.True(end > start, $"Missing following Razor variable: {nextVariableName}");
        return topRazor.Substring(start, end - start);
    }

    // ---------------------------------------------------------------------
    // 1. PaymentStatus API contract: explicit isPaid from PaymentStatus SSOT
    // ---------------------------------------------------------------------

    [Theory]
    [InlineData(PaymentMethod.MoMo, OrderStatus.Pending, PaymentStatus.Paid, true)]
    [InlineData(PaymentMethod.MoMo, OrderStatus.Confirmed, PaymentStatus.Paid, true)]
    [InlineData(PaymentMethod.BankTransfer, OrderStatus.Confirmed, PaymentStatus.Paid, true)]
    [InlineData(PaymentMethod.MoMo, OrderStatus.Pending, PaymentStatus.Pending, false)]
    [InlineData(PaymentMethod.BankTransfer, OrderStatus.Pending, PaymentStatus.PendingConfirmation, false)]
    [InlineData(PaymentMethod.MoMo, OrderStatus.Confirmed, PaymentStatus.Pending, false)]
    [InlineData(PaymentMethod.BankTransfer, OrderStatus.Confirmed, PaymentStatus.Unpaid, false)]
    [InlineData(PaymentMethod.MoMo, OrderStatus.Processing, PaymentStatus.Pending, false)]
    [InlineData(PaymentMethod.BankTransfer, OrderStatus.Shipped, PaymentStatus.Unpaid, false)]
    [InlineData(PaymentMethod.MoMo, OrderStatus.Cancelled, PaymentStatus.Pending, false)]
    [InlineData(PaymentMethod.BankTransfer, OrderStatus.Cancelled, PaymentStatus.Unpaid, false)]
    [InlineData(PaymentMethod.BankTransfer, OrderStatus.Delivered, PaymentStatus.Refunded, false)]
    public async Task PaymentStatus_ExposesIsPaidOnlyForPaidPaymentState_AndPreservesContract(
        PaymentMethod method,
        OrderStatus status,
        PaymentStatus paymentStatus,
        bool expectedIsPaid)
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, $"p6-status-{method}-{status}-{paymentStatus}@pay006.test");
        var order = await SeedOrderAsync(env, user, method, status, paymentStatus);
        var http = CreateHttp(user);
        var controller = BuildCheckoutController(env, http);

        var result = await controller.PaymentStatus(order.Id);

        var json = Assert.IsType<JsonResult>(result);
        Assert.NotNull(json.Value);
        var raw = JsonSerializer.Serialize(json.Value);
        using var doc = JsonDocument.Parse(raw);
        var root = doc.RootElement;

        Assert.True(root.GetProperty("success").GetBoolean());
        Assert.Equal(order.Id, root.GetProperty("orderId").GetInt32());
        Assert.Equal(status.ToString(), root.GetProperty("status").GetString());
        Assert.Equal(paymentStatus.ToString(), root.GetProperty("paymentStatus").GetString());
        Assert.Equal(method.ToString(), root.GetProperty("paymentMethod").GetString());
        Assert.Equal(order.DiscountedTotal, root.GetProperty("total").GetInt64());
        Assert.True(root.TryGetProperty("paidAtUtc", out _));
        Assert.True(root.TryGetProperty("paidAmount", out _));
        Assert.True(root.TryGetProperty("providerTransactionId", out _));
        Assert.True(root.TryGetProperty("providerOrderId", out _));
        Assert.True(root.TryGetProperty("isPaid", out var isPaid), "PaymentStatus response must expose explicit isPaid flag.");
        Assert.Equal(expectedIsPaid, isPaid.GetBoolean());
        Assert.Equal(paymentStatus == PaymentStatus.Paid, isPaid.GetBoolean());
    }

    // ---------------------------------------------------------------------
    // 2. Success Razor initial render: cancelled/refunded/confirmed-unpaid
    //    must not render paid-success copy or payment panels
    // ---------------------------------------------------------------------

    [Fact]
    public void SuccessView_InitialRender_DistinguishesCancelledRefundedAndConfirmedUnpaidStates()
    {
        var view = ReadSuccessView();
        var top = ExtractTopRazorBlock(view);

        Assert.Contains("Model.Status == OrderStatus.Cancelled", top);
        Assert.Contains("Model.PaymentStatus == PaymentStatus.Refunded", top);
        Assert.Contains("isCancelled", top);
        Assert.Contains("isRefunded", top);

        // Payment panels must never render for refunded/cancelled orders.
        var momoLine = top.Split('\n').Single(l => l.Contains("var isPendingMoMo", StringComparison.Ordinal));
        Assert.Contains("!isPaid", momoLine);
        Assert.Contains("!isRefunded", momoLine);
        var vietQrLine = top.Split('\n').Single(l => l.Contains("var isPendingVietQr", StringComparison.Ordinal));
        Assert.Contains("!isPaid", vietQrLine);
        Assert.Contains("!isRefunded", vietQrLine);
        var unconfiguredLine = top.Split('\n').Single(l => l.Contains("var isPendingBankTransferUnconfigured", StringComparison.Ordinal));
        Assert.Contains("!isPaid", unconfiguredLine);
        Assert.Contains("!isRefunded", unconfiguredLine);

        var iconExpr = ExtractVarBlock(top, "confirmIconClass", "confirmHeadingText");
        Assert.Contains("isCancelled", iconExpr);
        Assert.Contains("isRefunded", iconExpr);
        Assert.Contains("isOnlineUnpaid", iconExpr);

        var headingExpr = ExtractVarBlock(top, "confirmHeadingText", "confirmSubtitleText");
        Assert.Contains("isCancelled", headingExpr);
        Assert.Contains("isRefunded", headingExpr);
        Assert.Contains("isOnlineUnpaid", headingExpr);
        Assert.Contains("Đơn hàng đã hủy", headingExpr);
        Assert.Contains("hoàn tiền", headingExpr);
        Assert.Contains("Thanh toán thành công", headingExpr);
        Assert.Contains("Đặt hàng thành công", headingExpr);

        var subtitleExpr = ExtractVarBlock(top, "confirmSubtitleText", "isPendingOnline");
        Assert.Contains("isCancelled", subtitleExpr);
        Assert.Contains("isRefunded", subtitleExpr);
        Assert.Contains("isOnlineUnpaid", subtitleExpr);
        Assert.Contains("liên hệ", subtitleExpr);
        Assert.Contains("hoàn tiền", subtitleExpr);

        // The Razor markup must actually render the computed state copy.
        Assert.Contains("id=\"confirmIcon\"", view);
        Assert.Contains("@confirmIconClass", view);
        Assert.Contains("id=\"confirmHeading\">@confirmHeadingText</h1>", view);
        Assert.Contains("id=\"confirmSubtitle\">@confirmSubtitleText</p>", view);
        Assert.Contains("id=\"paymentStatusBadge\"", view);
        Assert.Contains("PaymentStatusHelper.GetBadgeClass(Model.PaymentStatus)", view);
        Assert.Contains("PaymentStatusHelper.GetDisplayName(Model.PaymentStatus)", view);
    }

    // ---------------------------------------------------------------------
    // 3. Success polling JS: only Paid marks paid; cancelled/refunded/unpaid
    //    render their own state and stop polling
    // ---------------------------------------------------------------------

    [Fact]
    public void SuccessView_Polling_OnlyMarksPaidForPaidPayment_AndStopsOnTerminalStates()
    {
        var view = ReadSuccessView();
        // ISSUE-AUTH-006: the inline script now carries the per-request CSP nonce attribute.
        var script = ExtractBetween(view, "<script", "</script>");

        // Root cause: any status !== Pending was treated as paid success.
        Assert.DoesNotContain("status !== 'Pending'", script);
        Assert.DoesNotContain("status !== \"Pending\"", script);

        var checkStatus = ExtractBetween(script, "async function checkStatus(evt)", "if (btnCheck)");
        Assert.Contains("fetch(statusUrl", checkStatus);
        Assert.Contains("if (inFlight) return;", checkStatus);
        Assert.Contains("res.ok", checkStatus);
        Assert.Contains("data.success", checkStatus);
        Assert.Contains("if (stopped) return;", checkStatus);

        var cancelledCheck = checkStatus.IndexOf("data.status === 'Cancelled'", StringComparison.Ordinal);
        var refundedCheck = checkStatus.IndexOf("data.paymentStatus === 'Refunded'", StringComparison.Ordinal);
        var paidCheck = checkStatus.IndexOf("data.paymentStatus === 'Paid'", StringComparison.Ordinal);
        var unpaidMark = checkStatus.IndexOf("markUnpaid(data)", StringComparison.Ordinal);
        Assert.True(cancelledCheck >= 0, "Cancelled order status must be handled explicitly.");
        Assert.True(refundedCheck >= 0, "Refunded payment status must be handled explicitly.");
        Assert.True(paidCheck >= 0, "Paid payment status must be the only success trigger.");
        Assert.True(unpaidMark >= 0, "Non-paid fulfillment status must stop polling without claiming payment.");
        Assert.True(cancelledCheck < paidCheck, "Cancelled must be evaluated before Paid so cancelled+paid never shows success.");
        Assert.True(refundedCheck < paidCheck, "Refunded must be evaluated before Paid.");
        Assert.True(paidCheck < unpaidMark, "Paid branch must resolve before the generic unpaid fulfillment branch.");
        Assert.Contains("markCancelled(data)", checkStatus);
        Assert.Contains("markRefunded(data)", checkStatus);
        Assert.Contains("markPaid(data)", checkStatus);
        Assert.Contains("fulfilledWithoutPayment", checkStatus);

        var paidConditionIdx = checkStatus.IndexOf("data.paymentStatus === 'Paid'", StringComparison.Ordinal);
        var paidCallIdx = checkStatus.IndexOf("markPaid(data)", StringComparison.Ordinal);
        Assert.True(paidCallIdx > paidConditionIdx, "markPaid must be guarded by PaymentStatus === Paid.");

        var stopPolling = ExtractBetween(script, "function stopPolling()", "function stopAutoPolling()");
        Assert.Contains("stopped = true", stopPolling);
        Assert.Contains("clearTimeout(timer)", stopPolling);

        var markPaid = ExtractBetween(script, "function markPaid(", "function markCancelled(");
        Assert.Contains("stopPolling();", markPaid);
        Assert.Contains("updateStatusLabels(data)", markPaid);
        Assert.Contains("removePaymentPanels()", markPaid);
        Assert.Contains("Thanh toán thành công", markPaid);
        Assert.Contains("Đơn hàng đã được xác nhận thanh toán!", markPaid);
        Assert.Contains("'success'", markPaid);

        var markCancelled = ExtractBetween(script, "function markCancelled(", "function markRefunded(");
        Assert.Contains("stopPolling();", markCancelled);
        Assert.Contains("updateStatusLabels(data)", markCancelled);
        Assert.Contains("removePaymentPanels()", markCancelled);
        Assert.Contains("Đơn hàng đã hủy", markCancelled);
        Assert.Contains("liên hệ", markCancelled);
        Assert.Contains("hoàn tiền", markCancelled);
        Assert.DoesNotContain("Thanh toán thành công", markCancelled);
        Assert.DoesNotContain("'success'", markCancelled);

        var markRefunded = ExtractBetween(script, "function markRefunded(", "function markUnpaid(");
        Assert.Contains("stopPolling();", markRefunded);
        Assert.Contains("updateStatusLabels(data)", markRefunded);
        Assert.Contains("removePaymentPanels()", markRefunded);
        Assert.Contains("hoàn tiền", markRefunded);
        Assert.DoesNotContain("Thanh toán thành công", markRefunded);

        var markUnpaid = ExtractBetween(script, "function markUnpaid(", "async function checkStatus(evt)");
        Assert.Contains("stopPolling();", markUnpaid);
        Assert.Contains("updateStatusLabels(data)", markUnpaid);
        Assert.Contains("removePaymentPanels()", markUnpaid);
        Assert.Contains("Chờ xác nhận thanh toán", markUnpaid);
        Assert.Contains("liên hệ", markUnpaid);
        Assert.DoesNotContain("Thanh toán thành công", markUnpaid);

        // ISSUE-PAYMENT-010: bounded recursive polling with backoff, in-flight guard,
        // explicit bounded sync POST, and focus/visibility refresh remain in place.
        Assert.DoesNotContain("setInterval", script);
        Assert.Contains("setTimeout", script);
        Assert.Contains("3000", script);
        Assert.Contains("5000", script);
        Assert.Contains("10000", script);
        Assert.Contains("30000", script);
        Assert.Contains("inFlight", script);
        Assert.Contains("syncUrl", script);
        Assert.Contains("method: 'POST'", script);
        Assert.Contains("RequestVerificationToken", script);
        Assert.Contains("window.addEventListener('focus', checkStatus)", script);
        Assert.Contains("visibilitychange", script);
        Assert.Contains("document.hidden", script);
        Assert.Contains("btnCheck.addEventListener('click', checkStatus)", script);
        Assert.Contains("paymentStatusLabels", script);
        Assert.Contains("paymentStatusBadge", script);
        Assert.Contains("orderStatusLabels", script);
    }
}

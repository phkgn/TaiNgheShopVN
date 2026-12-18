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
using TaiNgheVN.Web.Areas.Admin.Models;
using TaiNgheVN.Web.Controllers;
using TaiNgheVN.Web.Controllers.Api;
using TaiNgheVN.Web.Hubs;
using TaiNgheVN.Web.Models;
using TaiNgheVN.Web.Services;
using AdminOrdersController = TaiNgheVN.Web.Areas.Admin.Controllers.OrdersController;

namespace TaiNgheVN.Tests;

/// <summary>
/// Regression tests for ISSUE-PAYMENT-002: payment state must be a first-class SSOT on Order
/// (PaymentStatus / PaidAtUtc / PaidAmount / ProviderTransactionId / ProviderOrderId), separate
/// from the fulfillment Order.Status state machine, across checkout, VietQR notice, admin
/// reconciliation, MoMo callbacks, customer cancel, views/API and legacy data migration.
/// </summary>
public class AuditFix_ISSUE_PAYMENT_002_Tests
{
    private const string PreviousMigration = "20261217135109_AddReturnRequestIdempotencyKey";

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
        public bool CreateSucceeds { get; set; }
        public MoMoQueryPaymentResult QueryResult { get; set; } = MoMoQueryPaymentResult.Failure("Not used in payment-state tests.");
        public string? LastQueryOrderId { get; private set; }

        public Task<MoMoCreatePaymentResult> CreatePaymentAsync(Order order, string redirectUrl, string ipnUrl, CancellationToken cancellationToken = default)
            => Task.FromResult(CreateSucceeds
                ? MoMoCreatePaymentResult.Success($"https://pay.momo.test/{order.Id}", $"TNV_{order.Id}_900001", $"REQ-{order.Id}")
                : MoMoCreatePaymentResult.Failure("Not configured in this test."));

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
        services.AddSingleton<ICartService>(cart);
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<IWebHostEnvironment>(new FakeWebHostEnvironment(environmentName));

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
            new(ClaimTypes.Email, user.Email ?? ""),
            new("sub", user.Id)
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

    private static async Task<AppUser> CreateUserAsync(TestEnv env, string email, string fullName = "Payment 002 User")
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

    private static async Task<Order> SeedOrderAsync(
        TestEnv env,
        AppUser user,
        PaymentMethod method,
        OrderStatus status,
        long total = 200_000)
    {
        var order = new Order
        {
            UserId = user.Id,
            Status = status,
            PaymentMethod = method,
            Total = total,
            DiscountedTotal = total,
            PointsEarned = (int)(total / 10_000),
            ShippingName = user.FullName ?? "Payment Test User",
            ShippingAddress = "123 Payment Street",
            ShippingPhone = "0901234567",
            OrderDate = DateTime.UtcNow
        };
        env.Db.Orders.Add(order);
        await env.Db.SaveChangesAsync();
        return order;
    }

    private static async Task<(Product Product, Order Order)> SeedCancelablePendingOrderAsync(
        TestEnv env,
        AppUser user,
        PaymentMethod method,
        string couponCode)
    {
        var product = new Product
        {
            Name = "Payment002 Headphone",
            Price = 100_000,
            Stock = 3
        };
        env.Db.Products.Add(product);
        env.Db.Coupons.Add(new Coupon
        {
            Code = couponCode,
            DiscountPercent = 10,
            MaxUsage = 5,
            TimesUsed = 1,
            IsActive = true
        });
        await env.Db.SaveChangesAsync();

        var order = new Order
        {
            UserId = user.Id,
            Status = OrderStatus.Pending,
            PaymentMethod = method,
            Total = 200_000,
            DiscountedTotal = 200_000,
            CouponCode = couponCode,
            ShippingName = user.FullName ?? "Payment Test User",
            ShippingAddress = "123 Payment Street",
            ShippingPhone = "0901234567",
            OrderDate = DateTime.UtcNow,
            OrderItems = new List<OrderItem>
            {
                new() { ProductId = product.Id, VariantId = null, Quantity = 2, UnitPrice = 100_000 }
            }
        };
        env.Db.Orders.Add(order);
        await env.Db.SaveChangesAsync();
        return (product, order);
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
            Microsoft.Extensions.Logging.Abstractions.NullLogger<AccountController>.Instance);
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
        string environmentName = "Development")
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
            // MoMo flow tests exercise configured MoMo credentials; unconfigured MoMo is now
            // rejected before order creation (ISSUE-PAYMENT-008).
            Options.Create(new MoMoOptions
            {
                PartnerCode = "MOMOTEST",
                AccessKey = "test-access-key",
                SecretKey = "test-secret-key"
            }),
            new StockService(env.Db),
            new ConfigurationBuilder().Build(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<CheckoutController>.Instance,
            new FakeWebHostEnvironment(environmentName),
            Options.Create(new VietQrOptions()));
        var ctx = new ControllerContext { HttpContext = http };
        controller.ControllerContext = ctx;
        controller.TempData = new TempDataDictionary(http, new DummyTempDataProvider());
        controller.Url = new TestUrlHelper(new ActionContext { HttpContext = http, RouteData = new RouteData() });
        return controller;
    }

    private sealed record PaymentRow(
        string? PaymentStatus,
        string? PaidAtUtc,
        long? PaidAmount,
        string? ProviderTransactionId,
        string? ProviderOrderId);

    private static async Task<PaymentRow> ReadPaymentAsync(TestEnv env, int orderId)
    {
        await using var cmd = env.Connection.CreateCommand();
        cmd.CommandText = "SELECT \"PaymentStatus\", \"PaidAtUtc\", \"PaidAmount\", \"ProviderTransactionId\", \"ProviderOrderId\" FROM \"Orders\" WHERE \"Id\" = $id";
        var p = cmd.CreateParameter();
        p.ParameterName = "$id";
        p.Value = orderId;
        cmd.Parameters.Add(p);
        await using var reader = await cmd.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync(), $"Order #{orderId} not found.");
        return new PaymentRow(
            reader.IsDBNull(0) ? null : reader.GetString(0),
            reader.IsDBNull(1) ? null : reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetInt64(2),
            reader.IsDBNull(3) ? null : reader.GetString(3),
            reader.IsDBNull(4) ? null : reader.GetString(4));
    }

    /// <summary>
    /// Invokes Admin.OrdersController.UpdateStatus with the optional providerTransactionId when
    /// that surface exists; falls back to the legacy 2-parameter signature so the red test still
    /// compiles and reproduces the old behavior before the fix.
    /// </summary>
    private static async Task<IActionResult> InvokeUpdateStatusAsync(
        AdminOrdersController controller,
        int orderId,
        OrderStatus newStatus,
        string? providerTransactionId)
    {
        var methods = typeof(AdminOrdersController)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .Where(m => m.Name == nameof(AdminOrdersController.UpdateStatus))
            .ToArray();
        var with3 = methods.FirstOrDefault(m => m.GetParameters().Length == 3);
        var method = with3 ?? methods.First(m => m.GetParameters().Length == 2);
        var args = with3 is not null
            ? new object?[] { orderId, newStatus, providerTransactionId }
            : new object?[] { orderId, newStatus };
        var task = (Task<IActionResult>)method.Invoke(controller, args)!;
        return await task;
    }

    private static string? GetPaymentStatusString(object? entity)
        => entity?.GetType().GetProperty("PaymentStatus")?.GetValue(entity)?.ToString();

    /// <summary>
    /// Invokes the admin legacy online settlement action. Accepts the generalized action name
    /// (ConfirmLegacyOnlinePayment) and falls back to the previous BankTransfer-only name so the
    /// red test compiles and reproduces the old dead-end behavior before the fix.
    /// </summary>
    private static async Task<IActionResult> InvokeLegacySettlementAsync(
        AdminOrdersController controller,
        int orderId,
        string? providerTransactionId)
    {
        var all = typeof(AdminOrdersController)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .Where(m => m.GetParameters().Length == 2)
            .ToArray();
        var method = all.FirstOrDefault(m => m.Name == "ConfirmLegacyOnlinePayment")
            ?? all.FirstOrDefault(m => m.Name == "ConfirmBankTransferPayment");
        Assert.NotNull(method);
        var task = (Task<IActionResult>)method!.Invoke(controller, new object?[] { orderId, providerTransactionId })!;
        return await task;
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

    private static CheckoutViewModel BuildCheckoutVm(PaymentMethod method) => new()
    {
        ShippingName = "Payment Test User",
        ShippingProvince = "Thành phố Hồ Chí Minh",
        ShippingDistrict = "Quận Tân Phú",
        ShippingAddress = "123 Payment Street",
        ShippingPhone = "0901234567",
        PaymentMethod = method,
        SaveAddress = false
    };

    // ---------------------------------------------------------------------
    // 1. Order creation sets initial payment state per method
    // ---------------------------------------------------------------------

    [Theory]
    [InlineData(PaymentMethod.COD, "Unpaid")]
    [InlineData(PaymentMethod.BankTransfer, "Pending")]
    [InlineData(PaymentMethod.MoMo, "Pending")]
    public async Task PlaceOrder_SetsInitialPaymentState_PerPaymentMethod(PaymentMethod method, string expectedStatus)
    {
        using var env = CreateEnv();
        var user = await CreateUserAsync(env, $"create-{method}@pay002.test");
        var product = new Product { Name = "Pay002 Headphone", Price = 100_000, Stock = 10 };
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

        var http = CreateHttp(user);
        var momo = new FakeMoMoPaymentService { CreateSucceeds = true };
        var controller = BuildCheckoutController(env, user, http, momo);

        var result = await controller.PlaceOrder(BuildCheckoutVm(method));

        Assert.IsType<RedirectToActionResult>(result);
        env.Db.ChangeTracker.Clear();
        var order = await env.Db.Orders.AsNoTracking().SingleAsync(o => o.UserId == user.Id);
        var row = await ReadPaymentAsync(env, order.Id);

        Assert.Equal(expectedStatus, row.PaymentStatus);
        Assert.Null(row.PaidAtUtc);
        Assert.Null(row.PaidAmount);
        Assert.Null(row.ProviderTransactionId);
        Assert.Equal(OrderStatus.Pending, order.Status);
        if (method == PaymentMethod.MoMo)
            Assert.False(string.IsNullOrWhiteSpace(row.ProviderOrderId), "MoMo create must persist ProviderOrderId for reconciliation.");
        else
            Assert.Null(row.ProviderOrderId);
    }

    // ---------------------------------------------------------------------
    // 2. BankTransfer notice persists a real payment state (not just a log)
    // ---------------------------------------------------------------------

    [Fact]
    public async Task ConfirmBankTransferNotice_PersistsPendingConfirmation_AndIsIdempotent()
    {
        using var env = CreateEnv();
        var user = await CreateUserAsync(env, "bank-notice@pay002.test");
        var order = await SeedOrderAsync(env, user, PaymentMethod.BankTransfer, OrderStatus.Pending);
        var http = CreateHttp(user);
        var controller = BuildCheckoutController(env, user, http, new FakeMoMoPaymentService());

        var first = await controller.ConfirmBankTransferNotice(order.Id);
        var second = await controller.ConfirmBankTransferNotice(order.Id);

        Assert.IsType<RedirectToActionResult>(first);
        Assert.IsType<RedirectToActionResult>(second);

        env.Db.ChangeTracker.Clear();
        var reloaded = await env.Db.Orders.AsNoTracking().SingleAsync(o => o.Id == order.Id);
        Assert.Equal(OrderStatus.Pending, reloaded.Status);

        var row = await ReadPaymentAsync(env, order.Id);
        Assert.Equal("PendingConfirmation", row.PaymentStatus);
        Assert.Null(row.PaidAtUtc);
        Assert.Null(row.PaidAmount);
        Assert.Null(row.ProviderTransactionId);

        var logs = await env.Db.OrderLogs.AsNoTracking().Where(l => l.OrderId == order.Id).ToListAsync();
        Assert.Single(logs);
        Assert.Equal("Customer VietQR", logs[0].PerformedBy);
        Assert.Equal(OrderStatus.Pending, logs[0].NewStatus);
    }

    // ---------------------------------------------------------------------
    // 3. Admin BankTransfer confirmation requires a real bank transaction code
    // ---------------------------------------------------------------------

    [Fact]
    public async Task AdminUpdateStatus_BankTransferConfirm_WithoutTransactionCode_IsRejected()
    {
        using var env = CreateEnv();
        var admin = await CreateUserAsync(env, "admin-nocode@pay002.test", "Admin User");
        var customer = await CreateUserAsync(env, "buyer-nocode@pay002.test");
        var order = await SeedOrderAsync(env, customer, PaymentMethod.BankTransfer, OrderStatus.Pending, 350_000);
        var controller = BuildAdminOrdersController(env, admin, CreateHttp(admin, "Admin"));

        var result = await controller.UpdateStatus(order.Id, OrderStatus.Confirmed);

        Assert.IsType<RedirectToActionResult>(result);
        Assert.False(string.IsNullOrWhiteSpace(controller.TempData["Error"] as string),
            "Confirming a BankTransfer order without a bank transaction code must be rejected.");

        env.Db.ChangeTracker.Clear();
        var reloaded = await env.Db.Orders.AsNoTracking().SingleAsync(o => o.Id == order.Id);
        Assert.Equal(OrderStatus.Pending, reloaded.Status);

        var row = await ReadPaymentAsync(env, order.Id);
        Assert.NotEqual("Paid", row.PaymentStatus);
        Assert.Null(row.ProviderTransactionId);
        Assert.Null(row.PaidAtUtc);
        Assert.False(await env.Db.OrderLogs.AsNoTracking().AnyAsync(l => l.OrderId == order.Id));
    }

    [Fact]
    public async Task AdminUpdateStatus_BankTransferConfirm_WithTransactionCode_PersistsPaidFields()
    {
        using var env = CreateEnv();
        var admin = await CreateUserAsync(env, "admin-code@pay002.test", "Admin User");
        var customer = await CreateUserAsync(env, "buyer-code@pay002.test");
        var order = await SeedOrderAsync(env, customer, PaymentMethod.BankTransfer, OrderStatus.Pending, 350_000);
        var controller = BuildAdminOrdersController(env, admin, CreateHttp(admin, "Admin"));

        var result = await InvokeUpdateStatusAsync(controller, order.Id, OrderStatus.Confirmed, "VCB-261217-0001");

        Assert.IsType<RedirectToActionResult>(result);
        Assert.Null(controller.TempData["Error"]);
        Assert.False(string.IsNullOrWhiteSpace(controller.TempData["Success"] as string));

        env.Db.ChangeTracker.Clear();
        var reloaded = await env.Db.Orders.AsNoTracking().SingleAsync(o => o.Id == order.Id);
        Assert.Equal(OrderStatus.Confirmed, reloaded.Status);

        var row = await ReadPaymentAsync(env, order.Id);
        Assert.Equal("Paid", row.PaymentStatus);
        Assert.Equal("VCB-261217-0001", row.ProviderTransactionId);
        Assert.Equal(350_000, row.PaidAmount);
        Assert.False(string.IsNullOrWhiteSpace(row.PaidAtUtc));
        Assert.Null(row.ProviderOrderId);
    }

    [Fact]
    public async Task AdminUpdateStatus_BankTransferConfirm_DuplicateTransactionCode_IsRejected()
    {
        using var env = CreateEnv();
        var admin = await CreateUserAsync(env, "admin-dup@pay002.test", "Admin User");
        var customer = await CreateUserAsync(env, "buyer-dup@pay002.test");
        var first = await SeedOrderAsync(env, customer, PaymentMethod.BankTransfer, OrderStatus.Pending, 100_000);
        var second = await SeedOrderAsync(env, customer, PaymentMethod.BankTransfer, OrderStatus.Pending, 120_000);
        var controller = BuildAdminOrdersController(env, admin, CreateHttp(admin, "Admin"));

        await InvokeUpdateStatusAsync(controller, first.Id, OrderStatus.Confirmed, "MB-UNIQUE-777");
        var result = await InvokeUpdateStatusAsync(controller, second.Id, OrderStatus.Confirmed, "MB-UNIQUE-777");

        Assert.IsType<RedirectToActionResult>(result);
        Assert.False(string.IsNullOrWhiteSpace(controller.TempData["Error"] as string),
            "A bank transaction code already used by another order must be rejected.");

        env.Db.ChangeTracker.Clear();
        var reloaded = await env.Db.Orders.AsNoTracking().SingleAsync(o => o.Id == second.Id);
        Assert.Equal(OrderStatus.Pending, reloaded.Status);
        var row = await ReadPaymentAsync(env, second.Id);
        Assert.NotEqual("Paid", row.PaymentStatus);
        Assert.Null(row.ProviderTransactionId);
    }

    [Fact]
    public async Task AdminConfirmLegacyOnlinePayment_BankTransferConfirmedUnpaid_RequiresCodeAndPersistsPaid()
    {
        using var env = CreateEnv();
        var admin = await CreateUserAsync(env, "admin-legacy-bank@pay002.test", "Admin User");
        var customer = await CreateUserAsync(env, "buyer-legacy-bank@pay002.test");
        var order = await SeedOrderAsync(env, customer, PaymentMethod.BankTransfer, OrderStatus.Confirmed, 275_000);
        var controller = BuildAdminOrdersController(env, admin, CreateHttp(admin, "Admin"));

        // Missing/blank code must be rejected.
        var rejected = await InvokeLegacySettlementAsync(controller, order.Id, "   ");
        Assert.IsType<RedirectToActionResult>(rejected);
        Assert.False(string.IsNullOrWhiteSpace(controller.TempData["Error"] as string));
        Assert.NotEqual("Paid", (await ReadPaymentAsync(env, order.Id)).PaymentStatus);
        controller.TempData.Remove("Error");

        // Valid code persists payment proof without changing fulfillment status.
        var accepted = await InvokeLegacySettlementAsync(controller, order.Id, "ACB-261217-9988");
        Assert.IsType<RedirectToActionResult>(accepted);
        Assert.Null(controller.TempData["Error"]);
        env.Db.ChangeTracker.Clear();
        var reloaded = await env.Db.Orders.AsNoTracking().SingleAsync(o => o.Id == order.Id);
        Assert.Equal(OrderStatus.Confirmed, reloaded.Status);
        var row = await ReadPaymentAsync(env, order.Id);
        Assert.Equal("Paid", row.PaymentStatus);
        Assert.Equal("ACB-261217-9988", row.ProviderTransactionId);
        Assert.Equal(275_000, row.PaidAmount);
        Assert.False(string.IsNullOrWhiteSpace(row.PaidAtUtc));
    }

    [Fact]
    public async Task ConfirmLegacyOnlinePayment_CraftedForPendingBankTransfer_IsRejectedWithoutPaymentMutation()
    {
        using var env = CreateEnv();
        var admin = await CreateUserAsync(env, "admin-pending-settlement@pay002.test", "Admin User");
        var user = await CreateUserAsync(env, "buyer-pending-settlement@pay002.test");
        var product = new Product { Name = "Pending Bank Headphone", Price = 100_000, Stock = 10 };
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
        var http = CreateHttp(user);
        var checkout = BuildCheckoutController(env, user, http, new FakeMoMoPaymentService());
        var placeResult = await checkout.PlaceOrder(BuildCheckoutVm(PaymentMethod.BankTransfer));
        Assert.IsType<RedirectToActionResult>(placeResult);

        env.Db.ChangeTracker.Clear();
        var order = await env.Db.Orders.AsNoTracking().SingleAsync(o => o.UserId == user.Id);
        var before = await ReadPaymentAsync(env, order.Id);
        Assert.Equal("Pending", before.PaymentStatus);
        Assert.Equal(OrderStatus.Pending, order.Status);

        var controller = BuildAdminOrdersController(env, admin, CreateHttp(admin, "Admin"));
        var result = await InvokeLegacySettlementAsync(controller, order.Id, "CRAFTED-PENDING-REF");

        Assert.IsType<RedirectToActionResult>(result);
        Assert.False(string.IsNullOrWhiteSpace(controller.TempData["Error"] as string),
            "Legacy settlement must reject Pending BankTransfer orders; Pending->Confirmed must use UpdateStatus with a bank code.");
        env.Db.ChangeTracker.Clear();
        var reloaded = await env.Db.Orders.AsNoTracking().SingleAsync(o => o.Id == order.Id);
        Assert.Equal(OrderStatus.Pending, reloaded.Status);
        var row = await ReadPaymentAsync(env, order.Id);
        Assert.Equal("Pending", row.PaymentStatus);
        Assert.Null(row.ProviderTransactionId);
        Assert.Null(row.PaidAtUtc);
        var logs = await env.Db.OrderLogs.AsNoTracking().Where(l => l.OrderId == order.Id).ToListAsync();
        var initialLog = Assert.Single(logs);
        Assert.Null(initialLog.OldStatus);
        Assert.Equal(OrderStatus.Pending, initialLog.NewStatus);
        Assert.Equal("Đơn hàng được tạo.", initialLog.Note);
        Assert.DoesNotContain(logs, l => l.PerformedBy.Contains("Admin", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task AdminUpdateStatus_LegacyMoMoShippedUnpaid_RequiresSettlementThenDeliveredSucceeds()
    {
        using var env = CreateEnv();
        var admin = await CreateUserAsync(env, "admin-legacy-momo@pay002.test", "Admin User");
        var customer = await CreateUserAsync(env, "buyer-legacy-momo@pay002.test");
        var shipped = await SeedOrderAsync(env, customer, PaymentMethod.MoMo, OrderStatus.Shipped, 420_000);
        var confirmed = await SeedOrderAsync(env, customer, PaymentMethod.MoMo, OrderStatus.Confirmed, 310_000);
        var controller = BuildAdminOrdersController(env, admin, CreateHttp(admin, "Admin"));

        // Shipped legacy MoMo without payment proof cannot be delivered before settlement.
        var blocked = await controller.UpdateStatus(shipped.Id, OrderStatus.Delivered);
        Assert.IsType<RedirectToActionResult>(blocked);
        Assert.False(string.IsNullOrWhiteSpace(controller.TempData["Error"] as string));
        controller.TempData.Remove("Error");
        env.Db.ChangeTracker.Clear();
        Assert.Equal(OrderStatus.Shipped, (await env.Db.Orders.AsNoTracking().SingleAsync(o => o.Id == shipped.Id)).Status);

        // Blank reference rejected; legacy Confirmed MoMo without proof still cannot progress.
        var blank = await InvokeLegacySettlementAsync(controller, shipped.Id, "  ");
        Assert.IsType<RedirectToActionResult>(blank);
        Assert.False(string.IsNullOrWhiteSpace(controller.TempData["Error"] as string));
        controller.TempData.Remove("Error");
        Assert.NotEqual("Paid", (await ReadPaymentAsync(env, shipped.Id)).PaymentStatus);

        var confirmedNoProof = await InvokeLegacySettlementAsync(controller, confirmed.Id, null);
        Assert.IsType<RedirectToActionResult>(confirmedNoProof);
        Assert.False(string.IsNullOrWhiteSpace(controller.TempData["Error"] as string));
        controller.TempData.Remove("Error");

        var confirmedBlocked = await controller.UpdateStatus(confirmed.Id, OrderStatus.Processing);
        Assert.IsType<RedirectToActionResult>(confirmedBlocked);
        Assert.False(string.IsNullOrWhiteSpace(controller.TempData["Error"] as string));
        controller.TempData.Remove("Error");
        env.Db.ChangeTracker.Clear();
        Assert.Equal(OrderStatus.Confirmed, (await env.Db.Orders.AsNoTracking().SingleAsync(o => o.Id == confirmed.Id)).Status);

        // Settlement with MoMo transaction reference persists proof and unblocks delivery.
        var settled = await InvokeLegacySettlementAsync(controller, shipped.Id, "MOMO-261217-4455");
        Assert.IsType<RedirectToActionResult>(settled);
        Assert.Null(controller.TempData["Error"]);
        env.Db.ChangeTracker.Clear();
        var settledRow = await ReadPaymentAsync(env, shipped.Id);
        Assert.Equal("Paid", settledRow.PaymentStatus);
        Assert.Equal("MOMO-261217-4455", settledRow.ProviderTransactionId);
        Assert.Equal(420_000, settledRow.PaidAmount);
        Assert.False(string.IsNullOrWhiteSpace(settledRow.PaidAtUtc));

        controller = BuildAdminOrdersController(env, admin, CreateHttp(admin, "Admin"));
        var delivered = await controller.UpdateStatus(shipped.Id, OrderStatus.Delivered);
        Assert.IsType<RedirectToActionResult>(delivered);
        Assert.Null(controller.TempData["Error"]);
        env.Db.ChangeTracker.Clear();
        Assert.Equal(OrderStatus.Delivered, (await env.Db.Orders.AsNoTracking().SingleAsync(o => o.Id == shipped.Id)).Status);
    }

    // ---------------------------------------------------------------------
    // 4. Online unpaid orders cannot be confirmed/fulfilled without payment proof
    // ---------------------------------------------------------------------

    public static IEnumerable<object[]> UnpaidOnlineTransitions()
    {
        yield return new object[] { PaymentMethod.MoMo, OrderStatus.Pending, OrderStatus.Confirmed };
        yield return new object[] { PaymentMethod.BankTransfer, OrderStatus.Confirmed, OrderStatus.Processing };
        yield return new object[] { PaymentMethod.BankTransfer, OrderStatus.Shipped, OrderStatus.Delivered };
    }

    [Theory]
    [MemberData(nameof(UnpaidOnlineTransitions))]
    public async Task AdminUpdateStatus_OnlineUnpaidFulfillmentTransition_IsRejected(
        PaymentMethod method,
        OrderStatus fromStatus,
        OrderStatus toStatus)
    {
        using var env = CreateEnv();
        var admin = await CreateUserAsync(env, $"admin-block-{method}-{fromStatus}@pay002.test", "Admin User");
        var customer = await CreateUserAsync(env, $"buyer-block-{method}-{fromStatus}@pay002.test");
        var order = await SeedOrderAsync(env, customer, method, fromStatus, 450_000);
        var controller = BuildAdminOrdersController(env, admin, CreateHttp(admin, "Admin"));

        var result = await controller.UpdateStatus(order.Id, toStatus);

        Assert.IsType<RedirectToActionResult>(result);
        Assert.False(string.IsNullOrWhiteSpace(controller.TempData["Error"] as string),
            "Online unpaid orders must not be confirmed/fulfilled without payment proof.");

        env.Db.ChangeTracker.Clear();
        var reloaded = await env.Db.Orders.AsNoTracking().SingleAsync(o => o.Id == order.Id);
        Assert.Equal(fromStatus, reloaded.Status);
        Assert.NotEqual("Paid", (await ReadPaymentAsync(env, order.Id)).PaymentStatus);
    }

    // ---------------------------------------------------------------------
    // 5. MoMo IPN persists payment fields and is idempotent on replay
    // ---------------------------------------------------------------------

    [Fact]
    public async Task MoMoIpn_Success_PersistsPaymentFields_AndReplayIsIdempotent()
    {
        using var env = CreateEnv();
        var user = await CreateUserAsync(env, "momo-ipn-pay002@pay002.test");
        var order = await SeedOrderAsync(env, user, PaymentMethod.MoMo, OrderStatus.Pending, 450_000);
        var http = CreateHttp(user);
        var controller = BuildCheckoutController(env, user, http, new FakeMoMoPaymentService());
        var momoOrderId = $"TNV_{order.Id}_55";
        var payload = new MoMoCallbackPayload
        {
            OrderId = momoOrderId,
            Amount = order.DiscountedTotal,
            TransId = 888999,
            ResultCode = 0,
            Message = "Successful"
        };

        var first = await controller.MoMoIpn(payload);

        Assert.IsType<NoContentResult>(first);
        env.Db.ChangeTracker.Clear();
        var reloaded = await env.Db.Orders.AsNoTracking().SingleAsync(o => o.Id == order.Id);
        Assert.Equal(OrderStatus.Confirmed, reloaded.Status);
        var row = await ReadPaymentAsync(env, order.Id);
        Assert.Equal("Paid", row.PaymentStatus);
        Assert.Equal("888999", row.ProviderTransactionId);
        Assert.Equal(momoOrderId, row.ProviderOrderId);
        Assert.Equal(450_000, row.PaidAmount);
        Assert.False(string.IsNullOrWhiteSpace(row.PaidAtUtc));
        var paidAt = row.PaidAtUtc;

        // Replay of the same IPN must not mutate payment state or add another log.
        var second = await controller.MoMoIpn(payload);
        Assert.IsType<NoContentResult>(second);
        env.Db.ChangeTracker.Clear();
        var rowAfterReplay = await ReadPaymentAsync(env, order.Id);
        Assert.Equal("Paid", rowAfterReplay.PaymentStatus);
        Assert.Equal("888999", rowAfterReplay.ProviderTransactionId);
        Assert.Equal(paidAt, rowAfterReplay.PaidAtUtc);
        Assert.Single(await env.Db.OrderLogs.AsNoTracking().Where(l => l.OrderId == order.Id).ToListAsync());
    }

    // ---------------------------------------------------------------------
    // 6. Customer cancel after BankTransfer notice is blocked by payment state
    // ---------------------------------------------------------------------

    [Fact]
    public async Task CustomerCancel_AfterBankTransferNotice_IsBlockedWithoutSideEffects()
    {
        using var env = CreateEnv();
        var user = await CreateUserAsync(env, "buyer-cancel-notice@pay002.test");
        var (product, order) = await SeedCancelablePendingOrderAsync(env, user, PaymentMethod.BankTransfer, "PAY002");
        var http = CreateHttp(user);
        var checkout = BuildCheckoutController(env, user, http, new FakeMoMoPaymentService());

        await checkout.ConfirmBankTransferNotice(order.Id);
        var noticeRow = await ReadPaymentAsync(env, order.Id);
        Assert.Equal("PendingConfirmation", noticeRow.PaymentStatus);

        http = CreateHttp(user);
        var account = BuildAccountController(env, user, http);
        var cancelResult = await account.CancelOrder(order.Id);

        Assert.IsType<RedirectToActionResult>(cancelResult);
        Assert.False(string.IsNullOrWhiteSpace(account.TempData["Error"] as string),
            "Customer cancel must be blocked once a bank transfer notice is recorded in payment state.");

        env.Db.ChangeTracker.Clear();
        var reloaded = await env.Db.Orders.AsNoTracking().SingleAsync(o => o.Id == order.Id);
        Assert.Equal(OrderStatus.Pending, reloaded.Status);
        Assert.Equal("PendingConfirmation", (await ReadPaymentAsync(env, order.Id)).PaymentStatus);
        Assert.Equal(3, (await env.Db.Products.AsNoTracking().SingleAsync(p => p.Id == product.Id)).Stock);
        Assert.Equal(1, (await env.Db.Coupons.AsNoTracking().SingleAsync(c => c.Code == "PAY002")).TimesUsed);
        Assert.False(await env.Db.StockLogs.AsNoTracking().AnyAsync(l => l.ReferenceId == $"Order#{order.Id}"));
        var logs = await env.Db.OrderLogs.AsNoTracking().Where(l => l.OrderId == order.Id).ToListAsync();
        Assert.Single(logs);
        Assert.Equal("Customer VietQR", logs[0].PerformedBy);
    }

    // ---------------------------------------------------------------------
    // 7. API + PaymentStatus + views consume/expose payment state
    // ---------------------------------------------------------------------

    [Fact]
    public async Task OrdersApi_And_PaymentStatus_ExposePaymentStateContract()
    {
        using var env = CreateEnv();
        var user = await CreateUserAsync(env, "api-pay002@pay002.test");
        var bankOrder = await SeedOrderAsync(env, user, PaymentMethod.BankTransfer, OrderStatus.Pending, 200_000);
        var momoOrder = await SeedOrderAsync(env, user, PaymentMethod.MoMo, OrderStatus.Pending, 450_000);
        var http = CreateHttp(user);
        var momo = new FakeMoMoPaymentService();
        var checkout = BuildCheckoutController(env, user, http, momo);

        await checkout.ConfirmBankTransferNotice(bankOrder.Id);
        await checkout.MoMoIpn(new MoMoCallbackPayload
        {
            OrderId = $"TNV_{momoOrder.Id}_77",
            Amount = momoOrder.DiscountedTotal,
            TransId = 123321,
            ResultCode = 0,
            Message = "Successful"
        });

        var statusResult = await checkout.PaymentStatus(bankOrder.Id);
        var statusJson = JsonSerializer.Serialize(Assert.IsType<JsonResult>(statusResult).Value);
        Assert.Contains("\"paymentStatus\":\"PendingConfirmation\"", statusJson);

        var apiHttp = CreateHttp(user);
        var api = new OrdersApiController(new OrderRepository(env.Db), env.Db)
        {
            ControllerContext = new ControllerContext { HttpContext = apiHttp }
        };
        var mine = Assert.IsType<OkObjectResult>(await api.Mine());
        var mineJson = JsonSerializer.Serialize(mine.Value);
        Assert.Contains("\"paymentStatus\":\"PendingConfirmation\"", mineJson);
        Assert.Contains("\"paymentStatus\":\"Paid\"", mineJson);
        Assert.Contains("\"providerTransactionId\":\"123321\"", mineJson);
        Assert.Contains("\"providerOrderId\":", mineJson);
        Assert.Contains("\"paidAtUtc\":", mineJson);
        Assert.Contains("\"paidAmount\":", mineJson);

        var details = Assert.IsType<OkObjectResult>(await api.Details(momoOrder.Id));
        var detailsJson = JsonSerializer.Serialize(details.Value);
        Assert.Contains("\"paymentStatus\":\"Paid\"", detailsJson);
        Assert.Contains("\"providerTransactionId\":\"123321\"", detailsJson);
        Assert.Contains("\"paidAmount\":450000", detailsJson);
    }

    [Fact]
    public async Task AdminAndCustomerSurfaces_DisplayPaymentStateContract()
    {
        using var env = CreateEnv();
        var admin = await CreateUserAsync(env, "admin-view@pay002.test", "Admin User");
        var user = await CreateUserAsync(env, "customer-view@pay002.test");
        var order = await SeedOrderAsync(env, user, PaymentMethod.BankTransfer, OrderStatus.Pending, 200_000);
        var http = CreateHttp(user);
        var checkout = BuildCheckoutController(env, user, http, new FakeMoMoPaymentService());
        await checkout.ConfirmBankTransferNotice(order.Id);

        var adminController = BuildAdminOrdersController(env, admin, CreateHttp(admin, "Admin"));
        var indexView = Assert.IsType<ViewResult>(await adminController.Index());
        var listVm = Assert.IsType<AdminOrderListViewModel>(indexView.Model);
        Assert.Equal("PendingConfirmation", GetPaymentStatusString(listVm.Orders.Single(o => o.Id == order.Id)));

        var detailsView = Assert.IsType<ViewResult>(await adminController.Details(order.Id));
        Assert.Equal("PendingConfirmation", GetPaymentStatusString(detailsView.Model));

        var accountController = BuildAccountController(env, user, CreateHttp(user));
        var myOrdersView = Assert.IsType<ViewResult>(await accountController.MyOrders());
        var orders = Assert.IsType<List<Order>>(myOrdersView.Model);
        Assert.Equal("PendingConfirmation", GetPaymentStatusString(orders.Single(o => o.Id == order.Id)));

        var orderDetailsView = Assert.IsType<ViewResult>(await accountController.OrderDetails(order.Id));
        Assert.Equal("PendingConfirmation", GetPaymentStatusString(orderDetailsView.Model));

        Assert.Contains("PaymentStatus", File.ReadAllText(ResolveRepoFile("TaiNgheVN.Web", "Areas", "Admin", "Views", "Orders", "Index.cshtml")));
        Assert.Contains("PaymentStatus", File.ReadAllText(ResolveRepoFile("TaiNgheVN.Web", "Areas", "Admin", "Views", "Orders", "Details.cshtml")));
        Assert.Contains("providerTransactionId", File.ReadAllText(ResolveRepoFile("TaiNgheVN.Web", "Areas", "Admin", "Views", "Orders", "Details.cshtml")));
        Assert.Contains("PaymentStatus", File.ReadAllText(ResolveRepoFile("TaiNgheVN.Web", "Views", "Account", "MyOrders.cshtml")));
        Assert.Contains("PaymentStatus", File.ReadAllText(ResolveRepoFile("TaiNgheVN.Web", "Views", "Account", "OrderDetails.cshtml")));
        Assert.Contains("PaymentStatus", File.ReadAllText(ResolveRepoFile("TaiNgheVN.Web", "Views", "Checkout", "Success.cshtml")));
    }

    // ---------------------------------------------------------------------
    // 8. COD flow is unaffected (no payment proof needed; paid on delivery)
    // ---------------------------------------------------------------------

    [Fact]
    public async Task CodFlow_AdminFulfillmentSucceedsWithoutPaymentProof_AndMarksPaidOnDelivery()
    {
        using var env = CreateEnv();
        var admin = await CreateUserAsync(env, "admin-cod-pay002@pay002.test", "Admin User");
        var user = await CreateUserAsync(env, "buyer-cod-pay002@pay002.test");
        var order = await SeedOrderAsync(env, user, PaymentMethod.COD, OrderStatus.Pending, 300_000);
        var controller = BuildAdminOrdersController(env, admin, CreateHttp(admin, "Admin"));

        foreach (var next in new[] { OrderStatus.Confirmed, OrderStatus.Processing, OrderStatus.Shipped, OrderStatus.Delivered })
        {
            var result = await controller.UpdateStatus(order.Id, next);
            Assert.IsType<RedirectToActionResult>(result);
            Assert.Null(controller.TempData["Error"]);
            controller.TempData.Remove("Error");
            controller.TempData.Remove("Success");
        }

        env.Db.ChangeTracker.Clear();
        var reloaded = await env.Db.Orders.AsNoTracking().SingleAsync(o => o.Id == order.Id);
        Assert.Equal(OrderStatus.Delivered, reloaded.Status);

        var row = await ReadPaymentAsync(env, order.Id);
        Assert.Equal("Paid", row.PaymentStatus);
        Assert.Equal(300_000, row.PaidAmount);
        Assert.False(string.IsNullOrWhiteSpace(row.PaidAtUtc));
        Assert.Null(row.ProviderTransactionId);
    }

    [Fact]
    public async Task CodPending_CustomerCancel_StillWorks_AndPaymentStaysUnpaid()
    {
        using var env = CreateEnv();
        var user = await CreateUserAsync(env, "buyer-cod-cancel-pay002@pay002.test");
        var (product, order) = await SeedCancelablePendingOrderAsync(env, user, PaymentMethod.COD, "COD002");
        var account = BuildAccountController(env, user, CreateHttp(user));

        var result = await account.CancelOrder(order.Id);

        Assert.IsType<RedirectToActionResult>(result);
        Assert.Null(account.TempData["Error"]);
        Assert.False(string.IsNullOrWhiteSpace(account.TempData["Success"] as string));
        env.Db.ChangeTracker.Clear();
        var reloaded = await env.Db.Orders.AsNoTracking().SingleAsync(o => o.Id == order.Id);
        Assert.Equal(OrderStatus.Cancelled, reloaded.Status);
        Assert.Equal("Unpaid", (await ReadPaymentAsync(env, order.Id)).PaymentStatus);
        Assert.Equal(5, (await env.Db.Products.AsNoTracking().SingleAsync(p => p.Id == product.Id)).Stock);
        Assert.Equal(0, (await env.Db.Coupons.AsNoTracking().SingleAsync(c => c.Code == "COD002")).TimesUsed);
    }

    // ---------------------------------------------------------------------
    // 9. Migration: adds payment columns/indexes, backfills legacy orders, down safe
    // ---------------------------------------------------------------------

    private static async Task<long> InsertLegacyOrderAsync(
        SqliteConnection conn,
        string paymentMethod,
        string status,
        DateTime orderDate)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO "Orders"
                ("OrderDate","Total","DiscountedTotal","DiscountPercent","MembershipDiscountAmount",
                 "CouponDiscountPercent","CouponDiscountAmount","ShippingFee","PointsEarned",
                 "Status","IsReadByAdmin","ShippingName","ShippingAddress","ShippingPhone","PaymentMethod")
            VALUES
                ($d, 500000, 500000, 0, 0, 0, 0, 0, 0, $s, 0, 'Legacy Customer', '123 Legacy St', '0901234567', $m);
            SELECT last_insert_rowid();
            """;
        cmd.Parameters.AddWithValue("$d", orderDate);
        cmd.Parameters.AddWithValue("$s", status);
        cmd.Parameters.AddWithValue("$m", paymentMethod);
        var id = await cmd.ExecuteScalarAsync();
        return Convert.ToInt64(id);
    }

    private static async Task InsertLegacyLogAsync(
        SqliteConnection conn,
        long orderId,
        DateTime timestamp,
        string performedBy,
        string? oldStatus,
        string newStatus,
        string? note)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO "OrderLogs" ("OrderId","Timestamp","PerformedBy","UserId","OldStatus","NewStatus","Note")
            VALUES ($oid, $ts, $by, NULL, $old, $new, $note);
            """;
        cmd.Parameters.AddWithValue("$oid", orderId);
        cmd.Parameters.AddWithValue("$ts", timestamp);
        cmd.Parameters.AddWithValue("$by", performedBy);
        cmd.Parameters.AddWithValue("$old", (object?)oldStatus ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$new", newStatus);
        cmd.Parameters.AddWithValue("$note", (object?)note ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<PaymentRow> ReadPaymentRawAsync(SqliteConnection conn, long orderId)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT \"PaymentStatus\", \"PaidAtUtc\", \"PaidAmount\", \"ProviderTransactionId\", \"ProviderOrderId\" FROM \"Orders\" WHERE \"Id\" = $id";
        cmd.Parameters.AddWithValue("$id", orderId);
        await using var reader = await cmd.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return new PaymentRow(
            reader.IsDBNull(0) ? null : reader.GetString(0),
            reader.IsDBNull(1) ? null : reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetInt64(2),
            reader.IsDBNull(3) ? null : reader.GetString(3),
            reader.IsDBNull(4) ? null : reader.GetString(4));
    }

    private static async Task<List<string>> GetOrderColumnsAsync(SqliteConnection conn)
    {
        var cols = new List<string>();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT name FROM pragma_table_info('Orders');";
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync()) cols.Add(reader.GetString(0));
        return cols;
    }

    private static async Task<string?> GetIndexSqlAsync(SqliteConnection conn, string indexName)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT sql FROM sqlite_master WHERE type = 'index' AND tbl_name = 'Orders' AND name = $n";
        cmd.Parameters.AddWithValue("$n", indexName);
        return await cmd.ExecuteScalarAsync() as string;
    }

    [Fact]
    public async Task Migration_AddsPaymentState_BackfillsLegacyOrders_AndDownIsSafe()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"tainghevn-pay002-{Guid.NewGuid():N}.db");
        try
        {
            var options = new DbContextOptionsBuilder<AppDbContext>()
                .UseSqlite($"Data Source={dbPath};Default Timeout=30")
                .Options;

            await using var db = new AppDbContext(options);
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync(PreviousMigration);

            var baseDate = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
            long codPendingId, codDeliveredId, bankPendingId, bankNotifiedId, bankConfirmedNotifiedId;
            long momoPendingId, momoPaidId, momoOrphanId;

            await using (var conn = new SqliteConnection($"Data Source={dbPath}"))
            {
                await conn.OpenAsync();
                codPendingId = await InsertLegacyOrderAsync(conn, "COD", "Pending", baseDate);
                codDeliveredId = await InsertLegacyOrderAsync(conn, "COD", "Delivered", baseDate.AddDays(1));
                await InsertLegacyLogAsync(conn, codDeliveredId, baseDate.AddDays(2), "Admin", "Shipped", "Delivered", "Delivered");

                bankPendingId = await InsertLegacyOrderAsync(conn, "BankTransfer", "Pending", baseDate.AddDays(3));
                bankNotifiedId = await InsertLegacyOrderAsync(conn, "BankTransfer", "Pending", baseDate.AddDays(4));
                await InsertLegacyLogAsync(conn, bankNotifiedId, baseDate.AddDays(4).AddMinutes(5), "Customer VietQR", "Pending", "Pending", "Khách báo đã chuyển khoản VietQR");
                bankConfirmedNotifiedId = await InsertLegacyOrderAsync(conn, "BankTransfer", "Confirmed", baseDate.AddDays(5));
                await InsertLegacyLogAsync(conn, bankConfirmedNotifiedId, baseDate.AddDays(5).AddMinutes(5), "Customer VietQR", "Pending", "Pending", "Khách báo đã chuyển khoản VietQR");

                momoPendingId = await InsertLegacyOrderAsync(conn, "MoMo", "Pending", baseDate.AddDays(6));
                momoPaidId = await InsertLegacyOrderAsync(conn, "MoMo", "Pending", baseDate.AddDays(7));
                await InsertLegacyLogAsync(conn, momoPaidId, baseDate.AddDays(7).AddMinutes(3), "MoMo IPN", "Pending", "Confirmed", "Thanh toán MoMo thành công (Mã GD: 987654)");
                momoOrphanId = await InsertLegacyOrderAsync(conn, "MoMo", "Cancelled", baseDate.AddDays(8));
                await InsertLegacyLogAsync(conn, momoOrphanId, baseDate.AddDays(8).AddMinutes(3), "MoMo IPN (orphan)", "Cancelled", "Cancelled", "CẢNH BÁO: MoMo báo thanh toán thành công (Mã GD: 111222) cho đơn đã hủy. Cần hoàn tiền/đối soát thủ công.");
            }

            await migrator.MigrateAsync();

            await using (var conn = new SqliteConnection($"Data Source={dbPath}"))
            {
                await conn.OpenAsync();

                var codPending = await ReadPaymentRawAsync(conn, codPendingId);
                Assert.Equal("Unpaid", codPending.PaymentStatus);
                Assert.Null(codPending.PaidAtUtc);
                Assert.Null(codPending.PaidAmount);

                var codDelivered = await ReadPaymentRawAsync(conn, codDeliveredId);
                Assert.Equal("Paid", codDelivered.PaymentStatus);
                Assert.Equal(500_000, codDelivered.PaidAmount);
                Assert.False(string.IsNullOrWhiteSpace(codDelivered.PaidAtUtc));

                var bankPending = await ReadPaymentRawAsync(conn, bankPendingId);
                Assert.Equal("Pending", bankPending.PaymentStatus);
                Assert.Null(bankPending.ProviderTransactionId);

                var bankNotified = await ReadPaymentRawAsync(conn, bankNotifiedId);
                Assert.Equal("PendingConfirmation", bankNotified.PaymentStatus);
                Assert.Null(bankNotified.PaidAtUtc);
                Assert.Null(bankNotified.ProviderTransactionId);

                var bankConfirmedNotified = await ReadPaymentRawAsync(conn, bankConfirmedNotifiedId);
                Assert.Equal("PendingConfirmation", bankConfirmedNotified.PaymentStatus);
                Assert.Null(bankConfirmedNotified.ProviderTransactionId);

                var momoPending = await ReadPaymentRawAsync(conn, momoPendingId);
                Assert.Equal("Pending", momoPending.PaymentStatus);
                Assert.Null(momoPending.PaidAtUtc);

                var momoPaid = await ReadPaymentRawAsync(conn, momoPaidId);
                Assert.Equal("Paid", momoPaid.PaymentStatus);
                Assert.Equal("987654", momoPaid.ProviderTransactionId);
                Assert.Equal(500_000, momoPaid.PaidAmount);
                Assert.False(string.IsNullOrWhiteSpace(momoPaid.PaidAtUtc));

                var momoOrphan = await ReadPaymentRawAsync(conn, momoOrphanId);
                Assert.Equal("Unpaid", momoOrphan.PaymentStatus);
                Assert.Null(momoOrphan.ProviderTransactionId);
                Assert.Null(momoOrphan.PaidAtUtc);

                var txIndex = await GetIndexSqlAsync(conn, "IX_Orders_ProviderTransactionId");
                Assert.False(string.IsNullOrWhiteSpace(txIndex));
                Assert.Contains("UNIQUE", txIndex!, StringComparison.OrdinalIgnoreCase);
                var orderIndex = await GetIndexSqlAsync(conn, "IX_Orders_ProviderOrderId");
                Assert.False(string.IsNullOrWhiteSpace(orderIndex));
                Assert.Contains("UNIQUE", orderIndex!, StringComparison.OrdinalIgnoreCase);
            }

            // Down migration must remove only the payment-state columns/indexes and keep order data.
            await migrator.MigrateAsync(PreviousMigration);
            await using (var conn = new SqliteConnection($"Data Source={dbPath}"))
            {
                await conn.OpenAsync();
                var cols = await GetOrderColumnsAsync(conn);
                Assert.DoesNotContain("PaymentStatus", cols);
                Assert.DoesNotContain("PaidAtUtc", cols);
                Assert.DoesNotContain("PaidAmount", cols);
                Assert.DoesNotContain("ProviderTransactionId", cols);
                Assert.DoesNotContain("ProviderOrderId", cols);
                await using var countCmd = conn.CreateCommand();
                countCmd.CommandText = "SELECT COUNT(*) FROM \"Orders\";";
                Assert.Equal(8L, Convert.ToInt64(await countCmd.ExecuteScalarAsync()));
            }

            // Re-applying Up must succeed and backfill again.
            await migrator.MigrateAsync();
            await using (var conn = new SqliteConnection($"Data Source={dbPath}"))
            {
                await conn.OpenAsync();
                var reapplied = await ReadPaymentRawAsync(conn, momoPaidId);
                Assert.Equal("Paid", reapplied.PaymentStatus);
                Assert.Equal("987654", reapplied.ProviderTransactionId);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(dbPath)) File.Delete(dbPath);
        }
    }
}

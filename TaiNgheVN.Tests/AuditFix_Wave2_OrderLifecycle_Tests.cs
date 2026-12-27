using System.Security.Claims;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging;
using TaiNgheVN.Core;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Web.Services;
using AdminOrdersController = TaiNgheVN.Web.Areas.Admin.Controllers.OrdersController;
using AdminReportsController = TaiNgheVN.Web.Areas.Admin.Controllers.ReportsController;

namespace TaiNgheVN.Tests;

/// <summary>
/// Regression tests for Wave 2 order-lifecycle audit fixes:
/// - A2: Admin rejecting a customer bank-transfer claim (PendingConfirmation), with or without
///   cancelling the order and its stock/coupon/payment-transaction side effects.
/// - A3: Cancelling a Paid order creates a RefundPending obligation instead of leaving
///   Cancelled/Paid, and confirming the refund settles it; cancelled refund-pending orders
///   are never counted as valid net revenue.
/// </summary>
public class AuditFix_Wave2_OrderLifecycle_Tests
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

    private sealed class TestEnv : IDisposable
    {
        public required SqliteConnection Connection { get; init; }
        public required ServiceProvider RootServices { get; init; }
        public required IServiceScope Scope { get; init; }
        public required AppDbContext Db { get; init; }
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
            User = new ClaimsPrincipal(new ClaimsIdentity(claims, "TestAuth"))
        };
        http.RequestAborted = CancellationToken.None;
        http.Request.Scheme = "https";
        http.Request.Host = new HostString("localhost");
        return http;
    }

    private static async Task<AppUser> CreateUserAsync(TestEnv env, string email, string fullName)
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

    private static AdminOrdersController BuildAdminOrdersController(TestEnv env, DefaultHttpContext http)
    {
        env.HttpAccessor.HttpContext = http;
        var controller = new AdminOrdersController(
            env.Db,
            null!,
            new StockService(env.Db),
            new AuditLogger(env.Db, env.HttpAccessor));
        controller.ControllerContext = new ControllerContext { HttpContext = http };
        controller.TempData = new TempDataDictionary(http, new DummyTempDataProvider());
        return controller;
    }

    private static async Task<(Product Product, Order Order)> SeedOrderAsync(
        TestEnv env,
        AppUser user,
        PaymentMethod method,
        PaymentStatus paymentStatus,
        OrderStatus status,
        int stockAfterSale,
        int orderedQty,
        string? couponCode = null,
        DateTime? transferNotifiedAtUtc = null,
        long? paidAmount = null,
        DateTime? paidAtUtc = null)
    {
        var product = new Product
        {
            Name = "Wave2 Headphone",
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
            Status = status,
            PaymentMethod = method,
            PaymentStatus = paymentStatus,
            Total = orderedQty * 100_000,
            DiscountedTotal = orderedQty * 100_000,
            ShippingFee = 0,
            CouponCode = couponCode,
            ShippingName = user.FullName ?? "Test User",
            ShippingAddress = "123 Test Street",
            ShippingPhone = "0901234567",
            OrderDate = DateTime.UtcNow,
            TransferNotifiedAtUtc = transferNotifiedAtUtc,
            PaidAmount = paidAmount,
            PaidAtUtc = paidAtUtc,
            OrderItems = new List<OrderItem>
            {
                new()
                {
                    ProductId = product.Id,
                    ProductName = product.Name,
                    VariantId = null,
                    Quantity = orderedQty,
                    UnitPrice = 100_000
                }
            }
        };
        env.Db.Orders.Add(order);
        await env.Db.SaveChangesAsync();
        return (product, order);
    }

    // ---------------------------------------------------------------------
    // A2: RejectBankTransfer
    // ---------------------------------------------------------------------

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task RejectBankTransfer_EmptyOrWhitespaceReason_FailsAndLeavesOrderUnchanged(string? reason)
    {
        using var env = CreateEnv();
        var admin = await CreateUserAsync(env, "admin-reject-invalid@test.vn", "Admin User");
        var customer = await CreateUserAsync(env, "buyer-reject-invalid@test.vn", "Buyer");
        var notifiedAt = DateTime.UtcNow.AddMinutes(-5);
        var (product, order) = await SeedOrderAsync(
            env, customer,
            PaymentMethod.BankTransfer,
            PaymentStatus.PendingConfirmation,
            OrderStatus.Pending,
            stockAfterSale: 3,
            orderedQty: 2,
            transferNotifiedAtUtc: notifiedAt);
        var http = CreateHttp(admin, "Admin");
        var controller = BuildAdminOrdersController(env, http);

        var result = await controller.RejectBankTransfer(order.Id, reason, cancelOrder: false);

        Assert.IsType<RedirectToActionResult>(result);
        Assert.False(string.IsNullOrWhiteSpace(controller.TempData["Error"] as string),
            "Rejecting a bank-transfer claim without a reason must surface an explicit error.");
        Assert.Null(controller.TempData["Success"]);

        env.Db.ChangeTracker.Clear();
        var reloaded = await env.Db.Orders.AsNoTracking().FirstAsync(o => o.Id == order.Id);
        Assert.Equal(OrderStatus.Pending, reloaded.Status);
        Assert.Equal(PaymentStatus.PendingConfirmation, reloaded.PaymentStatus);
        Assert.Equal(notifiedAt, reloaded.TransferNotifiedAtUtc);
        Assert.Equal(3, (await env.Db.Products.AsNoTracking().FirstAsync(p => p.Id == product.Id)).Stock);
        Assert.False(await env.Db.OrderLogs.AsNoTracking().AnyAsync(l => l.OrderId == order.Id));
        Assert.False(await env.Db.AuditLogs.AsNoTracking().AnyAsync());
        Assert.False(await env.Db.StockLogs.AsNoTracking().AnyAsync());
    }

    [Fact]
    public async Task RejectBankTransfer_ValidReasonWithoutCancel_MarksFailedKeepsPendingAndLogs()
    {
        using var env = CreateEnv();
        var admin = await CreateUserAsync(env, "admin-reject-keep@test.vn", "Admin User");
        var customer = await CreateUserAsync(env, "buyer-reject-keep@test.vn", "Buyer");
        const string reason = "No matching transfer in bank statement";
        var (product, order) = await SeedOrderAsync(
            env, customer,
            PaymentMethod.BankTransfer,
            PaymentStatus.PendingConfirmation,
            OrderStatus.Pending,
            stockAfterSale: 3,
            orderedQty: 2,
            transferNotifiedAtUtc: DateTime.UtcNow.AddMinutes(-5));
        var http = CreateHttp(admin, "Admin");
        var controller = BuildAdminOrdersController(env, http);

        var result = await controller.RejectBankTransfer(order.Id, reason, cancelOrder: false);

        Assert.IsType<RedirectToActionResult>(result);
        Assert.Null(controller.TempData["Error"]);
        Assert.False(string.IsNullOrWhiteSpace(controller.TempData["Success"] as string));

        env.Db.ChangeTracker.Clear();
        var reloaded = await env.Db.Orders.AsNoTracking().FirstAsync(o => o.Id == order.Id);
        Assert.Equal(OrderStatus.Pending, reloaded.Status);
        Assert.Equal(PaymentStatus.Failed, reloaded.PaymentStatus);
        Assert.Null(reloaded.TransferNotifiedAtUtc);
        Assert.Equal(3, (await env.Db.Products.AsNoTracking().FirstAsync(p => p.Id == product.Id)).Stock);
        Assert.False(await env.Db.StockLogs.AsNoTracking().AnyAsync());

        var orderLog = await env.Db.OrderLogs.AsNoTracking().SingleAsync(l => l.OrderId == order.Id);
        Assert.Equal(OrderStatus.Pending, orderLog.OldStatus);
        Assert.Equal(OrderStatus.Pending, orderLog.NewStatus);
        Assert.Contains(reason, orderLog.Note);

        var audit = await env.Db.AuditLogs.AsNoTracking().SingleAsync();
        Assert.Equal("RejectBankTransfer", audit.Action);
        Assert.Equal("Order", audit.EntityName);
        Assert.Equal(order.Id.ToString(), audit.EntityId);
        Assert.Contains(reason, audit.NewValuesJson);
    }

    [Fact]
    public async Task RejectBankTransfer_WithCancel_CancelsMarksFailedRestoresStockOnceReconcilesCouponAndRetiresPendingTransactions()
    {
        using var env = CreateEnv();
        var admin = await CreateUserAsync(env, "admin-reject-cancel@test.vn", "Admin User");
        var customer = await CreateUserAsync(env, "buyer-reject-cancel@test.vn", "Buyer");
        const string reason = "Transfer not found";
        var (product, order) = await SeedOrderAsync(
            env, customer,
            PaymentMethod.BankTransfer,
            PaymentStatus.PendingConfirmation,
            OrderStatus.Pending,
            stockAfterSale: 3,
            orderedQty: 2,
            couponCode: "REJECT10",
            transferNotifiedAtUtc: DateTime.UtcNow.AddMinutes(-5));

        var paidCompletedAt = DateTime.UtcNow.AddMinutes(-2);
        var pendingTx = new PaymentTransaction
        {
            OrderId = order.Id,
            Provider = "BankTransfer",
            ProviderOrderId = $"BT-{order.Id}-pending",
            Amount = order.DiscountedTotal,
            Status = PaymentTransactionStatus.Pending
        };
        var paidTx = new PaymentTransaction
        {
            OrderId = order.Id,
            Provider = "BankTransfer",
            ProviderOrderId = $"BT-{order.Id}-paid",
            Amount = order.DiscountedTotal,
            Status = PaymentTransactionStatus.Paid,
            TransId = "BANK-PAID-1",
            CompletedAt = paidCompletedAt
        };
        env.Db.PaymentTransactions.AddRange(pendingTx, paidTx);
        await env.Db.SaveChangesAsync();

        var http = CreateHttp(admin, "Admin");
        var controller = BuildAdminOrdersController(env, http);

        var result = await controller.RejectBankTransfer(order.Id, reason, cancelOrder: true);

        Assert.IsType<RedirectToActionResult>(result);
        Assert.Null(controller.TempData["Error"]);
        Assert.False(string.IsNullOrWhiteSpace(controller.TempData["Success"] as string));

        env.Db.ChangeTracker.Clear();
        var reloaded = await env.Db.Orders.AsNoTracking().FirstAsync(o => o.Id == order.Id);
        Assert.Equal(OrderStatus.Cancelled, reloaded.Status);
        Assert.Equal(PaymentStatus.Failed, reloaded.PaymentStatus);
        Assert.Null(reloaded.TransferNotifiedAtUtc);
        Assert.Equal(5, (await env.Db.Products.AsNoTracking().FirstAsync(p => p.Id == product.Id)).Stock);
        Assert.Equal(0, (await env.Db.Coupons.AsNoTracking().FirstAsync(c => c.Code == "REJECT10")).TimesUsed);

        var stockLog = await env.Db.StockLogs.AsNoTracking().SingleAsync(l => l.ReferenceId == $"Order#{order.Id}");
        Assert.Equal(StockChangeType.CancelReturn, stockLog.Type);
        Assert.Equal(2, stockLog.ChangeQty);
        Assert.Equal(3, stockLog.OldStock);
        Assert.Equal(5, stockLog.NewStock);

        var reloadedPending = await env.Db.PaymentTransactions.AsNoTracking().FirstAsync(t => t.Id == pendingTx.Id);
        Assert.Equal(PaymentTransactionStatus.Failed, reloadedPending.Status);
        Assert.NotNull(reloadedPending.CompletedAt);
        Assert.False(string.IsNullOrWhiteSpace(reloadedPending.Note));

        var reloadedPaid = await env.Db.PaymentTransactions.AsNoTracking().FirstAsync(t => t.Id == paidTx.Id);
        Assert.Equal(PaymentTransactionStatus.Paid, reloadedPaid.Status);
        Assert.Equal(paidCompletedAt, reloadedPaid.CompletedAt);

        var orderLog = await env.Db.OrderLogs.AsNoTracking().SingleAsync(l => l.OrderId == order.Id);
        Assert.Equal(OrderStatus.Pending, orderLog.OldStatus);
        Assert.Equal(OrderStatus.Cancelled, orderLog.NewStatus);
        Assert.Contains(reason, orderLog.Note);

        var audit = await env.Db.AuditLogs.AsNoTracking().SingleAsync();
        Assert.Equal("RejectBankTransfer", audit.Action);
        Assert.Equal(order.Id.ToString(), audit.EntityId);
        Assert.Contains("\"CancelOrder\":true", audit.NewValuesJson);

        // A repeated request must not restore stock, coupon, or write duplicate logs.
        var secondResult = await controller.RejectBankTransfer(order.Id, reason, cancelOrder: true);

        Assert.IsType<RedirectToActionResult>(secondResult);
        Assert.False(string.IsNullOrWhiteSpace(controller.TempData["Error"] as string));
        env.Db.ChangeTracker.Clear();
        Assert.Equal(5, (await env.Db.Products.AsNoTracking().FirstAsync(p => p.Id == product.Id)).Stock);
        Assert.Equal(1, await env.Db.StockLogs.AsNoTracking()
            .CountAsync(l => l.ReferenceId == $"Order#{order.Id}" && l.Type == StockChangeType.CancelReturn));
        Assert.Equal(1, await env.Db.OrderLogs.AsNoTracking().CountAsync(l => l.OrderId == order.Id));
        Assert.Equal(0, (await env.Db.Coupons.AsNoTracking().FirstAsync(c => c.Code == "REJECT10")).TimesUsed);
    }

    // ---------------------------------------------------------------------
    // A3: Paid order cancellation → RefundPending → Refunded
    // ---------------------------------------------------------------------

    [Fact]
    public async Task UpdateStatus_CancelPaidOrder_MovesToRefundPendingPreservingPaidHistory_ThenConfirmRefundSetsRefundedAmount()
    {
        using var env = CreateEnv();
        var admin = await CreateUserAsync(env, "admin-paid-cancel@test.vn", "Admin User");
        var customer = await CreateUserAsync(env, "buyer-paid-cancel@test.vn", "Buyer");
        var paidAtUtc = DateTime.UtcNow.AddHours(-2);
        var (product, order) = await SeedOrderAsync(
            env, customer,
            PaymentMethod.BankTransfer,
            PaymentStatus.Paid,
            OrderStatus.Confirmed,
            stockAfterSale: 3,
            orderedQty: 2,
            paidAmount: 200_000,
            paidAtUtc: paidAtUtc);

        var http = CreateHttp(admin, "Admin");
        var controller = BuildAdminOrdersController(env, http);

        var cancelResult = await controller.UpdateStatus(order.Id, OrderStatus.Cancelled);

        Assert.IsType<RedirectToActionResult>(cancelResult);
        Assert.Null(controller.TempData["Error"]);

        env.Db.ChangeTracker.Clear();
        var cancelled = await env.Db.Orders.AsNoTracking().FirstAsync(o => o.Id == order.Id);
        Assert.Equal(OrderStatus.Cancelled, cancelled.Status);
        Assert.Equal(PaymentStatus.RefundPending, cancelled.PaymentStatus);
        Assert.Equal(200_000, cancelled.PaidAmount);
        Assert.Equal(paidAtUtc, cancelled.PaidAtUtc);
        Assert.Equal(0, cancelled.RefundedAmount);
        Assert.Equal(5, (await env.Db.Products.AsNoTracking().FirstAsync(p => p.Id == product.Id)).Stock);

        var auditActionsAfterCancel = await env.Db.AuditLogs.AsNoTracking().Select(a => a.Action).ToListAsync();
        Assert.Contains("StatusChange", auditActionsAfterCancel);
        Assert.Contains("CancelPaidOrderRefundObligation", auditActionsAfterCancel);

        var refundResult = await controller.ConfirmCancelRefund(order.Id, "Bank transfer refund", "REFUND-TX-001");

        Assert.IsType<RedirectToActionResult>(refundResult);
        Assert.Null(controller.TempData["Error"]);
        Assert.False(string.IsNullOrWhiteSpace(controller.TempData["Success"] as string));

        env.Db.ChangeTracker.Clear();
        var refunded = await env.Db.Orders.AsNoTracking().FirstAsync(o => o.Id == order.Id);
        Assert.Equal(OrderStatus.Cancelled, refunded.Status);
        Assert.Equal(PaymentStatus.Refunded, refunded.PaymentStatus);
        Assert.Equal(200_000, refunded.PaidAmount);
        Assert.Equal(paidAtUtc, refunded.PaidAtUtc);
        Assert.Equal(refunded.PaidAmount, refunded.RefundedAmount);

        var auditActionsAfterRefund = await env.Db.AuditLogs.AsNoTracking().Select(a => a.Action).ToListAsync();
        Assert.Contains("ConfirmCancelRefund", auditActionsAfterRefund);
    }

    // ---------------------------------------------------------------------
    // A3: Reporting excludes Cancelled + RefundPending
    // ---------------------------------------------------------------------

    [Fact]
    public async Task ReportsIndex_CancelledRefundPendingOrder_IsNotCountedAsValidNetRevenue()
    {
        using var env = CreateEnv();
        var localToday = DateTime.UtcNow.ToLocalFromUtc().Date;
        var orderDateUtc = DateTime.UtcNow;

        var validOrder = new Order
        {
            OrderDate = orderDateUtc,
            Status = OrderStatus.Confirmed,
            PaymentMethod = PaymentMethod.BankTransfer,
            PaymentStatus = PaymentStatus.Paid,
            Total = 300_000,
            DiscountedTotal = 300_000,
            PaidAmount = 300_000,
            ShippingName = "Valid Revenue",
            ShippingAddress = "Test Address",
            ShippingPhone = "0900000001"
        };
        var cancelledRefundPending = new Order
        {
            OrderDate = orderDateUtc,
            Status = OrderStatus.Cancelled,
            PaymentMethod = PaymentMethod.BankTransfer,
            PaymentStatus = PaymentStatus.RefundPending,
            Total = 500_000,
            DiscountedTotal = 500_000,
            PaidAmount = 500_000,
            ShippingName = "Cancelled Refund Pending",
            ShippingAddress = "Test Address",
            ShippingPhone = "0900000002"
        };
        env.Db.Orders.AddRange(validOrder, cancelledRefundPending);
        await env.Db.SaveChangesAsync();

        var controller = new AdminReportsController(env.Db, new ReportExporter())
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

        var result = await controller.Index(from: localToday.AddDays(-1), to: localToday.AddDays(1));

        Assert.IsType<ViewResult>(result);
        var rows = Assert.IsType<List<RevenueRow>>(controller.ViewData["Revenue"]);
        var row = Assert.Single(rows);
        Assert.Equal(1, row.Orders);
        Assert.Equal(300_000L, row.Revenue);
        Assert.Equal(300_000L, controller.ViewData["TotalRevenue"]);
        Assert.Equal(1, controller.ViewData["TotalOrders"]);
    }
}

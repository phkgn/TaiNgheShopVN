using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TaiNgheVN.Core;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Core.Interfaces;
using TaiNgheVN.Core.Pricing;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Web.Areas.Admin.Controllers;
using TaiNgheVN.Web.Areas.Admin.Models;
using TaiNgheVN.Web.Controllers;
using TaiNgheVN.Web.Hubs;
using TaiNgheVN.Web.Models;
using TaiNgheVN.Web.Services;
using AdminReturnsController = TaiNgheVN.Web.Areas.Admin.Controllers.ReturnsController;

namespace TaiNgheVN.Tests;

/// <summary>
/// Regression tests for ISSUE-RMA-007: approving/completing a return must sync the
/// Order (refunded amount + returned quantities + payment state + timeline log) and
/// reporting/Profile TotalSpent must only count net revenue after refunds.
/// Uses real SQLite migrations (DB-011 guard), no EnsureCreated.
/// </summary>
public class AuditFix_ISSUE_RMA_007_Tests
{
    private sealed class DummyTempDataProvider : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }

    private sealed class SeededOrder
    {
        public string AdminId { get; init; } = "";
        public string BuyerId { get; init; } = "";
        public Product Product { get; init; } = null!;
        public ProductVariant Variant { get; init; } = null!;
        public Order Order { get; init; } = null!;
        public OrderItem Item { get; init; } = null!;
    }

    private static DbContextOptions<AppDbContext> SqliteOptions(string dbPath)
        => new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={dbPath};Default Timeout=30")
            .Options;

    private static string NewDbPath()
        => Path.Combine(Path.GetTempPath(), $"tainghevn-rma007-{Guid.NewGuid():N}.db");

    private static void DeleteDb(string dbPath)
    {
        SqliteConnection.ClearAllPools();
        if (File.Exists(dbPath)) File.Delete(dbPath);
    }

    private static AppUser NewUser(string fullName, string email, int points) => new()
    {
        Id = Guid.NewGuid().ToString("N"),
        UserName = email,
        NormalizedUserName = email.ToUpperInvariant(),
        Email = email,
        NormalizedEmail = email.ToUpperInvariant(),
        EmailConfirmed = true,
        FullName = fullName,
        MembershipPoints = points,
        SecurityStamp = Guid.NewGuid().ToString("N"),
        ConcurrencyStamp = Guid.NewGuid().ToString("N")
    };

    private static (int OrderItemId, int Quantity)[] Items(params (int OrderItemId, int Quantity)[] lines)
        => lines;

    private static AdminReturnsController BuildReturnsController(AppDbContext db, string adminId, string adminName = "admin@rma007.test")
    {
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.NameIdentifier, adminId),
                new Claim(ClaimTypes.Name, adminName),
                new Claim(ClaimTypes.Role, "Admin")
            }, "TestAuth"))
        };
        return new AdminReturnsController(
            db,
            new StockService(db),
            new AuditLogger(db, new HttpContextAccessor { HttpContext = http }))
        {
            ControllerContext = new ControllerContext { HttpContext = http },
            TempData = new TempDataDictionary(http, new DummyTempDataProvider())
        };
    }

    private static async Task<SeededOrder> SeedDeliveredPaidOrderAsync(
        string dbPath,
        int orderedQty,
        long unitPrice,
        long shippingFee,
        int pointsEarned,
        int buyerPoints,
        int initialStock = 10,
        OrderStatus status = OrderStatus.Delivered,
        DateTime? orderDateUtc = null)
    {
        await using var db = new AppDbContext(SqliteOptions(dbPath));
        await db.Database.MigrateAsync();

        var admin = NewUser("Admin RMA007", "admin@rma007.test", 0);
        var buyer = NewUser("Buyer RMA007", "buyer@rma007.test", buyerPoints);
        db.Users.AddRange(admin, buyer);

        var product = new Product { Name = "RMA007 Headphone", Price = unitPrice, Stock = initialStock };
        var variant = new ProductVariant
        {
            Product = product,
            SKU = $"RMA007-{Guid.NewGuid():N}",
            Color = "Black",
            PriceType = "fixed",
            Price = unitPrice,
            Stock = initialStock
        };
        product.Variants.Add(variant);
        db.Products.Add(product);
        await db.SaveChangesAsync();

        var subtotal = (long)orderedQty * unitPrice;
        var discountedTotal = subtotal + shippingFee;
        var order = new Order
        {
            UserId = buyer.Id,
            Status = status,
            PaymentMethod = PaymentMethod.COD,
            PaymentStatus = PaymentStatus.Paid,
            PaidAtUtc = DateTime.UtcNow.AddHours(-1),
            PaidAmount = discountedTotal,
            Total = subtotal,
            DiscountedTotal = discountedTotal,
            ShippingFee = shippingFee,
            PointsEarned = pointsEarned,
            ShippingName = "Buyer RMA007",
            ShippingAddress = "123 Test Street",
            ShippingPhone = "0901234567",
            OrderDate = orderDateUtc ?? DateTime.UtcNow
        };
        var item = new OrderItem
        {
            Product = product,
            ProductId = product.Id,
            VariantId = variant.Id,
            Quantity = orderedQty,
            UnitPrice = unitPrice
        };
        order.OrderItems.Add(item);
        db.Orders.Add(order);
        await db.SaveChangesAsync();

        return new SeededOrder
        {
            AdminId = admin.Id,
            BuyerId = buyer.Id,
            Product = product,
            Variant = variant,
            Order = order,
            Item = item
        };
    }

    private static async Task<SeededOrder> SeedSecondDeliveredOrderAsync(
        string dbPath,
        string buyerId,
        string productName,
        int qty,
        long unitPrice,
        DateTime orderDateUtc)
    {
        await using var db = new AppDbContext(SqliteOptions(dbPath));
        var product = new Product { Name = productName, Price = unitPrice, Stock = 10 };
        var variant = new ProductVariant
        {
            Product = product,
            SKU = $"RMA007-{Guid.NewGuid():N}",
            Color = "Blue",
            PriceType = "fixed",
            Price = unitPrice,
            Stock = 10
        };
        product.Variants.Add(variant);
        db.Products.Add(product);
        await db.SaveChangesAsync();

        var order = new Order
        {
            UserId = buyerId,
            Status = OrderStatus.Delivered,
            PaymentMethod = PaymentMethod.COD,
            PaymentStatus = PaymentStatus.Paid,
            PaidAtUtc = orderDateUtc,
            PaidAmount = (long)qty * unitPrice,
            Total = (long)qty * unitPrice,
            DiscountedTotal = (long)qty * unitPrice,
            ShippingFee = 0,
            ShippingName = "Buyer RMA007",
            ShippingAddress = "123 Test Street",
            ShippingPhone = "0901234567",
            OrderDate = orderDateUtc
        };
        order.OrderItems.Add(new OrderItem
        {
            ProductId = product.Id,
            VariantId = variant.Id,
            Quantity = qty,
            UnitPrice = unitPrice
        });
        db.Orders.Add(order);
        await db.SaveChangesAsync();
        return new SeededOrder
        {
            BuyerId = buyerId,
            Product = product,
            Variant = variant,
            Order = order,
            Item = order.OrderItems.Single()
        };
    }

    private static async Task<int> AddReturnRequestAsync(string dbPath, int orderId, string userId, (int OrderItemId, int Quantity)[] lines)
    {
        await using var db = new AppDbContext(SqliteOptions(dbPath));
        var request = new ReturnRequest
        {
            OrderId = orderId,
            UserId = userId,
            Items = lines.Select(l => new ReturnRequestItem
            {
                OrderItemId = l.OrderItemId,
                Quantity = l.Quantity
            }).ToList(),
            Reason = "Sản phẩm bị lỗi khi nhận hàng.",
            Status = ReturnStatus.Pending
        };
        db.ReturnRequests.Add(request);
        await db.SaveChangesAsync();
        return request.Id;
    }

    private static async Task<AdminReturnsController> ApproveAsync(string dbPath, int requestId, string adminId)
    {
        await using var db = new AppDbContext(SqliteOptions(dbPath));
        var controller = BuildReturnsController(db, adminId);
        await controller.Approve(requestId, "Duyệt test RMA007");
        return controller;
    }

    private static async Task<AdminReturnsController> CompleteAsync(string dbPath, int requestId, string adminId)
    {
        await using var db = new AppDbContext(SqliteOptions(dbPath));
        var controller = BuildReturnsController(db, adminId);
        await controller.Complete(requestId);
        return controller;
    }

    private static long ReadLongProperty(object instance, string propertyName)
    {
        var prop = instance.GetType().GetProperty(propertyName);
        Assert.True(prop is not null, $"{instance.GetType().Name} must expose persisted property '{propertyName}'.");
        return Convert.ToInt64(prop!.GetValue(instance));
    }

    private static UserManager<AppUser> CreateUserManager(AppDbContext db)
    {
        var store = new UserStore<AppUser, IdentityRole, AppDbContext>(db);
        return new UserManager<AppUser>(
            store,
            Options.Create(new IdentityOptions()),
            new PasswordHasher<AppUser>(),
            Array.Empty<IUserValidator<AppUser>>(),
            Array.Empty<IPasswordValidator<AppUser>>(),
            new UpperInvariantLookupNormalizer(),
            new IdentityErrorDescriber(),
            new ServiceCollection().BuildServiceProvider(),
            NullLogger<UserManager<AppUser>>.Instance);
    }

    private sealed class NullEmailSender : IEmailSender
    {
        public Task SendEmailAsync(string toEmail, string subject, string htmlBody) => Task.CompletedTask;
    }

    private sealed class NoopClientProxy : IClientProxy
    {
        public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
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
        public Task AddToGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
        public Task RemoveFromGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }

    private sealed class NoopAdminHubContext : IHubContext<AdminHub>
    {
        public IHubClients Clients { get; } = new NoopHubClients();
        public IGroupManager Groups { get; } = new NoopGroupManager();
    }

    private static AccountController BuildAccountController(AppDbContext db, AppUser user)
    {
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.NameIdentifier, user.Id),
                new Claim(ClaimTypes.Name, user.UserName ?? user.Email ?? "buyer"),
                new Claim(ClaimTypes.Role, "Customer")
            }, "TestAuth"))
        };
        var userManager = CreateUserManager(db);
        var accessor = new HttpContextAccessor { HttpContext = http };
        return new AccountController(
            userManager,
            null!,
            db,
            new DbCartService(accessor, db),
            new StockService(db),
            new NullEmailSender(),
            new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(),
            NullLogger<AccountController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = http }
        };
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

    // -------------------------------------------------------------------------
    // 1. Full return approval must sync Order refund snapshot, item returned qty,
    //    PaymentStatus=Refunded (paid order), OrderLog timeline; stock/points stay.
    // -------------------------------------------------------------------------
    [Fact]
    public async Task Approve_FullReturn_SyncsOrderRefundStateItemQuantitiesAndOrderLog()
    {
        var dbPath = NewDbPath();
        try
        {
            var seeded = await SeedDeliveredPaidOrderAsync(
                dbPath, orderedQty: 2, unitPrice: 5_000_000, shippingFee: 0,
                pointsEarned: 1000, buyerPoints: 1000, initialStock: 3);

            var requestId = await AddReturnRequestAsync(
                dbPath, seeded.Order.Id, seeded.BuyerId, Items((seeded.Item.Id, 2)));

            var approveCtrl = await ApproveAsync(dbPath, requestId, seeded.AdminId);
            Assert.False(string.IsNullOrWhiteSpace(approveCtrl.TempData["Success"] as string));

            var controller = await CompleteAsync(dbPath, requestId, seeded.AdminId);
            Assert.False(string.IsNullOrWhiteSpace(controller.TempData["Success"] as string));

            await using var verify = new AppDbContext(SqliteOptions(dbPath));
            var request = await verify.ReturnRequests.AsNoTracking().FirstAsync(r => r.Id == requestId);
            Assert.Equal(ReturnStatus.Completed, request.Status);
            Assert.Equal(10_000_000, request.RefundAmount);

            var order = await verify.Orders.AsNoTracking().FirstAsync(o => o.Id == seeded.Order.Id);
            Assert.Equal(OrderStatus.Delivered, order.Status);
            Assert.Equal(PaymentStatus.Refunded, order.PaymentStatus);
            Assert.Equal(10_000_000L, ReadLongProperty(order, "RefundedAmount"));

            var item = await verify.OrderItems.AsNoTracking().FirstAsync(oi => oi.Id == seeded.Item.Id);
            Assert.Equal(2L, ReadLongProperty(item, "ReturnedQuantity"));

            var logs = await verify.OrderLogs.AsNoTracking()
                .Where(l => l.OrderId == seeded.Order.Id)
                .ToListAsync();
            Assert.Contains(logs, l =>
                l.Note is not null &&
                l.Note.Contains($"#{requestId}", StringComparison.Ordinal) &&
                l.Note.Contains("hoàn", StringComparison.OrdinalIgnoreCase));

            var variant = await verify.ProductVariants.AsNoTracking().FirstAsync(v => v.Id == seeded.Variant.Id);
            Assert.Equal(5, variant.Stock);
            var buyer = await verify.Users.AsNoTracking().FirstAsync(u => u.Id == seeded.BuyerId);
            Assert.Equal(0, buyer.MembershipPoints);
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    // -------------------------------------------------------------------------
    // 2. Partial approvals accumulate refunded amount/returned qty and keep
    //    PaymentStatus=Paid until the whole goods value is refunded.
    // -------------------------------------------------------------------------
    [Fact]
    public async Task Approve_PartialReturns_AccumulateOrderRefundAndFlipPaymentOnlyWhenFullyRefunded()
    {
        var dbPath = NewDbPath();
        try
        {
            var seeded = await SeedDeliveredPaidOrderAsync(
                dbPath, orderedQty: 2, unitPrice: 4_750_000, shippingFee: 500_000,
                pointsEarned: 950, buyerPoints: 950, initialStock: 4);

            var req1 = await AddReturnRequestAsync(
                dbPath, seeded.Order.Id, seeded.BuyerId, Items((seeded.Item.Id, 1)));
            var req2 = await AddReturnRequestAsync(
                dbPath, seeded.Order.Id, seeded.BuyerId, Items((seeded.Item.Id, 1)));

            var firstApprove = await ApproveAsync(dbPath, req1, seeded.AdminId);
            Assert.False(string.IsNullOrWhiteSpace(firstApprove.TempData["Success"] as string));
            var first = await CompleteAsync(dbPath, req1, seeded.AdminId);
            Assert.False(string.IsNullOrWhiteSpace(first.TempData["Success"] as string));

            await using (var verify = new AppDbContext(SqliteOptions(dbPath)))
            {
                var order = await verify.Orders.AsNoTracking().FirstAsync(o => o.Id == seeded.Order.Id);
                Assert.Equal(PaymentStatus.Paid, order.PaymentStatus);
                Assert.Equal(4_750_000L, ReadLongProperty(order, "RefundedAmount"));
                var item = await verify.OrderItems.AsNoTracking().FirstAsync(oi => oi.Id == seeded.Item.Id);
                Assert.Equal(1L, ReadLongProperty(item, "ReturnedQuantity"));
            }

            var secondApprove = await ApproveAsync(dbPath, req2, seeded.AdminId);
            Assert.False(string.IsNullOrWhiteSpace(secondApprove.TempData["Success"] as string));
            var second = await CompleteAsync(dbPath, req2, seeded.AdminId);
            Assert.False(string.IsNullOrWhiteSpace(second.TempData["Success"] as string));

            await using (var verify = new AppDbContext(SqliteOptions(dbPath)))
            {
                var order = await verify.Orders.AsNoTracking().FirstAsync(o => o.Id == seeded.Order.Id);
                Assert.Equal(PaymentStatus.Refunded, order.PaymentStatus);
                Assert.Equal(9_500_000L, ReadLongProperty(order, "RefundedAmount"));
                var item = await verify.OrderItems.AsNoTracking().FirstAsync(oi => oi.Id == seeded.Item.Id);
                Assert.Equal(2L, ReadLongProperty(item, "ReturnedQuantity"));
                var logs = await verify.OrderLogs.AsNoTracking().Where(l => l.OrderId == seeded.Order.Id).ToListAsync();
                Assert.Contains(logs, l => l.Note != null && l.Note.Contains($"#{req1}", StringComparison.Ordinal));
                Assert.Contains(logs, l => l.Note != null && l.Note.Contains($"#{req2}", StringComparison.Ordinal));
            }
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    // -------------------------------------------------------------------------
    // 3. Complete must append an OrderLog audit trail for the RMA event.
    // -------------------------------------------------------------------------
    [Fact]
    public async Task Complete_Return_AppendsOrderLogTrail()
    {
        var dbPath = NewDbPath();
        try
        {
            var seeded = await SeedDeliveredPaidOrderAsync(
                dbPath, orderedQty: 1, unitPrice: 1_000_000, shippingFee: 0,
                pointsEarned: 100, buyerPoints: 100, initialStock: 2);
            var requestId = await AddReturnRequestAsync(
                dbPath, seeded.Order.Id, seeded.BuyerId, Items((seeded.Item.Id, 1)));

            await ApproveAsync(dbPath, requestId, seeded.AdminId);
            var complete = await CompleteAsync(dbPath, requestId, seeded.AdminId);
            Assert.False(string.IsNullOrWhiteSpace(complete.TempData["Success"] as string));

            await using var verify = new AppDbContext(SqliteOptions(dbPath));
            var request = await verify.ReturnRequests.AsNoTracking().FirstAsync(r => r.Id == requestId);
            Assert.Equal(ReturnStatus.Completed, request.Status);

            var logs = await verify.OrderLogs.AsNoTracking()
                .Where(l => l.OrderId == seeded.Order.Id)
                .ToListAsync();
            Assert.Contains(logs, l =>
                l.Note is not null &&
                l.Note.Contains($"#{requestId}", StringComparison.Ordinal) &&
                l.Note.Contains("hoàn tất", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    // -------------------------------------------------------------------------
    // 4. Fully returned order becomes ineligible for another return request.
    // -------------------------------------------------------------------------
    [Fact]
    public async Task ReturnEligibility_FullyReturnedOrder_IsIneligible()
    {
        var dbPath = NewDbPath();
        try
        {
            var seeded = await SeedDeliveredPaidOrderAsync(
                dbPath, orderedQty: 1, unitPrice: 1_000_000, shippingFee: 0,
                pointsEarned: 100, buyerPoints: 100, initialStock: 2);
            var requestId = await AddReturnRequestAsync(
                dbPath, seeded.Order.Id, seeded.BuyerId, Items((seeded.Item.Id, 1)));
            await ApproveAsync(dbPath, requestId, seeded.AdminId);
            await CompleteAsync(dbPath, requestId, seeded.AdminId);

            await using var verify = new AppDbContext(SqliteOptions(dbPath));
            var order = await verify.Orders.AsNoTracking()
                .Include(o => o.OrderItems)
                .FirstAsync(o => o.Id == seeded.Order.Id);
            var eligibility = await ReturnEligibilityService.EvaluateAsync(verify, order, DateTime.UtcNow);
            Assert.False(eligibility.IsEligible);
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    // -------------------------------------------------------------------------
    // 5. Dashboard/Reports/Profile net revenue after full return: refunded goods
    //    are excluded, shipping retained, best sellers net of returned qty.
    // -------------------------------------------------------------------------
    [Fact]
    public async Task FullReturn_IsExcludedFromDashboardReportsAndProfileTotalSpent()
    {
        var dbPath = NewDbPath();
        try
        {
            var localToday = DateTime.UtcNow.ToLocalFromUtc().Date;
            var todayUtc = DateTime.SpecifyKind(localToday.Date.AddHours(12), DateTimeKind.Local).ToUniversalTime();

            var seeded = await SeedDeliveredPaidOrderAsync(
                dbPath, orderedQty: 2, unitPrice: 5_000_000, shippingFee: 0,
                pointsEarned: 1000, buyerPoints: 1000, initialStock: 5, orderDateUtc: todayUtc);
            var second = await SeedSecondDeliveredOrderAsync(
                dbPath, seeded.BuyerId, "RMA007 Other Product", qty: 1,
                unitPrice: 2_000_000, orderDateUtc: todayUtc);

            var requestId = await AddReturnRequestAsync(
                dbPath, seeded.Order.Id, seeded.BuyerId, Items((seeded.Item.Id, 2)));
            await ApproveAsync(dbPath, requestId, seeded.AdminId);
            await CompleteAsync(dbPath, requestId, seeded.AdminId);

            await using var verify = new AppDbContext(SqliteOptions(dbPath));

            // Dashboard
            var dashboard = new DashboardController(
                verify, CreateUserManager(verify), new NoopAdminHubContext(), new StockService(verify));
            var dashResult = await dashboard.Index();
            var vm = Assert.IsType<DashboardViewModel>(Assert.IsType<ViewResult>(dashResult).Model);
            Assert.Equal(2_000_000, vm.TotalRevenue);
            Assert.Equal(2_000_000, vm.TodayRevenue);
            Assert.Equal(2_000_000, vm.RevenueChartData.Sum(p => p.Amount));
            Assert.DoesNotContain(vm.BestSellers, b => b.ProductId == seeded.Product.Id);
            var otherBestSeller = Assert.Single(vm.BestSellers, b => b.ProductId == second.Product.Id);
            Assert.Equal(1, otherBestSeller.TotalQuantity);
            Assert.Equal(2_000_000, otherBestSeller.TotalRevenue);

            var chartJson = Assert.IsType<JsonResult>(await dashboard.RevenueData("30d"));
            using var doc = JsonDocument.Parse(JsonSerializer.Serialize(chartJson.Value,
                new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
            Assert.Equal(2_000_000, doc.RootElement.GetProperty("total").GetInt64());

            // Reports
            var reports = new ReportsController(verify, new ReportExporter());
            await reports.Index(from: localToday, to: localToday);
            Assert.Equal(2_000_000L, reports.ViewData["TotalRevenue"]);

            // Customer profile TotalSpent
            var buyer = await verify.Users.AsNoTracking().FirstAsync(u => u.Id == seeded.BuyerId);
            var account = BuildAccountController(verify, buyer);
            var profileResult = await account.Profile();
            var profile = Assert.IsType<ProfileViewModel>(Assert.IsType<ViewResult>(profileResult).Model);
            Assert.Equal(2_000_000, profile.TotalSpent);
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    // -------------------------------------------------------------------------
    // 6. Partial return reduces revenue by exact allocated refund only; paid
    //    payment state stays Paid and shipping is retained.
    // -------------------------------------------------------------------------
    [Fact]
    public async Task PartialReturn_ReducesRevenueByRefundOnly_KeepsPaymentPaidAndShipping()
    {
        var dbPath = NewDbPath();
        try
        {
            var localToday = DateTime.UtcNow.ToLocalFromUtc().Date;
            var todayUtc = DateTime.SpecifyKind(localToday.Date.AddHours(12), DateTimeKind.Local).ToUniversalTime();

            var seeded = await SeedDeliveredPaidOrderAsync(
                dbPath, orderedQty: 2, unitPrice: 4_750_000, shippingFee: 500_000,
                pointsEarned: 950, buyerPoints: 950, initialStock: 5, orderDateUtc: todayUtc);

            var requestId = await AddReturnRequestAsync(
                dbPath, seeded.Order.Id, seeded.BuyerId, Items((seeded.Item.Id, 1)));
            await ApproveAsync(dbPath, requestId, seeded.AdminId);
            await CompleteAsync(dbPath, requestId, seeded.AdminId);

            await using var verify = new AppDbContext(SqliteOptions(dbPath));
            var order = await verify.Orders.AsNoTracking().FirstAsync(o => o.Id == seeded.Order.Id);
            Assert.Equal(PaymentStatus.Paid, order.PaymentStatus);
            Assert.Equal(4_750_000L, ReadLongProperty(order, "RefundedAmount"));

            var dashboard = new DashboardController(
                verify, CreateUserManager(verify), new NoopAdminHubContext(), new StockService(verify));
            var vm = Assert.IsType<DashboardViewModel>(Assert.IsType<ViewResult>(await dashboard.Index()).Model);
            // DiscountedTotal 10,000,000 - refunded 4,750,000 = 5,250,000 (shipping retained).
            Assert.Equal(5_250_000, vm.TotalRevenue);

            var reports = new ReportsController(verify, new ReportExporter());
            await reports.Index(from: localToday, to: localToday);
            Assert.Equal(5_250_000L, reports.ViewData["TotalRevenue"]);

            var buyer = await verify.Users.AsNoTracking().FirstAsync(u => u.Id == seeded.BuyerId);
            var account = BuildAccountController(verify, buyer);
            var profile = Assert.IsType<ProfileViewModel>(Assert.IsType<ViewResult>(await account.Profile()).Model);
            Assert.Equal(5_250_000, profile.TotalSpent);
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    // -------------------------------------------------------------------------
    // 7. Order views must surface the refunded/returned state to staff/customer.
    // -------------------------------------------------------------------------
    [Fact]
    public void OrderViews_ExposeRefundedStateAndReturnedQuantities()
    {
        var adminDetails = File.ReadAllText(ResolveRepoFile("TaiNgheVN.Web", "Areas", "Admin", "Views", "Orders", "Details.cshtml"));
        Assert.Contains("RefundedAmount", adminDetails, StringComparison.Ordinal);
        Assert.Contains("ReturnedQuantity", adminDetails, StringComparison.Ordinal);

        var customerDetails = File.ReadAllText(ResolveRepoFile("TaiNgheVN.Web", "Views", "Account", "OrderDetails.cshtml"));
        Assert.Contains("RefundedAmount", customerDetails, StringComparison.Ordinal);
        Assert.Contains("ReturnedQuantity", customerDetails, StringComparison.Ordinal);
        // Cancel-alert `else` must stay bound to the cancelled branch, not be hijacked by the refund alert.
        var cancelBranchStart = customerDetails.IndexOf(
            "@if (Model.Status == TaiNgheVN.Core.Entities.OrderStatus.Cancelled)", StringComparison.Ordinal);
        Assert.True(cancelBranchStart >= 0);
        var cancelElse = customerDetails.IndexOf("else", cancelBranchStart, StringComparison.Ordinal);
        Assert.True(cancelElse > cancelBranchStart);
        Assert.DoesNotContain("RefundedAmount",
            customerDetails[cancelBranchStart..cancelElse], StringComparison.Ordinal);
        Assert.True(customerDetails.IndexOf("Model.RefundedAmount > 0", cancelElse, StringComparison.Ordinal) > cancelElse);

        var customerList = File.ReadAllText(ResolveRepoFile("TaiNgheVN.Web", "Views", "Account", "MyOrders.cshtml"));
        Assert.Contains("RefundedAmount", customerList, StringComparison.Ordinal);
    }
}

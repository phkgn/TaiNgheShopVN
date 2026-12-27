using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Core.Pricing;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Web.Services;
using AdminReturnsController = TaiNgheVN.Web.Areas.Admin.Controllers.ReturnsController;

namespace TaiNgheVN.Tests;

/// <summary>
/// Wave 2 A4 regression tests: multi-part returns must settle cumulative refunds
/// and cumulative points clawbacks without leaving 1₫ / 1 point remainders.
/// </summary>
public class AuditFix_Wave2_ReturnMath_Tests
{
    private sealed class DummyTempDataProvider : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }

    private sealed record SeededReturnOrder(
        string AdminId,
        string BuyerId,
        int OrderId,
        int ItemId);

    private static DbContextOptions<AppDbContext> SqliteOptions(string dbPath)
        => new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={dbPath};Default Timeout=30")
            .Options;

    private static string NewDbPath()
        => Path.Combine(Path.GetTempPath(), $"tainghevn-wave2-returnmath-{Guid.NewGuid():N}.db");

    private static void DeleteDb(string dbPath)
    {
        SqliteConnection.ClearAllPools();
        foreach (var suffix in new[] { "", "-shm", "-wal" })
        {
            var file = dbPath + suffix;
            if (File.Exists(file)) File.Delete(file);
        }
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

    private static async Task<SeededReturnOrder> SeedOrderAsync(
        string dbPath,
        long orderTotal,
        long discountedTotal,
        long shippingFee,
        int pointsEarned,
        int buyerPoints,
        int orderedQty,
        long unitPrice)
    {
        await using var db = new AppDbContext(SqliteOptions(dbPath));
        await db.Database.MigrateAsync();

        var admin = NewUser("Admin Wave2 ReturnMath", "admin@wave2return.test", 0);
        var buyer = NewUser("Buyer Wave2 ReturnMath", "buyer@wave2return.test", buyerPoints);
        db.Users.AddRange(admin, buyer);

        var product = new Product
        {
            Name = "Wave2 ReturnMath Headphone",
            Price = unitPrice,
            Stock = 10
        };
        db.Products.Add(product);
        await db.SaveChangesAsync();

        var order = new Order
        {
            UserId = buyer.Id,
            Status = OrderStatus.Delivered,
            PaymentStatus = PaymentStatus.Paid,
            Total = orderTotal,
            DiscountedTotal = discountedTotal,
            ShippingFee = shippingFee,
            PointsEarned = pointsEarned,
            ShippingName = "Buyer Wave2 ReturnMath",
            ShippingAddress = "123 Test Street",
            ShippingPhone = "0901234567",
            OrderDate = DateTime.UtcNow
        };
        var item = new OrderItem
        {
            Product = product,
            ProductId = product.Id,
            VariantId = null,
            Quantity = orderedQty,
            UnitPrice = unitPrice
        };
        order.OrderItems.Add(item);
        db.Orders.Add(order);
        await db.SaveChangesAsync();

        return new SeededReturnOrder(admin.Id, buyer.Id, order.Id, item.Id);
    }

    private static async Task<int> AddReturnRequestAsync(
        string dbPath,
        SeededReturnOrder seeded,
        int quantity)
    {
        await using var db = new AppDbContext(SqliteOptions(dbPath));
        var request = new ReturnRequest
        {
            OrderId = seeded.OrderId,
            UserId = seeded.BuyerId,
            Items = new List<ReturnRequestItem>
            {
                new() { OrderItemId = seeded.ItemId, Quantity = quantity }
            },
            Reason = "Sản phẩm bị lỗi khi nhận hàng.",
            Status = ReturnStatus.Pending
        };
        db.ReturnRequests.Add(request);
        await db.SaveChangesAsync();
        return request.Id;
    }

    private static AdminReturnsController BuildReturnsController(AppDbContext db, string adminId)
    {
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.NameIdentifier, adminId),
                new Claim(ClaimTypes.Name, "admin@wave2return.test"),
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

    private static async Task ApproveAndCompleteAsync(string dbPath, string adminId, int requestId)
    {
        await using var db = new AppDbContext(SqliteOptions(dbPath));
        var controller = BuildReturnsController(db, adminId);
        await controller.Approve(requestId, "Duyệt test Wave2 ReturnMath");
        Assert.False(string.IsNullOrWhiteSpace(controller.TempData["Success"] as string),
            "Approve should succeed: " + controller.TempData["Error"]);
        await controller.Complete(requestId, "Chuyển khoản", $"TX-W2-{requestId}");
        Assert.False(string.IsNullOrWhiteSpace(controller.TempData["Success"] as string),
            "Complete should succeed: " + controller.TempData["Error"]);
    }

    // -------------------------------------------------------------------------
    // Three partial returns of 1/3 each on a 12,000,000₫ order with 11,500,000₫
    // goods paid (shipping excluded): cumulative refund must settle exactly at
    // GoodsPaidTotal with zero 1₫ remainder.
    // -------------------------------------------------------------------------
    [Fact]
    public async Task ThreePartialReturns_CumulativeRefundSettlesExactlyAtGoodsPaidTotal()
    {
        var dbPath = NewDbPath();
        try
        {
            var seeded = await SeedOrderAsync(
                dbPath,
                orderTotal: 12_000_000,
                discountedTotal: 11_550_000, // 11,500,000 goods + 50,000 shipping
                shippingFee: 50_000,
                pointsEarned: 0,
                buyerPoints: 0,
                orderedQty: 3,
                unitPrice: 4_000_000);

            var requestIds = new int[3];
            for (var i = 0; i < requestIds.Length; i++)
                requestIds[i] = await AddReturnRequestAsync(dbPath, seeded, quantity: 1);

            foreach (var requestId in requestIds)
                await ApproveAndCompleteAsync(dbPath, seeded.AdminId, requestId);

            await using var verify = new AppDbContext(SqliteOptions(dbPath));
            var requests = await verify.ReturnRequests.AsNoTracking()
                .Where(r => r.OrderId == seeded.OrderId)
                .OrderBy(r => r.Id)
                .ToListAsync();

            Assert.Equal(3, requests.Count);
            Assert.All(requests, r => Assert.Equal(ReturnStatus.Completed, r.Status));
            Assert.Equal(new[] { 3_833_333L, 3_833_334L, 3_833_333L },
                requests.Select(r => r.RefundAmount).ToArray());
            Assert.Equal(11_500_000L, requests.Sum(r => r.RefundAmount));

            var order = await verify.Orders.AsNoTracking().SingleAsync(o => o.Id == seeded.OrderId);
            Assert.Equal(11_500_000L, OrderMath.GoodsPaidTotal(order));
            Assert.Equal(11_500_000L, order.RefundedAmount);
            Assert.True(OrderMath.IsFullyRefunded(order));
            Assert.Equal(PaymentStatus.Refunded, order.PaymentStatus);

            var item = await verify.OrderItems.AsNoTracking().SingleAsync(oi => oi.Id == seeded.ItemId);
            Assert.Equal(3, item.ReturnedQuantity);
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    // -------------------------------------------------------------------------
    // Three partial refunds of 105,000₫ each on a 315,000₫ / 31-point order:
    // cumulative points revoked must reach exactly 31 with no double revocation.
    // -------------------------------------------------------------------------
    [Fact]
    public async Task ThreePartialRefunds_CumulativePointsRevokedMatchesPointsEarned()
    {
        var dbPath = NewDbPath();
        try
        {
            var seeded = await SeedOrderAsync(
                dbPath,
                orderTotal: 315_000,
                discountedTotal: 315_000,
                shippingFee: 0,
                pointsEarned: 31,
                buyerPoints: 100,
                orderedQty: 3,
                unitPrice: 105_000);

            var requestIds = new int[3];
            for (var i = 0; i < requestIds.Length; i++)
                requestIds[i] = await AddReturnRequestAsync(dbPath, seeded, quantity: 1);

            foreach (var requestId in requestIds)
                await ApproveAndCompleteAsync(dbPath, seeded.AdminId, requestId);

            await using (var verify = new AppDbContext(SqliteOptions(dbPath)))
            {
                var requests = await verify.ReturnRequests.AsNoTracking()
                    .Where(r => r.OrderId == seeded.OrderId)
                    .OrderBy(r => r.Id)
                    .ToListAsync();
                Assert.Equal(3, requests.Count);
                Assert.All(requests, r => Assert.Equal(ReturnStatus.Completed, r.Status));
                Assert.Equal(new[] { 105_000L, 105_000L, 105_000L },
                    requests.Select(r => r.RefundAmount).ToArray());
                Assert.Equal(new[] { 10, 11, 10 },
                    requests.Select(r => r.PointsRevoked).ToArray());
                Assert.Equal(31, requests.Sum(r => r.PointsRevoked));

                var order = await verify.Orders.AsNoTracking().SingleAsync(o => o.Id == seeded.OrderId);
                Assert.Equal(315_000L, order.RefundedAmount);
                Assert.Equal(PaymentStatus.Refunded, order.PaymentStatus);

                var buyer = await verify.Users.AsNoTracking().SingleAsync(u => u.Id == seeded.BuyerId);
                Assert.Equal(69, buyer.MembershipPoints);
                Assert.Equal(0, buyer.PointsDebt);

                var ledger = await verify.PointTransactions.AsNoTracking()
                    .Where(t => t.OrderId == seeded.OrderId && t.Type == PointTransactionType.Revoked)
                    .OrderBy(t => t.Id)
                    .ToListAsync();
                Assert.Equal(3, ledger.Count);
                Assert.Equal(31, ledger.Sum(t => t.RequestedPoints));
                Assert.Equal(requestIds.Select(id => $"Return#{id}:Revoked"),
                    ledger.Select(t => t.Reference).ToArray());
            }

            // Retrying Complete on an already-completed request must not double-revoke.
            await using (var retryDb = new AppDbContext(SqliteOptions(dbPath)))
            {
                var controller = BuildReturnsController(retryDb, seeded.AdminId);
                await controller.Complete(requestIds[0], "Chuyển khoản", "TX-RETRY");
                Assert.False(string.IsNullOrWhiteSpace(controller.TempData["Error"] as string));
            }

            await using (var verifyAfterRetry = new AppDbContext(SqliteOptions(dbPath)))
            {
                var buyer = await verifyAfterRetry.Users.AsNoTracking()
                    .SingleAsync(u => u.Id == seeded.BuyerId);
                Assert.Equal(69, buyer.MembershipPoints);
                var totalRevoked = await verifyAfterRetry.PointTransactions.AsNoTracking()
                    .Where(t => t.OrderId == seeded.OrderId && t.Type == PointTransactionType.Revoked)
                    .SumAsync(t => t.RequestedPoints);
                Assert.Equal(31, totalRevoked);
            }
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }
}

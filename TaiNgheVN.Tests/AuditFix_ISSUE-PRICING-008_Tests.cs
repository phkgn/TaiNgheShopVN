using System.Security.Claims;
using System.Text.Json;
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
/// Regression tests for ISSUE-PRICING-008: one documented rounding policy for money,
/// points and percentage display — decimal arithmetic with MidpointRounding.AwayFromZero.
/// Full-order refunds of all lines must never exceed OrderMath.GoodsPaidTotal.
/// </summary>
public class AuditFix_PRICING008_Tests
{
    private sealed class DummyTempDataProvider : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }

    // -------------------------------------------------------------------------
    // Discount helpers: decimal + MidpointRounding.AwayFromZero (no truncation).
    // 199,999 * 3% = 5,999.97 -> 6,000; 999 * 10% = 99.9 -> 100.
    // -------------------------------------------------------------------------
    [Fact]
    public void DiscountHelpers_RoundHalfAwayFromZero_UsingDecimal()
    {
        Assert.Equal(6_000, OrderMath.MembershipDiscountAmount(199_999, 3));
        Assert.Equal(6_000, OrderMath.MembershipDiscountAmount(199_999, MembershipLevel.Silver));
        Assert.Equal(100, OrderMath.CouponDiscountAmount(999, 10));

        // Caps are applied after the decimal rounding and still clamp the result.
        Assert.Equal(5_999, OrderMath.MembershipDiscountAmount(199_999, 3, maxDiscountCap: 5_999));
        Assert.Equal(6_000, OrderMath.MembershipDiscountAmount(199_999, 3, maxDiscountCap: 6_000));
        Assert.Equal(99, OrderMath.CouponDiscountAmount(999, 10, maxDiscountAmount: 99));
    }

    [Fact]
    public void EffectiveAndRecordedFallbacks_UseSameAwayFromZeroPolicy()
    {
        var legacyCoupon = new Order { Total = 999, CouponDiscountPercent = 10 };
        Assert.Equal(100, OrderMath.EffectiveCouponDiscount(legacyCoupon));

        // orderTotal 999, goodsPaid 899 => actual discount 100 == coupon 100 => membership share 0.
        Assert.Equal(0, OrderMath.RecordedMembershipDiscount(999, 899, 3, 10));
        Assert.Equal(6_000, OrderMath.RecordedMembershipDiscount(199_999, 193_999, 3, 0));
    }

    // -------------------------------------------------------------------------
    // Refund / allocated revenue share the same decimal AwayFromZero per-line policy.
    // 100,000 * 200,000 / 300,000 = 66,666.666... -> 66,667.
    // -------------------------------------------------------------------------
    [Fact]
    public void RefundAndAllocatedRevenue_ShareDecimalAwayFromZeroPolicy()
    {
        Assert.Equal(66_667, OrderMath.RefundAmount(100_000, 1, 300_000, 200_000));
        Assert.Equal(66_667, OrderMath.AllocatedGoodsRevenue(100_000, 300_000, 200_000));
        Assert.Equal(33_667, OrderMath.RefundAmount(50_500, 1, 300_000, 200_000)); // 33,666.67 -> 33,667
    }

    [Fact]
    public void RevokePoints_UsesDecimalRatio_AwayFromZero()
    {
        // 50 * 1/3 = 16.666... -> 17; 10 * 1/4 = 2.5 -> 3; refund > goodsPaid clamps to earned.
        Assert.Equal(17, OrderMath.RevokePoints(50, 1, 3));
        Assert.Equal(33, OrderMath.RevokePoints(50, 2, 3));
        Assert.Equal(3, OrderMath.RevokePoints(10, 1, 4));
        Assert.Equal(2, OrderMath.RevokePoints(10, 1, 6)); // 1.666... -> 2
        Assert.Equal(20, OrderMath.RevokePoints(20, 200_000, 200_000));
        Assert.Equal(20, OrderMath.RevokePoints(20, 200_001, 200_000));
    }

    // -------------------------------------------------------------------------
    // Three lines of 100,000 (order total 300,000) with only 200,000 goods paid:
    // raw per-line AwayFromZero refunds sum to 200,001, so the shared calculator
    // must cap the total at GoodsPaidTotal = 200,000 and allocate the delta.
    // -------------------------------------------------------------------------
    [Fact]
    public void ReturnRefundCalculator_ThreeLinesFullReturn_TotalIsCappedAtGoodsPaidTotal()
    {
        var order = new Order
        {
            Id = 1,
            Total = 300_000,
            DiscountedTotal = 200_000,
            ShippingFee = 0
        };
        for (var i = 1; i <= 3; i++)
            order.OrderItems.Add(new OrderItem { Id = i, Quantity = 1, UnitPrice = 100_000 });

        var requested = order.OrderItems.Select(i => new ReturnRefundLine(i.Id, 1)).ToList();
        var preview = ReturnRefundCalculator.Calculate(order, requested, Array.Empty<ReturnRequest>());

        Assert.Equal(200_000, preview.GoodsPaidTotal);
        Assert.False(preview.QuantityExceeded);
        Assert.Equal(200_000, preview.TotalRefund);
        Assert.NotEqual(200_001, preview.TotalRefund);
        Assert.Equal(preview.TotalRefund, preview.Lines.Sum(l => l.ExpectedRefund));
        Assert.Equal(3, preview.Lines.Count);
        Assert.All(preview.Lines, l => Assert.Equal(66_667, l.RawRefundAmount));
        Assert.Equal(new[] { 66_667L, 66_667L, 66_666L }, preview.Lines.Select(l => l.ExpectedRefund).ToArray());
    }

    // -------------------------------------------------------------------------
    // Product percentage display: decimal math with AwayFromZero, not double/banker's.
    // (1 - 170,000/400,000) * 100 = 57.5 -> 58 (double produced 57 due to 57.49999999999999).
    // (1 - 3,000,000/8,000,000) * 100 = 62.5 -> 63 (banker's produced 62).
    // -------------------------------------------------------------------------
    [Theory]
    [InlineData(400_000, 170_000, 58)]
    [InlineData(8_000_000, 3_000_000, 63)]
    public void ProductDiscountPercentage_UsesDecimalAwayFromZero(long price, long salePrice, int expected)
    {
        var product = new Product
        {
            Price = price,
            SalePrice = salePrice,
            SaleEndDate = DateTime.UtcNow.AddDays(1)
        };
        Assert.True(product.IsOnSale);
        Assert.Equal(expected, product.DiscountPercentage);
        Assert.Equal(expected, product.DisplayDiscountPercentage);

        var baseVariant = new ProductVariant { PriceType = "base", Product = product };
        product.Variants.Add(baseVariant);
        Assert.Equal(expected, product.GetVariantDiscountPercentage(baseVariant));
    }

    // -------------------------------------------------------------------------
    // Integration on real migrated SQLite (DB-011 guard: MigrateAsync, no EnsureCreated):
    // full return approval of the 3-line order stores exactly GoodsPaidTotal (200,000),
    // marks the order refunded, restocks, and revokes the full decimal point ratio once.
    // -------------------------------------------------------------------------
    [Fact]
    public async Task Approve_FullThreeLineReturn_PersistsExactlyGoodsPaidTotal_AndPointsRatio()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"tainghevn-pricing008-{Guid.NewGuid():N}.db");
        try
        {
            var options = new DbContextOptionsBuilder<AppDbContext>()
                .UseSqlite($"Data Source={dbPath};Default Timeout=30")
                .Options;

            string adminId, buyerId;
            int orderId, requestId;
            var productIds = new List<int>();

            await using (var db = new AppDbContext(options))
            {
                await db.Database.MigrateAsync();

                var admin = NewUser("Admin Pricing008", "admin@pricing008.test", 0);
                var buyer = NewUser("Buyer Pricing008", "buyer@pricing008.test", 100);
                db.Users.AddRange(admin, buyer);

                var products = new List<Product>();
                for (var i = 1; i <= 3; i++)
                {
                    var product = new Product
                    {
                        Name = $"Pricing008 Headphone {i}",
                        Price = 100_000,
                        Stock = 5
                    };
                    products.Add(product);
                }
                db.Products.AddRange(products);
                await db.SaveChangesAsync();

                productIds.AddRange(products.Select(p => p.Id));

                var order = new Order
                {
                    UserId = buyer.Id,
                    Status = OrderStatus.Delivered,
                    PaymentStatus = PaymentStatus.Paid,
                    Total = 300_000,
                    DiscountedTotal = 200_000,
                    ShippingFee = 0,
                    PointsEarned = 20, // 200,000 goods paid / 10,000
                    ShippingName = "Buyer Pricing008",
                    ShippingAddress = "123 Test Street",
                    ShippingPhone = "0901234567",
                    OrderDate = DateTime.UtcNow
                };
                foreach (var product in products)
                {
                    order.OrderItems.Add(new OrderItem
                    {
                        Product = product,
                        ProductId = product.Id,
                        VariantId = null,
                        Quantity = 1,
                        UnitPrice = 100_000
                    });
                }
                db.Orders.Add(order);
                await db.SaveChangesAsync();

                orderId = order.Id;
                adminId = admin.Id;
                buyerId = buyer.Id;

                var request = new ReturnRequest
                {
                    OrderId = order.Id,
                    UserId = buyer.Id,
                    Items = order.OrderItems.Select(oi => new ReturnRequestItem
                    {
                        OrderItemId = oi.Id,
                        Quantity = 1
                    }).ToList(),
                    Reason = "Sản phẩm bị lỗi khi nhận hàng.",
                    Status = ReturnStatus.Pending
                };
                db.ReturnRequests.Add(request);
                await db.SaveChangesAsync();
                requestId = request.Id;
            }

            await using (var db = new AppDbContext(options))
            {
                var controller = BuildReturnsController(db, adminId);
                await controller.Approve(requestId, "Duyệt test Pricing008");
                Assert.False(string.IsNullOrWhiteSpace(controller.TempData["Success"] as string),
                    "Approve should succeed: " + controller.TempData["Error"]);
                await controller.Complete(requestId);
                Assert.False(string.IsNullOrWhiteSpace(controller.TempData["Success"] as string),
                    "Complete should succeed: " + controller.TempData["Error"]);
            }

            await using (var verify = new AppDbContext(options))
            {
                var request = await verify.ReturnRequests.AsNoTracking().SingleAsync(r => r.Id == requestId);
                Assert.Equal(ReturnStatus.Completed, request.Status);
                Assert.Equal(200_000, request.RefundAmount);
                Assert.NotEqual(200_001, request.RefundAmount);
                Assert.Equal(20, request.PointsRevoked);

                var order = await verify.Orders.AsNoTracking().SingleAsync(o => o.Id == orderId);
                Assert.Equal(200_000, OrderMath.GoodsPaidTotal(order));
                Assert.Equal(200_000, order.RefundedAmount);
                Assert.True(order.RefundedAmount <= OrderMath.GoodsPaidTotal(order));
                Assert.Equal(PaymentStatus.Refunded, order.PaymentStatus);
                Assert.True(OrderMath.IsFullyRefunded(order));

                var buyer = await verify.Users.AsNoTracking().SingleAsync(u => u.Id == buyerId);
                Assert.Equal(80, buyer.MembershipPoints);

                var ledger = await verify.PointTransactions.AsNoTracking()
                    .Where(t => t.ReturnRequestId == requestId && t.Type == PointTransactionType.Revoked)
                    .ToListAsync();
                Assert.NotEmpty(ledger);
                Assert.Equal(-20, ledger.Sum(t => t.PointsDelta));

                foreach (var productId in productIds)
                {
                    var product = await verify.Products.AsNoTracking().SingleAsync(p => p.Id == productId);
                    Assert.Equal(6, product.Stock); // 5 + 1 restocked
                }
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            foreach (var suffix in new[] { "", "-shm", "-wal" })
            {
                var file = dbPath + suffix;
                if (File.Exists(file)) File.Delete(file);
            }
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

    private static AdminReturnsController BuildReturnsController(AppDbContext db, string adminId)
    {
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.NameIdentifier, adminId),
                new Claim(ClaimTypes.Name, "admin@pricing008.test"),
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
}

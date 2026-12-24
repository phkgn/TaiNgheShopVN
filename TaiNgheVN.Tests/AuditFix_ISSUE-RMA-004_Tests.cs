using System.Collections;
using System.Reflection;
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
/// Regression tests for ISSUE-RMA-004: Admin Return Details must preview the real
/// refund (allocated discount, shipping excluded, cumulative order caps applied)
/// using the same calculation as Approve, instead of the gross UnitPrice * Quantity.
/// </summary>
public class AuditFix_RMA004_Tests
{
    private sealed class DummyTempDataProvider : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }

    private sealed record SeededOrder(
        string AdminId,
        string BuyerId,
        Order Order,
        List<OrderItem> Items);

    private static DbContextOptions<AppDbContext> SqliteOptions(string dbPath)
        => new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={dbPath};Default Timeout=30")
            .Options;

    private static string NewDbPath()
        => Path.Combine(Path.GetTempPath(), $"tainghevn-rma004-{Guid.NewGuid():N}.db");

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

    private static async Task<SeededOrder> SeedOrderAsync(
        string dbPath,
        (long UnitPrice, int Quantity)[] lines,
        long total,
        long discountedTotal,
        long shippingFee,
        long membershipDiscount = 0,
        long couponDiscount = 0,
        int pointsEarned = 0)
    {
        var options = SqliteOptions(dbPath);
        await using var db = new AppDbContext(options);
        await db.Database.MigrateAsync();

        var admin = NewUser("Admin RMA004", "admin@rma004.test", 0);
        var buyer = NewUser("Buyer RMA004", "buyer@rma004.test", 0);
        db.Users.AddRange(admin, buyer);

        var products = new List<Product>();
        var items = new List<OrderItem>();
        var index = 0;
        foreach (var (unitPrice, quantity) in lines)
        {
            index++;
            var product = new Product
            {
                Name = $"RMA004 Product {index}",
                Price = unitPrice,
                Stock = 5
            };
            products.Add(product);
            items.Add(new OrderItem
            {
                Product = product,
                ProductId = product.Id,
                VariantId = null,
                Quantity = quantity,
                UnitPrice = unitPrice
            });
        }
        db.Products.AddRange(products);
        await db.SaveChangesAsync();

        var order = new Order
        {
            UserId = buyer.Id,
            Status = OrderStatus.Delivered,
            Total = total,
            DiscountedTotal = discountedTotal,
            ShippingFee = shippingFee,
            MembershipDiscountAmount = membershipDiscount,
            CouponDiscountAmount = couponDiscount,
            PointsEarned = pointsEarned,
            ShippingName = "Buyer RMA004",
            ShippingAddress = "123 Test Street",
            ShippingPhone = "0901234567",
            OrderDate = DateTime.UtcNow
        };
        foreach (var item in items)
        {
            item.ProductId = item.Product!.Id;
            order.OrderItems.Add(item);
        }
        db.Orders.Add(order);
        await db.SaveChangesAsync();

        return new SeededOrder(admin.Id, buyer.Id, order, items);
    }

    private static async Task<int> AddReturnRequestAsync(
        string dbPath,
        int orderId,
        string userId,
        (int OrderItemId, int Quantity)[] lines,
        ReturnStatus status = ReturnStatus.Pending,
        long refundAmount = 0)
    {
        var options = SqliteOptions(dbPath);
        await using var db = new AppDbContext(options);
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
            Status = status,
            RefundAmount = refundAmount
        };
        db.ReturnRequests.Add(request);
        await db.SaveChangesAsync();
        return request.Id;
    }

    private static (int OrderItemId, int Quantity)[] Items(params (int OrderItemId, int Quantity)[] lines)
        => lines;

    private static AdminReturnsController BuildController(AppDbContext db, string adminId)
    {
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.NameIdentifier, adminId),
                new Claim(ClaimTypes.Name, "admin@rma004.test"),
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

    private static object GetPreview(ViewResult view)
    {
        Assert.NotNull(view.Model);
        var previewProperty = view.Model!.GetType().GetProperty(
            "Preview", BindingFlags.Public | BindingFlags.Instance);
        Assert.True(previewProperty is not null,
            $"Details view model {view.Model.GetType().FullName} must expose a Preview property.");
        var preview = previewProperty!.GetValue(view.Model);
        Assert.NotNull(preview);
        return preview!;
    }

    private static object? GetPropertyValue(object target, string name)
    {
        var property = target.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
        Assert.True(property is not null,
            $"Preview type {target.GetType().FullName} must expose property {name}.");
        return property!.GetValue(target);
    }

    private static long GetLong(object target, string name)
        => Convert.ToInt64(GetPropertyValue(target, name));

    private static bool GetBool(object target, string name)
        => Convert.ToBoolean(GetPropertyValue(target, name));

    private static IReadOnlyList<object> GetLines(object preview)
    {
        var value = GetPropertyValue(preview, "Lines");
        var enumerable = Assert.IsAssignableFrom<IEnumerable>(value);
        return enumerable.Cast<object>().ToList();
    }

    private static async Task<object> GetDetailsPreviewAsync(string dbPath, int requestId, string adminId)
    {
        await using var db = new AppDbContext(SqliteOptions(dbPath));
        var controller = BuildController(db, adminId);
        var action = await controller.Details(requestId);
        var view = Assert.IsType<ViewResult>(action);
        return GetPreview(view);
    }

    private static async Task<AdminReturnsController> ApproveAsync(string dbPath, int requestId, string adminId)
    {
        await using var db = new AppDbContext(SqliteOptions(dbPath));
        var controller = BuildController(db, adminId);
        await controller.Approve(requestId, "Duyệt test RMA004");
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

    // -------------------------------------------------------------------------
    // Issue reproduction: item 690.000, order.Total 690.000, DiscountedTotal 129.000
    // (includes 60.000 shipping) => GoodsPaidTotal 69.000. Preview must show 69.000
    // and Approve must persist that same amount.
    // -------------------------------------------------------------------------
    [Fact]
    public async Task Details_PendingRequest_AllocatesDiscountAndExcludesShipping_MatchesApprove()
    {
        var dbPath = NewDbPath();
        try
        {
            var seeded = await SeedOrderAsync(
                dbPath,
                lines: new[] { (690_000L, 1) },
                total: 690_000,
                discountedTotal: 129_000,
                shippingFee: 60_000,
                membershipDiscount: 600_000,
                pointsEarned: 0);

            var requestId = await AddReturnRequestAsync(
                dbPath, seeded.Order.Id, seeded.BuyerId, Items((seeded.Items[0].Id, 1)));

            var preview = await GetDetailsPreviewAsync(dbPath, requestId, seeded.AdminId);
            var expectedRefund = OrderMath.RefundAmount(690_000, 1, 690_000, 69_000);
            Assert.Equal(69_000, expectedRefund);

            Assert.Equal(69_000, GetLong(preview, "GoodsPaidTotal"));
            Assert.Equal(69_000, GetLong(preview, "TotalRefund"));
            Assert.False(GetBool(preview, "QuantityExceeded"));

            var previewLine = Assert.Single(GetLines(preview));
            Assert.Equal(690_000, GetLong(previewLine, "GrossAmount"));
            Assert.Equal(expectedRefund, GetLong(previewLine, "ExpectedRefund"));
            Assert.Equal(1, GetLong(previewLine, "RequestedQuantity"));

            await ApproveAsync(dbPath, requestId, seeded.AdminId);

            await using var verify = new AppDbContext(SqliteOptions(dbPath));
            var persisted = await verify.ReturnRequests.AsNoTracking().SingleAsync(r => r.Id == requestId);
            Assert.Equal(ReturnStatus.Approved, persisted.Status);
            Assert.Equal(GetLong(preview, "TotalRefund"), persisted.RefundAmount);
            Assert.Equal(69_000, persisted.RefundAmount);
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    // -------------------------------------------------------------------------
    // Multi-line order with membership + coupon discounts and shipping:
    // each line's preview refund must follow OrderMath.RefundAmount allocation
    // and sum to the persisted RefundAmount.
    // -------------------------------------------------------------------------
    [Fact]
    public async Task Details_MultiLineDiscounts_PerLineAndTotalMatchOrderMathAndApprove()
    {
        var dbPath = NewDbPath();
        try
        {
            var seeded = await SeedOrderAsync(
                dbPath,
                lines: new[] { (500_000L, 2), (1_000_000L, 1) },
                total: 2_000_000,
                discountedTotal: 1_750_000, // 100k membership + 200k coupon + 50k shipping
                shippingFee: 50_000,
                membershipDiscount: 100_000,
                couponDiscount: 200_000);

            var requestId = await AddReturnRequestAsync(
                dbPath, seeded.Order.Id, seeded.BuyerId,
                Items((seeded.Items[0].Id, 1), (seeded.Items[1].Id, 1)));

            var preview = await GetDetailsPreviewAsync(dbPath, requestId, seeded.AdminId);
            const long goodsPaidTotal = 1_700_000;
            var expectedLineA = OrderMath.RefundAmount(500_000, 1, 2_000_000, goodsPaidTotal);
            var expectedLineB = OrderMath.RefundAmount(1_000_000, 1, 2_000_000, goodsPaidTotal);
            Assert.Equal(425_000, expectedLineA);
            Assert.Equal(850_000, expectedLineB);

            Assert.Equal(goodsPaidTotal, GetLong(preview, "GoodsPaidTotal"));
            Assert.Equal(expectedLineA + expectedLineB, GetLong(preview, "TotalRefund"));

            var lines = GetLines(preview);
            Assert.Equal(2, lines.Count);
            var lineA = lines.Single(l => GetLong(l, "OrderItemId") == seeded.Items[0].Id);
            var lineB = lines.Single(l => GetLong(l, "OrderItemId") == seeded.Items[1].Id);
            Assert.Equal(500_000, GetLong(lineA, "GrossAmount"));
            Assert.Equal(expectedLineA, GetLong(lineA, "ExpectedRefund"));
            Assert.Equal(1_000_000, GetLong(lineB, "GrossAmount"));
            Assert.Equal(expectedLineB, GetLong(lineB, "ExpectedRefund"));

            await ApproveAsync(dbPath, requestId, seeded.AdminId);

            await using var verify = new AppDbContext(SqliteOptions(dbPath));
            var persisted = await verify.ReturnRequests.AsNoTracking().SingleAsync(r => r.Id == requestId);
            Assert.Equal(ReturnStatus.Approved, persisted.Status);
            Assert.Equal(1_275_000, persisted.RefundAmount);
            Assert.Equal(GetLong(preview, "TotalRefund"), persisted.RefundAmount);
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    // -------------------------------------------------------------------------
    // Apportioned rounding can make the sum of per-line refunds exceed the
    // remaining GoodsPaidTotal. Preview must apply the same cumulative cap as
    // Approve (already approved refunds + current total <= GoodsPaidTotal) and
    // its per-line expected amounts must sum to the capped total.
    // -------------------------------------------------------------------------
    [Fact]
    public async Task Details_WithPriorApprovedRefund_AppliesCumulativeCapAndMatchesApprove()
    {
        var dbPath = NewDbPath();
        try
        {
            var seeded = await SeedOrderAsync(
                dbPath,
                lines: new[] { (100L, 1), (100L, 1), (100L, 1) },
                total: 300,
                discountedTotal: 101,
                shippingFee: 0);

            var approvedRequestId = await AddReturnRequestAsync(
                dbPath, seeded.Order.Id, seeded.BuyerId, Items((seeded.Items[0].Id, 1)));
            await ApproveAsync(dbPath, approvedRequestId, seeded.AdminId);

            await using (var verifyFirst = new AppDbContext(SqliteOptions(dbPath)))
            {
                var first = await verifyFirst.ReturnRequests.AsNoTracking().SingleAsync(r => r.Id == approvedRequestId);
                Assert.Equal(ReturnStatus.Approved, first.Status);
                Assert.Equal(34, first.RefundAmount);
            }

            var pendingRequestId = await AddReturnRequestAsync(
                dbPath, seeded.Order.Id, seeded.BuyerId,
                Items((seeded.Items[1].Id, 1), (seeded.Items[2].Id, 1)));

            var preview = await GetDetailsPreviewAsync(dbPath, pendingRequestId, seeded.AdminId);
            Assert.Equal(101, GetLong(preview, "GoodsPaidTotal"));
            Assert.Equal(34, GetLong(preview, "AlreadyRefunded"));
            Assert.Equal(67, GetLong(preview, "TotalRefund"));

            var lines = GetLines(preview);
            Assert.Equal(2, lines.Count);
            Assert.All(lines, l => Assert.True(GetLong(l, "ExpectedRefund") >= 0));
            Assert.Equal(67, lines.Sum(l => GetLong(l, "ExpectedRefund")));

            await ApproveAsync(dbPath, pendingRequestId, seeded.AdminId);

            await using var verify = new AppDbContext(SqliteOptions(dbPath));
            var persisted = await verify.ReturnRequests.AsNoTracking().SingleAsync(r => r.Id == pendingRequestId);
            Assert.Equal(ReturnStatus.Approved, persisted.Status);
            Assert.Equal(67, persisted.RefundAmount);
            Assert.Equal(GetLong(preview, "TotalRefund"), persisted.RefundAmount);

            var order = await verify.Orders.AsNoTracking().SingleAsync(o => o.Id == seeded.Order.Id);
            var cumulative = await verify.ReturnRequests.AsNoTracking()
                .Where(r => r.OrderId == order.Id &&
                            (r.Status == ReturnStatus.Approved || r.Status == ReturnStatus.Completed))
                .SumAsync(r => r.RefundAmount);
            Assert.Equal(OrderMath.GoodsPaidTotal(order), cumulative);
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    // -------------------------------------------------------------------------
    // RMA-001 rejects requests exceeding the remaining ordered quantity instead
    // of clamping. The preview must not advertise a refund for such a request:
    // flag the violation, zero the expected total and keep Approve blocked.
    // -------------------------------------------------------------------------
    [Fact]
    public async Task Details_PendingRequestExceedingRemainingQuantity_FlagsBlockedAndZeroRefund()
    {
        var dbPath = NewDbPath();
        try
        {
            var seeded = await SeedOrderAsync(
                dbPath,
                lines: new[] { (500_000L, 1) },
                total: 500_000,
                discountedTotal: 500_000,
                shippingFee: 0);

            var approvedRequestId = await AddReturnRequestAsync(
                dbPath, seeded.Order.Id, seeded.BuyerId, Items((seeded.Items[0].Id, 1)));
            await ApproveAsync(dbPath, approvedRequestId, seeded.AdminId);

            var pendingRequestId = await AddReturnRequestAsync(
                dbPath, seeded.Order.Id, seeded.BuyerId, Items((seeded.Items[0].Id, 1)));

            var preview = await GetDetailsPreviewAsync(dbPath, pendingRequestId, seeded.AdminId);
            Assert.True(GetBool(preview, "QuantityExceeded"));
            Assert.Equal(0, GetLong(preview, "TotalRefund"));
            var line = Assert.Single(GetLines(preview));
            Assert.True(GetBool(line, "ExceedsRemaining"));
            Assert.Equal(0, GetLong(line, "ExpectedRefund"));

            var controller = await ApproveAsync(dbPath, pendingRequestId, seeded.AdminId);
            Assert.False(string.IsNullOrWhiteSpace(controller.TempData["Error"] as string));

            await using var verify = new AppDbContext(SqliteOptions(dbPath));
            var stillPending = await verify.ReturnRequests.AsNoTracking().SingleAsync(r => r.Id == pendingRequestId);
            Assert.Equal(ReturnStatus.Pending, stillPending.Status);
            Assert.Equal(0, stillPending.RefundAmount);
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    [Fact]
    public async Task Details_DuplicateLinesWithinRequest_AreMergedAndFlaggedWhenExceedingOrderedQty()
    {
        var dbPath = NewDbPath();
        try
        {
            var seeded = await SeedOrderAsync(
                dbPath,
                lines: new[] { (400_000L, 1) },
                total: 400_000,
                discountedTotal: 400_000,
                shippingFee: 0);

            var requestId = await AddReturnRequestAsync(
                dbPath, seeded.Order.Id, seeded.BuyerId,
                Items((seeded.Items[0].Id, 2)));

            var preview = await GetDetailsPreviewAsync(dbPath, requestId, seeded.AdminId);
            var line = Assert.Single(GetLines(preview));
            Assert.Equal(2, GetLong(line, "RequestedQuantity"));
            Assert.True(GetBool(preview, "QuantityExceeded"));
            Assert.Equal(0, GetLong(preview, "TotalRefund"));

            // Pure calculator still merges duplicate ReturnRefundLine entries if passed in-memory.
            var calcWithDups = ReturnRefundCalculator.Calculate(
                seeded.Order,
                new[] { new ReturnRefundLine(seeded.Items[0].Id, 1), new ReturnRefundLine(seeded.Items[0].Id, 1) },
                Array.Empty<ReturnRequest>());
            Assert.True(calcWithDups.QuantityExceeded);
            Assert.Equal(0, calcWithDups.TotalRefund);
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    [Fact]
    public void DetailsView_RendersSharedPreviewAndRefundDisclaimer_NotGrossFormula()
    {
        var view = File.ReadAllText(ResolveRepoFile(
            "TaiNgheVN.Web", "Areas", "Admin", "Views", "Returns", "Details.cshtml"));

        Assert.DoesNotContain("oi.UnitPrice * l.Quantity", view);
        Assert.DoesNotContain("total += amt", view);
        Assert.Contains("Model.Preview", view);
        Assert.Contains("ExpectedRefund", view);
        Assert.Contains("không gồm phí ship", view);
    }
}

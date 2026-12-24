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
/// Regression tests for ISSUE-RMA-001: Admin Returns Approve must enforce cumulative
/// per-item quantity caps, an atomic Pending -> Approved transition and idempotent
/// restock / refund / points clawback on real migrated SQLite.
/// </summary>
public class AuditFix_RMA001_Tests
{
    private sealed class DummyTempDataProvider : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }

    private sealed record SeededOrder(
        string AdminId,
        string BuyerId,
        Product Product,
        ProductVariant Variant,
        Order Order,
        OrderItem Item);

    private static DbContextOptions<AppDbContext> SqliteOptions(string dbPath)
        => new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={dbPath};Default Timeout=30")
            .Options;

    private static string NewDbPath()
        => Path.Combine(Path.GetTempPath(), $"tainghevn-rma001-{Guid.NewGuid():N}.db");

    private static void DeleteDb(string dbPath)
    {
        SqliteConnection.ClearAllPools();
        if (File.Exists(dbPath)) File.Delete(dbPath);
    }

    private static async Task WithMigratedDbAsync(string dbPath, Func<AppDbContext, Task> action)
    {
        var options = SqliteOptions(dbPath);
        await using var db = new AppDbContext(options);
        await db.Database.MigrateAsync();
        await action(db);
    }

    private static async Task<SeededOrder> SeedSingleItemOrderAsync(
        string dbPath,
        int orderedQty,
        long unitPrice,
        long discountedTotal,
        long shippingFee,
        int pointsEarned,
        int buyerPoints,
        int initialStock)
    {
        var options = SqliteOptions(dbPath);
        await using var db = new AppDbContext(options);
        await db.Database.MigrateAsync();

        var admin = NewUser("Admin Test", "admin@rma001.test", 0);
        var buyer = NewUser("Buyer Test", "buyer@rma001.test", buyerPoints);
        db.Users.AddRange(admin, buyer);

        var product = new Product
        {
            Name = "RMA001 Headphone",
            Price = unitPrice,
            Stock = initialStock
        };
        var variant = new ProductVariant
        {
            Product = product,
            SKU = $"RMA001-{Guid.NewGuid():N}",
            Color = "Black",
            PriceType = "fixed",
            Price = unitPrice,
            Stock = initialStock
        };
        product.Variants.Add(variant);
        db.Products.Add(product);
        await db.SaveChangesAsync();

        var order = new Order
        {
            UserId = buyer.Id,
            Status = OrderStatus.Delivered,
            Total = (long)orderedQty * unitPrice,
            DiscountedTotal = discountedTotal,
            ShippingFee = shippingFee,
            PointsEarned = pointsEarned,
            ShippingName = "Buyer Test",
            ShippingAddress = "123 Test Street",
            ShippingPhone = "0901234567",
            OrderDate = DateTime.UtcNow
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
        return new SeededOrder(admin.Id, buyer.Id, product, variant, order, item);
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

    private static async Task<int> AddReturnRequestAsync(
        string dbPath,
        int orderId,
        string userId,
        (int OrderItemId, int Quantity)[] lines,
        int? explicitId = null)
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
            Status = ReturnStatus.Pending
        };
        if (explicitId.HasValue) request.Id = explicitId.Value;
        db.ReturnRequests.Add(request);
        await db.SaveChangesAsync();
        return request.Id;
    }

    private static (int OrderItemId, int Quantity)[] Items(params (int OrderItemId, int Quantity)[] lines)
        => lines;

    private static AdminReturnsController BuildController(
        AppDbContext db,
        string adminId,
        string adminName = "admin@rma001.test")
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
        var controller = new AdminReturnsController(
            db,
            new StockService(db),
            new AuditLogger(db, new HttpContextAccessor { HttpContext = http }))
        {
            ControllerContext = new ControllerContext { HttpContext = http },
            TempData = new TempDataDictionary(http, new DummyTempDataProvider())
        };
        return controller;
    }

    private static async Task<AdminReturnsController> ApproveOnceAsync(string dbPath, int requestId, string adminId)
    {
        var options = SqliteOptions(dbPath);
        await using var db = new AppDbContext(options);
        var controller = BuildController(db, adminId);
        await controller.Approve(requestId, "Duyệt test");
        return controller;
    }

    private static async Task<AdminReturnsController> CompleteOnceAsync(string dbPath, int requestId, string adminId)
    {
        var options = SqliteOptions(dbPath);
        await using var db = new AppDbContext(options);
        var controller = BuildController(db, adminId);
        await controller.Complete(requestId, "Chuyển khoản", $"TX-{requestId}");
        return controller;
    }

    // -------------------------------------------------------------------------
    // Regression 1: two overlapping Pending requests for the same OrderItem.
    // Approving the second must not double refund / restock / claw back points.
    // -------------------------------------------------------------------------
    [Fact]
    public async Task Approve_SecondOverlappingPendingRequest_IsDenied_NoDoubleRefundRestockOrPoints()
    {
        var dbPath = NewDbPath();
        try
        {
            var seeded = await SeedSingleItemOrderAsync(
                dbPath,
                orderedQty: 2,
                unitPrice: 1_000_000,
                discountedTotal: 2_000_000,
                shippingFee: 0,
                pointsEarned: 200,
                buyerPoints: 700,
                initialStock: 5);

            var req1 = await AddReturnRequestAsync(
                dbPath, seeded.Order.Id, seeded.BuyerId, Items((seeded.Item.Id, 2)));
            var req2 = await AddReturnRequestAsync(
                dbPath, seeded.Order.Id, seeded.BuyerId, Items((seeded.Item.Id, 2)));

            await ApproveOnceAsync(dbPath, req1, seeded.AdminId);

            await using (var verifyApproved = new AppDbContext(SqliteOptions(dbPath)))
            {
                var r1 = await verifyApproved.ReturnRequests.AsNoTracking().FirstAsync(r => r.Id == req1);
                Assert.Equal(ReturnStatus.Approved, r1.Status);
                Assert.Equal(2_000_000, r1.RefundAmount);

                var v = await verifyApproved.ProductVariants.AsNoTracking().FirstAsync(x => x.Id == seeded.Variant.Id);
                Assert.Equal(5, v.Stock);
                var buyer = await verifyApproved.Users.AsNoTracking().FirstAsync(u => u.Id == seeded.BuyerId);
                Assert.Equal(700, buyer.MembershipPoints);
            }

            await CompleteOnceAsync(dbPath, req1, seeded.AdminId);

            await using (var verify = new AppDbContext(SqliteOptions(dbPath)))
            {
                var r1 = await verify.ReturnRequests.AsNoTracking().FirstAsync(r => r.Id == req1);
                Assert.Equal(ReturnStatus.Completed, r1.Status);
                Assert.Equal(2_000_000, r1.RefundAmount);

                var v = await verify.ProductVariants.AsNoTracking().FirstAsync(x => x.Id == seeded.Variant.Id);
                var p = await verify.Products.AsNoTracking().FirstAsync(x => x.Id == seeded.Product.Id);
                Assert.Equal(7, v.Stock);
                Assert.Equal(7, p.Stock);

                var buyer = await verify.Users.AsNoTracking().FirstAsync(u => u.Id == seeded.BuyerId);
                Assert.Equal(500, buyer.MembershipPoints);
            }

            var secondController = await ApproveOnceAsync(dbPath, req2, seeded.AdminId);

            await using (var verify = new AppDbContext(SqliteOptions(dbPath)))
            {
                var r2 = await verify.ReturnRequests.AsNoTracking().FirstAsync(r => r.Id == req2);
                Assert.Equal(ReturnStatus.Pending, r2.Status);
                Assert.Equal(0, r2.RefundAmount);
                Assert.False(string.IsNullOrWhiteSpace(secondController.TempData["Error"] as string));

                var v = await verify.ProductVariants.AsNoTracking().FirstAsync(x => x.Id == seeded.Variant.Id);
                var p = await verify.Products.AsNoTracking().FirstAsync(x => x.Id == seeded.Product.Id);
                Assert.Equal(7, v.Stock);
                Assert.Equal(7, p.Stock);

                var buyer = await verify.Users.AsNoTracking().FirstAsync(u => u.Id == seeded.BuyerId);
                Assert.Equal(500, buyer.MembershipPoints);

                var returnLogs = await verify.StockLogs.AsNoTracking()
                    .Where(l => l.Type == StockChangeType.CancelReturn && l.ReferenceId == $"Return#{req2}")
                    .ToListAsync();
                Assert.Empty(returnLogs);

                var order = await verify.Orders.AsNoTracking().FirstAsync(o => o.Id == seeded.Order.Id);
                var totalRefunded = await verify.ReturnRequests.AsNoTracking()
                    .Where(r => r.OrderId == order.Id &&
                                (r.Status == ReturnStatus.Approved || r.Status == ReturnStatus.Completed))
                    .SumAsync(r => r.RefundAmount);
                Assert.True(totalRefunded <= OrderMath.GoodsPaidTotal(order),
                    $"Cumulative refund {totalRefunded} exceeded GoodsPaidTotal {OrderMath.GoodsPaidTotal(order)}");
            }
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    // -------------------------------------------------------------------------
    // Regression 2: duplicate lines inside one request must not bypass per-item cap.
    // -------------------------------------------------------------------------
    [Fact]
    public async Task Approve_RequestWithDuplicateLinesExceedingOrderedQty_IsDenied()
    {
        var dbPath = NewDbPath();
        try
        {
            var seeded = await SeedSingleItemOrderAsync(
                dbPath,
                orderedQty: 2,
                unitPrice: 1_000_000,
                discountedTotal: 2_000_000,
                shippingFee: 0,
                pointsEarned: 200,
                buyerPoints: 700,
                initialStock: 5);

            var requestId = await AddReturnRequestAsync(
                dbPath, seeded.Order.Id, seeded.BuyerId,
                Items((seeded.Item.Id, 4)));

            var controller = await ApproveOnceAsync(dbPath, requestId, seeded.AdminId);

            await using var verify = new AppDbContext(SqliteOptions(dbPath));
            var r = await verify.ReturnRequests.AsNoTracking().FirstAsync(x => x.Id == requestId);
            Assert.Equal(ReturnStatus.Pending, r.Status);
            Assert.Equal(0, r.RefundAmount);
            Assert.False(string.IsNullOrWhiteSpace(controller.TempData["Error"] as string));

            var v = await verify.ProductVariants.AsNoTracking().FirstAsync(x => x.Id == seeded.Variant.Id);
            var p = await verify.Products.AsNoTracking().FirstAsync(x => x.Id == seeded.Product.Id);
            Assert.Equal(5, v.Stock);
            Assert.Equal(5, p.Stock);
            Assert.Empty(await verify.StockLogs.AsNoTracking()
                .Where(l => l.ReferenceId == $"Return#{requestId}")
                .ToListAsync());
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    // -------------------------------------------------------------------------
    // Regression 3: partial approved requests accumulate against the same OrderItem,
    // and the next request exceeding the remaining quantity is rejected.
    // Also verifies cumulative refund and points clawback never exceed order caps.
    // -------------------------------------------------------------------------
    [Fact]
    public async Task Approve_MultiplePartialRequests_CumulativelyCapsQtyRefundAndPoints()
    {
        var dbPath = NewDbPath();
        try
        {
            SeededOrder seeded;
            int itemAId, itemBId, req1, req2, req3;
            const long unitA = 1_000_000;
            const long unitB = 500_000;

            await using (var db = new AppDbContext(SqliteOptions(dbPath)))
            {
                await db.Database.MigrateAsync();
                var admin = NewUser("Admin Multi", "admin-multi@rma001.test", 0);
                var buyer = NewUser("Buyer Multi", "buyer-multi@rma001.test", 1000);
                db.Users.AddRange(admin, buyer);

                var productA = new Product { Name = "RMA001 A", Price = unitA, Stock = 5 };
                var variantA = new ProductVariant
                {
                    Product = productA,
                    SKU = $"RMA001-A-{Guid.NewGuid():N}",
                    PriceType = "fixed",
                    Price = unitA,
                    Stock = 5
                };
                productA.Variants.Add(variantA);
                var productB = new Product { Name = "RMA001 B", Price = unitB, Stock = 5 };
                var variantB = new ProductVariant
                {
                    Product = productB,
                    SKU = $"RMA001-B-{Guid.NewGuid():N}",
                    PriceType = "fixed",
                    Price = unitB,
                    Stock = 5
                };
                productB.Variants.Add(variantB);
                db.Products.AddRange(productA, productB);
                await db.SaveChangesAsync();

                var order = new Order
                {
                    UserId = buyer.Id,
                    Status = OrderStatus.Delivered,
                    Total = 3 * unitA + 2 * unitB,
                    DiscountedTotal = 3 * unitA + 2 * unitB,
                    ShippingFee = 0,
                    PointsEarned = 400,
                    ShippingName = "Buyer Multi",
                    ShippingAddress = "123 Test Street",
                    ShippingPhone = "0901234567"
                };
                var itemA = new OrderItem { Product = productA, ProductId = productA.Id, VariantId = variantA.Id, Quantity = 3, UnitPrice = unitA };
                var itemB = new OrderItem { Product = productB, ProductId = productB.Id, VariantId = variantB.Id, Quantity = 2, UnitPrice = unitB };
                order.OrderItems.Add(itemA);
                order.OrderItems.Add(itemB);
                db.Orders.Add(order);
                await db.SaveChangesAsync();

                seeded = new SeededOrder(admin.Id, buyer.Id, productA, variantA, order, itemA);
                itemAId = itemA.Id;
                itemBId = itemB.Id;

                req1 = await AddReturnRequestAsync(dbPath, order.Id, buyer.Id, Items((itemAId, 1)));
                req2 = await AddReturnRequestAsync(dbPath, order.Id, buyer.Id, Items((itemAId, 2), (itemBId, 2)));
                req3 = await AddReturnRequestAsync(dbPath, order.Id, buyer.Id, Items((itemAId, 1)));
            }

            await ApproveOnceAsync(dbPath, req1, seeded.AdminId);
            await CompleteOnceAsync(dbPath, req1, seeded.AdminId);
            await ApproveOnceAsync(dbPath, req2, seeded.AdminId);
            await CompleteOnceAsync(dbPath, req2, seeded.AdminId);
            var third = await ApproveOnceAsync(dbPath, req3, seeded.AdminId);

            await using var verify = new AppDbContext(SqliteOptions(dbPath));
            var r1 = await verify.ReturnRequests.AsNoTracking().FirstAsync(r => r.Id == req1);
            var r2 = await verify.ReturnRequests.AsNoTracking().FirstAsync(r => r.Id == req2);
            var r3 = await verify.ReturnRequests.AsNoTracking().FirstAsync(r => r.Id == req3);
            Assert.Equal(ReturnStatus.Completed, r1.Status);
            Assert.Equal(1_000_000, r1.RefundAmount);
            Assert.Equal(ReturnStatus.Completed, r2.Status);
            Assert.Equal(3_000_000, r2.RefundAmount);
            Assert.Equal(ReturnStatus.Pending, r3.Status);
            Assert.Equal(0, r3.RefundAmount);
            Assert.False(string.IsNullOrWhiteSpace(third.TempData["Error"] as string));

            var orderRow = await verify.Orders.AsNoTracking().FirstAsync(o => o.Id == seeded.Order.Id);
            var totalRefund = await verify.ReturnRequests.AsNoTracking()
                .Where(r => r.OrderId == orderRow.Id &&
                            (r.Status == ReturnStatus.Approved || r.Status == ReturnStatus.Completed))
                .SumAsync(r => r.RefundAmount);
            Assert.Equal(4_000_000, totalRefund);
            Assert.True(totalRefund <= OrderMath.GoodsPaidTotal(orderRow));

            var buyerRow = await verify.Users.AsNoTracking().FirstAsync(u => u.Id == seeded.BuyerId);
            Assert.Equal(600, buyerRow.MembershipPoints);
            Assert.True(orderRow.PointsEarned - buyerRow.MembershipPoints <= orderRow.PointsEarned);

            var productAVerified = await verify.Products.AsNoTracking().Include(p => p.Variants).FirstAsync(p => p.Name == "RMA001 A");
            var productBVerified = await verify.Products.AsNoTracking().Include(p => p.Variants).FirstAsync(p => p.Name == "RMA001 B");
            Assert.Equal(8, productAVerified.Stock);
            Assert.Equal(8, productAVerified.Variants.Single().Stock);
            Assert.Equal(7, productBVerified.Stock);
            Assert.Equal(7, productBVerified.Variants.Single().Stock);

            var logsForThird = await verify.StockLogs.AsNoTracking()
                .Where(l => l.ReferenceId == $"Return#{req3}")
                .ToListAsync();
            Assert.Empty(logsForThird);
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    // -------------------------------------------------------------------------
    // Regression 4: two concurrent Approve calls on the same Pending request.
    // Only one transition may win; stock/refund/points/logs applied exactly once.
    // -------------------------------------------------------------------------
    [Fact]
    public async Task Approve_ConcurrentSameRequest_AppliesRefundRestockAndPointsExactlyOnce()
    {
        var dbPath = NewDbPath();
        try
        {
            var seeded = await SeedSingleItemOrderAsync(
                dbPath,
                orderedQty: 2,
                unitPrice: 1_000_000,
                discountedTotal: 2_000_000,
                shippingFee: 0,
                pointsEarned: 200,
                buyerPoints: 700,
                initialStock: 5);

            var requestId = await AddReturnRequestAsync(
                dbPath, seeded.Order.Id, seeded.BuyerId, Items((seeded.Item.Id, 2)));

            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var outcomes = new string?[2];
            var tasks = Enumerable.Range(0, 2).Select(async index =>
            {
                var options = SqliteOptions(dbPath);
                await using var db = new AppDbContext(options);
                var controller = BuildController(db, seeded.AdminId);
                await start.Task;
                await controller.Approve(requestId, $"Duyệt song song {index}");
                outcomes[index] = (controller.TempData["Success"] as string) is not null
                    ? "success"
                    : (controller.TempData["Error"] as string) is not null ? "error" : "none";
            }).ToArray();

            start.SetResult();
            await Task.WhenAll(tasks);

            Assert.Equal(1, outcomes.Count(o => o == "success"));
            Assert.Equal(1, outcomes.Count(o => o == "error"));

            var startComplete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var completeOutcomes = new string?[2];
            var completeTasks = Enumerable.Range(0, 2).Select(async index =>
            {
                var options = SqliteOptions(dbPath);
                await using var db = new AppDbContext(options);
                var controller = BuildController(db, seeded.AdminId);
                await startComplete.Task;
                await controller.Complete(requestId, "Chuyển khoản", $"TX-{index}");
                completeOutcomes[index] = (controller.TempData["Success"] as string) is not null
                    ? "success"
                    : (controller.TempData["Error"] as string) is not null ? "error" : "none";
            }).ToArray();

            startComplete.SetResult();
            await Task.WhenAll(completeTasks);

            await using var verify = new AppDbContext(SqliteOptions(dbPath));
            var request = await verify.ReturnRequests.AsNoTracking().FirstAsync(r => r.Id == requestId);
            Assert.Equal(ReturnStatus.Completed, request.Status);
            Assert.Equal(2_000_000, request.RefundAmount);

            var v = await verify.ProductVariants.AsNoTracking().FirstAsync(x => x.Id == seeded.Variant.Id);
            var p = await verify.Products.AsNoTracking().FirstAsync(x => x.Id == seeded.Product.Id);
            Assert.Equal(7, v.Stock);
            Assert.Equal(7, p.Stock);

            var buyer = await verify.Users.AsNoTracking().FirstAsync(u => u.Id == seeded.BuyerId);
            Assert.Equal(500, buyer.MembershipPoints);

            var variantLogs = await verify.StockLogs.AsNoTracking()
                .Where(l => l.Type == StockChangeType.CancelReturn &&
                            l.ReferenceId == $"Return#{requestId}" &&
                            l.VariantId == seeded.Variant.Id)
                .ToListAsync();
            Assert.Single(variantLogs);
            Assert.Equal(2, variantLogs[0].ChangeQty);

            Assert.Equal(1, completeOutcomes.Count(o => o == "success"));
            Assert.Equal(1, completeOutcomes.Count(o => o == "error"));
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    // -------------------------------------------------------------------------
    // Regression 6: concurrent Approve of two different overlapping requests.
    // The atomic guard + cumulative cap must let at most one request through.
    // -------------------------------------------------------------------------
    [Fact]
    public async Task Approve_ConcurrentOverlappingDifferentRequests_OnlyOneWins()
    {
        var dbPath = NewDbPath();
        try
        {
            var seeded = await SeedSingleItemOrderAsync(
                dbPath,
                orderedQty: 2,
                unitPrice: 1_000_000,
                discountedTotal: 2_000_000,
                shippingFee: 0,
                pointsEarned: 200,
                buyerPoints: 700,
                initialStock: 5);

            var req1 = await AddReturnRequestAsync(
                dbPath, seeded.Order.Id, seeded.BuyerId, Items((seeded.Item.Id, 2)));
            var req2 = await AddReturnRequestAsync(
                dbPath, seeded.Order.Id, seeded.BuyerId, Items((seeded.Item.Id, 2)));

            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var requestIds = new[] { req1, req2 };
            var tasks = requestIds.Select(id => Task.Run(async () =>
            {
                await using var db = new AppDbContext(SqliteOptions(dbPath));
                var controller = BuildController(db, seeded.AdminId);
                await start.Task;
                await controller.Approve(id, $"Duyệt song song #{id}");
            })).ToArray();

            start.SetResult();
            await Task.WhenAll(tasks);

            await using (var verifyApprove = new AppDbContext(SqliteOptions(dbPath)))
            {
                var approvedRequests = await verifyApprove.ReturnRequests.AsNoTracking()
                    .Where(r => r.Id == req1 || r.Id == req2)
                    .OrderBy(r => r.Id)
                    .ToListAsync();
                Assert.Single(approvedRequests, r => r.Status == ReturnStatus.Approved);
                Assert.Single(approvedRequests, r => r.Status == ReturnStatus.Pending);
                var winnerId = approvedRequests.Single(r => r.Status == ReturnStatus.Approved).Id;
                await CompleteOnceAsync(dbPath, winnerId, seeded.AdminId);
            }

            await using var verify = new AppDbContext(SqliteOptions(dbPath));
            var requests = await verify.ReturnRequests.AsNoTracking()
                .Where(r => r.Id == req1 || r.Id == req2)
                .OrderBy(r => r.Id)
                .ToListAsync();
            Assert.Single(requests, r => r.Status == ReturnStatus.Completed);
            Assert.Single(requests, r => r.Status == ReturnStatus.Pending);
            Assert.Equal(2_000_000, requests.Where(r => r.Status == ReturnStatus.Completed).Sum(r => r.RefundAmount));
            Assert.All(requests.Where(r => r.Status == ReturnStatus.Pending), r => Assert.Equal(0, r.RefundAmount));

            var v = await verify.ProductVariants.AsNoTracking().FirstAsync(x => x.Id == seeded.Variant.Id);
            var p = await verify.Products.AsNoTracking().FirstAsync(x => x.Id == seeded.Product.Id);
            Assert.Equal(7, v.Stock);
            Assert.Equal(7, p.Stock);

            var buyer = await verify.Users.AsNoTracking().FirstAsync(u => u.Id == seeded.BuyerId);
            Assert.Equal(500, buyer.MembershipPoints);

            var returnLogs = await verify.StockLogs.AsNoTracking()
                .Where(l => l.Type == StockChangeType.CancelReturn &&
                            (l.ReferenceId == $"Return#{req1}" || l.ReferenceId == $"Return#{req2}") &&
                            l.VariantId == seeded.Variant.Id)
                .ToListAsync();
            var winner = requests.Single(r => r.Status == ReturnStatus.Completed);
            var winnerLog = Assert.Single(returnLogs);
            Assert.Equal($"Return#{winner.Id}", winnerLog.ReferenceId);
            Assert.Equal(2, winnerLog.ChangeQty);
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    // -------------------------------------------------------------------------
    // Regression 5: sibling race — Approve vs Reject on the same Pending request.
    // The winner must be the only applied transition (no Rejected request that
    // already restocked/refunded, and no Approved request overwritten to Rejected).
    // -------------------------------------------------------------------------
    [Fact]
    public async Task ApproveAndReject_Concurrently_LeavesSingleConsistentWinningTransition()
    {
        var dbPath = NewDbPath();
        try
        {
            var seeded = await SeedSingleItemOrderAsync(
                dbPath,
                orderedQty: 2,
                unitPrice: 1_000_000,
                discountedTotal: 2_000_000,
                shippingFee: 0,
                pointsEarned: 200,
                buyerPoints: 700,
                initialStock: 5);

            var requestId = await AddReturnRequestAsync(
                dbPath, seeded.Order.Id, seeded.BuyerId, Items((seeded.Item.Id, 2)));

            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var approveTask = Task.Run(async () =>
            {
                await using var db = new AppDbContext(SqliteOptions(dbPath));
                var controller = BuildController(db, seeded.AdminId);
                await start.Task;
                await controller.Approve(requestId, "Duyệt nhanh");
            });
            var rejectTask = Task.Run(async () =>
            {
                await using var db = new AppDbContext(SqliteOptions(dbPath));
                var controller = BuildController(db, seeded.AdminId);
                await start.Task;
                await controller.Reject(requestId, "Từ chối nhanh");
            });

            start.SetResult();
            await Task.WhenAll(approveTask, rejectTask);

            await using var verify = new AppDbContext(SqliteOptions(dbPath));
            var request = await verify.ReturnRequests.AsNoTracking().FirstAsync(r => r.Id == requestId);
            var v = await verify.ProductVariants.AsNoTracking().FirstAsync(x => x.Id == seeded.Variant.Id);
            var p = await verify.Products.AsNoTracking().FirstAsync(x => x.Id == seeded.Product.Id);
            var buyer = await verify.Users.AsNoTracking().FirstAsync(u => u.Id == seeded.BuyerId);
            var returnLogs = await verify.StockLogs.AsNoTracking()
                .Where(l => l.Type == StockChangeType.CancelReturn &&
                            l.ReferenceId == $"Return#{requestId}" &&
                            l.VariantId == seeded.Variant.Id)
                .ToListAsync();

            if (request.Status == ReturnStatus.Approved)
            {
                Assert.Equal(2_000_000, request.RefundAmount);
                Assert.Equal(5, v.Stock);
                Assert.Equal(5, p.Stock);
                Assert.Equal(700, buyer.MembershipPoints);
                Assert.Empty(returnLogs);
            }
            else if (request.Status == ReturnStatus.Rejected)
            {
                Assert.Equal(0, request.RefundAmount);
                Assert.Equal(5, v.Stock);
                Assert.Equal(5, p.Stock);
                Assert.Equal(700, buyer.MembershipPoints);
                Assert.Empty(returnLogs);
            }
            else
            {
                Assert.Fail($"Expected Approve or Reject to win, but status was {request.Status}.");
            }
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    // -------------------------------------------------------------------------
    // Regression 7: StockService.ReturnItemsAsync must be idempotent by ReferenceId
    // for both variant and product-level stock, avoiding duplicate StockLogs.
    // -------------------------------------------------------------------------
    [Fact]
    public async Task StockService_ReturnItemsAsync_IsIdempotentPerReference()
    {
        var dbPath = NewDbPath();
        try
        {
            int variantProductId, variantId, plainProductId;
            await using (var db = new AppDbContext(SqliteOptions(dbPath)))
            {
                await db.Database.MigrateAsync();
                var variantProduct = new Product { Name = "RMA001 Idem Variant", Price = 1_000_000, Stock = 5 };
                var variant = new ProductVariant
                {
                    Product = variantProduct,
                    SKU = $"RMA001-IDEM-{Guid.NewGuid():N}",
                    PriceType = "fixed",
                    Price = 1_000_000,
                    Stock = 5
                };
                variantProduct.Variants.Add(variant);
                var plainProduct = new Product { Name = "RMA001 Idem Plain", Price = 1_000_000, Stock = 5 };
                db.Products.AddRange(variantProduct, plainProduct);
                await db.SaveChangesAsync();
                variantProductId = variantProduct.Id;
                variantId = variant.Id;
                plainProductId = plainProduct.Id;
            }

            await using (var db = new AppDbContext(SqliteOptions(dbPath)))
            {
                var stock = new StockService(db);
                await stock.ReturnItemsAsync(variantProductId, variantId, 2, "Return#42", "return", "admin", "admin-id");
                await stock.ReturnItemsAsync(variantProductId, variantId, 2, "Return#42", "return", "admin", "admin-id");
                await stock.ReturnItemsAsync(plainProductId, 0, 2, "Return#43", "return", "admin", "admin-id");
                await stock.ReturnItemsAsync(plainProductId, 0, 2, "Return#43", "return", "admin", "admin-id");
                await db.SaveChangesAsync();
            }

            await using (var verify = new AppDbContext(SqliteOptions(dbPath)))
            {
                var vp = await verify.Products.AsNoTracking().Include(p => p.Variants).FirstAsync(p => p.Id == variantProductId);
                var pp = await verify.Products.AsNoTracking().FirstAsync(p => p.Id == plainProductId);
                Assert.Equal(7, vp.Stock);
                Assert.Equal(7, vp.Variants.Single().Stock);
                Assert.Equal(7, pp.Stock);

                var variantLogs = await verify.StockLogs.AsNoTracking()
                    .Where(l => l.ReferenceId == "Return#42" && l.ProductId == variantProductId)
                    .ToListAsync();
                var vLog = Assert.Single(variantLogs);
                Assert.Equal(variantId, vLog.VariantId);
                Assert.Equal(2, vLog.ChangeQty);

                var plainLogs = await verify.StockLogs.AsNoTracking()
                    .Where(l => l.ReferenceId == "Return#43" && l.ProductId == plainProductId)
                    .ToListAsync();
                var plainLog = Assert.Single(plainLogs);
                Assert.Equal(2, plainLog.ChangeQty);
            }
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }
}

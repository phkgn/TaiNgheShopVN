using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Web.Services;
using AdminOrdersController = TaiNgheVN.Web.Areas.Admin.Controllers.OrdersController;
using AdminReturnsController = TaiNgheVN.Web.Areas.Admin.Controllers.ReturnsController;

namespace TaiNgheVN.Tests;

/// <summary>
/// Regression tests for ISSUE-DB-017: AppUser.MembershipPoints / PointsDebt must be
/// mutated atomically (no read-modify-write lost updates) when concurrent Delivered
/// earn and Return Approve clawback events hit the same buyer.
/// </summary>
public class AuditFix_ISSUE_DB017_Tests
{
    private sealed class DummyTempDataProvider : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }

    private sealed record SeededBuyer(string AdminId, string BuyerId);

    private static DbContextOptions<AppDbContext> SqliteOptions(string dbPath)
        => new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={dbPath};Default Timeout=30")
            .Options;

    private static string NewDbPath()
        => Path.Combine(Path.GetTempPath(), $"tainghevn-db017-{Guid.NewGuid():N}.db");

    private static void DeleteDb(string dbPath)
    {
        SqliteConnection.ClearAllPools();
        foreach (var suffix in new[] { "", "-journal", "-shm", "-wal" })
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

    private static async Task<SeededBuyer> SeedBuyerAsync(string dbPath, int buyerPoints)
    {
        var options = SqliteOptions(dbPath);
        await using var db = new AppDbContext(options);
        await db.Database.MigrateAsync();

        var admin = NewUser("Admin DB017", "admin@db017.test", 0);
        var buyer = NewUser("Buyer DB017", "buyer@db017.test", buyerPoints);
        db.Users.AddRange(admin, buyer);
        await db.SaveChangesAsync();
        return new SeededBuyer(admin.Id, buyer.Id);
    }

    private static async Task<int> AddShippedOrderAsync(string dbPath, string buyerId, int pointsEarned)
    {
        var options = SqliteOptions(dbPath);
        await using var db = new AppDbContext(options);
        var order = new Order
        {
            UserId = buyerId,
            Status = OrderStatus.Shipped,
            Total = pointsEarned * 10_000L,
            DiscountedTotal = pointsEarned * 10_000L,
            ShippingFee = 0,
            PointsEarned = pointsEarned,
            ShippingName = "Buyer DB017",
            ShippingAddress = "123 Test Street",
            ShippingPhone = "0901234567",
            OrderDate = DateTime.UtcNow
        };
        db.Orders.Add(order);
        await db.SaveChangesAsync();
        return order.Id;
    }

    private static async Task<(int OrderId, int ItemId)> AddDeliveredOrderAsync(
        string dbPath,
        string buyerId,
        int pointsEarned,
        long unitPrice)
    {
        var options = SqliteOptions(dbPath);
        await using var db = new AppDbContext(options);

        var product = new Product { Name = $"DB017 Headphone {Guid.NewGuid():N}", Price = unitPrice, Stock = 10 };
        var variant = new ProductVariant
        {
            Product = product,
            SKU = $"DB017-{Guid.NewGuid():N}",
            Color = "Black",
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
            Total = unitPrice,
            DiscountedTotal = unitPrice,
            ShippingFee = 0,
            PointsEarned = pointsEarned,
            ShippingName = "Buyer DB017",
            ShippingAddress = "123 Test Street",
            ShippingPhone = "0901234567",
            OrderDate = DateTime.UtcNow
        };
        var item = new OrderItem
        {
            Product = product,
            ProductId = product.Id,
            VariantId = variant.Id,
            Quantity = 1,
            UnitPrice = unitPrice
        };
        order.OrderItems.Add(item);
        db.Orders.Add(order);
        await db.SaveChangesAsync();
        return (order.Id, item.Id);
    }

    private static async Task<int> AddPendingReturnAsync(string dbPath, int orderId, string buyerId, int itemId)
    {
        var options = SqliteOptions(dbPath);
        await using var db = new AppDbContext(options);
        var request = new ReturnRequest
        {
            OrderId = orderId,
            UserId = buyerId,
            Items = new List<ReturnRequestItem> { new() { OrderItemId = itemId, Quantity = 1 } },
            Reason = "Sản phẩm bị lỗi khi nhận hàng.",
            Status = ReturnStatus.Pending
        };
        db.ReturnRequests.Add(request);
        await db.SaveChangesAsync();
        return request.Id;
    }

    private static DefaultHttpContext BuildHttp(string userId, string name, string role)
    {
        return new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.NameIdentifier, userId),
                new Claim(ClaimTypes.Name, name),
                new Claim(ClaimTypes.Role, role)
            }, "TestAuth"))
        };
    }

    private static AdminOrdersController BuildOrdersController(AppDbContext db, string adminId)
    {
        var http = BuildHttp(adminId, "admin@db017.test", "Admin");
        return new AdminOrdersController(
            db,
            null!,
            new StockService(db),
            new AuditLogger(db, new HttpContextAccessor { HttpContext = http }))
        {
            ControllerContext = new ControllerContext { HttpContext = http },
            TempData = new TempDataDictionary(http, new DummyTempDataProvider())
        };
    }

    private static AdminReturnsController BuildReturnsController(AppDbContext db, string adminId)
    {
        var http = BuildHttp(adminId, "admin@db017.test", "Admin");
        return new AdminReturnsController(
            db,
            new StockService(db),
            new AuditLogger(db, new HttpContextAccessor { HttpContext = http }))
        {
            ControllerContext = new ControllerContext { HttpContext = http },
            TempData = new TempDataDictionary(http, new DummyTempDataProvider())
        };
    }

    private static async Task<AppUser> ReadUserAsync(string dbPath, string userId)
    {
        var options = SqliteOptions(dbPath);
        await using var db = new AppDbContext(options);
        return await db.Users.AsNoTracking().SingleAsync(u => u.Id == userId);
    }

    private static async Task<List<PointTransaction>> ReadLedgerAsync(string dbPath, string userId)
    {
        var options = SqliteOptions(dbPath);
        await using var db = new AppDbContext(options);
        return await db.PointTransactions.AsNoTracking()
            .Where(t => t.UserId == userId)
            .OrderBy(t => t.Id)
            .ToListAsync();
    }

    /// <summary>
    /// Verifies ledger integrity: every row's BalanceAfter/DebtAfter equals the running
    /// balance/debt applied from the opening state, counters never go negative, and the
    /// chain ends at the persisted AppUser row.
    /// </summary>
    private static void AssertLedgerChain(
        IReadOnlyList<PointTransaction> ledger,
        int openingBalance,
        int openingDebt,
        AppUser finalUser)
    {
        var balance = openingBalance;
        var debt = openingDebt;
        foreach (var row in ledger)
        {
            balance += row.PointsDelta;
            debt += row.DebtDelta;
            Assert.True(balance >= 0, $"Ledger produced negative balance {balance} at transaction {row.Id}.");
            Assert.True(debt >= 0, $"Ledger produced negative debt {debt} at transaction {row.Id}.");
            Assert.Equal(balance, row.BalanceAfter);
            Assert.Equal(debt, row.DebtAfter);
        }
        Assert.Equal(balance, finalUser.MembershipPoints);
        Assert.Equal(debt, finalUser.PointsDebt);
    }

    // -------------------------------------------------------------------------
    // Two concurrent Admin UpdateStatus(Delivered) calls for two orders of the
    // same buyer, where both request contexts already observed the same stale
    // buyer snapshot (the classic read-modify-write interleaving). Final balance
    // must equal opening + 200 + 300 = 1500, never 1200/1300.
    // -------------------------------------------------------------------------
    [Fact]
    public async Task Delivered_TwoConcurrentControllers_WithStalePreloadedContexts_AccumulatesBothEarnedPoints()
    {
        var dbPath = NewDbPath();
        try
        {
            var seeded = await SeedBuyerAsync(dbPath, buyerPoints: 1000);
            var order1 = await AddShippedOrderAsync(dbPath, seeded.BuyerId, pointsEarned: 200);
            var order2 = await AddShippedOrderAsync(dbPath, seeded.BuyerId, pointsEarned: 300);

            await using var db1 = new AppDbContext(SqliteOptions(dbPath));
            await using var db2 = new AppDbContext(SqliteOptions(dbPath));

            // Both concurrent requests load the buyer before either commits (stale snapshot).
            var buyer1 = await db1.Users.FindAsync(seeded.BuyerId);
            var buyer2 = await db2.Users.FindAsync(seeded.BuyerId);
            Assert.Equal(1000, buyer1!.MembershipPoints);
            Assert.Equal(1000, buyer2!.MembershipPoints);

            var controller1 = BuildOrdersController(db1, seeded.AdminId);
            var controller2 = BuildOrdersController(db2, seeded.AdminId);

            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var tasks = new[]
            {
                Task.Run(async () =>
                {
                    await start.Task;
                    await controller1.UpdateStatus(order1, OrderStatus.Delivered);
                }),
                Task.Run(async () =>
                {
                    await start.Task;
                    await controller2.UpdateStatus(order2, OrderStatus.Delivered);
                })
            };
            start.SetResult();
            await Task.WhenAll(tasks);

            Assert.Null(controller1.TempData["Error"]);
            Assert.Null(controller2.TempData["Error"]);

            await using (var verify = new AppDbContext(SqliteOptions(dbPath)))
            {
                var o1 = await verify.Orders.AsNoTracking().SingleAsync(o => o.Id == order1);
                var o2 = await verify.Orders.AsNoTracking().SingleAsync(o => o.Id == order2);
                Assert.Equal(OrderStatus.Delivered, o1.Status);
                Assert.Equal(OrderStatus.Delivered, o2.Status);
            }

            var finalUser = await ReadUserAsync(dbPath, seeded.BuyerId);
            Assert.Equal(1500, finalUser.MembershipPoints);
            Assert.Equal(0, finalUser.PointsDebt);

            var ledger = await ReadLedgerAsync(dbPath, seeded.BuyerId);
            Assert.Equal(2, ledger.Count);
            Assert.All(ledger, row =>
            {
                Assert.Equal(PointTransactionType.Earned, row.Type);
                Assert.Equal(0, row.DebtDelta);
            });
            Assert.Equal(new[] { 200, 300 }, ledger.Select(l => l.PointsDelta).OrderBy(x => x).ToArray());
            Assert.Contains(ledger, l => l.Reference == $"Order#{order1}:Earned" && l.PointsDelta == 200);
            Assert.Contains(ledger, l => l.Reference == $"Order#{order2}:Earned" && l.PointsDelta == 300);
            AssertLedgerChain(ledger, openingBalance: 1000, openingDebt: 0, finalUser);
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    // -------------------------------------------------------------------------
    // True concurrent Delivered calls without preloaded state (issue verification
    // step 1): two DbContexts on a SQLite file, same buyer, 200 + 300 points.
    // -------------------------------------------------------------------------
    [Fact]
    public async Task Delivered_TwoConcurrentControllers_NoPreload_AccumulatesBothEarnedPoints()
    {
        var dbPath = NewDbPath();
        try
        {
            var seeded = await SeedBuyerAsync(dbPath, buyerPoints: 1000);
            var order1 = await AddShippedOrderAsync(dbPath, seeded.BuyerId, pointsEarned: 200);
            var order2 = await AddShippedOrderAsync(dbPath, seeded.BuyerId, pointsEarned: 300);

            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var controllers = new AdminOrdersController[2];
            var orderIds = new[] { order1, order2 };
            var tasks = new Task[2];
            for (var i = 0; i < 2; i++)
            {
                var index = i;
                tasks[i] = Task.Run(async () =>
                {
                    await using var db = new AppDbContext(SqliteOptions(dbPath));
                    var controller = BuildOrdersController(db, seeded.AdminId);
                    controllers[index] = controller;
                    await start.Task;
                    await controller.UpdateStatus(orderIds[index], OrderStatus.Delivered);
                });
            }
            start.SetResult();
            await Task.WhenAll(tasks);

            Assert.All(controllers, c => Assert.Null(c.TempData["Error"]));

            var finalUser = await ReadUserAsync(dbPath, seeded.BuyerId);
            Assert.Equal(1500, finalUser.MembershipPoints);
            Assert.Equal(0, finalUser.PointsDebt);

            var ledger = await ReadLedgerAsync(dbPath, seeded.BuyerId);
            Assert.Equal(2, ledger.Count);
            Assert.Equal(new[] { 200, 300 }, ledger.Select(l => l.PointsDelta).OrderBy(x => x).ToArray());
            AssertLedgerChain(ledger, openingBalance: 1000, openingDebt: 0, finalUser);
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    // -------------------------------------------------------------------------
    // Concurrent Delivered (+200) and Return Approve (-50) for the same buyer
    // whose contexts both loaded the pre-commit balance (1000). Final balance
    // must be 1000 + 200 - 50 = 1150, never 1200 or 950.
    // -------------------------------------------------------------------------
    [Fact]
    public async Task Delivered_And_ReturnApprove_ConcurrentStaleContexts_AppliesBothDeltas()
    {
        var dbPath = NewDbPath();
        try
        {
            var seeded = await SeedBuyerAsync(dbPath, buyerPoints: 1000);
            var (returnOrderId, returnItemId) = await AddDeliveredOrderAsync(
                dbPath, seeded.BuyerId, pointsEarned: 50, unitPrice: 1_000_000);
            var returnRequestId = await AddPendingReturnAsync(
                dbPath, returnOrderId, seeded.BuyerId, returnItemId);
            var deliverOrderId = await AddShippedOrderAsync(dbPath, seeded.BuyerId, pointsEarned: 200);

            await using var dbOrders = new AppDbContext(SqliteOptions(dbPath));
            await using var dbReturns = new AppDbContext(SqliteOptions(dbPath));

            // Both concurrent requests observe the same pre-mutation buyer snapshot.
            var buyerOrders = await dbOrders.Users.FindAsync(seeded.BuyerId);
            var buyerReturns = await dbReturns.Users.FindAsync(seeded.BuyerId);
            Assert.Equal(1000, buyerOrders!.MembershipPoints);
            Assert.Equal(1000, buyerReturns!.MembershipPoints);

            var ordersController = BuildOrdersController(dbOrders, seeded.AdminId);
            var returnsController = BuildReturnsController(dbReturns, seeded.AdminId);

            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var deliverTask = Task.Run(async () =>
            {
                await start.Task;
                await ordersController.UpdateStatus(deliverOrderId, OrderStatus.Delivered);
            });
            var approveTask = Task.Run(async () =>
            {
                await start.Task;
                await returnsController.Approve(returnRequestId, "Duyệt song song DB017");
                await returnsController.Complete(returnRequestId);
            });
            start.SetResult();
            await Task.WhenAll(deliverTask, approveTask);

            Assert.Null(ordersController.TempData["Error"]);
            Assert.False(string.IsNullOrWhiteSpace(returnsController.TempData["Success"] as string),
                "Return complete should succeed: " + returnsController.TempData["Error"]);

            var finalUser = await ReadUserAsync(dbPath, seeded.BuyerId);
            Assert.Equal(1150, finalUser.MembershipPoints);
            Assert.Equal(0, finalUser.PointsDebt);

            await using (var verify = new AppDbContext(SqliteOptions(dbPath)))
            {
                var request = await verify.ReturnRequests.AsNoTracking().SingleAsync(r => r.Id == returnRequestId);
                Assert.Equal(ReturnStatus.Completed, request.Status);
                Assert.Equal(50, request.PointsRevoked);

                var order = await verify.Orders.AsNoTracking().SingleAsync(o => o.Id == deliverOrderId);
                Assert.Equal(OrderStatus.Delivered, order.Status);
            }

            var ledger = await ReadLedgerAsync(dbPath, seeded.BuyerId);
            Assert.Equal(2, ledger.Count);
            Assert.Contains(ledger, l => l.Type == PointTransactionType.Earned && l.PointsDelta == 200 && l.DebtDelta == 0);
            Assert.Contains(ledger, l => l.Type == PointTransactionType.Revoked && l.PointsDelta == -50 && l.DebtDelta == 0);
            AssertLedgerChain(ledger, openingBalance: 1000, openingDebt: 0, finalUser);
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    // -------------------------------------------------------------------------
    // Two concurrent Approve clawbacks (50 + 30 requested) for a buyer with only
    // 5 points: balance must never go negative and total debt must accumulate to
    // 75 (5 collected, 75 owed), not overwrite each other (45 or 25).
    // -------------------------------------------------------------------------
    [Fact]
    public async Task Approve_TwoConcurrentClawbacks_ExceedingBalance_NeverNegativeAndAccumulatesDebt()
    {
        var dbPath = NewDbPath();
        try
        {
            var seeded = await SeedBuyerAsync(dbPath, buyerPoints: 5);
            var (order1Id, item1Id) = await AddDeliveredOrderAsync(
                dbPath, seeded.BuyerId, pointsEarned: 50, unitPrice: 1_000_000);
            var (order2Id, item2Id) = await AddDeliveredOrderAsync(
                dbPath, seeded.BuyerId, pointsEarned: 30, unitPrice: 1_000_000);
            var request1 = await AddPendingReturnAsync(dbPath, order1Id, seeded.BuyerId, item1Id);
            var request2 = await AddPendingReturnAsync(dbPath, order2Id, seeded.BuyerId, item2Id);

            await using var db1 = new AppDbContext(SqliteOptions(dbPath));
            await using var db2 = new AppDbContext(SqliteOptions(dbPath));

            // Both requests see the 5-point balance before either clawback commits.
            var buyer1 = await db1.Users.FindAsync(seeded.BuyerId);
            var buyer2 = await db2.Users.FindAsync(seeded.BuyerId);
            Assert.Equal(5, buyer1!.MembershipPoints);
            Assert.Equal(5, buyer2!.MembershipPoints);

            var controller1 = BuildReturnsController(db1, seeded.AdminId);
            var controller2 = BuildReturnsController(db2, seeded.AdminId);

            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var tasks = new[]
            {
                Task.Run(async () =>
                {
                    await start.Task;
                    await controller1.Approve(request1, "Duyệt song song 1");
                    await controller1.Complete(request1);
                }),
                Task.Run(async () =>
                {
                    await start.Task;
                    await controller2.Approve(request2, "Duyệt song song 2");
                    await controller2.Complete(request2);
                })
            };
            start.SetResult();
            await Task.WhenAll(tasks);

            Assert.False(string.IsNullOrWhiteSpace(controller1.TempData["Success"] as string),
                "Approve 1 should succeed: " + controller1.TempData["Error"]);
            Assert.False(string.IsNullOrWhiteSpace(controller2.TempData["Success"] as string),
                "Approve 2 should succeed: " + controller2.TempData["Error"]);

            var finalUser = await ReadUserAsync(dbPath, seeded.BuyerId);
            Assert.Equal(0, finalUser.MembershipPoints);
            Assert.Equal(75, finalUser.PointsDebt);

            var ledger = await ReadLedgerAsync(dbPath, seeded.BuyerId);
            Assert.Equal(2, ledger.Count);
            Assert.All(ledger, row => Assert.Equal(PointTransactionType.Revoked, row.Type));
            Assert.Equal(-5, ledger.Sum(l => l.PointsDelta));
            Assert.Equal(75, ledger.Sum(l => l.DebtDelta));
            Assert.Contains(ledger, l => l.Reference == $"Return#{request1}:Revoked" && l.RequestedPoints == 50);
            Assert.Contains(ledger, l => l.Reference == $"Return#{request2}:Revoked" && l.RequestedPoints == 30);
            AssertLedgerChain(ledger, openingBalance: 5, openingDebt: 0, finalUser);
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    // -------------------------------------------------------------------------
    // Direct service contract: two stale tracked AppUser instances passed to
    // MembershipPointsService must still accumulate atomically (the service is
    // the single mutation boundary, so it must not trust caller-loaded values).
    // -------------------------------------------------------------------------
    [Fact]
    public async Task MembershipPointsService_ConcurrentEarn_WithStaleTrackedBuyers_NoLostUpdate()
    {
        var dbPath = NewDbPath();
        try
        {
            var seeded = await SeedBuyerAsync(dbPath, buyerPoints: 1000);
            var order1 = await AddShippedOrderAsync(dbPath, seeded.BuyerId, pointsEarned: 200);
            var order2 = await AddShippedOrderAsync(dbPath, seeded.BuyerId, pointsEarned: 300);

            await using var db1 = new AppDbContext(SqliteOptions(dbPath));
            await using var db2 = new AppDbContext(SqliteOptions(dbPath));

            var buyer1 = await db1.Users.FindAsync(seeded.BuyerId);
            var buyer2 = await db2.Users.FindAsync(seeded.BuyerId);
            var order1Entity = await db1.Orders.AsNoTracking().SingleAsync(o => o.Id == order1);
            var order2Entity = await db2.Orders.AsNoTracking().SingleAsync(o => o.Id == order2);
            Assert.Equal(1000, buyer1!.MembershipPoints);
            Assert.Equal(1000, buyer2!.MembershipPoints);

            var service1 = new MembershipPointsService(db1);
            var service2 = new MembershipPointsService(db2);

            PointsMutationResult? result1 = null;
            PointsMutationResult? result2 = null;
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var tasks = new[]
            {
                Task.Run(async () =>
                {
                    await start.Task;
                    result1 = await service1.EarnForDeliveredOrderAsync(buyer1, order1Entity, "Admin");
                    Assert.NotNull(result1);
                    await db1.SaveChangesAsync();
                }),
                Task.Run(async () =>
                {
                    await start.Task;
                    result2 = await service2.EarnForDeliveredOrderAsync(buyer2, order2Entity, "Admin");
                    Assert.NotNull(result2);
                    await db2.SaveChangesAsync();
                })
            };
            start.SetResult();
            await Task.WhenAll(tasks);

            var finalUser = await ReadUserAsync(dbPath, seeded.BuyerId);
            Assert.Equal(1500, finalUser.MembershipPoints);
            Assert.Equal(0, finalUser.PointsDebt);

            var ledger = await ReadLedgerAsync(dbPath, seeded.BuyerId);
            Assert.Equal(2, ledger.Count);
            Assert.Equal(new[] { 200, 300 }, ledger.Select(l => l.PointsDelta).OrderBy(x => x).ToArray());
            AssertLedgerChain(ledger, openingBalance: 1000, openingDebt: 0, finalUser);

            // Each service call must sync its tracked caller entity to the atomic result it
            // produced (never leave the caller looking at the pre-mutation 1000 balance).
            Assert.Equal(result1!.BalanceAfter, buyer1.MembershipPoints);
            Assert.Equal(result2!.BalanceAfter, buyer2.MembershipPoints);
            Assert.NotEqual(1000, buyer1.MembershipPoints);
            Assert.NotEqual(1000, buyer2.MembershipPoints);
            // Whichever request committed last must have observed and reported the final 1500.
            Assert.Equal(1500, Math.Max(result1.BalanceAfter, result2.BalanceAfter));
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }
}

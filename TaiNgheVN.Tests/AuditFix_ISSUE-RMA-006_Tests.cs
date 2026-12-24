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
using TaiNgheVN.Web.Models;
using TaiNgheVN.Web.Services;
using AdminOrdersController = TaiNgheVN.Web.Areas.Admin.Controllers.OrdersController;
using AdminReturnsController = TaiNgheVN.Web.Areas.Admin.Controllers.ReturnsController;

namespace TaiNgheVN.Tests;

/// <summary>
/// Regression tests for ISSUE-RMA-006: membership points clawback must not silently
/// floor uncollected points at zero. The debt is tracked explicitly, every earn/revoke
/// mutation is recorded in a durable ledger, RevokePoints rounds deterministically
/// using decimal, and admin/customer surfaces can explain the balance.
/// </summary>
public class AuditFix_RMA006_Tests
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
        => Path.Combine(Path.GetTempPath(), $"tainghevn-rma006-{Guid.NewGuid():N}.db");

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

        var admin = NewUser("Admin RMA006", "admin@rma006.test", 0);
        var buyer = NewUser("Buyer RMA006", "buyer@rma006.test", buyerPoints);
        db.Users.AddRange(admin, buyer);

        var product = new Product { Name = "RMA006 Headphone", Price = unitPrice, Stock = initialStock };
        var variant = new ProductVariant
        {
            Product = product,
            SKU = $"RMA006-{Guid.NewGuid():N}",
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
            ShippingName = "Buyer RMA006",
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

    private static (int OrderItemId, int Quantity)[] Items(params (int OrderItemId, int Quantity)[] lines)
        => lines;

    private static async Task<int> AddReturnRequestAsync(string dbPath, int orderId, string userId, (int OrderItemId, int Quantity)[] lines)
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
        db.ReturnRequests.Add(request);
        await db.SaveChangesAsync();
        return request.Id;
    }

    private static DefaultHttpContext BuildHttp(string userId, string name, string role)
    {
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.NameIdentifier, userId),
                new Claim(ClaimTypes.Name, name),
                new Claim(ClaimTypes.Role, role)
            }, "TestAuth"))
        };
        return http;
    }

    private static AdminReturnsController BuildReturnsController(AppDbContext db, string adminId)
    {
        var http = BuildHttp(adminId, "admin@rma006.test", "Admin");
        return new AdminReturnsController(
            db,
            new StockService(db),
            new AuditLogger(db, new HttpContextAccessor { HttpContext = http }))
        {
            ControllerContext = new ControllerContext { HttpContext = http },
            TempData = new TempDataDictionary(http, new DummyTempDataProvider())
        };
    }

    private static AdminOrdersController BuildOrdersController(AppDbContext db, string adminId)
    {
        var http = BuildHttp(adminId, "admin@rma006.test", "Admin");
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

    private static async Task<AdminReturnsController> ApproveOnceAsync(string dbPath, int requestId, string adminId)
    {
        var options = SqliteOptions(dbPath);
        await using var db = new AppDbContext(options);
        var controller = BuildReturnsController(db, adminId);
        await controller.Approve(requestId, "Duyệt test RMA006");
        return controller;
    }

    private static async Task<AdminReturnsController> CompleteOnceAsync(string dbPath, int requestId, string adminId)
    {
        var options = SqliteOptions(dbPath);
        await using var db = new AppDbContext(options);
        var controller = BuildReturnsController(db, adminId);
        await controller.Complete(requestId, "Chuyển khoản", $"RMA006-{requestId}");
        return controller;
    }

    private static bool TableExists(string dbPath, string tableName)
    {
        using var conn = new SqliteConnection($"Data Source={dbPath}");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = $name";
        cmd.Parameters.AddWithValue("$name", tableName);
        return Convert.ToInt64(cmd.ExecuteScalar()) > 0;
    }

    private static bool ColumnExists(string dbPath, string tableName, string columnName)
    {
        using var conn = new SqliteConnection($"Data Source={dbPath}");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"PRAGMA table_info('{tableName}')";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            if (string.Equals(reader.GetString(1), columnName, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static List<Dictionary<string, object?>> Query(
        string dbPath,
        string sql,
        params (string Name, object? Value)[] args)
    {
        using var conn = new SqliteConnection($"Data Source={dbPath}");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in args)
            cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);

        using var reader = cmd.ExecuteReader();
        var rows = new List<Dictionary<string, object?>>();
        while (reader.Read())
        {
            var row = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < reader.FieldCount; i++)
                row[reader.GetName(i)] = reader.IsDBNull(i) ? null : reader.GetValue(i);
            rows.Add(row);
        }
        return rows;
    }

    private static long RowLong(Dictionary<string, object?> row, string column)
        => Convert.ToInt64(row[column]);

    private static string? RowString(Dictionary<string, object?> row, string column)
        => row[column]?.ToString();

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
    // Decimal rounding policy for point clawback: 50 * 1/3 = 16.67 -> 17,
    // 10 * 1/4 = 2.5 -> 3 (AwayFromZero), never dependent on double truncation.
    // -------------------------------------------------------------------------
    [Fact]
    public void OrderMath_RevokePoints_UsesDecimalRounding_AwayFromZero()
    {
        Assert.Equal(17, OrderMath.RevokePoints(50, 1, 3));
        Assert.Equal(33, OrderMath.RevokePoints(50, 2, 3));
        Assert.Equal(3, OrderMath.RevokePoints(10, 1, 4));
        Assert.Equal(3, OrderMath.RevokePoints(10, 1, 3));
        Assert.Equal(7, OrderMath.RevokePoints(10, 7, 10));
        Assert.Equal(50, OrderMath.RevokePoints(50, 100, 100));
        Assert.Equal(50, OrderMath.RevokePoints(50, 200, 100));
        Assert.Equal(0, OrderMath.RevokePoints(50, 0, 100));
        Assert.Equal(0, OrderMath.RevokePoints(0, 1, 1));
    }

    // -------------------------------------------------------------------------
    // Issue reproduction: buyer has only 5 points, full return revokes 50.
    // Must not silently floor at 0: collect 5, expose 45 debt, record ledger + audit.
    // -------------------------------------------------------------------------
    [Fact]
    public async Task Approve_InsufficientPoints_CollectsAvailable_RecordsDebtLedgerAndAudit_Idempotently()
    {
        var dbPath = NewDbPath();
        try
        {
            var seeded = await SeedSingleItemOrderAsync(
                dbPath,
                orderedQty: 1,
                unitPrice: 1_000_000,
                discountedTotal: 1_000_000,
                shippingFee: 0,
                pointsEarned: 50,
                buyerPoints: 5,
                initialStock: 5);

            var requestId = await AddReturnRequestAsync(
                dbPath, seeded.Order.Id, seeded.BuyerId, Items((seeded.Item.Id, 1)));

            var approveCtrl = await ApproveOnceAsync(dbPath, requestId, seeded.AdminId);
            Assert.False(string.IsNullOrWhiteSpace(approveCtrl.TempData["Success"] as string));

            var controller = await CompleteOnceAsync(dbPath, requestId, seeded.AdminId);
            Assert.False(string.IsNullOrWhiteSpace(controller.TempData["Success"] as string));

            await using (var verify = new AppDbContext(SqliteOptions(dbPath)))
            {
                var request = await verify.ReturnRequests.AsNoTracking().SingleAsync(r => r.Id == requestId);
                Assert.Equal(ReturnStatus.Completed, request.Status);
                Assert.Equal(1_000_000, request.RefundAmount);
                Assert.Equal(50, request.PointsRevoked);

                var buyer = await verify.Users.AsNoTracking().SingleAsync(u => u.Id == seeded.BuyerId);
                Assert.Equal(0, buyer.MembershipPoints);
            }

            Assert.True(ColumnExists(dbPath, "AspNetUsers", "PointsDebt"),
                "AppUser must persist explicit points debt (PointsDebt) instead of silently flooring at 0.");
            Assert.True(TableExists(dbPath, "PointTransactions"),
                "Point changes must be recorded in a durable PointTransactions ledger.");

            var userRows = Query(dbPath,
                "SELECT MembershipPoints, PointsDebt FROM AspNetUsers WHERE Id = $id",
                ("$id", seeded.BuyerId));
            var userRow = Assert.Single(userRows);
            Assert.Equal(0L, RowLong(userRow, "MembershipPoints"));
            Assert.Equal(45L, RowLong(userRow, "PointsDebt"));

            var reference = $"Return#{requestId}:Revoked";
            var ledgerRows = Query(dbPath, """
                SELECT Type, RequestedPoints, PointsDelta, DebtDelta, BalanceAfter, DebtAfter,
                       OrderId, ReturnRequestId, Reference
                FROM PointTransactions
                WHERE Reference = $ref
                """, ("$ref", reference));
            var ledger = Assert.Single(ledgerRows);
            Assert.Equal("Revoked", RowString(ledger, "Type"));
            Assert.Equal(50L, RowLong(ledger, "RequestedPoints"));
            Assert.Equal(-5L, RowLong(ledger, "PointsDelta"));
            Assert.Equal(45L, RowLong(ledger, "DebtDelta"));
            Assert.Equal(0L, RowLong(ledger, "BalanceAfter"));
            Assert.Equal(45L, RowLong(ledger, "DebtAfter"));
            Assert.Equal((long)seeded.Order.Id, RowLong(ledger, "OrderId"));
            Assert.Equal((long)requestId, RowLong(ledger, "ReturnRequestId"));
            Assert.Equal(reference, RowString(ledger, "Reference"));

            await using (var verify = new AppDbContext(SqliteOptions(dbPath)))
            {
                var audit = await verify.AuditLogs.AsNoTracking()
                    .Where(a => a.Action == "Complete" && a.EntityName == "ReturnRequest" && a.EntityId == requestId.ToString())
                    .OrderByDescending(a => a.Id)
                    .FirstAsync();
                using var doc = JsonDocument.Parse(audit.NewValuesJson!);
                var root = doc.RootElement;
                Assert.Equal(50, root.GetProperty("PointsRevoked").GetInt32());
                Assert.Equal(5, root.GetProperty("PointsCollected").GetInt32());
                Assert.Equal(45, root.GetProperty("PointsDebtAdded").GetInt32());
                Assert.Equal(0, root.GetProperty("PointsBalanceAfter").GetInt32());
                Assert.Equal(45, root.GetProperty("PointsDebtAfter").GetInt32());
            }

            // Re-completing must not claw back again or append a second ledger row.
            var second = await CompleteOnceAsync(dbPath, requestId, seeded.AdminId);
            Assert.False(string.IsNullOrWhiteSpace(second.TempData["Error"] as string));

            var ledgerAfterRetry = Query(dbPath,
                "SELECT COUNT(*) AS Cnt FROM PointTransactions WHERE Reference = $ref",
                ("$ref", reference));
            Assert.Equal(1L, RowLong(Assert.Single(ledgerAfterRetry), "Cnt"));

            var userRowsAfterRetry = Query(dbPath,
                "SELECT MembershipPoints, PointsDebt FROM AspNetUsers WHERE Id = $id",
                ("$id", seeded.BuyerId));
            var userAfterRetry = Assert.Single(userRowsAfterRetry);
            Assert.Equal(0L, RowLong(userAfterRetry, "MembershipPoints"));
            Assert.Equal(45L, RowLong(userAfterRetry, "PointsDebt"));
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    // -------------------------------------------------------------------------
    // Subsequent Delivered orders must pay down outstanding points debt before
    // crediting membership points, so the accounting balances over time.
    // -------------------------------------------------------------------------
    [Fact]
    public async Task Delivered_Orders_PayDownPointsDebtBeforeCreditingNewPoints()
    {
        var dbPath = NewDbPath();
        try
        {
            var seeded = await SeedSingleItemOrderAsync(
                dbPath,
                orderedQty: 1,
                unitPrice: 1_000_000,
                discountedTotal: 1_000_000,
                shippingFee: 0,
                pointsEarned: 50,
                buyerPoints: 5,
                initialStock: 5);

            var requestId = await AddReturnRequestAsync(
                dbPath, seeded.Order.Id, seeded.BuyerId, Items((seeded.Item.Id, 1)));
            await ApproveOnceAsync(dbPath, requestId, seeded.AdminId);
            await CompleteOnceAsync(dbPath, requestId, seeded.AdminId);

            int smallOrderId, bigOrderId;
            await using (var db = new AppDbContext(SqliteOptions(dbPath)))
            {
                var smallOrder = new Order
                {
                    UserId = seeded.BuyerId,
                    Status = OrderStatus.Shipped,
                    Total = 200_000,
                    DiscountedTotal = 200_000,
                    PointsEarned = 20,
                    ShippingName = "Buyer RMA006",
                    ShippingAddress = "123 Test Street",
                    ShippingPhone = "0901234567"
                };
                var bigOrder = new Order
                {
                    UserId = seeded.BuyerId,
                    Status = OrderStatus.Shipped,
                    Total = 400_000,
                    DiscountedTotal = 400_000,
                    PointsEarned = 40,
                    ShippingName = "Buyer RMA006",
                    ShippingAddress = "123 Test Street",
                    ShippingPhone = "0901234567"
                };
                db.Orders.AddRange(smallOrder, bigOrder);
                await db.SaveChangesAsync();
                smallOrderId = smallOrder.Id;
                bigOrderId = bigOrder.Id;
            }

            await using (var db = new AppDbContext(SqliteOptions(dbPath)))
            {
                var controller = BuildOrdersController(db, seeded.AdminId);
                await controller.UpdateStatus(smallOrderId, OrderStatus.Delivered);
                Assert.Null(controller.TempData["Error"]);
            }

            await using (var verify = new AppDbContext(SqliteOptions(dbPath)))
            {
                var buyer = await verify.Users.AsNoTracking().SingleAsync(u => u.Id == seeded.BuyerId);
                Assert.Equal(0, buyer.MembershipPoints);
            }

            var afterSmall = Assert.Single(Query(dbPath,
                "SELECT MembershipPoints, PointsDebt FROM AspNetUsers WHERE Id = $id",
                ("$id", seeded.BuyerId)));
            Assert.Equal(0L, RowLong(afterSmall, "MembershipPoints"));
            Assert.Equal(25L, RowLong(afterSmall, "PointsDebt"));

            await using (var db = new AppDbContext(SqliteOptions(dbPath)))
            {
                var controller = BuildOrdersController(db, seeded.AdminId);
                await controller.UpdateStatus(bigOrderId, OrderStatus.Delivered);
                Assert.Null(controller.TempData["Error"]);
            }

            var afterBig = Assert.Single(Query(dbPath,
                "SELECT MembershipPoints, PointsDebt FROM AspNetUsers WHERE Id = $id",
                ("$id", seeded.BuyerId)));
            Assert.Equal(15L, RowLong(afterBig, "MembershipPoints"));
            Assert.Equal(0L, RowLong(afterBig, "PointsDebt"));

            var smallRef = $"Order#{smallOrderId}:Earned";
            var smallLedger = Assert.Single(Query(dbPath, """
                SELECT Type, RequestedPoints, PointsDelta, DebtDelta, BalanceAfter, DebtAfter,
                       OrderId, ReturnRequestId
                FROM PointTransactions WHERE Reference = $ref
                """, ("$ref", smallRef)));
            Assert.Equal("Earned", RowString(smallLedger, "Type"));
            Assert.Equal(20L, RowLong(smallLedger, "RequestedPoints"));
            Assert.Equal(0L, RowLong(smallLedger, "PointsDelta"));
            Assert.Equal(-20L, RowLong(smallLedger, "DebtDelta"));
            Assert.Equal(0L, RowLong(smallLedger, "BalanceAfter"));
            Assert.Equal(25L, RowLong(smallLedger, "DebtAfter"));
            Assert.Equal((long)smallOrderId, RowLong(smallLedger, "OrderId"));
            Assert.Null(smallLedger["ReturnRequestId"]);

            var bigRef = $"Order#{bigOrderId}:Earned";
            var bigLedger = Assert.Single(Query(dbPath, """
                SELECT Type, RequestedPoints, PointsDelta, DebtDelta, BalanceAfter, DebtAfter,
                       OrderId, ReturnRequestId
                FROM PointTransactions WHERE Reference = $ref
                """, ("$ref", bigRef)));
            Assert.Equal("Earned", RowString(bigLedger, "Type"));
            Assert.Equal(40L, RowLong(bigLedger, "RequestedPoints"));
            Assert.Equal(15L, RowLong(bigLedger, "PointsDelta"));
            Assert.Equal(-25L, RowLong(bigLedger, "DebtDelta"));
            Assert.Equal(15L, RowLong(bigLedger, "BalanceAfter"));
            Assert.Equal(0L, RowLong(bigLedger, "DebtAfter"));
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    // -------------------------------------------------------------------------
    // Admin return details must expose the clawback breakdown (collected vs debt)
    // and customer profile must display outstanding points debt.
    // -------------------------------------------------------------------------
    [Fact]
    public async Task Approve_ReturnDetailsExposePointsCollectedAndDebt_AndProfileShowsDebt()
    {
        var dbPath = NewDbPath();
        try
        {
            var seeded = await SeedSingleItemOrderAsync(
                dbPath,
                orderedQty: 1,
                unitPrice: 1_000_000,
                discountedTotal: 1_000_000,
                shippingFee: 0,
                pointsEarned: 50,
                buyerPoints: 5,
                initialStock: 5);

            var requestId = await AddReturnRequestAsync(
                dbPath, seeded.Order.Id, seeded.BuyerId, Items((seeded.Item.Id, 1)));
            await ApproveOnceAsync(dbPath, requestId, seeded.AdminId);
            await CompleteOnceAsync(dbPath, requestId, seeded.AdminId);

            await using var db = new AppDbContext(SqliteOptions(dbPath));
            var controller = BuildReturnsController(db, seeded.AdminId);
            var details = Assert.IsType<ViewResult>(await controller.Details(requestId));
            var model = details.Model!;
            var collectedProp = model.GetType().GetProperty("PointsCollected");
            var debtProp = model.GetType().GetProperty("PointsDebtAdded");
            Assert.NotNull(collectedProp);
            Assert.NotNull(debtProp);
            Assert.Equal(5, Convert.ToInt32(collectedProp!.GetValue(model)));
            Assert.Equal(45, Convert.ToInt32(debtProp!.GetValue(model)));

            Assert.NotNull(typeof(AppUser).GetProperty("PointsDebt"));
            Assert.NotNull(typeof(ProfileViewModel).GetProperty("PointsDebt"));

            var returnsView = File.ReadAllText(ResolveRepoFile(
                "TaiNgheVN.Web", "Areas", "Admin", "Views", "Returns", "Details.cshtml"));
            Assert.Contains("PointsRevoked", returnsView);
            Assert.Contains("PointsDebtAdded", returnsView);

            var profileView = File.ReadAllText(ResolveRepoFile(
                "TaiNgheVN.Web", "Views", "Account", "Profile.cshtml"));
            Assert.Contains("PointsDebt", profileView);
            Assert.Contains("Đang nợ", profileView);
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }
}

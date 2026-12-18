using System.Data.Common;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Web.Areas.Admin.Controllers;
using TaiNgheVN.Web.Services;

namespace TaiNgheVN.Tests;

/// <summary>
/// Regression tests for ISSUE-DB-006: PurchaseOrder completion must use an atomic
/// Draft -> Completed transition (exactly-once import), reject invalid PO lines
/// explicitly with rollback, and keep CancelPO from overwriting a completed PO.
/// </summary>
public class AuditFix_ISSUE_DB_006_Tests
{
    private sealed class DummyTempDataProvider : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }

    private sealed class ReadBarrierState
    {
        private readonly int _expected;
        private int _arrived;
        public TaskCompletionSource Gate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ReadBarrierState(int expected) => _expected = expected;

        public async Task ArriveAsync(CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _arrived) >= _expected)
                Gate.TrySetResult();
            await Gate.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
        }
    }

    /// <summary>
    /// Deterministic scheduler aid for race tests: pauses both requests right after their
    /// first PurchaseOrder read (outside a transaction) returns, so both observe the same
    /// Draft row before either writes.
    /// </summary>
    private sealed class PurchaseOrderReadBarrier : DbCommandInterceptor
    {
        private readonly ReadBarrierState _state;
        public PurchaseOrderReadBarrier(ReadBarrierState state) => _state = state;

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command,
            CommandExecutedEventData eventData,
            DbDataReader result,
            CancellationToken cancellationToken = default)
        {
            if (eventData.Context?.Database.CurrentTransaction is null &&
                command.CommandText.Contains("SELECT", StringComparison.OrdinalIgnoreCase) &&
                command.CommandText.Contains("PurchaseOrders", StringComparison.OrdinalIgnoreCase))
            {
                await _state.ArriveAsync(cancellationToken);
            }
            return result;
        }
    }

    private static DbContextOptions<AppDbContext> SqliteOptions(
        string dbPath, DbCommandInterceptor? interceptor = null)
    {
        var builder = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={dbPath};Default Timeout=30");
        if (interceptor is not null) builder.AddInterceptors(interceptor);
        return builder.Options;
    }

    private static string NewDbPath()
        => Path.Combine(Path.GetTempPath(), $"tainghevn-db006-{Guid.NewGuid():N}.db");

    private static void DeleteDb(string dbPath)
    {
        SqliteConnection.ClearAllPools();
        if (File.Exists(dbPath)) File.Delete(dbPath);
    }

    private static InventoryController BuildController(AppDbContext db, string adminId = "admin-db006")
    {
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.NameIdentifier, adminId),
                new Claim(ClaimTypes.Name, "admin@db006.test"),
                new Claim(ClaimTypes.Role, "Admin"),
                new Claim(ClaimTypes.Role, "Manager")
            }, "TestAuth"))
        };
        return new InventoryController(
            db,
            new StockService(db),
            new AuditLogger(db, new HttpContextAccessor { HttpContext = http }))
        {
            ControllerContext = new ControllerContext { HttpContext = http },
            TempData = new TempDataDictionary(http, new DummyTempDataProvider())
        };
    }

    private static async Task<Product> AddPlainProductAsync(AppDbContext db, string name, int stock)
    {
        var product = new Product { Name = name, Price = 1_000_000, Stock = stock };
        db.Products.Add(product);
        await db.SaveChangesAsync();
        return product;
    }

    // =========================================================================
    // Concurrent CompletePO calls: exactly one transition + one stock import
    // =========================================================================
    [Fact]
    public async Task CompletePO_ConcurrentCalls_ImportsStockAndLogsExactlyOnce()
    {
        var dbPath = NewDbPath();
        try
        {
            int productId, targetVariantId, poId;
            await using (var db = new AppDbContext(SqliteOptions(dbPath)))
            {
                await db.Database.MigrateAsync();
                var product = new Product { Name = "DB006 Concurrent", Price = 1_000_000, Stock = 15 };
                var target = new ProductVariant
                {
                    Product = product,
                    SKU = $"DB006-C-{Guid.NewGuid():N}",
                    Color = "Đen",
                    OptionName = "Mặc định",
                    PriceType = "fixed",
                    Price = 1_000_000,
                    Stock = 10
                };
                var other = new ProductVariant
                {
                    Product = product,
                    SKU = $"DB006-O-{Guid.NewGuid():N}",
                    Color = "Bạc",
                    OptionName = "Mặc định",
                    PriceType = "fixed",
                    Price = 1_000_000,
                    Stock = 5
                };
                product.Variants.Add(target);
                product.Variants.Add(other);
                db.Products.Add(product);
                await db.SaveChangesAsync();

                var po = new PurchaseOrder
                {
                    SupplierName = "NCC DB006",
                    CreatedBy = "Manager Test",
                    TotalQty = 6,
                    TotalCost = 3_000_000
                };
                po.Items.Add(new PurchaseOrderItem
                {
                    ProductId = product.Id,
                    VariantId = target.Id,
                    Quantity = 6,
                    CostPrice = 500_000
                });
                db.PurchaseOrders.Add(po);
                await db.SaveChangesAsync();

                productId = product.Id;
                targetVariantId = target.Id;
                poId = po.Id;
            }

            var barrier = new ReadBarrierState(2);
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var outcomes = new string?[2];
            var tasks = Enumerable.Range(0, 2).Select(async index =>
            {
                await using var db = new AppDbContext(SqliteOptions(dbPath, new PurchaseOrderReadBarrier(barrier)));
                var controller = BuildController(db, $"admin-db006-{index}");
                await start.Task;
                await controller.CompletePO(poId);
                outcomes[index] = controller.TempData["Success"] is not null
                    ? "success"
                    : controller.TempData["Error"] is not null ? "error" : "none";
            }).ToArray();

            start.SetResult();
            await Task.WhenAll(tasks);

            Assert.Equal(1, outcomes.Count(o => o == "success"));
            Assert.Equal(1, outcomes.Count(o => o == "error"));

            await using var verify = new AppDbContext(SqliteOptions(dbPath));
            var poAfter = await verify.PurchaseOrders.AsNoTracking().SingleAsync(p => p.Id == poId);
            Assert.Equal(PurchaseOrderStatus.Completed, poAfter.Status);
            Assert.NotNull(poAfter.CompletedAt);
            Assert.Equal(6, poAfter.TotalQty);

            var productAfter = await verify.Products.AsNoTracking()
                .Include(p => p.Variants)
                .SingleAsync(p => p.Id == productId);
            Assert.Equal(16, productAfter.Variants.Single(v => v.Id == targetVariantId).Stock);
            Assert.Equal(5, productAfter.Variants.Single(v => v.Id != targetVariantId).Stock);
            Assert.Equal(21, productAfter.Stock);
            Assert.Equal(productAfter.TotalVariantStock, productAfter.Stock);

            var importLogs = await verify.StockLogs.AsNoTracking()
                .Where(l => l.Type == StockChangeType.Import && l.ReferenceId == $"PO#{poId}")
                .ToListAsync();
            Assert.Equal(2, importLogs.Count);
            var variantLog = Assert.Single(importLogs, l => l.VariantId == targetVariantId);
            Assert.Equal(6, variantLog.ChangeQty);
            Assert.Equal(10, variantLog.OldStock);
            Assert.Equal(16, variantLog.NewStock);
            var syncLog = Assert.Single(importLogs, l => l.VariantId == null);
            Assert.Equal(6, syncLog.ChangeQty);
            Assert.StartsWith("Sync từ variant", syncLog.Note);

            var importAudit = await verify.AuditLogs.AsNoTracking()
                .Where(a => a.Action == "Import" &&
                            a.EntityName == "PurchaseOrder" &&
                            a.EntityId == poId.ToString())
                .ToListAsync();
            Assert.Single(importAudit);
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    // =========================================================================
    // Invalid quantity lines must fail the whole PO explicitly (no silent skip)
    // =========================================================================
    [Theory]
    [InlineData(0)]
    [InlineData(-3)]
    public async Task CompletePO_PoWithNonPositiveQuantityLine_IsRejected_RollsBackWholePo(int invalidQty)
    {
        var dbPath = NewDbPath();
        try
        {
            int productId, poId;
            await using (var db = new AppDbContext(SqliteOptions(dbPath)))
            {
                await db.Database.MigrateAsync();
                var product = await AddPlainProductAsync(db, $"DB006 InvalidQty {invalidQty}", 7);

                var po = new PurchaseOrder
                {
                    SupplierName = "NCC DB006",
                    CreatedBy = "Manager Test",
                    TotalQty = 5 + invalidQty,
                    TotalCost = (5 + invalidQty) * 100_000L
                };
                po.Items.Add(new PurchaseOrderItem
                {
                    ProductId = product.Id,
                    VariantId = null,
                    Quantity = 5,
                    CostPrice = 100_000
                });
                po.Items.Add(new PurchaseOrderItem
                {
                    ProductId = product.Id,
                    VariantId = null,
                    Quantity = invalidQty,
                    CostPrice = 100_000
                });
                db.PurchaseOrders.Add(po);
                await db.SaveChangesAsync();
                productId = product.Id;
                poId = po.Id;
            }

            await using (var db = new AppDbContext(SqliteOptions(dbPath)))
            {
                var controller = BuildController(db);
                var result = await controller.CompletePO(poId);

                var redirect = Assert.IsType<RedirectToActionResult>(result);
                Assert.Equal(nameof(InventoryController.PurchaseOrders), redirect.ActionName);
                Assert.False(string.IsNullOrWhiteSpace(controller.TempData["Error"] as string));
                Assert.Null(controller.TempData["Success"]);
            }

            await using var verify = new AppDbContext(SqliteOptions(dbPath));
            var poAfter = await verify.PurchaseOrders.AsNoTracking().SingleAsync(p => p.Id == poId);
            Assert.Equal(PurchaseOrderStatus.Draft, poAfter.Status);
            Assert.Null(poAfter.CompletedAt);
            var productAfter = await verify.Products.AsNoTracking().SingleAsync(p => p.Id == productId);
            Assert.Equal(7, productAfter.Stock);
            Assert.Equal(0, await verify.StockLogs.AsNoTracking().CountAsync());
            Assert.Equal(0, await verify.AuditLogs.AsNoTracking().CountAsync());
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    [Fact]
    public async Task CompletePO_PoWithOnlyZeroQuantityLine_IsRejected_NoStockChange_PoStaysDraft()
    {
        var dbPath = NewDbPath();
        try
        {
            int productId, poId;
            await using (var db = new AppDbContext(SqliteOptions(dbPath)))
            {
                await db.Database.MigrateAsync();
                var product = await AddPlainProductAsync(db, "DB006 ZeroOnly", 7);
                var po = new PurchaseOrder
                {
                    SupplierName = "NCC DB006",
                    CreatedBy = "Manager Test",
                    TotalQty = 0,
                    TotalCost = 0
                };
                po.Items.Add(new PurchaseOrderItem
                {
                    ProductId = product.Id,
                    VariantId = null,
                    Quantity = 0,
                    CostPrice = 100_000
                });
                db.PurchaseOrders.Add(po);
                await db.SaveChangesAsync();
                productId = product.Id;
                poId = po.Id;
            }

            await using (var db = new AppDbContext(SqliteOptions(dbPath)))
            {
                var controller = BuildController(db);
                await controller.CompletePO(poId);
                Assert.False(string.IsNullOrWhiteSpace(controller.TempData["Error"] as string));
                Assert.Null(controller.TempData["Success"]);
            }

            await using var verify = new AppDbContext(SqliteOptions(dbPath));
            var poAfter = await verify.PurchaseOrders.AsNoTracking().SingleAsync(p => p.Id == poId);
            Assert.Equal(PurchaseOrderStatus.Draft, poAfter.Status);
            Assert.Null(poAfter.CompletedAt);
            Assert.Equal(7, (await verify.Products.AsNoTracking().SingleAsync(p => p.Id == productId)).Stock);
            Assert.Equal(0, await verify.StockLogs.AsNoTracking().CountAsync());
            Assert.Equal(0, await verify.AuditLogs.AsNoTracking().CountAsync());
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    [Fact]
    public async Task CompletePO_PoWithNoItems_IsRejected_NoStockChange_PoStaysDraft()
    {
        var dbPath = NewDbPath();
        try
        {
            int poId;
            await using (var db = new AppDbContext(SqliteOptions(dbPath)))
            {
                await db.Database.MigrateAsync();
                var po = new PurchaseOrder
                {
                    SupplierName = "NCC DB006 Empty",
                    CreatedBy = "Manager Test",
                    TotalQty = 0,
                    TotalCost = 0
                };
                db.PurchaseOrders.Add(po);
                await db.SaveChangesAsync();
                poId = po.Id;
            }

            await using (var db = new AppDbContext(SqliteOptions(dbPath)))
            {
                var controller = BuildController(db);
                await controller.CompletePO(poId);
                Assert.False(string.IsNullOrWhiteSpace(controller.TempData["Error"] as string));
                Assert.Null(controller.TempData["Success"]);
            }

            await using var verify = new AppDbContext(SqliteOptions(dbPath));
            var poAfter = await verify.PurchaseOrders.AsNoTracking().SingleAsync(p => p.Id == poId);
            Assert.Equal(PurchaseOrderStatus.Draft, poAfter.Status);
            Assert.Null(poAfter.CompletedAt);
            Assert.Equal(0, await verify.StockLogs.AsNoTracking().CountAsync());
            Assert.Equal(0, await verify.AuditLogs.AsNoTracking().CountAsync());
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    // =========================================================================
    // Success summary / TotalQty must match actually imported quantity
    // =========================================================================
    [Fact]
    public async Task CompletePO_StaleTotalQty_SyncsToImportedLinesAndReportsActualQuantity()
    {
        var dbPath = NewDbPath();
        try
        {
            int productId, poId;
            await using (var db = new AppDbContext(SqliteOptions(dbPath)))
            {
                await db.Database.MigrateAsync();
                var product = await AddPlainProductAsync(db, "DB006 StaleTotal", 7);
                var po = new PurchaseOrder
                {
                    SupplierName = "NCC DB006",
                    CreatedBy = "Manager Test",
                    TotalQty = 40,
                    TotalCost = 4 * 100_000L
                };
                po.Items.Add(new PurchaseOrderItem
                {
                    ProductId = product.Id,
                    VariantId = null,
                    Quantity = 4,
                    CostPrice = 100_000
                });
                db.PurchaseOrders.Add(po);
                await db.SaveChangesAsync();
                productId = product.Id;
                poId = po.Id;
            }

            string? success;
            await using (var db = new AppDbContext(SqliteOptions(dbPath)))
            {
                var controller = BuildController(db);
                await controller.CompletePO(poId);
                success = controller.TempData["Success"] as string;
                Assert.Null(controller.TempData["Error"]);
                Assert.NotNull(success);
                Assert.Contains("+4 sp", success);
                Assert.DoesNotContain("+40 sp", success);
            }

            await using var verify = new AppDbContext(SqliteOptions(dbPath));
            var poAfter = await verify.PurchaseOrders.AsNoTracking().SingleAsync(p => p.Id == poId);
            Assert.Equal(PurchaseOrderStatus.Completed, poAfter.Status);
            Assert.Equal(4, poAfter.TotalQty);
            Assert.Equal(11, (await verify.Products.AsNoTracking().SingleAsync(p => p.Id == productId)).Stock);
            var log = await verify.StockLogs.AsNoTracking().SingleAsync(l => l.Type == StockChangeType.Import);
            Assert.Equal(4, log.ChangeQty);
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    // =========================================================================
    // Service-level defensive validation and idempotency
    // =========================================================================
    [Fact]
    public async Task ImportFromPOAsync_NonPositiveQuantity_ThrowsBeforeMutating()
    {
        var dbPath = NewDbPath();
        try
        {
            int productId, poId;
            await using (var db = new AppDbContext(SqliteOptions(dbPath)))
            {
                await db.Database.MigrateAsync();
                var product = await AddPlainProductAsync(db, "DB006 Service Invalid", 7);
                var po = new PurchaseOrder
                {
                    SupplierName = "NCC DB006",
                    CreatedBy = "Manager Test",
                    TotalQty = -1,
                    TotalCost = 0
                };
                po.Items.Add(new PurchaseOrderItem
                {
                    ProductId = product.Id,
                    VariantId = null,
                    Quantity = -1,
                    CostPrice = 100_000
                });
                db.PurchaseOrders.Add(po);
                await db.SaveChangesAsync();
                productId = product.Id;
                poId = po.Id;
            }

            await using (var db = new AppDbContext(SqliteOptions(dbPath)))
            {
                var po = await db.PurchaseOrders.Include(p => p.Items).SingleAsync(p => p.Id == poId);
                var service = new StockService(db);

                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    service.ImportFromPOAsync(po, "admin@db006.test", "admin-db006"));

                Assert.False(db.ChangeTracker.HasChanges());
                await db.SaveChangesAsync();
            }

            await using var verify = new AppDbContext(SqliteOptions(dbPath));
            Assert.Equal(7, (await verify.Products.AsNoTracking().SingleAsync(p => p.Id == productId)).Stock);
            Assert.Equal(0, await verify.StockLogs.AsNoTracking().CountAsync());
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    [Fact]
    public async Task ImportFromPOAsync_RepeatedImportForSamePo_ThrowsWithoutDoubleImport()
    {
        var dbPath = NewDbPath();
        try
        {
            int productId, poId;
            await using (var db = new AppDbContext(SqliteOptions(dbPath)))
            {
                await db.Database.MigrateAsync();
                var product = await AddPlainProductAsync(db, "DB006 Service Idem", 5);
                var po = new PurchaseOrder
                {
                    SupplierName = "NCC DB006",
                    CreatedBy = "Manager Test",
                    TotalQty = 3,
                    TotalCost = 300_000
                };
                po.Items.Add(new PurchaseOrderItem
                {
                    ProductId = product.Id,
                    VariantId = null,
                    Quantity = 3,
                    CostPrice = 100_000
                });
                db.PurchaseOrders.Add(po);
                await db.SaveChangesAsync();
                productId = product.Id;
                poId = po.Id;
            }

            await using (var db = new AppDbContext(SqliteOptions(dbPath)))
            {
                var po = await db.PurchaseOrders.Include(p => p.Items).SingleAsync(p => p.Id == poId);
                var service = new StockService(db);

                await service.ImportFromPOAsync(po, "admin@db006.test", "admin-db006");
                await db.SaveChangesAsync();

                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    service.ImportFromPOAsync(po, "admin@db006.test", "admin-db006"));
                await db.SaveChangesAsync();
            }

            await using var verify = new AppDbContext(SqliteOptions(dbPath));
            Assert.Equal(8, (await verify.Products.AsNoTracking().SingleAsync(p => p.Id == productId)).Stock);
            var logs = await verify.StockLogs.AsNoTracking()
                .Where(l => l.Type == StockChangeType.Import && l.ReferenceId == $"PO#{poId}")
                .ToListAsync();
            var log = Assert.Single(logs);
            Assert.Equal(3, log.ChangeQty);
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    // =========================================================================
    // Sibling transition race: CancelPO vs CompletePO must not overwrite winner
    // =========================================================================
    [Fact]
    public async Task CompletePO_ConcurrentWithCancelPO_OnlyOneTransitionWinsConsistently()
    {
        var dbPath = NewDbPath();
        try
        {
            int productId, poId;
            await using (var db = new AppDbContext(SqliteOptions(dbPath)))
            {
                await db.Database.MigrateAsync();
                var product = await AddPlainProductAsync(db, "DB006 CompleteVsCancel", 7);
                var po = new PurchaseOrder
                {
                    SupplierName = "NCC DB006",
                    CreatedBy = "Manager Test",
                    TotalQty = 5,
                    TotalCost = 500_000
                };
                po.Items.Add(new PurchaseOrderItem
                {
                    ProductId = product.Id,
                    VariantId = null,
                    Quantity = 5,
                    CostPrice = 100_000
                });
                db.PurchaseOrders.Add(po);
                await db.SaveChangesAsync();
                productId = product.Id;
                poId = po.Id;
            }

            var barrier = new ReadBarrierState(2);
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            string? completeOutcome = null;
            string? cancelOutcome = null;

            var completeTask = Task.Run(async () =>
            {
                await using var db = new AppDbContext(SqliteOptions(dbPath, new PurchaseOrderReadBarrier(barrier)));
                var controller = BuildController(db, "admin-complete");
                await start.Task;
                await controller.CompletePO(poId);
                completeOutcome = controller.TempData["Success"] is not null
                    ? "success"
                    : controller.TempData["Error"] is not null ? "error" : "none";
            });
            var cancelTask = Task.Run(async () =>
            {
                await using var db = new AppDbContext(SqliteOptions(dbPath, new PurchaseOrderReadBarrier(barrier)));
                var controller = BuildController(db, "admin-cancel");
                await start.Task;
                await controller.CancelPO(poId);
                cancelOutcome = controller.TempData["Success"] is not null
                    ? "success"
                    : controller.TempData["Error"] is not null ? "error" : "none";
            });

            start.SetResult();
            await Task.WhenAll(completeTask, cancelTask);

            Assert.Equal(1, new[] { completeOutcome, cancelOutcome }.Count(o => o == "success"));
            Assert.Equal(1, new[] { completeOutcome, cancelOutcome }.Count(o => o == "error"));

            await using var verify = new AppDbContext(SqliteOptions(dbPath));
            var poAfter = await verify.PurchaseOrders.AsNoTracking().SingleAsync(p => p.Id == poId);
            var productAfter = await verify.Products.AsNoTracking().SingleAsync(p => p.Id == productId);
            var importLogs = await verify.StockLogs.AsNoTracking()
                .Where(l => l.Type == StockChangeType.Import && l.ReferenceId == $"PO#{poId}")
                .ToListAsync();
            var importAudit = await verify.AuditLogs.AsNoTracking()
                .Where(a => a.Action == "Import" &&
                            a.EntityName == "PurchaseOrder" &&
                            a.EntityId == poId.ToString())
                .ToListAsync();

            if (poAfter.Status == PurchaseOrderStatus.Completed)
            {
                Assert.Equal("success", completeOutcome);
                Assert.Equal("error", cancelOutcome);
                Assert.NotNull(poAfter.CompletedAt);
                Assert.Equal(12, productAfter.Stock);
                var log = Assert.Single(importLogs);
                Assert.Equal(5, log.ChangeQty);
                Assert.Single(importAudit);
            }
            else if (poAfter.Status == PurchaseOrderStatus.Cancelled)
            {
                Assert.Equal("error", completeOutcome);
                Assert.Equal("success", cancelOutcome);
                Assert.Null(poAfter.CompletedAt);
                Assert.Equal(7, productAfter.Stock);
                Assert.Empty(importLogs);
                Assert.Empty(importAudit);
            }
            else
            {
                Assert.Fail($"Expected Completed or Cancelled, got {poAfter.Status}.");
            }
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }
}

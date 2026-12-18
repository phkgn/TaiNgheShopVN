using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Web.Areas.Admin.Controllers;
using TaiNgheVN.Web.Areas.Admin.Models;
using TaiNgheVN.Web.Services;

namespace TaiNgheVN.Tests;

/// <summary>
/// Regression tests for ISSUE-STOCK-002: PurchaseOrder import must not allow a
/// product-level ("kho chung", VariantId = null) line for a product that has variants.
/// Invalid lines must be rejected at CreatePO and defensively at CompletePO /
/// ImportFromPOAsync, and valid variant imports must land in the right variant stock
/// and StockLog entries.
/// </summary>
public class AuditFix_ISSUE_STOCK_002_Tests
{
    private sealed class DummyTempDataProvider : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }

    private static (SqliteConnection Connection, AppDbContext Db) CreateSqliteDb()
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(connection)
            .Options;
        var db = new AppDbContext(options);
        db.Database.Migrate();
        return (connection, db);
    }

    private static InventoryController BuildController(AppDbContext db)
    {
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.NameIdentifier, "admin-stock-002"),
                new Claim(ClaimTypes.Name, "admin@stock002.test"),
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

    private static async Task<Product> AddVariantProductAsync(
        AppDbContext db, string name, params (string Sku, int Stock)[] variants)
    {
        var product = new Product
        {
            Name = name,
            Price = 1_000_000,
            Stock = variants.Sum(v => v.Stock)
        };
        foreach (var (sku, stock) in variants)
        {
            product.Variants.Add(new ProductVariant
            {
                SKU = sku,
                Color = "Đen",
                OptionName = "Mặc định",
                PriceType = "fixed",
                Price = 1_000_000,
                Stock = stock
            });
        }
        db.Products.Add(product);
        await db.SaveChangesAsync();
        return product;
    }

    private static async Task<Product> AddPlainProductAsync(AppDbContext db, string name, int stock)
    {
        var product = new Product { Name = name, Price = 1_000_000, Stock = stock };
        db.Products.Add(product);
        await db.SaveChangesAsync();
        return product;
    }

    private static async Task<PurchaseOrder> AddDraftPoAsync(
        AppDbContext db, params PurchaseOrderItem[] items)
    {
        var po = new PurchaseOrder
        {
            SupplierName = "NCC Test",
            CreatedBy = "Manager Test",
            TotalQty = items.Sum(i => i.Quantity),
            TotalCost = items.Sum(i => i.Quantity * i.CostPrice)
        };
        foreach (var item in items) po.Items.Add(item);
        db.PurchaseOrders.Add(po);
        await db.SaveChangesAsync();
        return po;
    }

    // =========================================================================
    // CreatePO option generation (view model)
    // =========================================================================

    [Fact]
    public void PurchaseOrderLineOptions_VariantProduct_ExposesOnlyConcreteVariants()
    {
        var variantProduct = new Product
        {
            Id = 10,
            Name = "Sony WH-1000XM5",
            Stock = 15,
            Variants = new List<ProductVariant>
            {
                new() { Id = 101, Color = "Đen", OptionName = "Mặc định", Stock = 5 },
                new() { Id = 102, Color = "Bạc", OptionName = "Mặc định", Stock = 10 }
            }
        };

        var options = PurchaseOrderLineOption.Build(new[] { variantProduct });

        Assert.Equal(new[] { 101, 102 }, options.Select(o => o.VariantId).ToArray());
        Assert.All(options, o =>
        {
            Assert.Equal(10, o.ProductId);
            Assert.Contains("Sony WH-1000XM5", o.Label);
        });
        Assert.Contains(options, o => o.Label.Contains("Đen") && o.Label.Contains("kho 5"));
        Assert.Contains(options, o => o.Label.Contains("Bạc") && o.Label.Contains("kho 10"));
        Assert.DoesNotContain(options, o => o.VariantId == 0);
        Assert.DoesNotContain(options, o => o.Label.Contains("kho chung"));
    }

    [Fact]
    public void PurchaseOrderLineOptions_PlainProduct_UsesProductLevelOption()
    {
        var plainProduct = new Product { Id = 20, Name = "Hộp đựng tai nghe", Stock = 8 };
        var variantProduct = new Product
        {
            Id = 30,
            Name = "Sony WH-1000XM5",
            Stock = 5,
            Variants = new List<ProductVariant> { new() { Id = 301, Color = "Đen", OptionName = "Mặc định", Stock = 5 } }
        };

        var options = PurchaseOrderLineOption.Build(new[] { plainProduct, variantProduct });

        var plainOption = Assert.Single(options, o => o.ProductId == 20);
        Assert.Equal(0, plainOption.VariantId);
        Assert.Contains("Hộp đựng tai nghe", plainOption.Label);
        Assert.Contains("kho chung", plainOption.Label);

        var variantOptions = options.Where(o => o.ProductId == 30).ToList();
        Assert.Single(variantOptions);
        Assert.Equal(301, variantOptions[0].VariantId);
        Assert.DoesNotContain(variantOptions, o => o.VariantId == 0);
    }

    // =========================================================================
    // CreatePO validation
    // =========================================================================

    [Fact]
    public async Task CreatePO_ProductLevelLine_ForVariantProduct_IsRejected_WithoutPersisting()
    {
        var (connection, db) = CreateSqliteDb();
        await using var _ = db;
        using var __ = connection;

        var product = await AddVariantProductAsync(db, "Sony WH-1000XM5", ("XM5-BLK", 5), ("XM5-SLV", 10));
        var controller = BuildController(db);

        var result = await controller.CreatePO(
            "NCC Test", null,
            new List<int> { product.Id },
            new List<int> { 0 },
            new List<int> { 20 },
            new List<long> { 5_000_000 });

        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal(nameof(InventoryController.CreatePO), redirect.ActionName);
        Assert.Null(controller.TempData["Success"]);
        Assert.False(string.IsNullOrWhiteSpace(controller.TempData["Error"] as string));
        Assert.Equal(0, await db.PurchaseOrders.AsNoTracking().CountAsync());
        Assert.Equal(0, await db.AuditLogs.AsNoTracking().CountAsync());
    }

    [Fact]
    public async Task CreatePO_MixedLines_WithInvalidProductLevelLine_RejectsWholePo()
    {
        var (connection, db) = CreateSqliteDb();
        await using var _ = db;
        using var __ = connection;

        var variantProduct = await AddVariantProductAsync(db, "Sony WH-1000XM5", ("XM5-BLK", 5));
        var plainProduct = await AddPlainProductAsync(db, "Hộp đựng tai nghe", 8);
        var controller = BuildController(db);

        var result = await controller.CreatePO(
            "NCC Test", null,
            new List<int> { plainProduct.Id, variantProduct.Id },
            new List<int> { 0, 0 },
            new List<int> { 4, 20 },
            new List<long> { 100_000, 5_000_000 });

        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal(nameof(InventoryController.CreatePO), redirect.ActionName);
        Assert.False(string.IsNullOrWhiteSpace(controller.TempData["Error"] as string));
        Assert.Null(controller.TempData["Success"]);
        Assert.Equal(0, await db.PurchaseOrders.AsNoTracking().CountAsync());
    }

    [Fact]
    public async Task CreatePO_VariantFromAnotherProduct_IsRejected_WithoutPersisting()
    {
        var (connection, db) = CreateSqliteDb();
        await using var _ = db;
        using var __ = connection;

        var productA = await AddVariantProductAsync(db, "Product A", ("PA-BLK", 5));
        var productB = await AddVariantProductAsync(db, "Product B", ("PB-BLK", 7));
        var foreignVariantId = productB.Variants.Single().Id;
        var controller = BuildController(db);

        var result = await controller.CreatePO(
            "NCC Test", null,
            new List<int> { productA.Id },
            new List<int> { foreignVariantId },
            new List<int> { 3 },
            new List<long> { 100_000 });

        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal(nameof(InventoryController.CreatePO), redirect.ActionName);
        Assert.False(string.IsNullOrWhiteSpace(controller.TempData["Error"] as string));
        Assert.Null(controller.TempData["Success"]);
        Assert.Equal(0, await db.PurchaseOrders.AsNoTracking().CountAsync());
    }

    [Fact]
    public async Task CreatePO_UnknownProductId_IsRejected_WithoutThrowingOrPersisting()
    {
        var (connection, db) = CreateSqliteDb();
        await using var _ = db;
        using var __ = connection;

        var controller = BuildController(db);

        var result = await controller.CreatePO(
            "NCC Test", null,
            new List<int> { 999_999 },
            new List<int> { 0 },
            new List<int> { 3 },
            new List<long> { 100_000 });

        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal(nameof(InventoryController.CreatePO), redirect.ActionName);
        Assert.False(string.IsNullOrWhiteSpace(controller.TempData["Error"] as string));
        Assert.Null(controller.TempData["Success"]);
        Assert.Equal(0, await db.PurchaseOrders.AsNoTracking().CountAsync());
    }

    [Fact]
    public async Task CreatePO_ValidVariantAndPlainProductLines_PersistCorrectTargets()
    {
        var (connection, db) = CreateSqliteDb();
        await using var _ = db;
        using var __ = connection;

        var variantProduct = await AddVariantProductAsync(db, "Sony WH-1000XM5", ("XM5-BLK", 5), ("XM5-SLV", 10));
        var variant = variantProduct.Variants.Single(v => v.SKU == "XM5-SLV");
        var plainProduct = await AddPlainProductAsync(db, "Hộp đựng tai nghe", 8);
        var controller = BuildController(db);

        var result = await controller.CreatePO(
            "NCC Test", "Ghi chú",
            new List<int> { variantProduct.Id, plainProduct.Id },
            new List<int> { variant.Id, 0 },
            new List<int> { 3, 4 },
            new List<long> { 100_000, 200_000 });

        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal(nameof(InventoryController.PurchaseOrders), redirect.ActionName);
        Assert.NotNull(controller.TempData["Success"]);
        Assert.Null(controller.TempData["Error"]);

        var po = await db.PurchaseOrders.Include(p => p.Items).AsNoTracking().SingleAsync();
        Assert.Equal(7, po.TotalQty);
        Assert.Equal(3 * 100_000L + 4 * 200_000L, po.TotalCost);
        var variantItem = Assert.Single(po.Items, i => i.ProductId == variantProduct.Id);
        Assert.Equal(variant.Id, variantItem.VariantId);
        Assert.Equal(3, variantItem.Quantity);
        var plainItem = Assert.Single(po.Items, i => i.ProductId == plainProduct.Id);
        Assert.Null(plainItem.VariantId);
        Assert.Equal(4, plainItem.Quantity);
    }

    // =========================================================================
    // ImportFromPOAsync defensive guard (service level)
    // =========================================================================

    [Fact]
    public async Task ImportFromPOAsync_ProductLevelLine_ForVariantProduct_ThrowsBeforeMutating()
    {
        var (connection, db) = CreateSqliteDb();
        await using var _ = db;
        using var __ = connection;

        var product = await AddVariantProductAsync(db, "Sony WH-1000XM5", ("XM5-BLK", 5), ("XM5-SLV", 10));
        var po = await AddDraftPoAsync(db,
            new PurchaseOrderItem { ProductId = product.Id, VariantId = null, Quantity = 20, CostPrice = 1_000_000 });
        db.ChangeTracker.Clear();

        var service = new StockService(db);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ImportFromPOAsync(po, "admin@stock002.test", "admin-stock-002"));

        Assert.False(db.ChangeTracker.HasChanges());
        await db.SaveChangesAsync();
        var reloaded = await db.Products.Include(p => p.Variants).AsNoTracking().SingleAsync(p => p.Id == product.Id);
        Assert.Equal(15, reloaded.Stock);
        Assert.Equal(new[] { 5, 10 }, reloaded.Variants.OrderBy(v => v.Id).Select(v => v.Stock).ToArray());
        Assert.Equal(0, await db.StockLogs.AsNoTracking().CountAsync());
    }

    [Fact]
    public async Task ImportFromPOAsync_MixedValidAndInvalidLines_ThrowsBeforeStagingAnyMutation()
    {
        var (connection, db) = CreateSqliteDb();
        await using var _ = db;
        using var __ = connection;

        var productA = await AddVariantProductAsync(db, "Product A", ("PA-BLK", 5));
        var productB = await AddVariantProductAsync(db, "Product B", ("PB-BLK", 7), ("PB-SLV", 8));
        var variantA = productA.Variants.Single();
        var po = await AddDraftPoAsync(db,
            new PurchaseOrderItem { ProductId = productA.Id, VariantId = variantA.Id, Quantity = 3, CostPrice = 100_000 },
            new PurchaseOrderItem { ProductId = productB.Id, VariantId = null, Quantity = 9, CostPrice = 100_000 });
        db.ChangeTracker.Clear();

        var service = new StockService(db);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ImportFromPOAsync(po, "admin@stock002.test", "admin-stock-002"));

        Assert.False(db.ChangeTracker.HasChanges());
        await db.SaveChangesAsync();
        Assert.Equal(5, (await db.Products.AsNoTracking().SingleAsync(p => p.Id == productA.Id)).Stock);
        Assert.Equal(5, (await db.ProductVariants.AsNoTracking().SingleAsync(v => v.Id == variantA.Id)).Stock);
        Assert.Equal(15, (await db.Products.AsNoTracking().SingleAsync(p => p.Id == productB.Id)).Stock);
        Assert.Equal(0, await db.StockLogs.AsNoTracking().CountAsync());
    }

    // =========================================================================
    // CompletePO end-to-end
    // =========================================================================

    [Fact]
    public async Task CompletePO_LegacyProductLevelPo_ForVariantProduct_IsRejected_PoStaysDraft_NoStockChange()
    {
        var (connection, db) = CreateSqliteDb();
        await using var _ = db;
        using var __ = connection;

        var product = await AddVariantProductAsync(db, "Sony WH-1000XM5", ("XM5-BLK", 5), ("XM5-SLV", 10));
        var po = await AddDraftPoAsync(db,
            new PurchaseOrderItem { ProductId = product.Id, VariantId = null, Quantity = 20, CostPrice = 5_000_000 });
        var controller = BuildController(db);

        var result = await controller.CompletePO(po.Id);

        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal(nameof(InventoryController.PurchaseOrders), redirect.ActionName);
        Assert.False(string.IsNullOrWhiteSpace(controller.TempData["Error"] as string));
        Assert.Null(controller.TempData["Success"]);

        db.ChangeTracker.Clear();
        var poAfter = await db.PurchaseOrders.AsNoTracking().SingleAsync(p => p.Id == po.Id);
        Assert.Equal(PurchaseOrderStatus.Draft, poAfter.Status);
        Assert.Null(poAfter.CompletedAt);
        var productAfter = await db.Products.Include(p => p.Variants).AsNoTracking().SingleAsync(p => p.Id == product.Id);
        Assert.Equal(15, productAfter.Stock);
        Assert.Equal(new[] { 5, 10 }, productAfter.Variants.OrderBy(v => v.Id).Select(v => v.Stock).ToArray());
        Assert.Equal(0, await db.StockLogs.AsNoTracking().CountAsync());
        Assert.Equal(0, await db.AuditLogs.AsNoTracking().CountAsync());
    }

    [Fact]
    public async Task CompletePO_LegacyCleanedDeletedVariant_IsRejected_PoStaysDraft_NoStockChange()
    {
        var (connection, db) = CreateSqliteDb();
        await using var _ = db;
        using var __ = connection;

        var product = await AddVariantProductAsync(db, "Sony WH-1000XM5", ("XM5-BLK", 5), ("XM5-SLV", 10));
        var deletedVariant = product.Variants.Single(v => v.SKU == "XM5-BLK");
        var remainingVariant = product.Variants.Single(v => v.SKU == "XM5-SLV");
        // Legacy row: after ISSUE-DB-007 cleanup, a PO line whose variant was deleted has
        // VariantId = NULL (previously 0 sentinel). Product still has another variant, so
        // product-level import must be explicitly rejected.
        var po = await AddDraftPoAsync(db,
            new PurchaseOrderItem { ProductId = product.Id, VariantId = null, Quantity = 4, CostPrice = 5_000_000 });

        db.ProductVariants.Remove(deletedVariant);
        product.Stock = remainingVariant.Stock;
        await db.SaveChangesAsync();

        var controller = BuildController(db);

        var result = await controller.CompletePO(po.Id);

        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal(nameof(InventoryController.PurchaseOrders), redirect.ActionName);
        Assert.False(string.IsNullOrWhiteSpace(controller.TempData["Error"] as string));
        Assert.Null(controller.TempData["Success"]);

        db.ChangeTracker.Clear();
        var poAfter = await db.PurchaseOrders.AsNoTracking().SingleAsync(p => p.Id == po.Id);
        Assert.Equal(PurchaseOrderStatus.Draft, poAfter.Status);
        var productAfter = await db.Products.Include(p => p.Variants).AsNoTracking().SingleAsync(p => p.Id == product.Id);
        Assert.Equal(10, productAfter.Stock);
        Assert.Equal(10, productAfter.Variants.Single(v => v.Id == remainingVariant.Id).Stock);
        Assert.Equal(0, await db.StockLogs.AsNoTracking().CountAsync());
        Assert.Equal(0, await db.AuditLogs.AsNoTracking().CountAsync());
    }

    [Fact]
    public async Task CompletePO_VariantFromAnotherProduct_IsRejected_PoStaysDraft_NoStockChange()
    {
        var (connection, db) = CreateSqliteDb();
        await using var _ = db;
        using var __ = connection;

        var productA = await AddVariantProductAsync(db, "Product A", ("PA-BLK", 5));
        var productB = await AddVariantProductAsync(db, "Product B", ("PB-BLK", 8));
        var foreignVariant = productB.Variants.Single();
        var po = await AddDraftPoAsync(db,
            new PurchaseOrderItem { ProductId = productA.Id, VariantId = foreignVariant.Id, Quantity = 3, CostPrice = 100_000 });
        var controller = BuildController(db);

        var result = await controller.CompletePO(po.Id);

        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal(nameof(InventoryController.PurchaseOrders), redirect.ActionName);
        Assert.False(string.IsNullOrWhiteSpace(controller.TempData["Error"] as string));
        Assert.Null(controller.TempData["Success"]);

        db.ChangeTracker.Clear();
        var poAfter = await db.PurchaseOrders.AsNoTracking().SingleAsync(p => p.Id == po.Id);
        Assert.Equal(PurchaseOrderStatus.Draft, poAfter.Status);
        Assert.Equal(5, (await db.Products.AsNoTracking().SingleAsync(p => p.Id == productA.Id)).Stock);
        Assert.Equal(8, (await db.ProductVariants.AsNoTracking().SingleAsync(v => v.Id == foreignVariant.Id)).Stock);
        Assert.Equal(0, await db.StockLogs.AsNoTracking().CountAsync());
        Assert.Equal(0, await db.AuditLogs.AsNoTracking().CountAsync());
    }

    [Fact]
    public async Task CompletePO_ValidVariantPo_ImportsIntoVariantStock_SyncsProduct_AndLogsImport()
    {
        var (connection, db) = CreateSqliteDb();
        await using var _ = db;
        using var __ = connection;

        var product = await AddVariantProductAsync(db, "Sony WH-1000XM5", ("XM5-BLK", 5), ("XM5-SLV", 10));
        var targetVariant = product.Variants.Single(v => v.SKU == "XM5-SLV");
        var otherVariant = product.Variants.Single(v => v.SKU == "XM5-BLK");
        var po = await AddDraftPoAsync(db,
            new PurchaseOrderItem { ProductId = product.Id, VariantId = targetVariant.Id, Quantity = 6, CostPrice = 5_000_000 });
        var controller = BuildController(db);

        var result = await controller.CompletePO(po.Id);

        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal(nameof(InventoryController.PurchaseOrders), redirect.ActionName);
        Assert.NotNull(controller.TempData["Success"]);
        Assert.Null(controller.TempData["Error"]);

        db.ChangeTracker.Clear();
        var poAfter = await db.PurchaseOrders.AsNoTracking().SingleAsync(p => p.Id == po.Id);
        Assert.Equal(PurchaseOrderStatus.Completed, poAfter.Status);
        Assert.NotNull(poAfter.CompletedAt);

        var productAfter = await db.Products.Include(p => p.Variants).AsNoTracking().SingleAsync(p => p.Id == product.Id);
        Assert.Equal(16, productAfter.Variants.Single(v => v.Id == targetVariant.Id).Stock);
        Assert.Equal(5, productAfter.Variants.Single(v => v.Id == otherVariant.Id).Stock);
        Assert.Equal(21, productAfter.Stock);
        Assert.Equal(productAfter.TotalVariantStock, productAfter.Stock);

        var logs = await db.StockLogs.AsNoTracking().OrderBy(l => l.Id).ToListAsync();
        Assert.Equal(2, logs.Count);
        var variantLog = Assert.Single(logs, l => l.VariantId == targetVariant.Id);
        Assert.Equal(product.Id, variantLog.ProductId);
        Assert.Equal(6, variantLog.ChangeQty);
        Assert.Equal(10, variantLog.OldStock);
        Assert.Equal(16, variantLog.NewStock);
        Assert.Equal(StockChangeType.Import, variantLog.Type);
        Assert.Equal($"PO#{po.Id}", variantLog.ReferenceId);
        var syncLog = Assert.Single(logs, l => l.VariantId == null);
        Assert.Equal(product.Id, syncLog.ProductId);
        Assert.Equal(6, syncLog.ChangeQty);
        Assert.Equal(15, syncLog.OldStock);
        Assert.Equal(21, syncLog.NewStock);
        Assert.Equal(StockChangeType.Import, syncLog.Type);
        Assert.Equal($"PO#{po.Id}", syncLog.ReferenceId);
        Assert.StartsWith("Sync từ variant", syncLog.Note);
    }

    [Fact]
    public async Task CompletePO_PlainProductPo_ImportsIntoProductStock_AndLogsImport()
    {
        var (connection, db) = CreateSqliteDb();
        await using var _ = db;
        using var __ = connection;

        var product = await AddPlainProductAsync(db, "Hộp đựng tai nghe", 7);
        var po = await AddDraftPoAsync(db,
            new PurchaseOrderItem { ProductId = product.Id, VariantId = null, Quantity = 5, CostPrice = 100_000 });
        var controller = BuildController(db);

        var result = await controller.CompletePO(po.Id);

        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal(nameof(InventoryController.PurchaseOrders), redirect.ActionName);
        Assert.NotNull(controller.TempData["Success"]);
        Assert.Null(controller.TempData["Error"]);

        db.ChangeTracker.Clear();
        var productAfter = await db.Products.AsNoTracking().SingleAsync(p => p.Id == product.Id);
        Assert.Equal(12, productAfter.Stock);
        var log = Assert.Single(await db.StockLogs.AsNoTracking().ToListAsync());
        Assert.Equal(product.Id, log.ProductId);
        Assert.Null(log.VariantId);
        Assert.Equal(5, log.ChangeQty);
        Assert.Equal(7, log.OldStock);
        Assert.Equal(12, log.NewStock);
        Assert.Equal(StockChangeType.Import, log.Type);
        Assert.Equal($"PO#{po.Id}", log.ReferenceId);
    }
}

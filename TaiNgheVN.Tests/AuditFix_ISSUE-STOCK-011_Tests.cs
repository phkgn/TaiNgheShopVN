using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Web.Services;
using AdminInventoryController = TaiNgheVN.Web.Areas.Admin.Controllers.InventoryController;

namespace TaiNgheVN.Tests;

/// <summary>
/// Regression tests for ISSUE-STOCK-011: StockService.AdjustAsync must not silently no-op
/// for missing products/variants or mismatched variants, InventoryController.Adjust must
/// report an error without writing a false AuditLog/Success, product-level adjust on a
/// variant product must be rejected, and successful adjusts must audit the actual saved
/// old/new stock values. All harnesses use real EF migrations (MigrateAsync, DB-011).
/// </summary>
public class AuditFix_ISSUE_STOCK_011_Tests
{
    private const string AdminId = "stock011-admin";
    private const string AdminEmail = "admin@stock011.test";

    private sealed class DummyTempDataProvider : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }

    private static DbContextOptions<AppDbContext> SqliteOptions(string dbPath)
        => new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={dbPath};Default Timeout=30")
            .Options;

    private static string NewDbPath()
        => Path.Combine(Path.GetTempPath(), $"tainghevn-stock011-{Guid.NewGuid():N}.db");

    private static void DeleteDb(string dbPath)
    {
        SqliteConnection.ClearAllPools();
        foreach (var suffix in new[] { "", "-shm", "-wal" })
        {
            var file = dbPath + suffix;
            if (File.Exists(file)) File.Delete(file);
        }
    }

    private static DefaultHttpContext BuildHttp()
    {
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.NameIdentifier, AdminId),
                new Claim(ClaimTypes.Name, AdminEmail),
                new Claim(ClaimTypes.Role, "Admin")
            }, "TestAuth"))
        };
        http.Connection.RemoteIpAddress = System.Net.IPAddress.Parse("198.51.100.11");
        return http;
    }

    private static AdminInventoryController BuildController(AppDbContext db, DefaultHttpContext http)
        => new(
            db,
            new StockService(db),
            new AuditLogger(db, new HttpContextAccessor { HttpContext = http }))
        {
            ControllerContext = new ControllerContext { HttpContext = http },
            TempData = new TempDataDictionary(http, new DummyTempDataProvider())
        };

    private static async Task<int> SeedPlainProductAsync(string dbPath, string name, int stock)
    {
        await using var db = new AppDbContext(SqliteOptions(dbPath));
        await db.Database.MigrateAsync();
        var product = new Product { Name = name, Price = 1_000_000, Stock = stock };
        db.Products.Add(product);
        await db.SaveChangesAsync();
        return product.Id;
    }

    private static async Task<(int ProductId, int VariantAId, int VariantBId)> SeedVariantProductAsync(
        string dbPath, string name, int stockA, int stockB)
    {
        await using var db = new AppDbContext(SqliteOptions(dbPath));
        await db.Database.MigrateAsync();
        var product = new Product
        {
            Name = name,
            Price = 1_000_000,
            Stock = stockA + stockB
        };
        var variantA = new ProductVariant
        {
            SKU = $"STK011-A-{Guid.NewGuid():N}",
            Color = "Đen",
            OptionName = "Mặc định",
            PriceType = "fixed",
            Price = 1_000_000,
            Stock = stockA
        };
        var variantB = new ProductVariant
        {
            SKU = $"STK011-B-{Guid.NewGuid():N}",
            Color = "Bạc",
            OptionName = "Mặc định",
            PriceType = "fixed",
            Price = 1_100_000,
            Stock = stockB
        };
        product.Variants.Add(variantA);
        product.Variants.Add(variantB);
        product.SyncStockFromVariants();
        db.Products.Add(product);
        await db.SaveChangesAsync();
        return (product.Id, variantA.Id, variantB.Id);
    }

    // =====================================================================
    // Service contract: explicit errors instead of silent no-op.
    // =====================================================================

    [Fact]
    public async Task AdjustAsync_MissingProduct_ThrowsInsteadOfSilentNoop()
    {
        var dbPath = NewDbPath();
        try
        {
            await SeedPlainProductAsync(dbPath, "STK011 Missing Product Seed", 10);

            await using (var db = new AppDbContext(SqliteOptions(dbPath)))
            {
                var service = new StockService(db);
                var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                    () => service.AdjustAsync(987_654, 0, 99, "admin", AdminId, "missing product"));
                Assert.False(string.IsNullOrWhiteSpace(ex.Message));
            }

            await using var verify = new AppDbContext(SqliteOptions(dbPath));
            Assert.Equal(0, await verify.StockLogs.AsNoTracking().CountAsync());
            Assert.Equal(0, await verify.AuditLogs.AsNoTracking().CountAsync());
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    [Fact]
    public async Task AdjustAsync_MissingVariant_ThrowsInsteadOfSilentNoop()
    {
        var dbPath = NewDbPath();
        try
        {
            var (productId, variantAId, variantBId) =
                await SeedVariantProductAsync(dbPath, "STK011 Missing Variant Seed", 3, 4);

            await using (var db = new AppDbContext(SqliteOptions(dbPath)))
            {
                var service = new StockService(db);
                var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                    () => service.AdjustAsync(productId, 999_999, 9, "admin", AdminId, "missing variant"));
                Assert.False(string.IsNullOrWhiteSpace(ex.Message));
            }

            await using var verify = new AppDbContext(SqliteOptions(dbPath));
            var product = await verify.Products.AsNoTracking()
                .Include(p => p.Variants)
                .SingleAsync(p => p.Id == productId);
            Assert.Equal(7, product.Stock);
            Assert.Equal(3, product.Variants.Single(v => v.Id == variantAId).Stock);
            Assert.Equal(4, product.Variants.Single(v => v.Id == variantBId).Stock);
            Assert.Equal(0, await verify.StockLogs.AsNoTracking().CountAsync());
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    [Fact]
    public async Task AdjustAsync_VariantFromDifferentProduct_ThrowsInsteadOfSilentNoop()
    {
        var dbPath = NewDbPath();
        try
        {
            var (productAId, variantAId, _) =
                await SeedVariantProductAsync(dbPath, "STK011 Product A", 5, 1);
            var (productBId, _, variantBId) =
                await SeedVariantProductAsync(dbPath, "STK011 Product B", 2, 6);

            await using (var db = new AppDbContext(SqliteOptions(dbPath)))
            {
                var service = new StockService(db);
                var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                    () => service.AdjustAsync(productAId, variantBId, 9, "admin", AdminId, "wrong product variant"));
                Assert.False(string.IsNullOrWhiteSpace(ex.Message));
            }

            await using var verify = new AppDbContext(SqliteOptions(dbPath));
            var productA = await verify.Products.AsNoTracking()
                .Include(p => p.Variants)
                .SingleAsync(p => p.Id == productAId);
            var productB = await verify.Products.AsNoTracking()
                .Include(p => p.Variants)
                .SingleAsync(p => p.Id == productBId);
            Assert.Equal(6, productA.Stock);
            Assert.Equal(5, productA.Variants.Single(v => v.Id == variantAId).Stock);
            Assert.Equal(8, productB.Stock);
            Assert.Equal(6, productB.Variants.Single(v => v.Id == variantBId).Stock);
            Assert.Equal(0, await verify.StockLogs.AsNoTracking().CountAsync());
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    [Fact]
    public async Task AdjustAsync_ProductLevelOnVariantProduct_RejectsAndPreservesInvariant()
    {
        var dbPath = NewDbPath();
        try
        {
            var (productId, variantAId, variantBId) =
                await SeedVariantProductAsync(dbPath, "STK011 Variant Product Guard", 3, 4);

            await using (var db = new AppDbContext(SqliteOptions(dbPath)))
            {
                var service = new StockService(db);
                var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                    () => service.AdjustAsync(productId, 0, 999, "admin", AdminId, "forged product-level"));
                Assert.False(string.IsNullOrWhiteSpace(ex.Message));
            }

            await using var verify = new AppDbContext(SqliteOptions(dbPath));
            var product = await verify.Products.AsNoTracking()
                .Include(p => p.Variants)
                .SingleAsync(p => p.Id == productId);
            Assert.Equal(7, product.Stock);
            Assert.Equal(7, product.TotalVariantStock);
            Assert.Equal(7, product.EffectiveStock);
            Assert.Equal(3, product.Variants.Single(v => v.Id == variantAId).Stock);
            Assert.Equal(4, product.Variants.Single(v => v.Id == variantBId).Stock);
            Assert.Equal(0, await verify.StockLogs.AsNoTracking().CountAsync());
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    [Fact]
    public async Task AdjustAsync_NegativeVariantId_RejectsAndCreatesNoLog()
    {
        var dbPath = NewDbPath();
        try
        {
            var productId = await SeedPlainProductAsync(dbPath, "STK011 Negative VariantId Seed", 10);

            await using (var db = new AppDbContext(SqliteOptions(dbPath)))
            {
                var service = new StockService(db);
                var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                    () => service.AdjustAsync(productId, -1, 4, "admin", AdminId, "negative variant id"));
                Assert.False(string.IsNullOrWhiteSpace(ex.Message));
            }

            await using var verify = new AppDbContext(SqliteOptions(dbPath));
            Assert.Equal(10, (await verify.Products.AsNoTracking().SingleAsync(p => p.Id == productId)).Stock);
            Assert.Equal(0, await verify.StockLogs.AsNoTracking().CountAsync());
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(-25)]
    public async Task AdjustAsync_NegativeNewStock_RejectedWithoutMutation(int negativeStock)
    {
        var dbPath = NewDbPath();
        try
        {
            var (productId, variantAId, variantBId) =
                await SeedVariantProductAsync(dbPath, "STK011 Negative Stock Seed", 3, 4);

            await using (var db = new AppDbContext(SqliteOptions(dbPath)))
            {
                var service = new StockService(db);
                await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
                    () => service.AdjustAsync(productId, variantAId, negativeStock, "admin", AdminId, "neg variant"));
                await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
                    () => service.AdjustAsync(productId, 0, negativeStock, "admin", AdminId, "neg product"));
            }

            await using var verify = new AppDbContext(SqliteOptions(dbPath));
            var product = await verify.Products.AsNoTracking()
                .Include(p => p.Variants)
                .SingleAsync(p => p.Id == productId);
            Assert.Equal(7, product.Stock);
            Assert.Equal(3, product.Variants.Single(v => v.Id == variantAId).Stock);
            Assert.Equal(4, product.Variants.Single(v => v.Id == variantBId).Stock);
            Assert.Equal(0, await verify.StockLogs.AsNoTracking().CountAsync());
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    // =====================================================================
    // Controller contract: errors -> TempData Error, no Success/AuditLog.
    // =====================================================================

    [Fact]
    public async Task Adjust_MissingProduct_ReturnsErrorNoSuccessNoAuditLog()
    {
        var dbPath = NewDbPath();
        try
        {
            var seededId = await SeedPlainProductAsync(dbPath, "STK011 Controller Missing Product", 10);

            await using (var db = new AppDbContext(SqliteOptions(dbPath)))
            {
                var http = BuildHttp();
                var controller = BuildController(db, http);
                var result = await controller.Adjust(987_654, 0, 99, "missing product");
                var redirect = Assert.IsType<RedirectToActionResult>(result);
                Assert.Equal(nameof(AdminInventoryController.Index), redirect.ActionName);
                Assert.Null(controller.TempData["Success"]);
                var error = Assert.IsType<string>(controller.TempData["Error"]);
                Assert.False(string.IsNullOrWhiteSpace(error));
            }

            await using var verify = new AppDbContext(SqliteOptions(dbPath));
            Assert.Equal(10, (await verify.Products.AsNoTracking().SingleAsync(p => p.Id == seededId)).Stock);
            Assert.Equal(0, await verify.StockLogs.AsNoTracking().CountAsync());
            Assert.Equal(0, await verify.AuditLogs.AsNoTracking().CountAsync());
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    [Fact]
    public async Task Adjust_MissingVariant_ReturnsErrorNoSuccessNoAuditLog()
    {
        var dbPath = NewDbPath();
        try
        {
            var (productId, variantAId, variantBId) =
                await SeedVariantProductAsync(dbPath, "STK011 Controller Missing Variant", 3, 4);

            await using (var db = new AppDbContext(SqliteOptions(dbPath)))
            {
                var http = BuildHttp();
                var controller = BuildController(db, http);
                var result = await controller.Adjust(productId, 999_999, 9, "missing variant");
                var redirect = Assert.IsType<RedirectToActionResult>(result);
                Assert.Equal(nameof(AdminInventoryController.Index), redirect.ActionName);
                Assert.Null(controller.TempData["Success"]);
                var error = Assert.IsType<string>(controller.TempData["Error"]);
                Assert.False(string.IsNullOrWhiteSpace(error));
            }

            await using var verify = new AppDbContext(SqliteOptions(dbPath));
            var product = await verify.Products.AsNoTracking()
                .Include(p => p.Variants)
                .SingleAsync(p => p.Id == productId);
            Assert.Equal(7, product.Stock);
            Assert.Equal(3, product.Variants.Single(v => v.Id == variantAId).Stock);
            Assert.Equal(4, product.Variants.Single(v => v.Id == variantBId).Stock);
            Assert.Equal(0, await verify.StockLogs.AsNoTracking().CountAsync());
            Assert.Equal(0, await verify.AuditLogs.AsNoTracking().CountAsync());
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    [Fact]
    public async Task Adjust_VariantFromDifferentProduct_ReturnsErrorNoSuccessNoAuditLog()
    {
        var dbPath = NewDbPath();
        try
        {
            var (productAId, variantAId, _) =
                await SeedVariantProductAsync(dbPath, "STK011 Controller Product A", 5, 1);
            var (productBId, _, variantBId) =
                await SeedVariantProductAsync(dbPath, "STK011 Controller Product B", 2, 6);

            await using (var db = new AppDbContext(SqliteOptions(dbPath)))
            {
                var http = BuildHttp();
                var controller = BuildController(db, http);
                var result = await controller.Adjust(productAId, variantBId, 9, "wrong product variant");
                var redirect = Assert.IsType<RedirectToActionResult>(result);
                Assert.Equal(nameof(AdminInventoryController.Index), redirect.ActionName);
                Assert.Null(controller.TempData["Success"]);
                var error = Assert.IsType<string>(controller.TempData["Error"]);
                Assert.False(string.IsNullOrWhiteSpace(error));
            }

            await using var verify = new AppDbContext(SqliteOptions(dbPath));
            var productA = await verify.Products.AsNoTracking()
                .Include(p => p.Variants)
                .SingleAsync(p => p.Id == productAId);
            var productB = await verify.Products.AsNoTracking()
                .Include(p => p.Variants)
                .SingleAsync(p => p.Id == productBId);
            Assert.Equal(6, productA.Stock);
            Assert.Equal(5, productA.Variants.Single(v => v.Id == variantAId).Stock);
            Assert.Equal(8, productB.Stock);
            Assert.Equal(6, productB.Variants.Single(v => v.Id == variantBId).Stock);
            Assert.Equal(0, await verify.StockLogs.AsNoTracking().CountAsync());
            Assert.Equal(0, await verify.AuditLogs.AsNoTracking().CountAsync());
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    [Fact]
    public async Task Adjust_ProductLevelOnVariantProduct_ReturnsErrorNoAuditAndKeepsProductStock()
    {
        var dbPath = NewDbPath();
        try
        {
            var (productId, variantAId, variantBId) =
                await SeedVariantProductAsync(dbPath, "STK011 Controller Variant Product", 3, 4);

            await using (var db = new AppDbContext(SqliteOptions(dbPath)))
            {
                var http = BuildHttp();
                var controller = BuildController(db, http);
                var result = await controller.Adjust(productId, 0, 999, "forged product-level");
                var redirect = Assert.IsType<RedirectToActionResult>(result);
                Assert.Equal(nameof(AdminInventoryController.Index), redirect.ActionName);
                Assert.Null(controller.TempData["Success"]);
                var error = Assert.IsType<string>(controller.TempData["Error"]);
                Assert.False(string.IsNullOrWhiteSpace(error));
            }

            await using var verify = new AppDbContext(SqliteOptions(dbPath));
            var product = await verify.Products.AsNoTracking()
                .Include(p => p.Variants)
                .SingleAsync(p => p.Id == productId);
            Assert.Equal(7, product.Stock);
            Assert.Equal(7, product.TotalVariantStock);
            Assert.Equal(3, product.Variants.Single(v => v.Id == variantAId).Stock);
            Assert.Equal(4, product.Variants.Single(v => v.Id == variantBId).Stock);
            Assert.Equal(0, await verify.StockLogs.AsNoTracking().CountAsync());
            Assert.Equal(0, await verify.AuditLogs.AsNoTracking().CountAsync());
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    [Fact]
    public async Task Adjust_NegativeNewStock_ReturnsErrorNoSuccessNoAuditLog()
    {
        var dbPath = NewDbPath();
        try
        {
            var productId = await SeedPlainProductAsync(dbPath, "STK011 Controller Negative Stock", 10);

            await using (var db = new AppDbContext(SqliteOptions(dbPath)))
            {
                var http = BuildHttp();
                var controller = BuildController(db, http);
                var result = await controller.Adjust(productId, 0, -5, "negative");
                var redirect = Assert.IsType<RedirectToActionResult>(result);
                Assert.Equal(nameof(AdminInventoryController.Index), redirect.ActionName);
                Assert.Null(controller.TempData["Success"]);
                var error = Assert.IsType<string>(controller.TempData["Error"]);
                Assert.False(string.IsNullOrWhiteSpace(error));
            }

            await using var verify = new AppDbContext(SqliteOptions(dbPath));
            Assert.Equal(10, (await verify.Products.AsNoTracking().SingleAsync(p => p.Id == productId)).Stock);
            Assert.Equal(0, await verify.StockLogs.AsNoTracking().CountAsync());
            Assert.Equal(0, await verify.AuditLogs.AsNoTracking().CountAsync());
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    // =====================================================================
    // Success path: audit must persist the actual saved old/new stock values.
    // =====================================================================

    [Fact]
    public async Task Adjust_PlainProductSuccess_PersistsActualOldNewStockAndAuditValues()
    {
        var dbPath = NewDbPath();
        try
        {
            var productId = await SeedPlainProductAsync(dbPath, "STK011 Plain Success", 10);

            await using (var db = new AppDbContext(SqliteOptions(dbPath)))
            {
                var http = BuildHttp();
                var controller = BuildController(db, http);
                var result = await controller.Adjust(productId, 0, 8, "Kiểm kê thực tế");
                var redirect = Assert.IsType<RedirectToActionResult>(result);
                Assert.Equal(nameof(AdminInventoryController.Index), redirect.ActionName);
                Assert.Null(controller.TempData["Error"]);
                Assert.NotNull(controller.TempData["Success"]);
            }

            await using var verify = new AppDbContext(SqliteOptions(dbPath));
            Assert.Equal(8, (await verify.Products.AsNoTracking().SingleAsync(p => p.Id == productId)).Stock);

            var stockLog = await verify.StockLogs.AsNoTracking().SingleAsync(l => l.ProductId == productId);
            Assert.Equal(StockChangeType.Adjust, stockLog.Type);
            Assert.Null(stockLog.VariantId);
            Assert.Equal(10, stockLog.OldStock);
            Assert.Equal(8, stockLog.NewStock);
            Assert.Equal(-2, stockLog.ChangeQty);
            Assert.Equal(AdminEmail, stockLog.PerformedBy);
            Assert.Equal(AdminId, stockLog.UserId);
            Assert.Equal("Kiểm kê thực tế", stockLog.Note);

            var audit = await verify.AuditLogs.AsNoTracking().SingleAsync();
            Assert.Equal("Update", audit.Action);
            Assert.Equal("Product", audit.EntityName);
            Assert.Equal(productId.ToString(), audit.EntityId);
            Assert.Equal(AdminId, audit.UserId);
            Assert.Equal(AdminEmail, audit.UserName);
            using var oldDoc = JsonDocument.Parse(audit.OldValuesJson!);
            Assert.Equal(10, oldDoc.RootElement.GetProperty("OldStock").GetInt32());
            Assert.Equal(10, oldDoc.RootElement.GetProperty("OldProductStock").GetInt32());
            using var newDoc = JsonDocument.Parse(audit.NewValuesJson!);
            Assert.Equal(8, newDoc.RootElement.GetProperty("NewStock").GetInt32());
            Assert.Equal(8, newDoc.RootElement.GetProperty("NewProductStock").GetInt32());
            Assert.Equal("Kiểm kê thực tế", newDoc.RootElement.GetProperty("Note").GetString());
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    [Fact]
    public async Task Adjust_VariantSuccess_PersistsVariantAndProductStockAndAuditValues()
    {
        var dbPath = NewDbPath();
        try
        {
            var (productId, variantAId, variantBId) =
                await SeedVariantProductAsync(dbPath, "STK011 Variant Success", 5, 3);

            await using (var db = new AppDbContext(SqliteOptions(dbPath)))
            {
                var http = BuildHttp();
                var controller = BuildController(db, http);
                var result = await controller.Adjust(productId, variantAId, 9, "Kiểm kê biến thể");
                var redirect = Assert.IsType<RedirectToActionResult>(result);
                Assert.Equal(nameof(AdminInventoryController.Index), redirect.ActionName);
                Assert.Null(controller.TempData["Error"]);
                Assert.NotNull(controller.TempData["Success"]);
            }

            await using var verify = new AppDbContext(SqliteOptions(dbPath));
            var product = await verify.Products.AsNoTracking()
                .Include(p => p.Variants)
                .SingleAsync(p => p.Id == productId);
            Assert.Equal(9, product.Variants.Single(v => v.Id == variantAId).Stock);
            Assert.Equal(3, product.Variants.Single(v => v.Id == variantBId).Stock);
            Assert.Equal(12, product.Stock);
            Assert.Equal(12, product.TotalVariantStock);

            var logs = await verify.StockLogs.AsNoTracking()
                .Where(l => l.ProductId == productId)
                .OrderBy(l => l.Id)
                .ToListAsync();
            Assert.Equal(2, logs.Count);
            var variantLog = logs.Single(l => l.VariantId == variantAId);
            Assert.Equal(StockChangeType.Adjust, variantLog.Type);
            Assert.Equal(5, variantLog.OldStock);
            Assert.Equal(9, variantLog.NewStock);
            Assert.Equal(4, variantLog.ChangeQty);
            Assert.Equal("Kiểm kê biến thể", variantLog.Note);
            var productLog = logs.Single(l => l.VariantId == null);
            Assert.Equal(StockChangeType.Adjust, productLog.Type);
            Assert.Equal(8, productLog.OldStock);
            Assert.Equal(12, productLog.NewStock);
            Assert.Equal(4, productLog.ChangeQty);
            Assert.Contains("Sync từ variant", productLog.Note);

            var audit = await verify.AuditLogs.AsNoTracking().SingleAsync();
            Assert.Equal("Update", audit.Action);
            Assert.Equal("Product", audit.EntityName);
            Assert.Equal(productId.ToString(), audit.EntityId);
            using var oldDoc = JsonDocument.Parse(audit.OldValuesJson!);
            Assert.Equal(5, oldDoc.RootElement.GetProperty("OldStock").GetInt32());
            Assert.Equal(8, oldDoc.RootElement.GetProperty("OldProductStock").GetInt32());
            Assert.Equal(variantAId, oldDoc.RootElement.GetProperty("VariantId").GetInt32());
            using var newDoc = JsonDocument.Parse(audit.NewValuesJson!);
            Assert.Equal(9, newDoc.RootElement.GetProperty("NewStock").GetInt32());
            Assert.Equal(12, newDoc.RootElement.GetProperty("NewProductStock").GetInt32());
            Assert.Equal("Kiểm kê biến thể", newDoc.RootElement.GetProperty("Note").GetString());
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    [Fact]
    public void Adjust_PreservesAdminOnlyPostAntiForgeryContract()
    {
        var method = typeof(AdminInventoryController).GetMethod(
            nameof(AdminInventoryController.Adjust),
            new[] { typeof(int), typeof(int), typeof(int), typeof(string) });
        Assert.NotNull(method);
        Assert.NotNull(method!.GetCustomAttribute<HttpPostAttribute>());
        Assert.NotNull(method.GetCustomAttribute<ValidateAntiForgeryTokenAttribute>());
        var actionAuth = method.GetCustomAttribute<AuthorizeAttribute>();
        Assert.NotNull(actionAuth);
        Assert.Equal("Admin", actionAuth!.Roles);
        var classAuth = typeof(AdminInventoryController).GetCustomAttribute<AuthorizeAttribute>();
        Assert.NotNull(classAuth);
        Assert.Equal("Admin,Manager", classAuth!.Roles);
    }
}

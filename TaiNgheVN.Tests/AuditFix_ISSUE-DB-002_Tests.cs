using System.Collections;
using System.Reflection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Infrastructure.Repositories;
using TaiNgheVN.Web.Controllers;
using TaiNgheVN.Web.Controllers.Api;
using TaiNgheVN.Web.Services;
using AdminProductsController = TaiNgheVN.Web.Areas.Admin.Controllers.ProductsController;

namespace TaiNgheVN.Tests;

/// <summary>
/// Regression tests for ISSUE-DB-002: Product.Stock and SUM(ProductVariant.Stock) are
/// not allowed to drift. Variant products use variant stock as the authoritative SSOT,
/// Product.Stock is an aggregate kept equal to SUM(variants), reads must use that
/// effective stock, and existing drifted rows must be backfilled by a migration.
/// </summary>
public class AuditFix_ISSUE_DB_002_Tests
{
    private const string PreFixMigration = "20261217154042_AddPaymentTransactions";

    private static DbContextOptions<AppDbContext> Options(string dbPath)
        => new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={dbPath};Default Timeout=30")
            .Options;

    private static string NewDbPath()
        => Path.Combine(Path.GetTempPath(), $"tainghevn-db002-{Guid.NewGuid():N}.db");

    private static void DeleteDb(string dbPath)
    {
        SqliteConnection.ClearAllPools();
        foreach (var suffix in new[] { "", "-shm", "-wal" })
        {
            var file = dbPath + suffix;
            if (File.Exists(file)) File.Delete(file);
        }
    }

    private static async Task<List<(int Id, int Stock, int VariantSum)>> FindDriftAsync(AppDbContext db)
    {
        var products = await db.Products.AsNoTracking()
            .Include(p => p.Variants)
            .OrderBy(p => p.Id)
            .ToListAsync();
        return products
            .Where(p => p.Variants.Count > 0 && p.Stock != p.TotalVariantStock)
            .Select(p => (p.Id, p.Stock, p.TotalVariantStock))
            .ToList();
    }

    private static object? GetPropertyValue(object value, string propertyName)
    {
        var prop = value.GetType().GetProperty(
            propertyName,
            BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
        Assert.NotNull(prop);
        return prop!.GetValue(value);
    }

    [Fact]
    public async Task FreshMigratedDatabase_SeedAndVariantProducts_StockInvariantHolds()
    {
        var dbPath = NewDbPath();
        try
        {
            await using var db = new AppDbContext(Options(dbPath));
            await db.Database.MigrateAsync();
            BaselineCatalogSeed.Seed(db);

            var drift = await FindDriftAsync(db);
            Assert.True(drift.Count == 0,
                "Product.Stock must equal SUM(ProductVariant.Stock) for variant products, drift: " +
                string.Join("; ", drift.Select(d => $"Product {d.Id} Stock={d.Stock} variants={d.VariantSum}")));

            var product1 = await db.Products.AsNoTracking()
                .Include(p => p.Variants)
                .SingleAsync(p => p.Id == 1);
            Assert.Equal(35, product1.TotalVariantStock);
            Assert.Equal(35, product1.Stock);
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    [Fact]
    public async Task Migrate_BackfillsExistingDrift_ForVariantProductsOnly()
    {
        var dbPath = NewDbPath();
        try
        {
            int liveProductId;
            int plainProductId;

            await using (var db = new AppDbContext(Options(dbPath)))
            {
                await db.GetService<IMigrator>().MigrateAsync(PreFixMigration);

                // Legacy schema at PreFixMigration predates Product.IsActive / ProductVariant.IsActive.
                // Temporarily add them to seed via current EF model, then drop before applying real migrations.
                await db.Database.ExecuteSqlRawAsync("ALTER TABLE \"Products\" ADD COLUMN \"IsActive\" INTEGER NOT NULL DEFAULT 1;");
                await db.Database.ExecuteSqlRawAsync("ALTER TABLE \"ProductVariants\" ADD COLUMN \"IsActive\" INTEGER NOT NULL DEFAULT 1;");
                BaselineCatalogSeed.Seed(db);

                // Simulate existing drifted database rows (seed Product 1 + live drift rows).
                await db.Database.ExecuteSqlRawAsync("UPDATE Products SET Stock = 0 WHERE Id = 1;");
                await db.Database.ExecuteSqlRawAsync("UPDATE Products SET Stock = 999 WHERE Id = 2;");
                await db.Database.ExecuteSqlRawAsync("UPDATE Products SET Stock = 14 WHERE Id = 4;");
                await db.Database.ExecuteSqlRawAsync("UPDATE Products SET Stock = 49 WHERE Id = 5;");
                await db.Database.ExecuteSqlRawAsync("UPDATE Products SET Stock = 999 WHERE Id = 6;");

                var live = new Product { Name = "DB002 Live Drift", Price = 7_000_000, Stock = 43 };
                live.Variants.Add(new ProductVariant
                {
                    Color = "Đen", OptionName = "Mặc định", PriceType = "fixed", Price = 7_000_000,
                    Stock = 12, SKU = "DB002-LIVE-A"
                });
                live.Variants.Add(new ProductVariant
                {
                    Color = "Bạc", OptionName = "Mặc định", PriceType = "fixed", Price = 7_000_000,
                    Stock = 10, SKU = "DB002-LIVE-B"
                });
                db.Products.Add(live);

                var plain = new Product { Name = "DB002 Plain Product", Price = 500_000, Stock = 7 };
                db.Products.Add(plain);
                await db.SaveChangesAsync();
                liveProductId = live.Id;
                plainProductId = plain.Id;

                await db.Database.ExecuteSqlRawAsync("ALTER TABLE \"Products\" DROP COLUMN \"IsActive\";");
                await db.Database.ExecuteSqlRawAsync("ALTER TABLE \"ProductVariants\" DROP COLUMN \"IsActive\";");
            }

            await using (var db = new AppDbContext(Options(dbPath)))
            {
                await db.Database.MigrateAsync();
            }

            await using (var verify = new AppDbContext(Options(dbPath)))
            {
                var drift = await FindDriftAsync(verify);
                Assert.Empty(drift);

                var products = await verify.Products.AsNoTracking()
                    .Include(p => p.Variants)
                    .ToListAsync();
                foreach (var p in products.Where(p => p.Variants.Count > 0))
                    Assert.Equal(p.TotalVariantStock, p.Stock);

                Assert.Equal(35, products.Single(p => p.Id == 1).Stock);
                Assert.Equal(40, products.Single(p => p.Id == 2).Stock);
                Assert.Equal(15, products.Single(p => p.Id == 4).Stock);
                Assert.Equal(50, products.Single(p => p.Id == 5).Stock);
                Assert.Equal(20, products.Single(p => p.Id == 6).Stock);
                Assert.Equal(22, products.Single(p => p.Id == liveProductId).Stock);
                Assert.Equal(7, products.Single(p => p.Id == plainProductId).Stock);
            }
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    [Fact]
    public async Task ReadPaths_UseVariantSum_InsteadOfStaleProductStock()
    {
        var dbPath = NewDbPath();
        try
        {
            await using (var db = new AppDbContext(Options(dbPath)))
            {
                await db.Database.MigrateAsync();
                BaselineCatalogSeed.Seed(db);

                // Product 1: variants = 25 + 10 = 35, Product.Stock stale 2 -> NOT low stock.
                await db.Database.ExecuteSqlRawAsync("UPDATE Products SET Stock = 2 WHERE Id = 1;");
                // Product 3: variants = 0, Product.Stock stale 50 -> out of stock.
                await db.Database.ExecuteSqlRawAsync("UPDATE ProductVariants SET Stock = 0 WHERE ProductId = 3;");
                await db.Database.ExecuteSqlRawAsync("UPDATE Products SET Stock = 50 WHERE Id = 3;");
                // Product 4: variants = 15, Product.Stock stale 0 -> still in stock.
                await db.Database.ExecuteSqlRawAsync("UPDATE Products SET Stock = 0 WHERE Id = 4;");
                // Product 6: variants = 1 + 1 = 2 (<5), Product.Stock stale 250 -> low stock.
                await db.Database.ExecuteSqlRawAsync("UPDATE ProductVariants SET Stock = 1 WHERE ProductId = 6;");
                await db.Database.ExecuteSqlRawAsync("UPDATE Products SET Stock = 250 WHERE Id = 6;");
                // Product 2: on-sale with base variants, Product.Stock stale 0 -> still in stock / on sale.
                await db.Database.ExecuteSqlRawAsync("UPDATE Products SET Stock = 0, SalePrice = 5000000, SaleEndDate = '2030-01-01 00:00:00' WHERE Id = 2;");
                await db.Database.ExecuteSqlRawAsync("UPDATE ProductVariants SET PriceType = 'base' WHERE ProductId = 2;");
            }

            await using (var db = new AppDbContext(Options(dbPath)))
            {
                var stock = new StockService(db);

                var low = await stock.GetLowStockAsync();
                Assert.Contains(low, p => p.Id == 6);
                Assert.DoesNotContain(low, p => p.Id == 1);
                Assert.Contains(low, p => p.Id == 3); // effective stock 0 is still < threshold (same as legacy low-stock semantics)
                Assert.DoesNotContain(low, p => p.Id == 4);
                var lowProduct6 = low.Single(p => p.Id == 6);
                Assert.Equal(2, lowProduct6.TotalVariantStock);

                Assert.False(await stock.CanSellAsync(3, 0, 1));
                Assert.True(await stock.CanSellAsync(4, 0, 1));

                var repo = new ProductRepository(db);
                var inStock = (await repo.GetInStockAsync()).ToList();
                Assert.Contains(inStock, p => p.Id == 4);
                Assert.DoesNotContain(inStock, p => p.Id == 3);

                var related = (await repo.GetRelatedAsync(-1, 3, 20)).ToList();
                Assert.Contains(related, p => p.Id == 4);
                Assert.DoesNotContain(related, p => p.Id == 3);

                var onSale = (await repo.GetOnSaleAsync(10)).ToList();
                Assert.Contains(onSale, p => p.Id == 2);

                var admin = new AdminProductsController(db);
                var lowResult = Assert.IsType<ViewResult>(await admin.Index(q: null, categoryId: null, filter: "low", page: 1));
                var lowIds = Assert.IsAssignableFrom<IEnumerable<Product>>(lowResult.Model).Select(p => p.Id).ToList();
                Assert.Contains(6, lowIds);
                Assert.DoesNotContain(1, lowIds);
                Assert.DoesNotContain(4, lowIds);

                var outResult = Assert.IsType<ViewResult>(await admin.Index(q: null, categoryId: null, filter: "out", page: 1));
                var outIds = Assert.IsAssignableFrom<IEnumerable<Product>>(outResult.Model).Select(p => p.Id).ToList();
                Assert.Contains(3, outIds);
                Assert.DoesNotContain(4, outIds);
            }

            await using (var db = new AppDbContext(Options(dbPath)))
            {
                var home = new HomeController(
                    new ProductRepository(db),
                    db,
                    new MemoryCache(new MemoryCacheOptions()),
                    new ConfigurationBuilder().Build());
                home.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
                var homeResult = await home.Index();
                Assert.IsType<ViewResult>(homeResult);
                var counts = Assert.IsType<Dictionary<int, int>>(home.ViewData["CategoryCounts"]);
                // Category 3 (Gaming) has Product 4 (effective 15) even though Product.Stock = 0.
                Assert.True(counts.TryGetValue(3, out var gamingCount) && gamingCount == 1,
                    "Home category count must use variant-sum effective stock; category 3 count=" + gamingCount);
                // Category 2 (In-ear) should count Product 2 (effective 40), not Product 3 (effective 0).
                Assert.True(counts.TryGetValue(2, out var inEarCount) && inEarCount == 1,
                    "Home category count must exclude out-of-stock variant Product 3; category 2 count=" + inEarCount);
            }
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    [Fact]
    public async Task SemanticSuggestAndApi_ExposeEffectiveVariantStock()
    {
        var dbPath = NewDbPath();
        try
        {
            await using (var db = new AppDbContext(Options(dbPath)))
            {
                await db.Database.MigrateAsync();
                BaselineCatalogSeed.Seed(db);
                await db.Database.ExecuteSqlRawAsync("UPDATE ProductVariants SET Stock = 0 WHERE ProductId = 1;");
                await db.Database.ExecuteSqlRawAsync("UPDATE Products SET Stock = 100 WHERE Id = 1;");
            }

            await using (var db = new AppDbContext(Options(dbPath)))
            {
                var cache = new MemoryCache(new MemoryCacheOptions());
                var suggest = new ProductSuggestionService(db, cache);
                var items = await suggest.SuggestAsync("Sony WH-1000XM5", 8);
                var product1 = items.Single(x => x.Id == 1);
                Assert.Equal(0, product1.Stock);

                var api = new ProductsApiController(new ProductRepository(db), db, suggest);
                var detail = Assert.IsType<OkObjectResult>(await api.Details(1));
                Assert.Equal(0, (int)GetPropertyValue(detail.Value!, "Stock")!);

                var list = Assert.IsType<OkObjectResult>(await api.List(null, null, null, null, null, null, 1, 50));
                var rawItems = Assert.IsAssignableFrom<IEnumerable>(GetPropertyValue(list.Value!, "items"));
                var listProduct1 = rawItems.Cast<object>().Single(x => (int)GetPropertyValue(x, "Id")! == 1);
                Assert.Equal(0, (int)GetPropertyValue(listProduct1, "Stock")!);
            }
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    [Fact]
    public async Task AdjustAsync_ProductLevelOnVariantProduct_RejectsInsteadOfDrifting()
    {
        var dbPath = NewDbPath();
        try
        {
            int productId;
            await using (var db = new AppDbContext(Options(dbPath)))
            {
                await db.Database.MigrateAsync();
                BaselineCatalogSeed.Seed(db);
                var product = new Product { Name = "DB002 Adjust Guard", Price = 1_000_000, Stock = 0 };
                product.Variants.Add(new ProductVariant
                {
                    Color = "Đen", OptionName = "Mặc định", PriceType = "fixed", Price = 1_000_000,
                    Stock = 3, SKU = "DB002-ADJ-A"
                });
                product.Variants.Add(new ProductVariant
                {
                    Color = "Bạc", OptionName = "Mặc định", PriceType = "fixed", Price = 1_000_000,
                    Stock = 4, SKU = "DB002-ADJ-B"
                });
                product.SyncStockFromVariants();
                db.Products.Add(product);
                await db.SaveChangesAsync();
                productId = product.Id;
            }

            await using (var db = new AppDbContext(Options(dbPath)))
            {
                var service = new StockService(db);
                await Assert.ThrowsAsync<InvalidOperationException>(
                    () => service.AdjustAsync(productId, 0, 99, "tester", "u1", "forged product-level adjust"));
                await db.SaveChangesAsync();
            }

            await using (var verify = new AppDbContext(Options(dbPath)))
            {
                var product = await verify.Products.AsNoTracking()
                    .Include(p => p.Variants)
                    .SingleAsync(p => p.Id == productId);
                Assert.Equal(7, product.Stock);
                Assert.Equal(7, product.TotalVariantStock);
                Assert.Equal(7, product.EffectiveStock);
                Assert.Equal(0, await verify.StockLogs.AsNoTracking().CountAsync());
            }
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    [Fact]
    public async Task StockServiceWritePaths_PreserveProductEqualsVariantSum()
    {
        var dbPath = NewDbPath();
        try
        {
            int productId;
            int variantAId;
            int variantBId;

            await using (var db = new AppDbContext(Options(dbPath)))
            {
                await db.Database.MigrateAsync();
                BaselineCatalogSeed.Seed(db);
                var product = new Product { Name = "DB002 Write Invariant", Price = 1_000_000, Stock = 15 };
                var a = new ProductVariant
                {
                    Color = "Đen", OptionName = "Mặc định", PriceType = "fixed", Price = 1_000_000,
                    Stock = 10, SKU = "DB002-WRITE-A"
                };
                var b = new ProductVariant
                {
                    Color = "Bạc", OptionName = "Mặc định", PriceType = "fixed", Price = 1_000_000,
                    Stock = 5, SKU = "DB002-WRITE-B"
                };
                product.Variants.Add(a);
                product.Variants.Add(b);
                db.Products.Add(product);
                await db.SaveChangesAsync();
                productId = product.Id;
                variantAId = a.Id;
                variantBId = b.Id;
            }

            async Task AssertInvariantAsync()
            {
                await using var verify = new AppDbContext(Options(dbPath));
                var p = await verify.Products.AsNoTracking().Include(x => x.Variants).SingleAsync(x => x.Id == productId);
                Assert.Equal(p.TotalVariantStock, p.Stock);
            }

            await using (var db = new AppDbContext(Options(dbPath)))
            {
                var service = new StockService(db);
                var product = await db.Products.Include(p => p.Variants).SingleAsync(p => p.Id == productId);

                var deduct = await service.DeductForSaleAsync(product, variantAId, 2, "Order#9001", "tester", "u1");
                Assert.True(deduct.ok, deduct.error);
                await db.SaveChangesAsync();
            }
            await AssertInvariantAsync();

            await using (var db = new AppDbContext(Options(dbPath)))
            {
                var service = new StockService(db);
                await service.ReturnItemsAsync(productId, variantAId, 1, "Return#9001", "return", "tester", "u1");
                await db.SaveChangesAsync();
            }
            await AssertInvariantAsync();

            await using (var db = new AppDbContext(Options(dbPath)))
            {
                var service = new StockService(db);
                await service.AdjustAsync(productId, variantBId, 4, "tester", "u1", "count");
                await db.SaveChangesAsync();
            }
            await AssertInvariantAsync();

            await using (var db = new AppDbContext(Options(dbPath)))
            {
                var service = new StockService(db);
                var order = new Order
                {
                    ShippingName = "A", ShippingAddress = "B", ShippingPhone = "0901234567",
                    OrderItems = new List<OrderItem>
                    {
                        new() { ProductId = productId, VariantId = variantAId, Quantity = 1, UnitPrice = 1_000_000 }
                    }
                };
                await service.ReturnOnCancelAsync(order, "tester", "u1");
                await db.SaveChangesAsync();
            }
            await AssertInvariantAsync();

            await using (var db = new AppDbContext(Options(dbPath)))
            {
                var service = new StockService(db);
                var po = new PurchaseOrder
                {
                    SupplierName = "DB002 Supplier",
                    Items = new List<PurchaseOrderItem>
                    {
                        new() { ProductId = productId, VariantId = variantBId, Quantity = 3, CostPrice = 500_000 }
                    }
                };
                await service.ImportFromPOAsync(po, "tester", "u1");
                await db.SaveChangesAsync();
            }
            await AssertInvariantAsync();
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    [Fact]
    public async Task NonVariantProducts_UseAuthoritativeProductStock_AcrossAllReadPaths()
    {
        var dbPath = NewDbPath();
        try
        {
            int plain10Id;
            int plain0Id;
            int plain3Id;
            int plainSaleId;

            await using (var db = new AppDbContext(Options(dbPath)))
            {
                await db.Database.MigrateAsync();
                BaselineCatalogSeed.Seed(db);
                var plain10 = new Product { Name = "DB002 Plain 10", Price = 1_000_000, Stock = 10, CategoryId = 4 };
                var plain0 = new Product { Name = "DB002 Plain 0", Price = 1_000_000, Stock = 0, CategoryId = 4 };
                var plain3 = new Product { Name = "DB002 Plain 3", Price = 1_000_000, Stock = 3, CategoryId = 3 };
                var plainSale = new Product
                {
                    Name = "DB002 Plain Sale", Price = 1_000_000, SalePrice = 900_000,
                    SaleEndDate = DateTime.UtcNow.AddDays(30), Stock = 10, CategoryId = 3
                };
                db.Products.AddRange(plain10, plain0, plain3, plainSale);
                await db.SaveChangesAsync();
                plain10Id = plain10.Id;
                plain0Id = plain0.Id;
                plain3Id = plain3.Id;
                plainSaleId = plainSale.Id;
            }

            await using (var db = new AppDbContext(Options(dbPath)))
            {
                var loaded = await db.Products.AsNoTracking()
                    .Where(p => new[] { plain10Id, plain0Id, plain3Id, plainSaleId }.Contains(p.Id))
                    .ToDictionaryAsync(p => p.Id);
                Assert.Equal(10, loaded[plain10Id].EffectiveStock);
                Assert.Equal(0, loaded[plain0Id].EffectiveStock);
                Assert.Equal(3, loaded[plain3Id].EffectiveStock);
                Assert.Equal(10, loaded[plainSaleId].EffectiveStock);

                var stock = new StockService(db);
                var low = await stock.GetLowStockAsync();
                Assert.Contains(low, p => p.Id == plain0Id); // 0 < threshold (legacy low-stock semantics)
                Assert.Contains(low, p => p.Id == plain3Id);
                Assert.DoesNotContain(low, p => p.Id == plain10Id);
                Assert.DoesNotContain(low, p => p.Id == plainSaleId);

                Assert.True(await stock.CanSellAsync(plain10Id, 0, 1));
                Assert.True(await stock.CanSellAsync(plain10Id, 0, 10));
                Assert.False(await stock.CanSellAsync(plain10Id, 0, 11));
                Assert.False(await stock.CanSellAsync(plain0Id, 0, 1));
                Assert.True(await stock.CanSellAsync(plain3Id, 0, 3));
                // Variant cases stay variant-authoritative
                Assert.True(await stock.CanSellAsync(1, 1, 25));
                Assert.False(await stock.CanSellAsync(1, 1, 26));
                Assert.True(await stock.CanSellAsync(1, 2, 10));

                var repo = new ProductRepository(db);
                var inStock = (await repo.GetInStockAsync()).ToList();
                Assert.Contains(inStock, p => p.Id == plain10Id);
                Assert.Contains(inStock, p => p.Id == plain3Id);
                Assert.Contains(inStock, p => p.Id == plainSaleId);
                Assert.DoesNotContain(inStock, p => p.Id == plain0Id);

                var related = (await repo.GetRelatedAsync(-1, 4, 20)).ToList();
                Assert.Contains(related, p => p.Id == plain10Id);
                Assert.DoesNotContain(related, p => p.Id == plain0Id);
                Assert.Contains(related, p => p.Id == 5); // variant product in same category

                var onSale = (await repo.GetOnSaleAsync(10)).ToList();
                Assert.Contains(onSale, p => p.Id == plainSaleId);

                var admin = new AdminProductsController(db);
                var lowResult = Assert.IsType<ViewResult>(await admin.Index(q: null, categoryId: null, filter: "low", page: 1));
                var lowIds = Assert.IsAssignableFrom<IEnumerable<Product>>(lowResult.Model).Select(p => p.Id).ToList();
                Assert.Contains(plain3Id, lowIds);
                Assert.DoesNotContain(plain0Id, lowIds);
                Assert.DoesNotContain(plain10Id, lowIds);
                Assert.DoesNotContain(plainSaleId, lowIds);

                var outResult = Assert.IsType<ViewResult>(await admin.Index(q: null, categoryId: null, filter: "out", page: 1));
                var outIds = Assert.IsAssignableFrom<IEnumerable<Product>>(outResult.Model).Select(p => p.Id).ToList();
                Assert.Contains(plain0Id, outIds);
                Assert.DoesNotContain(plain10Id, outIds);
                Assert.DoesNotContain(plain3Id, outIds);
                Assert.DoesNotContain(plainSaleId, outIds);
            }

            await using (var db = new AppDbContext(Options(dbPath)))
            {
                var home = new HomeController(
                    new ProductRepository(db),
                    db,
                    new MemoryCache(new MemoryCacheOptions()),
                    new ConfigurationBuilder().Build());
                home.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
                var homeResult = await home.Index();
                Assert.IsType<ViewResult>(homeResult);
                var counts = Assert.IsType<Dictionary<int, int>>(home.ViewData["CategoryCounts"]);
                // Category 4: seed Product 5 (variant sum 50) + Plain 10 (Stock=10); Plain 0 excluded.
                Assert.True(counts.TryGetValue(4, out var cat4) && cat4 == 2,
                    "Category 4 count must include non-variant Plain 10 and exclude Plain 0; got " + cat4);
                // Category 3: seed Product 4 (variant sum 15) + Plain 3 + Plain Sale; all in stock.
                Assert.True(counts.TryGetValue(3, out var cat3) && cat3 == 3,
                    "Category 3 count must include in-stock non-variant products; got " + cat3);
            }
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    [Fact]
    public async Task DeletedVariantReturn_WithRemainingVariants_PreservesInvariantAndLogsNotApplied()
    {
        var dbPath = NewDbPath();
        try
        {
            int productId;
            int remainingVariantId;
            int deletedVariantId;
            int zeroVariantProductId;
            int deletedOnlyVariantId;
            int orderId;

            await using (var db = new AppDbContext(Options(dbPath)))
            {
                await db.Database.MigrateAsync();
                BaselineCatalogSeed.Seed(db);

                var product = new Product { Name = "DB002 Deleted Variant Multi", Price = 1_000_000, Stock = 15 };
                var a = new ProductVariant
                {
                    Color = "Đen", OptionName = "Mặc định", PriceType = "fixed", Price = 1_000_000,
                    Stock = 5, SKU = "DB002-DEL-A"
                };
                var b = new ProductVariant
                {
                    Color = "Bạc", OptionName = "Mặc định", PriceType = "fixed", Price = 1_000_000,
                    Stock = 10, SKU = "DB002-DEL-B"
                };
                product.Variants.Add(a);
                product.Variants.Add(b);
                db.Products.Add(product);

                var zeroProduct = new Product { Name = "DB002 Deleted Only Variant", Price = 1_000_000, Stock = 5 };
                var only = new ProductVariant
                {
                    Color = "Đen", OptionName = "Mặc định", PriceType = "fixed", Price = 1_000_000,
                    Stock = 5, SKU = "DB002-DEL-ONLY"
                };
                zeroProduct.Variants.Add(only);
                db.Products.Add(zeroProduct);
                await db.SaveChangesAsync();

                productId = product.Id;
                remainingVariantId = b.Id;
                deletedVariantId = a.Id;
                zeroVariantProductId = zeroProduct.Id;
                deletedOnlyVariantId = only.Id;

                // Admin deletes variant A (remaining product variants = B); Product.Stock syncs to B=10.
                db.ProductVariants.Remove(a);
                product.Stock = 10;
                // Admin deletes the only variant of zeroProduct; no remaining variants on that product.
                db.ProductVariants.Remove(only);

                // ISSUE-DB-007: legacy orphan VariantId is normalized to NULL by migration;
                // the historical VariantInfo snapshot stays for display/audit.
                var order = new Order
                {
                    ShippingName = "A", ShippingAddress = "B", ShippingPhone = "0901234567",
                    OrderItems = new List<OrderItem>
                    {
                        new() { ProductId = productId, VariantId = null, VariantInfo = "Đen - Mặc định", Quantity = 2, UnitPrice = 1_000_000 }
                    }
                };
                db.Orders.Add(order);
                await db.SaveChangesAsync();
                orderId = order.Id;
            }

            await using (var db = new AppDbContext(Options(dbPath)))
            {
                var service = new StockService(db);

                var order = await db.Orders.Include(o => o.OrderItems).SingleAsync(o => o.Id == orderId);
                await service.ReturnOnCancelAsync(order, "tester", "u1");
                await db.SaveChangesAsync();
            }

            await using (var verify = new AppDbContext(Options(dbPath)))
            {
                var product = await verify.Products.AsNoTracking()
                    .Include(p => p.Variants)
                    .SingleAsync(p => p.Id == productId);
                Assert.Equal(10, product.Stock);
                Assert.Equal(10, product.TotalVariantStock);
                Assert.Equal(10, product.EffectiveStock);
                Assert.Equal(10, product.Variants.Single(v => v.Id == remainingVariantId).Stock);

                var orderItem = await verify.OrderItems.AsNoTracking().SingleAsync(i => i.OrderId == orderId);
                Assert.Null(orderItem.VariantId);
                Assert.Equal("Đen - Mặc định", orderItem.VariantInfo);

                var log = await verify.StockLogs.AsNoTracking()
                    .Where(l => l.ProductId == productId && l.ReferenceId == $"Order#{orderId}")
                    .SingleAsync();
                Assert.Equal(0, log.ChangeQty);
                Assert.Equal(10, log.OldStock);
                Assert.Equal(10, log.NewStock);
                Assert.Equal(StockChangeType.CancelReturn, log.Type);
                Assert.Contains("không có VariantId", log.Note);
            }

            await using (var db = new AppDbContext(Options(dbPath)))
            {
                var service = new StockService(db);
                await service.ReturnItemsAsync(productId, deletedVariantId, 2, "Return#9002", "return", "tester", "u1");
                await db.SaveChangesAsync();
                // Idempotent replay of same reference must not add another log.
                await service.ReturnItemsAsync(productId, deletedVariantId, 2, "Return#9002", "return", "tester", "u1");
                await db.SaveChangesAsync();

                // Product with no remaining variants: Product.Stock is authoritative and gets restocked.
                await service.ReturnItemsAsync(zeroVariantProductId, deletedOnlyVariantId, 2, "Return#9003", "return", "tester", "u1");
                await db.SaveChangesAsync();
            }

            await using (var verify = new AppDbContext(Options(dbPath)))
            {
                var product = await verify.Products.AsNoTracking()
                    .Include(p => p.Variants)
                    .SingleAsync(p => p.Id == productId);
                Assert.Equal(10, product.Stock);
                Assert.Equal(10, product.TotalVariantStock);
                Assert.Equal(10, product.EffectiveStock);

                var logs = await verify.StockLogs.AsNoTracking()
                    .Where(l => l.ProductId == productId && l.ReferenceId == "Return#9002")
                    .ToListAsync();
                var log = Assert.Single(logs);
                Assert.Equal(0, log.ChangeQty);
                Assert.Equal(10, log.OldStock);
                Assert.Equal(10, log.NewStock);
                Assert.Contains($"variant #{deletedVariantId} đã xóa", log.Note);

                var zeroProduct = await verify.Products.AsNoTracking()
                    .Include(p => p.Variants)
                    .SingleAsync(p => p.Id == zeroVariantProductId);
                Assert.Empty(zeroProduct.Variants);
                Assert.Equal(7, zeroProduct.Stock);
                Assert.Equal(7, zeroProduct.EffectiveStock);
            }

            // DeductForSaleAsync must not take the product-level branch for a variant product.
            await using (var db = new AppDbContext(Options(dbPath)))
            {
                var product = await db.Products.Include(p => p.Variants).SingleAsync(p => p.Id == productId);
                var (ok, error) = await new StockService(db).DeductForSaleAsync(product, 0, 1, "Order#9004", "tester", "u1");
                Assert.False(ok);
                Assert.NotNull(error);
            }

            await using (var verify = new AppDbContext(Options(dbPath)))
            {
                var product = await verify.Products.AsNoTracking()
                    .Include(p => p.Variants)
                    .SingleAsync(p => p.Id == productId);
                Assert.Equal(10, product.Stock);
                Assert.Equal(10, product.TotalVariantStock);
            }
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    [Fact]
    public void EffectiveStockExpressions_TranslateWithConditionalVariantExistence()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite("Data Source=:memory:")
            .Options;
        using var db = new AppDbContext(options);

        var queries = new[]
        {
            db.Products.Where(Product.InStockExpression).ToQueryString(),
            db.Products.Where(Product.OutOfStockExpression).ToQueryString(),
            db.Products.Where(Product.StockLessThan(5)).ToQueryString(),
            db.Products.Where(Product.StockAtMost(5)).ToQueryString(),
            db.Products.Where(Product.StockAtLeast(1)).ToQueryString(),
            db.Products.OrderBy(Product.EffectiveStockExpression).ToQueryString()
        };

        foreach (var sql in queries)
        {
            Assert.True(sql.Contains("EXISTS", StringComparison.OrdinalIgnoreCase), sql);
            Assert.True(sql.Contains("CASE", StringComparison.OrdinalIgnoreCase), sql);
            Assert.True(sql.Contains("ELSE", StringComparison.OrdinalIgnoreCase), sql);
        }
    }
}

using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Core.Interfaces;
using TaiNgheVN.Core.Models;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Infrastructure.Repositories;
using TaiNgheVN.Web.Controllers;
using TaiNgheVN.Web.Services;

namespace TaiNgheVN.Tests;

/// <summary>
/// Regression tests for ISSUE-STOCK-004 (+ alias ISSUE-DB-003):
/// Admin Products/Edit must not overwrite stock directly. Every stock change made
/// through the product edit form must go through StockService (StockLog Adjust),
/// concurrent checkout/PO stock changes must win against a stale edit form
/// (Product.ConcurrencyStamp invalidated by stock writes), Manager cannot change
/// stock, and the Product.Stock == SUM(variants.Stock) invariant is preserved.
/// </summary>
public class AuditFix_ISSUE_STOCK_004_Tests
{
    private sealed class DummyTempDataProvider : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }

    private sealed class FakeFileStorage : IFileStorageService
    {
        public Task<string> SaveFileAsync(FileUploadData file, string folderName)
            => Task.FromResult($"/user-uploads/{folderName}/test.jpg");
        public Task DeleteFileAsync(string filePath) => Task.CompletedTask;
    }

    private sealed class SimpleUrlHelper : IUrlHelper
    {
        public ActionContext ActionContext { get; }
        public SimpleUrlHelper(ActionContext ctx) => ActionContext = ctx;
        public string? Action(UrlActionContext actionContext) => $"/{actionContext.Action}";
        public string Content(string? contentPath) => contentPath ?? "";
        public bool IsLocalUrl(string? url) => !string.IsNullOrEmpty(url) && url.StartsWith('/');
        public string? Link(string? routeName, object? values) => "/";
        public string? RouteUrl(UrlRouteContext routeContext) => "/";
    }

    private static readonly Lazy<ServiceProvider> IdentityServices = new(() =>
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<AppDbContext>(o => o.UseSqlite("DataSource=:memory:"));
        services.AddIdentity<AppUser, IdentityRole>()
            .AddEntityFrameworkStores<AppDbContext>()
            .AddDefaultTokenProviders();
        services.AddHttpContextAccessor();
        return services.BuildServiceProvider();
    });

    private static DbContextOptions<AppDbContext> SqliteOptions(string dbPath)
        => new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={dbPath};Default Timeout=30")
            .Options;

    private static string NewDbPath()
        => Path.Combine(Path.GetTempPath(), $"tainghevn-stock004-{Guid.NewGuid():N}.db");

    private static void DeleteDb(string dbPath)
    {
        SqliteConnection.ClearAllPools();
        if (File.Exists(dbPath)) File.Delete(dbPath);
    }

    private static ProductsController BuildController(AppDbContext db, string role = "Admin")
    {
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.NameIdentifier, "stock004-user"),
                new Claim(ClaimTypes.Name, role == "Admin" ? "admin@stock004.test" : "manager@stock004.test"),
                new Claim(ClaimTypes.Role, role)
            }, "TestAuth")),
            RequestServices = IdentityServices.Value
        };
        http.Request.ContentType = "application/x-www-form-urlencoded";
        http.Request.Body = new MemoryStream();
        var accessor = new HttpContextAccessor { HttpContext = http };
        var controller = new ProductsController(
            new ProductRepository(db),
            new FakeFileStorage(),
            db,
            IdentityServices.Value.GetRequiredService<UserManager<AppUser>>(),
            new AuditLogger(db, accessor));
        var actionContext = new ActionContext(http, new RouteData(), new ActionDescriptor());
        controller.ControllerContext = new ControllerContext { HttpContext = http };
        controller.TempData = new TempDataDictionary(http, new DummyTempDataProvider());
        controller.Url = new SimpleUrlHelper(actionContext);
        return controller;
    }

    private static async Task<Product> SeedPlainProductAsync(string dbPath, string name, int stock)
    {
        var options = SqliteOptions(dbPath);
        await using var db = new AppDbContext(options);
        await db.Database.MigrateAsync();
        var product = new Product { Name = name, Price = 1_000_000, Stock = stock };
        db.Products.Add(product);
        await db.SaveChangesAsync();
        return product;
    }

    private static async Task<(int ProductId, int VariantAId, int VariantBId)> SeedVariantProductAsync(
        string dbPath, string name, int stockA, int stockB)
    {
        var options = SqliteOptions(dbPath);
        await using var db = new AppDbContext(options);
        await db.Database.MigrateAsync();

        var product = new Product
        {
            Name = name,
            Price = 1_000_000,
            Stock = stockA + stockB
        };
        var variantA = new ProductVariant
        {
            SKU = $"STK004-A-{Guid.NewGuid():N}",
            Color = "Đen",
            OptionName = "Mặc định",
            PriceType = "fixed",
            Price = 1_000_000,
            Stock = stockA
        };
        var variantB = new ProductVariant
        {
            SKU = $"STK004-B-{Guid.NewGuid():N}",
            Color = "Bạc",
            OptionName = "Mặc định",
            PriceType = "fixed",
            Price = 1_100_000,
            Stock = stockB
        };
        product.Variants.Add(variantA);
        product.Variants.Add(variantB);
        db.Products.Add(product);
        await db.SaveChangesAsync();
        return (product.Id, variantA.Id, variantB.Id);
    }

    /// <summary>Mô phỏng form Edit được render tại thời điểm gọi (snapshot posted values + ConcurrencyStamp).</summary>
    private static async Task<Product> LoadFormModelAsync(string dbPath, int productId)
    {
        var options = SqliteOptions(dbPath);
        await using var db = new AppDbContext(options);
        var p = await db.Products.AsNoTracking()
            .Include(x => x.Variants)
            .SingleAsync(x => x.Id == productId);
        return new Product
        {
            Id = p.Id,
            Name = p.Name,
            Price = p.Price,
            SalePrice = p.SalePrice,
            SaleEndDate = p.SaleEndDate,
            Brand = p.Brand,
            Description = p.Description,
            TechSpecsJson = p.TechSpecsJson,
            Stock = p.Stock,
            ImageUrl = p.ImageUrl,
            CategoryId = p.CategoryId,
            ConcurrencyStamp = p.ConcurrencyStamp,
            Variants = p.Variants.OrderBy(v => v.Id).Select(v => new ProductVariant
            {
                Id = v.Id,
                ProductId = v.ProductId,
                Color = v.Color,
                OptionName = v.OptionName,
                PriceType = v.PriceType,
                Price = v.Price,
                ExtraPrice = v.ExtraPrice,
                Stock = v.Stock,
                SKU = v.SKU
            }).ToList()
        };
    }

    private static async Task<List<StockLog>> GetStockLogsAsync(string dbPath, int productId)
    {
        await using var db = new AppDbContext(SqliteOptions(dbPath));
        return await db.StockLogs.AsNoTracking()
            .Where(l => l.ProductId == productId)
            .OrderBy(l => l.Id)
            .ToListAsync();
    }

    // =========================================================================
    // StockLog audit: mọi thay đổi tồn kho qua Edit phải đi qua StockService
    // =========================================================================

    [Fact]
    public async Task Edit_AdminChangesVariantStock_WritesAdjustStockLogsAndSyncsProductStock()
    {
        var dbPath = NewDbPath();
        try
        {
            var seeded = await SeedVariantProductAsync(dbPath, "STK004 Variant Log", 10, 5);
            var originalStamp = (await LoadFormModelAsync(dbPath, seeded.ProductId)).ConcurrencyStamp;
            var form = await LoadFormModelAsync(dbPath, seeded.ProductId);
            form.Name = "STK004 Variant Log Renamed";
            form.Variants.Single(v => v.Id == seeded.VariantAId).Stock = 13;

            await using (var db = new AppDbContext(SqliteOptions(dbPath)))
            {
                var controller = BuildController(db, "Admin");
                var result = await controller.Edit(form.Id, form, null, null);

                Assert.IsType<RedirectToActionResult>(result);
                Assert.True(controller.ModelState.IsValid,
                    string.Join("; ", controller.ModelState.Values.SelectMany(v => v.Errors).Select(e => e.ErrorMessage)));
                Assert.NotNull(controller.TempData["Success"]);
            }

            await using (var verify = new AppDbContext(SqliteOptions(dbPath)))
            {
                var product = await verify.Products.AsNoTracking()
                    .Include(p => p.Variants)
                    .SingleAsync(p => p.Id == seeded.ProductId);

                Assert.Equal("STK004 Variant Log Renamed", product.Name);
                Assert.Equal(13, product.Variants.Single(v => v.Id == seeded.VariantAId).Stock);
                Assert.Equal(5, product.Variants.Single(v => v.Id == seeded.VariantBId).Stock);
                Assert.Equal(18, product.Stock);
                Assert.Equal(product.TotalVariantStock, product.Stock);
                Assert.NotEqual(originalStamp, product.ConcurrencyStamp);
            }

            var logs = await GetStockLogsAsync(dbPath, seeded.ProductId);
            var adjustLogs = logs.Where(l => l.Type == StockChangeType.Adjust).ToList();
            Assert.Contains(adjustLogs, l =>
                l.VariantId == seeded.VariantAId &&
                l.OldStock == 10 && l.NewStock == 13 && l.ChangeQty == 3 &&
                l.PerformedBy == "admin@stock004.test" && l.UserId == "stock004-user");
            Assert.Contains(adjustLogs, l =>
                l.VariantId == null && l.OldStock == 15 && l.NewStock == 18 && l.ChangeQty == 3);
            Assert.DoesNotContain(adjustLogs, l => l.VariantId == seeded.VariantBId);
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    [Fact]
    public async Task Edit_AdminChangesPlainProductStock_WritesAdjustStockLog()
    {
        var dbPath = NewDbPath();
        try
        {
            var seeded = await SeedPlainProductAsync(dbPath, "STK004 Plain Log", 10);
            var form = await LoadFormModelAsync(dbPath, seeded.Id);
            form.Stock = 6;

            await using (var db = new AppDbContext(SqliteOptions(dbPath)))
            {
                var controller = BuildController(db, "Admin");
                var result = await controller.Edit(form.Id, form, null, null);

                Assert.IsType<RedirectToActionResult>(result);
                Assert.True(controller.ModelState.IsValid);
            }

            await using (var verify = new AppDbContext(SqliteOptions(dbPath)))
            {
                var product = await verify.Products.AsNoTracking().SingleAsync(p => p.Id == seeded.Id);
                Assert.Equal(6, product.Stock);
            }

            var logs = await GetStockLogsAsync(dbPath, seeded.Id);
            var adjust = Assert.Single(logs, l => l.Type == StockChangeType.Adjust);
            Assert.Null(adjust.VariantId);
            Assert.Equal(10, adjust.OldStock);
            Assert.Equal(6, adjust.NewStock);
            Assert.Equal(-4, adjust.ChangeQty);
            Assert.Equal("admin@stock004.test", adjust.PerformedBy);
            Assert.Equal("stock004-user", adjust.UserId);
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    [Fact]
    public async Task Edit_AdminAddsNewVariantWithStock_LogsInitialAdjustAndKeepsInvariant()
    {
        var dbPath = NewDbPath();
        try
        {
            var seeded = await SeedPlainProductAsync(dbPath, "STK004 New Variant", 0);
            var form = await LoadFormModelAsync(dbPath, seeded.Id);
            form.Variants = new List<ProductVariant>
            {
                new()
                {
                    Id = 0,
                    Color = "Xanh",
                    OptionName = "Mặc định",
                    PriceType = "fixed",
                    Price = 1_000_000,
                    ExtraPrice = 0,
                    Stock = 5,
                    SKU = "STK004-NEW-SKU"
                }
            };

            await using (var db = new AppDbContext(SqliteOptions(dbPath)))
            {
                var controller = BuildController(db, "Admin");
                var result = await controller.Edit(form.Id, form, null, null);

                Assert.IsType<RedirectToActionResult>(result);
                Assert.True(controller.ModelState.IsValid,
                    string.Join("; ", controller.ModelState.Values.SelectMany(v => v.Errors).Select(e => e.ErrorMessage)));
            }

            int newVariantId;
            await using (var verify = new AppDbContext(SqliteOptions(dbPath)))
            {
                var product = await verify.Products.AsNoTracking()
                    .Include(p => p.Variants)
                    .SingleAsync(p => p.Id == seeded.Id);
                var variant = Assert.Single(product.Variants);
                newVariantId = variant.Id;
                Assert.Equal("STK004-NEW-SKU", variant.SKU);
                Assert.Equal(5, variant.Stock);
                Assert.Equal(5, product.Stock);
                Assert.Equal(product.TotalVariantStock, product.Stock);
            }

            var logs = await GetStockLogsAsync(dbPath, seeded.Id);
            var adjustLogs = logs.Where(l => l.Type == StockChangeType.Adjust).ToList();
            Assert.Contains(adjustLogs, l =>
                l.VariantId == newVariantId &&
                l.OldStock == 0 && l.NewStock == 5 && l.ChangeQty == 5);
            Assert.Contains(adjustLogs, l =>
                l.VariantId == null &&
                l.OldStock == 0 && l.NewStock == 5 && l.ChangeQty == 5);
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    [Fact]
    public async Task Edit_ManagerAddsNewVariantWithStock_IsRejectedAndPreservesInventory()
    {
        var dbPath = NewDbPath();
        try
        {
            var seeded = await SeedVariantProductAsync(dbPath, "STK004 Manager New Variant", 10, 5);
            var form = await LoadFormModelAsync(dbPath, seeded.ProductId);
            form.Variants.Add(new ProductVariant
            {
                Id = 0,
                Color = "Xanh",
                OptionName = "Mặc định",
                PriceType = "fixed",
                Price = 1_200_000,
                ExtraPrice = 0,
                Stock = 7,
                SKU = "STK004-MGR-NEW-SKU"
            });

            await using (var db = new AppDbContext(SqliteOptions(dbPath)))
            {
                var controller = BuildController(db, "Manager");
                var result = await controller.Edit(form.Id, form, null, null);

                Assert.IsType<ViewResult>(result);
                Assert.False(controller.ModelState.IsValid);
            }

            await using (var verify = new AppDbContext(SqliteOptions(dbPath)))
            {
                var product = await verify.Products.AsNoTracking()
                    .Include(p => p.Variants)
                    .SingleAsync(p => p.Id == seeded.ProductId);
                Assert.Equal(2, product.Variants.Count);
                Assert.DoesNotContain(product.Variants, v => v.SKU == "STK004-MGR-NEW-SKU");
                Assert.Equal(10, product.Variants.Single(v => v.Id == seeded.VariantAId).Stock);
                Assert.Equal(5, product.Variants.Single(v => v.Id == seeded.VariantBId).Stock);
                Assert.Equal(15, product.Stock);
                Assert.Equal(product.TotalVariantStock, product.Stock);
            }

            var logs = await GetStockLogsAsync(dbPath, seeded.ProductId);
            Assert.DoesNotContain(logs, l => l.Type == StockChangeType.Adjust);
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    [Fact]
    public async Task Edit_ManagerAddsFirstVariantWithStock_OnPlainProduct_IsRejected()
    {
        var dbPath = NewDbPath();
        try
        {
            var seeded = await SeedPlainProductAsync(dbPath, "STK004 Manager Plain New Variant", 0);
            var form = await LoadFormModelAsync(dbPath, seeded.Id);
            form.Variants = new List<ProductVariant>
            {
                new()
                {
                    Id = 0,
                    Color = "Đỏ",
                    OptionName = "Mặc định",
                    PriceType = "fixed",
                    Price = 1_000_000,
                    ExtraPrice = 0,
                    Stock = 4,
                    SKU = "STK004-MGR-PLAIN-SKU"
                }
            };

            await using (var db = new AppDbContext(SqliteOptions(dbPath)))
            {
                var controller = BuildController(db, "Manager");
                var result = await controller.Edit(form.Id, form, null, null);

                Assert.IsType<ViewResult>(result);
                Assert.False(controller.ModelState.IsValid);
            }

            await using (var verify = new AppDbContext(SqliteOptions(dbPath)))
            {
                var product = await verify.Products.AsNoTracking()
                    .Include(p => p.Variants)
                    .SingleAsync(p => p.Id == seeded.Id);
                Assert.Empty(product.Variants);
                Assert.Equal(0, product.Stock);
            }

            var logs = await GetStockLogsAsync(dbPath, seeded.Id);
            Assert.DoesNotContain(logs, l => l.Type == StockChangeType.Adjust);
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    [Fact]
    public async Task Edit_ManagerAddsNewVariantWithZeroStock_IsAllowedWithoutStockLog()
    {
        var dbPath = NewDbPath();
        try
        {
            var seeded = await SeedVariantProductAsync(dbPath, "STK004 Manager Zero Variant", 10, 5);
            var form = await LoadFormModelAsync(dbPath, seeded.ProductId);
            form.Variants.Add(new ProductVariant
            {
                Id = 0,
                Color = "Xanh",
                OptionName = "Mặc định",
                PriceType = "fixed",
                Price = 1_200_000,
                ExtraPrice = 0,
                Stock = 0,
                SKU = "STK004-MGR-ZERO-SKU"
            });

            await using (var db = new AppDbContext(SqliteOptions(dbPath)))
            {
                var controller = BuildController(db, "Manager");
                var result = await controller.Edit(form.Id, form, null, null);

                Assert.IsType<RedirectToActionResult>(result);
                Assert.True(controller.ModelState.IsValid,
                    string.Join("; ", controller.ModelState.Values.SelectMany(v => v.Errors).Select(e => e.ErrorMessage)));
            }

            await using (var verify = new AppDbContext(SqliteOptions(dbPath)))
            {
                var product = await verify.Products.AsNoTracking()
                    .Include(p => p.Variants)
                    .SingleAsync(p => p.Id == seeded.ProductId);
                var added = product.Variants.Single(v => v.SKU == "STK004-MGR-ZERO-SKU");
                Assert.Equal(0, added.Stock);
                Assert.Equal(15, product.Stock);
                Assert.Equal(product.TotalVariantStock, product.Stock);
            }

            Assert.Empty(await GetStockLogsAsync(dbPath, seeded.ProductId));
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    [Fact]
    public async Task Edit_MetadataOnlyChange_DoesNotWriteStockLogsAndPreservesStock()
    {
        var dbPath = NewDbPath();
        try
        {
            var seeded = await SeedVariantProductAsync(dbPath, "STK004 No Stock Change", 10, 5);
            var form = await LoadFormModelAsync(dbPath, seeded.ProductId);
            form.Name = "STK004 No Stock Change Renamed";

            await using (var db = new AppDbContext(SqliteOptions(dbPath)))
            {
                var controller = BuildController(db, "Admin");
                var result = await controller.Edit(form.Id, form, null, null);

                Assert.IsType<RedirectToActionResult>(result);
                Assert.True(controller.ModelState.IsValid);
            }

            await using (var verify = new AppDbContext(SqliteOptions(dbPath)))
            {
                var product = await verify.Products.AsNoTracking()
                    .Include(p => p.Variants)
                    .SingleAsync(p => p.Id == seeded.ProductId);
                Assert.Equal("STK004 No Stock Change Renamed", product.Name);
                Assert.Equal(10, product.Variants.Single(v => v.Id == seeded.VariantAId).Stock);
                Assert.Equal(5, product.Variants.Single(v => v.Id == seeded.VariantBId).Stock);
                Assert.Equal(15, product.Stock);
            }

            var logs = await GetStockLogsAsync(dbPath, seeded.ProductId);
            Assert.DoesNotContain(logs, l => l.Type == StockChangeType.Adjust);
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    // =========================================================================
    // Concurrency: stale Edit form after checkout/PO must not overwrite stock
    // =========================================================================

    [Fact]
    public async Task Edit_StaleFormAfterConcurrentSale_DoesNotOverwriteStockAndReportsConflict()
    {
        var dbPath = NewDbPath();
        try
        {
            var seeded = await SeedVariantProductAsync(dbPath, "STK004 Race", 10, 5);
            // Admin mở form Edit: thấy variant A = 10, product = 15, stamp S.
            var staleForm = await LoadFormModelAsync(dbPath, seeded.ProductId);
            staleForm.Name = "STK004 Race Should Not Apply";
            staleForm.Variants.Single(v => v.Id == seeded.VariantAId).Stock = 10;

            // Khách checkout mua 3 variant A → DB variant A = 7, product = 12 (sync variant).
            await using (var checkoutDb = new AppDbContext(SqliteOptions(dbPath)))
            {
                var product = await checkoutDb.Products.Include(p => p.Variants)
                    .SingleAsync(p => p.Id == seeded.ProductId);
                var stock = new StockService(checkoutDb);
                var (ok, error) = await stock.DeductForSaleAsync(
                    product, seeded.VariantAId, 3, "Order#9001", "customer", "buyer-1");
                Assert.True(ok, error);
                await checkoutDb.SaveChangesAsync();
            }

            // Admin submit form cũ (vẫn gửi stock=10 + stamp S).
            string? editError = null;
            await using (var editDb = new AppDbContext(SqliteOptions(dbPath)))
            {
                var controller = BuildController(editDb, "Admin");
                var result = await controller.Edit(staleForm.Id, staleForm, null, null);

                Assert.IsType<RedirectToActionResult>(result);
                editError = controller.TempData["Error"] as string;
            }

            await using (var verify = new AppDbContext(SqliteOptions(dbPath)))
            {
                var product = await verify.Products.AsNoTracking()
                    .Include(p => p.Variants)
                    .SingleAsync(p => p.Id == seeded.ProductId);

                Assert.Equal(7, product.Variants.Single(v => v.Id == seeded.VariantAId).Stock);
                Assert.Equal(5, product.Variants.Single(v => v.Id == seeded.VariantBId).Stock);
                Assert.Equal(12, product.Stock);
                Assert.Equal(product.TotalVariantStock, product.Stock);
                Assert.Equal("STK004 Race", product.Name);
            }

            var logs = await GetStockLogsAsync(dbPath, seeded.ProductId);
            Assert.Contains(logs, l => l.Type == StockChangeType.Sale && l.VariantId == seeded.VariantAId && l.ChangeQty == -3);
            Assert.DoesNotContain(logs, l => l.Type == StockChangeType.Adjust);
            Assert.DoesNotContain(logs, l => l.Type == StockChangeType.Sale && l.VariantId == seeded.VariantAId && l.NewStock == 10);
            Assert.False(string.IsNullOrWhiteSpace(editError));
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    [Fact]
    public async Task Edit_StaleFormAfterPoImport_DoesNotOverwriteStockAndReportsConflict()
    {
        var dbPath = NewDbPath();
        try
        {
            var seeded = await SeedVariantProductAsync(dbPath, "STK004 Race PO", 10, 5);
            var staleForm = await LoadFormModelAsync(dbPath, seeded.ProductId);
            staleForm.Name = "STK004 Race PO Should Not Apply";
            staleForm.Variants.Single(v => v.Id == seeded.VariantAId).Stock = 10;

            // PO nhập thêm 4 variant A → variant A = 14, product = 19.
            await using (var poDb = new AppDbContext(SqliteOptions(dbPath)))
            {
                var po = new PurchaseOrder
                {
                    SupplierName = "NCC STK004",
                    CreatedBy = "admin",
                    TotalQty = 4,
                    TotalCost = 4_000_000
                };
                po.Items.Add(new PurchaseOrderItem
                {
                    ProductId = seeded.ProductId,
                    VariantId = seeded.VariantAId,
                    Quantity = 4,
                    CostPrice = 500_000
                });
                poDb.PurchaseOrders.Add(po);
                await poDb.SaveChangesAsync();

                var stock = new StockService(poDb);
                await stock.ImportFromPOAsync(po, "admin@stock004.test", "stock004-user");
                await poDb.SaveChangesAsync();
            }

            string? editError = null;
            await using (var editDb = new AppDbContext(SqliteOptions(dbPath)))
            {
                var controller = BuildController(editDb, "Admin");
                var result = await controller.Edit(staleForm.Id, staleForm, null, null);

                Assert.IsType<RedirectToActionResult>(result);
                editError = controller.TempData["Error"] as string;
            }

            await using (var verify = new AppDbContext(SqliteOptions(dbPath)))
            {
                var product = await verify.Products.AsNoTracking()
                    .Include(p => p.Variants)
                    .SingleAsync(p => p.Id == seeded.ProductId);

                Assert.Equal(14, product.Variants.Single(v => v.Id == seeded.VariantAId).Stock);
                Assert.Equal(5, product.Variants.Single(v => v.Id == seeded.VariantBId).Stock);
                Assert.Equal(19, product.Stock);
                Assert.Equal("STK004 Race PO", product.Name);
            }

            var logs = await GetStockLogsAsync(dbPath, seeded.ProductId);
            Assert.Contains(logs, l => l.Type == StockChangeType.Import && l.VariantId == seeded.VariantAId && l.ChangeQty == 4);
            Assert.DoesNotContain(logs, l => l.Type == StockChangeType.Adjust);
            Assert.False(string.IsNullOrWhiteSpace(editError));
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    [Fact]
    public async Task StockService_StockWrites_InvalidateProductConcurrencyStamp()
    {
        var dbPath = NewDbPath();
        try
        {
            var seeded = await SeedVariantProductAsync(dbPath, "STK004 Stamp", 10, 5);
            string stamp;
            await using (var db = new AppDbContext(SqliteOptions(dbPath)))
            {
                stamp = (await db.Products.AsNoTracking().SingleAsync(p => p.Id == seeded.ProductId)).ConcurrencyStamp;
            }

            // 1) Manual adjust (variant)
            await using (var db = new AppDbContext(SqliteOptions(dbPath)))
            {
                await new StockService(db).AdjustAsync(seeded.ProductId, seeded.VariantAId, 8,
                    "admin@stock004.test", "stock004-user", "Kiểm kê");
                await db.SaveChangesAsync();
            }
            var stampAfterAdjust = await GetStampAsync(dbPath, seeded.ProductId);
            Assert.NotEqual(stamp, stampAfterAdjust);

            // 2) Return item (RMA)
            await using (var db = new AppDbContext(SqliteOptions(dbPath)))
            {
                await new StockService(db).ReturnItemsAsync(seeded.ProductId, seeded.VariantAId, 1,
                    "Return#1", "Hoàn hàng", "admin@stock004.test", "stock004-user");
                await db.SaveChangesAsync();
            }
            var stampAfterReturn = await GetStampAsync(dbPath, seeded.ProductId);
            Assert.NotEqual(stampAfterAdjust, stampAfterReturn);

            // 3) Sale deduction
            await using (var db = new AppDbContext(SqliteOptions(dbPath)))
            {
                var product = await db.Products.Include(p => p.Variants)
                    .SingleAsync(p => p.Id == seeded.ProductId);
                var (ok, error) = await new StockService(db).DeductForSaleAsync(
                    product, seeded.VariantAId, 2, "Order#9002", "customer", "buyer-2");
                Assert.True(ok, error);
                await db.SaveChangesAsync();
            }
            var stampAfterSale = await GetStampAsync(dbPath, seeded.ProductId);
            Assert.NotEqual(stampAfterReturn, stampAfterSale);

            // 4) Purchase order import
            await using (var db = new AppDbContext(SqliteOptions(dbPath)))
            {
                var po = new PurchaseOrder
                {
                    SupplierName = "NCC Stamp",
                    CreatedBy = "admin",
                    TotalQty = 2,
                    TotalCost = 1_000_000
                };
                po.Items.Add(new PurchaseOrderItem
                {
                    ProductId = seeded.ProductId,
                    VariantId = seeded.VariantAId,
                    Quantity = 2,
                    CostPrice = 500_000
                });
                db.PurchaseOrders.Add(po);
                await db.SaveChangesAsync();
                await new StockService(db).ImportFromPOAsync(po, "admin@stock004.test", "stock004-user");
                await db.SaveChangesAsync();
            }
            var stampAfterImport = await GetStampAsync(dbPath, seeded.ProductId);
            Assert.NotEqual(stampAfterSale, stampAfterImport);
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    private static async Task<string> GetStampAsync(string dbPath, int productId)
    {
        await using var db = new AppDbContext(SqliteOptions(dbPath));
        return (await db.Products.AsNoTracking().SingleAsync(p => p.Id == productId)).ConcurrencyStamp;
    }

    // =========================================================================
    // Authorization: chỉ Admin được đổi stock qua Edit; Manager vẫn sửa metadata
    // =========================================================================

    [Fact]
    public async Task Edit_ManagerChangingStock_IsRejectedWithoutChangingStockOrWritingLogs()
    {
        var dbPath = NewDbPath();
        try
        {
            var seeded = await SeedVariantProductAsync(dbPath, "STK004 Manager Stock", 10, 5);
            var form = await LoadFormModelAsync(dbPath, seeded.ProductId);
            form.Name = "STK004 Manager Should Not Change";
            form.Variants.Single(v => v.Id == seeded.VariantAId).Stock = 20;

            await using (var db = new AppDbContext(SqliteOptions(dbPath)))
            {
                var controller = BuildController(db, "Manager");
                var result = await controller.Edit(form.Id, form, null, null);

                Assert.IsType<ViewResult>(result);
                Assert.False(controller.ModelState.IsValid);
            }

            await using (var verify = new AppDbContext(SqliteOptions(dbPath)))
            {
                var product = await verify.Products.AsNoTracking()
                    .Include(p => p.Variants)
                    .SingleAsync(p => p.Id == seeded.ProductId);
                Assert.Equal("STK004 Manager Stock", product.Name);
                Assert.Equal(10, product.Variants.Single(v => v.Id == seeded.VariantAId).Stock);
                Assert.Equal(5, product.Variants.Single(v => v.Id == seeded.VariantBId).Stock);
                Assert.Equal(15, product.Stock);
            }

            var logs = await GetStockLogsAsync(dbPath, seeded.ProductId);
            Assert.DoesNotContain(logs, l => l.Type == StockChangeType.Adjust);
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    [Fact]
    public async Task Edit_ManagerPlainProductStockChange_IsRejected()
    {
        var dbPath = NewDbPath();
        try
        {
            var seeded = await SeedPlainProductAsync(dbPath, "STK004 Manager Plain", 10);
            var form = await LoadFormModelAsync(dbPath, seeded.Id);
            form.Stock = 99;

            await using (var db = new AppDbContext(SqliteOptions(dbPath)))
            {
                var controller = BuildController(db, "Manager");
                var result = await controller.Edit(form.Id, form, null, null);

                Assert.IsType<ViewResult>(result);
                Assert.False(controller.ModelState.IsValid);
            }

            await using (var verify = new AppDbContext(SqliteOptions(dbPath)))
            {
                Assert.Equal(10, (await verify.Products.AsNoTracking().SingleAsync(p => p.Id == seeded.Id)).Stock);
            }
            Assert.Empty(await GetStockLogsAsync(dbPath, seeded.Id));
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    [Fact]
    public async Task Edit_ManagerMetadataOnlyChange_SucceedsAndPreservesStock()
    {
        var dbPath = NewDbPath();
        try
        {
            var seeded = await SeedVariantProductAsync(dbPath, "STK004 Manager Metadata", 10, 5);
            var form = await LoadFormModelAsync(dbPath, seeded.ProductId);
            form.Name = "STK004 Manager Metadata Renamed";

            await using (var db = new AppDbContext(SqliteOptions(dbPath)))
            {
                var controller = BuildController(db, "Manager");
                var result = await controller.Edit(form.Id, form, null, null);

                Assert.IsType<RedirectToActionResult>(result);
                Assert.True(controller.ModelState.IsValid,
                    string.Join("; ", controller.ModelState.Values.SelectMany(v => v.Errors).Select(e => e.ErrorMessage)));
            }

            await using (var verify = new AppDbContext(SqliteOptions(dbPath)))
            {
                var product = await verify.Products.AsNoTracking()
                    .Include(p => p.Variants)
                    .SingleAsync(p => p.Id == seeded.ProductId);
                Assert.Equal("STK004 Manager Metadata Renamed", product.Name);
                Assert.Equal(10, product.Variants.Single(v => v.Id == seeded.VariantAId).Stock);
                Assert.Equal(15, product.Stock);
            }
            Assert.Empty(await GetStockLogsAsync(dbPath, seeded.ProductId));
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    // =========================================================================
    // Variant/product stock sync invariant on delete/add
    // =========================================================================

    [Fact]
    public async Task Edit_DeletingVariantWithStock_IsRejectedAndPreservesInventory()
    {
        var dbPath = NewDbPath();
        try
        {
            var seeded = await SeedVariantProductAsync(dbPath, "STK004 Delete Stocked", 10, 5);
            var form = await LoadFormModelAsync(dbPath, seeded.ProductId);
            // Bỏ variant A khỏi form (xóa variant còn tồn 10)
            form.Variants = form.Variants.Where(v => v.Id != seeded.VariantAId).ToList();
            form.Stock = form.Variants.Sum(v => v.Stock);

            await using (var db = new AppDbContext(SqliteOptions(dbPath)))
            {
                var controller = BuildController(db, "Admin");
                var result = await controller.Edit(form.Id, form, null, null);

                Assert.IsType<ViewResult>(result);
                Assert.False(controller.ModelState.IsValid);
            }

            await using (var verify = new AppDbContext(SqliteOptions(dbPath)))
            {
                var product = await verify.Products.AsNoTracking()
                    .Include(p => p.Variants)
                    .SingleAsync(p => p.Id == seeded.ProductId);
                Assert.Equal(2, product.Variants.Count);
                Assert.Equal(10, product.Variants.Single(v => v.Id == seeded.VariantAId).Stock);
                Assert.Equal(5, product.Variants.Single(v => v.Id == seeded.VariantBId).Stock);
                Assert.Equal(15, product.Stock);
            }

            var logs = await GetStockLogsAsync(dbPath, seeded.ProductId);
            Assert.DoesNotContain(logs, l => l.Type == StockChangeType.Adjust);
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    [Fact]
    public async Task Edit_DeletingAllZeroStockVariants_KeepsCurrentProductStockInsteadOfPostedZero()
    {
        var dbPath = NewDbPath();
        try
        {
            // Product.Stock hiện tại = 7 (legacy/drift), variants đều 0 → form JS sẽ post Stock=0 khi xóa hết variant.
            int productId;
            await using (var seedDb = new AppDbContext(SqliteOptions(dbPath)))
            {
                await seedDb.Database.MigrateAsync();
                var product = new Product { Name = "STK004 Delete All", Price = 1_000_000, Stock = 7 };
                product.Variants.Add(new ProductVariant
                {
                    SKU = "STK004-DEL-A",
                    Color = "Đen",
                    OptionName = "Mặc định",
                    PriceType = "fixed",
                    Price = 1_000_000,
                    Stock = 0
                });
                seedDb.Products.Add(product);
                await seedDb.SaveChangesAsync();
                productId = product.Id;
            }

            var form = await LoadFormModelAsync(dbPath, productId);
            Assert.Equal(7, form.Stock);
            form.Variants.Clear();
            form.Stock = 0; // JS updateStockTotal() khi bảng variant rỗng

            await using (var db = new AppDbContext(SqliteOptions(dbPath)))
            {
                var controller = BuildController(db, "Admin");
                var result = await controller.Edit(form.Id, form, null, null);

                Assert.IsType<RedirectToActionResult>(result);
                Assert.True(controller.ModelState.IsValid,
                    string.Join("; ", controller.ModelState.Values.SelectMany(v => v.Errors).Select(e => e.ErrorMessage)));
            }

            await using (var verify = new AppDbContext(SqliteOptions(dbPath)))
            {
                var product = await verify.Products.AsNoTracking()
                    .Include(p => p.Variants)
                    .SingleAsync(p => p.Id == productId);
                Assert.Empty(product.Variants);
                Assert.Equal(7, product.Stock);
            }
            Assert.Empty(await GetStockLogsAsync(dbPath, productId));
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }
}

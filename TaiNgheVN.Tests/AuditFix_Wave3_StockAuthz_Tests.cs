using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Hosting;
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
using Microsoft.Extensions.FileProviders;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Core.Interfaces;
using TaiNgheVN.Core.Models;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Infrastructure.Repositories;
using TaiNgheVN.Infrastructure.Services;
using TaiNgheVN.Web.Controllers;
using TaiNgheVN.Web.Services;
using TaiNgheVN.Web.Services.ProductImport;
using C = TaiNgheVN.Web.Services.ProductImport.ProductImportColumns;

namespace TaiNgheVN.Tests;

/// <summary>
/// Wave 3 stock authorization regressions:
/// - Only Admin may set initial stock on Product Create.
/// - Adding the first variant to a stocked plain product must not silently wipe Product.Stock;
///   stock is relocated through StockService with net-zero StockLog delta.
/// - Manager cannot delete an unreferenced product that still has stock.
/// - Product import rejects creating the first variant with stock 0 on a stocked plain product.
/// </summary>
public class AuditFix_Wave3_StockAuthz_Tests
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
        public string? Content(string? contentPath) => contentPath ?? "";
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
        => Path.Combine(Path.GetTempPath(), $"tainghevn-wave3-stock-{Guid.NewGuid():N}.db");

    private static void DeleteDb(string dbPath)
    {
        SqliteConnection.ClearAllPools();
        foreach (var suffix in new[] { "", "-shm", "-wal" })
        {
            var file = dbPath + suffix;
            if (File.Exists(file)) File.Delete(file);
        }
    }

    private static ProductsController BuildController(AppDbContext db, string role)
    {
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.NameIdentifier, "wave3-user"),
                new Claim(ClaimTypes.Name, role == "Admin" ? "admin@wave3.test" : "manager@wave3.test"),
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
        await using var db = new AppDbContext(SqliteOptions(dbPath));
        await db.Database.MigrateAsync();
        var product = new Product { Name = name, Price = 1_000_000, Stock = stock };
        db.Products.Add(product);
        await db.SaveChangesAsync();
        return product;
    }

    private static async Task<Product> SeedVariantProductAsync(string dbPath, string name, int productStock, int variantStock)
    {
        await using var db = new AppDbContext(SqliteOptions(dbPath));
        await db.Database.MigrateAsync();
        var product = new Product { Name = name, Price = 1_000_000, Stock = productStock };
        product.Variants.Add(new ProductVariant
        {
            SKU = $"WAVE3-{Guid.NewGuid():N}",
            Color = "Đen",
            OptionName = "Mặc định",
            PriceType = "fixed",
            Price = 1_000_000,
            Stock = variantStock
        });
        db.Products.Add(product);
        await db.SaveChangesAsync();
        return product;
    }

    private static async Task<Product> LoadFormModelAsync(string dbPath, int productId)
    {
        await using var db = new AppDbContext(SqliteOptions(dbPath));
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
    // 1. First variant with Stock = 0 on a plain product with Stock = 8
    // =========================================================================

    [Theory]
    [InlineData("Manager")]
    [InlineData("Admin")]
    public async Task Edit_AddFirstVariantWithZeroStock_OnStockedPlainProduct_IsRejectedAndPreservesStock(string role)
    {
        var dbPath = NewDbPath();
        try
        {
            var seeded = await SeedPlainProductAsync(dbPath, "Wave3 Plain Zero Variant", 8);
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
                    Stock = 0,
                    SKU = $"WAVE3-ZERO-{role}"
                }
            };

            await using (var db = new AppDbContext(SqliteOptions(dbPath)))
            {
                var controller = BuildController(db, role);
                var result = await controller.Edit(form.Id, form, null, null);

                Assert.IsType<ViewResult>(result);
                Assert.False(controller.ModelState.IsValid);
            }

            await using (var verify = new AppDbContext(SqliteOptions(dbPath)))
            {
                var product = await verify.Products.AsNoTracking()
                    .Include(p => p.Variants)
                    .SingleAsync(p => p.Id == seeded.Id);
                Assert.Equal(8, product.Stock);
                Assert.Equal(8, product.EffectiveStock);
                Assert.Empty(product.Variants);
            }

            var logs = await GetStockLogsAsync(dbPath, seeded.Id);
            Assert.DoesNotContain(logs, l => l.Type == StockChangeType.Adjust);
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    // =========================================================================
    // 2. Admin relocates plain stock into first variant with net-zero StockLog
    // =========================================================================

    [Fact]
    public async Task Edit_AdminAddsFirstVariantWithMatchingStock_KeepsEffectiveStockAndNetZeroLogDelta()
    {
        var dbPath = NewDbPath();
        try
        {
            var seeded = await SeedPlainProductAsync(dbPath, "Wave3 Plain Relocate", 8);
            var form = await LoadFormModelAsync(dbPath, seeded.Id);
            form.Variants = new List<ProductVariant>
            {
                new()
                {
                    Id = 0,
                    Color = "Đen",
                    OptionName = "Mặc định",
                    PriceType = "fixed",
                    Price = 1_000_000,
                    ExtraPrice = 0,
                    Stock = 8,
                    SKU = "WAVE3-RELOCATE-1"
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

            int variantId;
            await using (var verify = new AppDbContext(SqliteOptions(dbPath)))
            {
                var product = await verify.Products.AsNoTracking()
                    .Include(p => p.Variants)
                    .SingleAsync(p => p.Id == seeded.Id);
                var variant = Assert.Single(product.Variants);
                variantId = variant.Id;
                Assert.Equal(8, variant.Stock);
                Assert.Equal(8, product.Stock);
                Assert.Equal(8, product.TotalVariantStock);
                Assert.Equal(8, product.EffectiveStock);
            }

            var logs = await GetStockLogsAsync(dbPath, seeded.Id);
            var adjustLogs = logs.Where(l => l.Type == StockChangeType.Adjust).ToList();
            Assert.Equal(2, adjustLogs.Count);
            Assert.Equal(0, adjustLogs.Sum(l => l.ChangeQty));

            Assert.Contains(adjustLogs, l =>
                l.VariantId is null && l.OldStock == 8 && l.NewStock == 0 && l.ChangeQty == -8);
            Assert.Contains(adjustLogs, l =>
                l.VariantId == variantId && l.OldStock == 0 && l.NewStock == 8 && l.ChangeQty == 8);
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    // =========================================================================
    // 3. Product Create initial stock is Admin-only and goes through StockLog
    // =========================================================================

    [Fact]
    public async Task Create_ManagerWithInitialStock_IsRejectedAndPersistsNothing()
    {
        var dbPath = NewDbPath();
        try
        {
            await using (var db = new AppDbContext(SqliteOptions(dbPath)))
            {
                await db.Database.MigrateAsync();
            }

            var product = new Product { Name = "Wave3 Manager Create", Price = 1_000_000, Stock = 8 };

            await using (var db = new AppDbContext(SqliteOptions(dbPath)))
            {
                var controller = BuildController(db, "Manager");
                var result = await controller.Create(product, null, null);

                Assert.IsType<ViewResult>(result);
                Assert.False(controller.ModelState.IsValid);
                Assert.True(controller.ModelState.TryGetValue(nameof(Product.Stock), out var stockState));
                Assert.NotEmpty(stockState!.Errors);
            }

            await using (var verify = new AppDbContext(SqliteOptions(dbPath)))
            {
                Assert.False(await verify.Products.AnyAsync(p => p.Name == "Wave3 Manager Create"));
                Assert.Empty(await verify.StockLogs.ToListAsync());
            }
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    [Fact]
    public async Task Create_AdminWithInitialStock_SucceedsAndWritesAdjustStockLog()
    {
        var dbPath = NewDbPath();
        try
        {
            await using (var db = new AppDbContext(SqliteOptions(dbPath)))
            {
                await db.Database.MigrateAsync();
            }

            var product = new Product { Name = "Wave3 Admin Create", Price = 1_000_000, Stock = 8 };

            await using (var db = new AppDbContext(SqliteOptions(dbPath)))
            {
                var controller = BuildController(db, "Admin");
                var result = await controller.Create(product, null, null);

                Assert.IsType<RedirectToActionResult>(result);
                Assert.True(controller.ModelState.IsValid,
                    string.Join("; ", controller.ModelState.Values.SelectMany(v => v.Errors).Select(e => e.ErrorMessage)));
            }

            int productId;
            await using (var verify = new AppDbContext(SqliteOptions(dbPath)))
            {
                var stored = await verify.Products.AsNoTracking().SingleAsync(p => p.Name == "Wave3 Admin Create");
                productId = stored.Id;
                Assert.Equal(8, stored.Stock);
            }

            var logs = await GetStockLogsAsync(dbPath, productId);
            var adjust = Assert.Single(logs, l => l.Type == StockChangeType.Adjust);
            Assert.Null(adjust.VariantId);
            Assert.Equal(0, adjust.OldStock);
            Assert.Equal(8, adjust.NewStock);
            Assert.Equal(8, adjust.ChangeQty);
            Assert.Equal("admin@wave3.test", adjust.PerformedBy);
            Assert.Equal("wave3-user", adjust.UserId);
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    // =========================================================================
    // 4. Manager cannot delete unreferenced product that still has stock
    // =========================================================================

    [Fact]
    public async Task DeleteConfirmed_ManagerOnStockedPlainProduct_IsBlocked()
    {
        var dbPath = NewDbPath();
        try
        {
            var seeded = await SeedPlainProductAsync(dbPath, "Wave3 Plain Delete", 6);

            await using (var db = new AppDbContext(SqliteOptions(dbPath)))
            {
                var controller = BuildController(db, "Manager");
                var result = await controller.DeleteConfirmed(seeded.Id);

                Assert.IsType<RedirectToActionResult>(result);
                Assert.False(string.IsNullOrWhiteSpace(controller.TempData["Error"] as string));
            }

            await using (var verify = new AppDbContext(SqliteOptions(dbPath)))
            {
                var product = await verify.Products.AsNoTracking().SingleOrDefaultAsync(p => p.Id == seeded.Id);
                Assert.NotNull(product);
                Assert.Equal(6, product!.Stock);
            }
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    [Fact]
    public async Task DeleteConfirmed_ManagerOnVariantProductWithEffectiveStock_IsBlocked()
    {
        var dbPath = NewDbPath();
        try
        {
            // Product.Stock = 0 but EffectiveStock = SUM(variants) = 3.
            var seeded = await SeedVariantProductAsync(dbPath, "Wave3 Variant Delete", 0, 3);

            await using (var db = new AppDbContext(SqliteOptions(dbPath)))
            {
                var controller = BuildController(db, "Manager");
                var result = await controller.DeleteConfirmed(seeded.Id);

                Assert.IsType<RedirectToActionResult>(result);
                Assert.False(string.IsNullOrWhiteSpace(controller.TempData["Error"] as string));
            }

            await using (var verify = new AppDbContext(SqliteOptions(dbPath)))
            {
                var product = await verify.Products.AsNoTracking()
                    .Include(p => p.Variants)
                    .SingleOrDefaultAsync(p => p.Id == seeded.Id);
                Assert.NotNull(product);
                Assert.Single(product!.Variants);
                Assert.Equal(3, product.EffectiveStock);
            }
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    // =========================================================================
    // 5. Import creating first variant with stock 0 on stocked plain product
    // =========================================================================

    private static ParsedImportRow ImportRow(int rowNumber, params (string Column, string Value)[] cells) => new()
    {
        RowNumber = rowNumber,
        Cells = cells.ToDictionary(x => x.Column, x => x.Value, StringComparer.OrdinalIgnoreCase)
    };

    [Fact]
    public async Task ImportValidator_FirstVariantWithZeroStock_OnStockedPlainProduct_IsRejected()
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options);
        await db.Database.MigrateAsync();

        var product = new Product { Name = "Wave3 Plain Import", Price = 1_000_000, Stock = 8 };
        db.Products.Add(product);
        await db.SaveChangesAsync();

        var catalog = await ProductImportCatalog.LoadAsync(db);
        var row = ImportRow(2,
            (C.Sku, "WAVE3-IMPORT-0"),
            (C.ProductName, "Wave3 Plain Import"),
            (C.Color, "Đen"),
            (C.OptionName, "Mặc định"),
            (C.PriceType, "fixed"),
            (C.Price, "1000000"),
            (C.Stock, "0"));

        var result = ProductImportValidator.Validate(new[] { row }, catalog, isAdmin: true);

        var plan = Assert.Single(result.Rows);
        Assert.False(plan.IsValid);
        Assert.Equal(ImportRowAction.Error, plan.Action);
        Assert.Contains(plan.Errors, e => e.Contains("chưa có biến thể", StringComparison.OrdinalIgnoreCase));

        var unchanged = await db.Products.AsNoTracking().SingleAsync(p => p.Id == product.Id);
        Assert.Equal(8, unchanged.Stock);
        Assert.Empty(await db.ProductVariants.Where(v => v.ProductId == product.Id).ToListAsync());
    }

    private sealed class StubWebHostEnvironment : IWebHostEnvironment
    {
        public StubWebHostEnvironment(string webRootPath) => WebRootPath = webRootPath;
        public string ApplicationName { get; set; } = "TaiNgheVN.Tests";
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; }
        public string EnvironmentName { get; set; } = "Development";
        public string ContentRootPath { get; set; } = string.Empty;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class ImportEnv : IAsyncDisposable
    {
        public required SqliteConnection Connection { get; init; }
        public required AppDbContext Db { get; init; }
        public required string WebRoot { get; init; }
        public required string PreviewRoot { get; init; }
        public required ProductImportPreviewStore Store { get; init; }
        public required ProductImportService Service { get; init; }

        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
            await Connection.DisposeAsync();
            foreach (var dir in new[] { WebRoot, PreviewRoot })
            {
                try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { /* best effort */ }
            }
        }
    }

    private static async Task<ImportEnv> CreateImportEnvAsync()
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options);
        await db.Database.MigrateAsync();

        var webRoot = Path.Combine(Path.GetTempPath(), "tainghevn-wave3-web-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(webRoot, "user-uploads", "products"));
        var previewRoot = Path.Combine(Path.GetTempPath(), "tainghevn-wave3-preview-" + Guid.NewGuid().ToString("N"));
        var storage = new LocalFileStorageService(new StubWebHostEnvironment(webRoot));
        var store = new ProductImportPreviewStore(previewRoot);
        var accessor = new HttpContextAccessor();
        var stock = new StockService(db);
        var audit = new AuditLogger(db, accessor);
        var service = new ProductImportService(db, storage, stock, audit, store, accessor, null);
        return new ImportEnv
        {
            Connection = connection, Db = db, WebRoot = webRoot, PreviewRoot = previewRoot,
            Store = store, Service = service
        };
    }

    private static IFormFile CsvUpload(string content)
    {
        var text = content.StartsWith('\uFEFF') ? content[1..] : content;
        var bytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(text)).ToArray();
        return new FormFile(new MemoryStream(bytes), 0, bytes.Length, "file", "data.csv");
    }

    private static string CsvLine(params string[] cells)
        => string.Join(",", cells.Select(ProductImportFileCodec.EscapeCsvCell));

    [Fact]
    public async Task ImportService_FirstVariantWithZeroStock_OnStockedPlainProduct_RejectsWithoutWipingStock()
    {
        await using var env = await CreateImportEnvAsync();
        var product = new Product { Name = "Wave3 Service Import", Price = 1_000_000, Stock = 8 };
        env.Db.Products.Add(product);
        await env.Db.SaveChangesAsync();

        var csv = "sku,product_name,color,option_name,price_type,price,stock\n" +
            CsvLine("WAVE3-SVC-0", "Wave3 Service Import", "Đen", "Mặc định", "fixed", "1000000", "0") + "\n";

        var created = await env.Service.CreatePreviewAsync(CsvUpload(csv), null, null, "admin-1", isAdmin: true);
        Assert.True(created.Ok, created.Error);

        var preview = await env.Service.GetPreviewAsync(created.Token!, "admin-1", isAdmin: true);
        Assert.NotNull(preview);
        var row = Assert.Single(preview!.Rows);
        Assert.False(row.IsValid);
        Assert.Contains(row.Errors, e => e.Contains("chưa có biến thể", StringComparison.OrdinalIgnoreCase));

        var confirm = await env.Service.ConfirmAsync(created.Token!, "admin-1", isAdmin: true, "admin@wave3.test");
        Assert.False(confirm.Ok);

        await using (var verify = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(env.Connection).Options))
        {
            var stored = await verify.Products.AsNoTracking()
                .Include(p => p.Variants)
                .SingleAsync(p => p.Id == product.Id);
            Assert.Equal(8, stored.Stock);
            Assert.Equal(8, stored.EffectiveStock);
            Assert.Empty(stored.Variants);
            Assert.Empty(await verify.StockLogs.ToListAsync());
        }
    }
}

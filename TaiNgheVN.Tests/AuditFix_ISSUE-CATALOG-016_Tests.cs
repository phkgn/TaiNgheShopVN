using System.Collections;
using System.Reflection;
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
using Microsoft.Extensions.Caching.Memory;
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
/// Regression tests for ISSUE-CATALOG-016: both suggest cache layers (SQL SearchSuggest
/// 2-minute cache + semantic suggest 10-minute cache) must be invalidated when catalog
/// data changes through admin product/stock mutations, so endpoints never serve stale
/// price/name/stock or links to deleted products.
/// </summary>
public class AuditFix_ISSUE_CATALOG_016_Tests
{
    private const string Keyword = "zcat016";
    private const string CategoryName = "ZCAT016 Category";

    private sealed class Env : IAsyncDisposable
    {
        public required string DbPath { get; init; }
        public required ServiceProvider Services { get; init; }
        public required IMemoryCache Cache { get; init; }
        public required UserManager<AppUser> UserManager { get; init; }
        public required DbContextOptions<AppDbContext> Options { get; init; }

        public AppDbContext NewDb() => new(Options);

        public async ValueTask DisposeAsync()
        {
            await Services.DisposeAsync();
            SqliteConnection.ClearAllPools();
            foreach (var suffix in new[] { "", "-shm", "-wal" })
            {
                var file = DbPath + suffix;
                if (File.Exists(file)) File.Delete(file);
            }
        }
    }

    private sealed record SuggestRow(int Id, string Name, long Price, int Stock, string? Url);

    private sealed class FakeFileStorage : IFileStorageService
    {
        public Task<string> SaveFileAsync(FileUploadData file, string folderName)
            => Task.FromResult($"/user-uploads/{folderName}/test-{Guid.NewGuid():N}.jpg");

        public Task DeleteFileAsync(string filePath) => Task.CompletedTask;
    }

    private sealed class DummyTempDataProvider : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }

    private sealed class SimpleUrlHelper : IUrlHelper
    {
        public ActionContext ActionContext { get; }
        public SimpleUrlHelper(ActionContext ctx) => ActionContext = ctx;
        public string? Action(UrlActionContext actionContext) =>
            $"/{actionContext.Controller}/{actionContext.Action}";
        public string? Content(string? contentPath) => contentPath ?? "";
        public bool IsLocalUrl(string? url) => !string.IsNullOrEmpty(url) && url.StartsWith('/');
        public string? Link(string? routeName, object? values) => "/";
        public string? RouteUrl(UrlRouteContext routeContext) => "/";
    }

    private static async Task<Env> CreateEnvAsync()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"tainghevn-catalog016-{Guid.NewGuid():N}.db");
        var connectionString = $"Data Source={dbPath};Default Timeout=30";

        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(connectionString)
            .Options;

        // DB-011: real EF Core migration pipeline on a real SQLite file.
        await using (var migrateDb = new AppDbContext(options))
        {
            await migrateDb.Database.MigrateAsync();
        }

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMemoryCache();
        services.AddDbContext<AppDbContext>(o => o.UseSqlite(connectionString));
        services.AddIdentity<AppUser, IdentityRole>()
            .AddEntityFrameworkStores<AppDbContext>()
            .AddDefaultTokenProviders();
        services.AddHttpContextAccessor();

        var sp = services.BuildServiceProvider();
        return new Env
        {
            DbPath = dbPath,
            Services = sp,
            Cache = sp.GetRequiredService<IMemoryCache>(),
            UserManager = sp.GetRequiredService<UserManager<AppUser>>(),
            Options = options
        };
    }

    private static async Task<int> EnsureCategoryAsync(AppDbContext db)
    {
        var category = await db.Categories.FirstOrDefaultAsync(c => c.Name == CategoryName);
        if (category is null)
        {
            category = new Category { Name = CategoryName, SortOrder = 1 };
            db.Categories.Add(category);
            await db.SaveChangesAsync();
        }
        return category.Id;
    }

    private static async Task<int> SeedProductAsync(Env env, string name, long price, int stock,
        bool withVariant = false, bool withGalleryImage = false)
    {
        await using var db = env.NewDb();
        var categoryId = await EnsureCategoryAsync(db);
        var product = new Product
        {
            Name = name,
            Brand = "ZCAT016Brand",
            Price = price,
            Stock = stock,
            CategoryId = categoryId,
            Description = "Tai nghe test ZCAT016",
            ImageUrl = $"/images/catalog016-{Guid.NewGuid():N}.jpg",
            CreatedDate = DateTime.UtcNow
        };
        if (withVariant)
        {
            product.Variants.Add(new ProductVariant
            {
                Color = "Đen",
                OptionName = "Mặc định",
                PriceType = "fixed",
                Price = price,
                Stock = stock,
                SKU = $"ZCAT016-{Guid.NewGuid():N}"[..30]
            });
        }
        db.Products.Add(product);
        await db.SaveChangesAsync();

        if (withGalleryImage)
        {
            db.ProductImages.Add(new ProductImage
            {
                ProductId = product.Id,
                ImageUrl = $"/user-uploads/products/gallery-{Guid.NewGuid():N}.jpg",
                SortOrder = 0
            });
            await db.SaveChangesAsync();
        }
        return product.Id;
    }

    private static ClaimsPrincipal AdminPrincipal()
    {
        var identity = new ClaimsIdentity(new[]
        {
            new Claim(ClaimTypes.NameIdentifier, "catalog016-admin"),
            new Claim(ClaimTypes.Name, "admin@catalog016.test"),
            new Claim(ClaimTypes.Role, "Admin")
        }, "TestAuth");
        return new ClaimsPrincipal(identity);
    }

    private static DefaultHttpContext NewHttpContext(Env env)
    {
        var http = new DefaultHttpContext
        {
            RequestServices = env.Services,
            User = AdminPrincipal()
        };
        http.Request.ContentType = "application/x-www-form-urlencoded";
        http.Request.Body = new MemoryStream();
        return http;
    }

    private static TaiNgheVN.Web.Controllers.ProductsController CreateProductsController(Env env, AppDbContext db)
    {
        var http = NewHttpContext(env);
        var accessor = new HttpContextAccessor { HttpContext = http };
        var controller = new TaiNgheVN.Web.Controllers.ProductsController(
            new ProductRepository(db),
            new FakeFileStorage(),
            db,
            env.UserManager,
            new AuditLogger(db, accessor))
        {
            ControllerContext = new ControllerContext { HttpContext = http },
            TempData = new TempDataDictionary(http, new DummyTempDataProvider()),
            Url = new SimpleUrlHelper(new ActionContext(http, new RouteData(), new ActionDescriptor()))
        };
        return controller;
    }

    private static TaiNgheVN.Web.Areas.Admin.Controllers.InventoryController CreateInventoryController(Env env, AppDbContext db)
    {
        var http = NewHttpContext(env);
        var accessor = new HttpContextAccessor { HttpContext = http };
        var controller = new TaiNgheVN.Web.Areas.Admin.Controllers.InventoryController(
            db,
            new StockService(db),
            new AuditLogger(db, accessor))
        {
            ControllerContext = new ControllerContext { HttpContext = http },
            TempData = new TempDataDictionary(http, new DummyTempDataProvider()),
            Url = new SimpleUrlHelper(new ActionContext(http, new RouteData(), new ActionDescriptor()))
        };
        return controller;
    }

    private static object? GetProperty(object value, string name)
    {
        var prop = value.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
        Assert.NotNull(prop);
        return prop!.GetValue(value);
    }

    private static async Task<List<SuggestRow>> QuerySqlSuggestAsync(Env env, string q, int limit = 6)
    {
        await using var db = env.NewDb();
        var controller = CreateProductsController(env, db);
        var result = await controller.SearchSuggest(q, limit, env.Cache);
        var json = Assert.IsType<JsonResult>(result);
        var items = Assert.IsAssignableFrom<IEnumerable>(json.Value).Cast<object>().ToList();
        return items.Select(item => new SuggestRow(
            Convert.ToInt32(GetProperty(item, "id")),
            (string)GetProperty(item, "name")!,
            Convert.ToInt64(GetProperty(item, "currentPrice")),
            Convert.ToInt32(GetProperty(item, "stock")),
            (string?)GetProperty(item, "url"))).ToList();
    }

    private static async Task<List<SuggestRow>> QuerySemanticSuggestAsync(Env env, string q, int limit = 6)
    {
        await using var db = env.NewDb();
        var http = NewHttpContext(env);
        var actionContext = new ActionContext(http, new RouteData(), new ActionDescriptor());
        var service = new SemanticSuggestService(db, env.Cache);
        var controller = new SuggestController(service)
        {
            ControllerContext = new ControllerContext { HttpContext = http },
            Url = new SimpleUrlHelper(actionContext)
        };
        var result = await controller.Get(q, limit);
        var json = Assert.IsType<JsonResult>(result);
        Assert.NotNull(json.Value);
        var items = Assert.IsAssignableFrom<IEnumerable>(GetProperty(json.Value!, "items"))
            .Cast<object>().ToList();
        return items.Select(item => new SuggestRow(
            Convert.ToInt32(GetProperty(item, "Id")),
            (string)GetProperty(item, "Name")!,
            Convert.ToInt64(GetProperty(item, "price")),
            Convert.ToInt32(GetProperty(item, "Stock")),
            (string?)GetProperty(item, "url"))).ToList();
    }

    private static async Task<Product> LoadProductAsync(Env env, int id)
    {
        await using var db = env.NewDb();
        return await db.Products.AsNoTracking().Include(p => p.Variants).SingleAsync(p => p.Id == id);
    }

    [Fact]
    public async Task Create_WarmCaches_NewProductVisibleInBothSuggestEndpoints()
    {
        var env = await CreateEnvAsync();
        try
        {
            // Warm both caches with a query that currently matches nothing.
            Assert.Empty(await QuerySqlSuggestAsync(env, "zcat016 new", 6));
            Assert.Empty(await QuerySemanticSuggestAsync(env, "zcat016 new", 6));

            await using (var db = env.NewDb())
            {
                var controller = CreateProductsController(env, db);
                var product = new Product
                {
                    Name = "ZCAT016 New Arrival",
                    Brand = "ZCAT016Brand",
                    Price = 2_500_000,
                    Stock = 4,
                    CategoryId = await EnsureCategoryAsync(db),
                    Description = "Sản phẩm mới ZCAT016",
                    ImageUrl = "/images/zcat016-new.jpg",
                    CreatedDate = DateTime.UtcNow
                };
                var result = await controller.Create(product, null, null);
                Assert.IsType<RedirectToActionResult>(result);
            }

            var sqlItems = await QuerySqlSuggestAsync(env, "zcat016 new", 6);
            Assert.Contains(sqlItems, x => x.Name == "ZCAT016 New Arrival" && x.Price == 2_500_000 && x.Stock == 4);

            var semanticItems = await QuerySemanticSuggestAsync(env, "zcat016 new", 6);
            Assert.Contains(semanticItems, x => x.Name == "ZCAT016 New Arrival" && x.Price == 2_500_000 && x.Stock == 4);
        }
        finally
        {
            await env.DisposeAsync();
        }
    }

    [Fact]
    public async Task Edit_NameAndPrice_WarmCaches_BothEndpointsReflectFreshValues()
    {
        var env = await CreateEnvAsync();
        try
        {
            var productId = await SeedProductAsync(env, "ZCAT016 Sony Old", 1_000_000, 5);

            var warmSql = await QuerySqlSuggestAsync(env, Keyword, 6);
            var warmSemantic = await QuerySemanticSuggestAsync(env, Keyword, 6);
            Assert.Contains(warmSql, x => x.Id == productId && x.Name == "ZCAT016 Sony Old" && x.Price == 1_000_000);
            Assert.Contains(warmSemantic, x => x.Id == productId && x.Name == "ZCAT016 Sony Old" && x.Price == 1_000_000);

            var existing = await LoadProductAsync(env, productId);
            await using (var db = env.NewDb())
            {
                var controller = CreateProductsController(env, db);
                var posted = new Product
                {
                    Id = existing.Id,
                    Name = "ZCAT016 Sony New",
                    Brand = existing.Brand,
                    Price = 1_500_000,
                    SalePrice = existing.SalePrice,
                    SaleEndDate = existing.SaleEndDate,
                    Stock = existing.Stock,
                    CategoryId = existing.CategoryId,
                    Description = existing.Description,
                    TechSpecsJson = existing.TechSpecsJson,
                    ImageUrl = existing.ImageUrl,
                    ConcurrencyStamp = existing.ConcurrencyStamp,
                    CreatedDate = existing.CreatedDate,
                    Variants = new List<ProductVariant>()
                };
                var result = await controller.Edit(productId, posted, null, null);
                Assert.IsType<RedirectToActionResult>(result);
            }

            var sqlAfter = await QuerySqlSuggestAsync(env, Keyword, 6);
            var sqlRow = Assert.Single(sqlAfter, x => x.Id == productId);
            Assert.Equal("ZCAT016 Sony New", sqlRow.Name);
            Assert.Equal(1_500_000, sqlRow.Price);

            var semanticAfter = await QuerySemanticSuggestAsync(env, Keyword, 6);
            var semanticRow = Assert.Single(semanticAfter, x => x.Id == productId);
            Assert.Equal("ZCAT016 Sony New", semanticRow.Name);
            Assert.Equal(1_500_000, semanticRow.Price);
        }
        finally
        {
            await env.DisposeAsync();
        }
    }

    [Fact]
    public async Task Delete_WarmCaches_BothEndpointsNoLongerReturnDeletedProduct()
    {
        var env = await CreateEnvAsync();
        try
        {
            var productId = await SeedProductAsync(env, "ZCAT016 Delete Me", 2_000_000, 3);

            var warmSql = await QuerySqlSuggestAsync(env, Keyword, 6);
            var warmSemantic = await QuerySemanticSuggestAsync(env, Keyword, 6);
            Assert.Contains(warmSql, x => x.Id == productId);
            Assert.Contains(warmSemantic, x => x.Id == productId);

            await using (var db = env.NewDb())
            {
                var controller = CreateProductsController(env, db);
                var result = await controller.DeleteConfirmed(productId);
                Assert.IsType<RedirectToActionResult>(result);
            }

            // Deleted product must not linger in either cache layer (no stale 404 links).
            var sqlAfter = await QuerySqlSuggestAsync(env, Keyword, 6);
            Assert.DoesNotContain(sqlAfter, x => x.Id == productId);

            var semanticAfter = await QuerySemanticSuggestAsync(env, Keyword, 6);
            Assert.DoesNotContain(semanticAfter, x => x.Id == productId);

            // Sanity: deleted product's Details route is 404.
            await using (var db = env.NewDb())
            {
                var controller = CreateProductsController(env, db);
                var details = await controller.Details(productId);
                Assert.IsType<NotFoundResult>(details);
            }
        }
        finally
        {
            await env.DisposeAsync();
        }
    }

    [Fact]
    public async Task DeleteGalleryImage_WarmCaches_InvalidatesBothSuggestCacheEntries()
    {
        var env = await CreateEnvAsync();
        try
        {
            var productId = await SeedProductAsync(env, "ZCAT016 Gallery Watch", 3_000_000, 4, withGalleryImage: true);

            var warmSql = await QuerySqlSuggestAsync(env, Keyword, 6);
            var warmSemantic = await QuerySemanticSuggestAsync(env, Keyword, 6);
            Assert.Contains(warmSql, x => x.Id == productId);
            Assert.Contains(warmSemantic, x => x.Id == productId);

            // Preserve CATALOG-004 key contracts while checking both entries exist after warming.
            Assert.True(env.Cache.TryGetValue($"suggest:{Keyword}:6", out _));
            Assert.True(env.Cache.TryGetValue($"semantic-suggest:{Keyword}", out _));

            int imageId;
            await using (var db = env.NewDb())
            {
                imageId = await db.ProductImages.Where(i => i.ProductId == productId).Select(i => i.Id).SingleAsync();
            }
            await using (var db = env.NewDb())
            {
                var controller = CreateProductsController(env, db);
                var result = await controller.DeleteGalleryImage(imageId);
                var json = Assert.IsType<JsonResult>(result);
                Assert.Equal(true, GetProperty(json.Value!, "success"));
            }

            Assert.False(env.Cache.TryGetValue($"suggest:{Keyword}:6", out _));
            Assert.False(env.Cache.TryGetValue($"semantic-suggest:{Keyword}", out _));
        }
        finally
        {
            await env.DisposeAsync();
        }
    }

    [Fact]
    public async Task AdminInventoryAdjustStock_WarmCaches_BothEndpointsReflectFreshEffectiveStock()
    {
        var env = await CreateEnvAsync();
        try
        {
            var productId = await SeedProductAsync(env, "ZCAT016 Stock Watch", 1_000_000, 5, withVariant: true);
            int variantId;
            await using (var db = env.NewDb())
            {
                variantId = await db.ProductVariants.Where(v => v.ProductId == productId).Select(v => v.Id).SingleAsync();
            }

            var warmSql = await QuerySqlSuggestAsync(env, Keyword, 6);
            var warmSemantic = await QuerySemanticSuggestAsync(env, Keyword, 6);
            Assert.Contains(warmSql, x => x.Id == productId && x.Stock == 5);
            Assert.Contains(warmSemantic, x => x.Id == productId && x.Stock == 5);

            await using (var db = env.NewDb())
            {
                var controller = CreateInventoryController(env, db);
                var result = await controller.Adjust(productId, variantId, 0, "Kiểm kê test");
                Assert.IsType<RedirectToActionResult>(result);
            }

            var sqlAfter = await QuerySqlSuggestAsync(env, Keyword, 6);
            Assert.Contains(sqlAfter, x => x.Id == productId && x.Stock == 0);

            var semanticAfter = await QuerySemanticSuggestAsync(env, Keyword, 6);
            Assert.Contains(semanticAfter, x => x.Id == productId && x.Stock == 0);
        }
        finally
        {
            await env.DisposeAsync();
        }
    }

    [Fact]
    public async Task AdminInventoryCompletePO_WarmCaches_BothEndpointsReflectImportedStock()
    {
        var env = await CreateEnvAsync();
        try
        {
            var productId = await SeedProductAsync(env, "ZCAT016 Import Watch", 1_200_000, 5);
            int poId;
            await using (var db = env.NewDb())
            {
                var po = new PurchaseOrder
                {
                    SupplierName = "ZCAT016 Supplier",
                    Status = PurchaseOrderStatus.Draft,
                    CreatedBy = "admin@catalog016.test",
                    CreatedById = "catalog016-admin",
                    TotalQty = 7,
                    TotalCost = 7 * 380_000
                };
                po.Items.Add(new PurchaseOrderItem
                {
                    ProductId = productId,
                    Quantity = 7,
                    CostPrice = 380_000
                });
                db.PurchaseOrders.Add(po);
                await db.SaveChangesAsync();
                poId = po.Id;
            }

            var warmSql = await QuerySqlSuggestAsync(env, Keyword, 6);
            var warmSemantic = await QuerySemanticSuggestAsync(env, Keyword, 6);
            Assert.Contains(warmSql, x => x.Id == productId && x.Stock == 5);
            Assert.Contains(warmSemantic, x => x.Id == productId && x.Stock == 5);

            await using (var db = env.NewDb())
            {
                var controller = CreateInventoryController(env, db);
                var result = await controller.CompletePO(poId);
                Assert.IsType<RedirectToActionResult>(result);
            }

            var sqlAfter = await QuerySqlSuggestAsync(env, Keyword, 6);
            Assert.Contains(sqlAfter, x => x.Id == productId && x.Stock == 12);

            var semanticAfter = await QuerySemanticSuggestAsync(env, Keyword, 6);
            Assert.Contains(semanticAfter, x => x.Id == productId && x.Stock == 12);
        }
        finally
        {
            await env.DisposeAsync();
        }
    }

    [Fact]
    public void CatalogSuggestCache_StaleSnapshotAfterInvalidate_CannotRepopulateCache()
    {
        var cache = new MemoryCache(new MemoryCacheOptions());
        var staleSnapshot = CatalogSuggestCache.Capture(cache);

        CatalogSuggestCache.Invalidate(cache);

        var wroteStale = CatalogSuggestCache.SetIfCurrent(
            cache, staleSnapshot, $"suggest:{Keyword}:6", new List<object> { "stale" }, TimeSpan.FromMinutes(2));
        Assert.False(wroteStale);
        Assert.False(cache.TryGetValue($"suggest:{Keyword}:6", out _));

        var currentSnapshot = CatalogSuggestCache.Capture(cache);
        var wroteFresh = CatalogSuggestCache.SetIfCurrent(
            cache, currentSnapshot, $"suggest:{Keyword}:6", new List<object> { "fresh" }, TimeSpan.FromMinutes(2));
        Assert.True(wroteFresh);
        Assert.True(cache.TryGetValue($"suggest:{Keyword}:6", out _));

        CatalogSuggestCache.Invalidate(cache);
        Assert.False(cache.TryGetValue($"suggest:{Keyword}:6", out _));
    }

    [Fact]
    public async Task StockServiceWithSharedCache_WarmCaches_InvalidatesBothSuggestEntries()
    {
        var env = await CreateEnvAsync();
        try
        {
            var productId = await SeedProductAsync(env, "ZCAT016 StockService Watch", 1_000_000, 5);

            var warmSql = await QuerySqlSuggestAsync(env, Keyword, 6);
            var warmSemantic = await QuerySemanticSuggestAsync(env, Keyword, 6);
            Assert.Contains(warmSql, x => x.Id == productId && x.Stock == 5);
            Assert.Contains(warmSemantic, x => x.Id == productId && x.Stock == 5);

            await using (var db = env.NewDb())
            {
                var stock = new StockService(db, env.Cache);
                await stock.AdjustAsync(productId, 0, 0, "admin", "admin-id", "test stock service invalidate");
                await db.SaveChangesAsync();
            }

            Assert.False(env.Cache.TryGetValue($"suggest:{Keyword}:6", out _));
            Assert.False(env.Cache.TryGetValue($"semantic-suggest:{Keyword}", out _));

            var sqlAfter = await QuerySqlSuggestAsync(env, Keyword, 6);
            Assert.Contains(sqlAfter, x => x.Id == productId && x.Stock == 0);
            var semanticAfter = await QuerySemanticSuggestAsync(env, Keyword, 6);
            Assert.Contains(semanticAfter, x => x.Id == productId && x.Stock == 0);
        }
        finally
        {
            await env.DisposeAsync();
        }
    }
}

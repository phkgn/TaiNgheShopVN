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
using TaiNgheVN.Web.Controllers.Api;
using TaiNgheVN.Web.Models;
using TaiNgheVN.Web.Services;

namespace TaiNgheVN.Tests;

/// <summary>
/// Regression tests for ISSUE-CATALOG-009: `sort` must be normalized in one shared SSOT
/// (case-insensitive whitelist, unknown -> default) so ProductRepository.SearchAsync,
/// ProductRepository.CountAsync, storefront ProductsController, API ProductsApiController
/// and Products/Index.cshtml heading/chip all agree for sale/SALE/Sale.
/// </summary>
public class AuditFix_ISSUE_CATALOG_009_Tests
{
    private const string Keyword = "ZCAT009";

    private sealed class Env : IAsyncDisposable
    {
        public SqliteConnection Connection { get; }
        public ServiceProvider Services { get; }
        public AppDbContext Db { get; }
        public DbContextOptions<AppDbContext> Options { get; }
        public string DbPath { get; }

        public Env(SqliteConnection connection, ServiceProvider services, AppDbContext db,
            DbContextOptions<AppDbContext> options, string dbPath)
        {
            Connection = connection;
            Services = services;
            Db = db;
            Options = options;
            DbPath = dbPath;
        }

        public AppDbContext NewContext() => new(Options);

        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
            Services.Dispose();
            await Connection.DisposeAsync();
            SqliteConnection.ClearAllPools();
            if (File.Exists(DbPath)) File.Delete(DbPath);
        }
    }

    // DB-011 guard: real EF Core migration pipeline on a real SQLite file.
    private static async Task<Env> CreateEnvAsync()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"catalog009-{Guid.NewGuid():N}.db");
        var connection = new SqliteConnection($"DataSource={dbPath};Pooling=False");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(connection)
            .Options;

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<AppDbContext>(o => o.UseSqlite(connection));
        services.AddIdentity<AppUser, IdentityRole>()
            .AddEntityFrameworkStores<AppDbContext>()
            .AddDefaultTokenProviders();
        services.AddHttpContextAccessor();
        var sp = services.BuildServiceProvider();
        var db = sp.GetRequiredService<AppDbContext>();
        await db.Database.MigrateAsync();
        return new Env(connection, sp, db, options, dbPath);
    }

    private sealed class SeededCatalog
    {
        public int SaleEnd20Id { get; init; }
        public int SaleEnd15Id { get; init; }
        public int SaleEnd10Id { get; init; }
        public int SaleVariantBaseId { get; init; }
        public int SaleFixedOnlyId { get; init; }
        public int SaleExpiredId { get; init; }
        public int NoSaleId { get; init; }
        public int SalePermanentId { get; init; }
        public int CategoryId { get; init; }
        public int[] AllIds { get; init; } = [];
        public int[] DefaultOrderIds { get; init; } = [];
        public int[] SaleOrderIds { get; init; } = [];
        public int[] PriceAscIds { get; init; } = [];
        public int[] PriceDescIds { get; init; } = [];
        public int[] NewestIds { get; init; } = [];
        public string[] NameAsc { get; init; } = [];
    }

    private static Product BuildProduct(string name, long price, int stock, string brand,
        int categoryId, DateTime createdDate, long? salePrice = null, DateTime? saleEndDate = null)
        => new()
        {
            Name = name,
            Price = price,
            SalePrice = salePrice,
            SaleEndDate = saleEndDate,
            Stock = stock,
            Brand = brand,
            CategoryId = categoryId,
            ImageUrl = $"/images/catalog009-{Guid.NewGuid():N}.jpg",
            CreatedDate = createdDate
        };

    private static async Task<SeededCatalog> SeedCatalogAsync(Env env)
    {
        var now = DateTime.UtcNow;
        var baseTime = now.AddDays(-60);

        int p1Id, p2Id, p3Id, p4Id, p5Id, p6Id, p7Id, p8Id, categoryId;
        var names = new List<string>();

        await using (var seed = env.NewContext())
        {
            var category = new Category { Name = "ZCAT009 Category", SortOrder = 500 };
            seed.Categories.Add(category);
            await seed.SaveChangesAsync();
            categoryId = category.Id;

            var p1 = BuildProduct($"{Keyword} Sale End 20", 2_000_000, 5, "BrandA", categoryId,
                baseTime.AddDays(1), 1_500_000, now.AddDays(20));
            var p2 = BuildProduct($"{Keyword} Sale End 10", 3_000_000, 7, "BrandB", categoryId,
                baseTime.AddDays(2), 2_000_000, now.AddDays(10));
            var p3 = BuildProduct($"{Keyword} Sale Permanent", 1_500_000, 3, "BrandA", categoryId,
                baseTime.AddDays(3), 1_000_000, null);
            var p4 = BuildProduct($"{Keyword} Sale Variant Base", 4_000_000, 0, "BrandA", categoryId,
                baseTime.AddDays(4), 3_000_000, now.AddDays(5));
            var p5 = BuildProduct($"{Keyword} Sale Fixed Only", 5_000_000, 10, "BrandA", categoryId,
                baseTime.AddDays(5), 4_000_000, now.AddDays(5));
            p5.Variants.Add(new ProductVariant
            {
                Color = "Đen", OptionName = "Mặc định", PriceType = "fixed", Price = 5_000_000,
                Stock = 4, SKU = "ZCAT009-P5-FIX"
            });
            var p6 = BuildProduct($"{Keyword} Sale Expired", 2_100_000, 4, "BrandB", categoryId,
                baseTime.AddDays(6), 1_500_000, now.AddDays(-1));
            var p7 = BuildProduct($"{Keyword} No Sale", 2_500_000, 6, "BrandB", categoryId,
                baseTime.AddDays(7));
            var p8 = BuildProduct($"{Keyword} Sale End 15", 2_200_000, 1, "BrandB", categoryId,
                baseTime.AddDays(8), 1_800_000, now.AddDays(15));

            // DB-002: stale product-level stock (0) must not drive EffectiveStock/DisplayPrice.
            p4.Variants.Add(new ProductVariant
            {
                Color = "Đen", OptionName = "Tiêu chuẩn", PriceType = "base", Price = 0,
                Stock = 2, SKU = "ZCAT009-P4-BASE"
            });
            p4.Variants.Add(new ProductVariant
            {
                Color = "Trắng", OptionName = "Nâng cấp", PriceType = "extra", ExtraPrice = 200_000,
                Stock = 3, SKU = "ZCAT009-P4-EXTRA"
            });
            p4.Variants.Add(new ProductVariant
            {
                Color = "Bạc", OptionName = "Giá riêng", PriceType = "fixed", Price = 4_500_000,
                Stock = 4, SKU = "ZCAT009-P4-FIXED"
            });

            var all = new[] { p1, p2, p3, p4, p5, p6, p7, p8 };
            seed.Products.AddRange(all);
            await seed.SaveChangesAsync();

            p1Id = p1.Id;
            p2Id = p2.Id;
            p3Id = p3.Id;
            p4Id = p4.Id;
            p5Id = p5.Id;
            p6Id = p6.Id;
            p7Id = p7.Id;
            p8Id = p8.Id;
            names.AddRange(all.Select(p => p.Name));
        }

        var asc = new Dictionary<int, long>
        {
            [p3Id] = 1_000_000, // 1.0M
            [p1Id] = 1_500_000, // 1.5M
            [p8Id] = 1_800_000, // 1.8M
            [p2Id] = 2_000_000, // 2.0M
            [p6Id] = 2_100_000, // expired -> Price 2.1M
            [p7Id] = 2_500_000, // 2.5M
            [p4Id] = 3_000_000, // base variant sale price 3.0M
            [p5Id] = 5_000_000  // fixed-only variant 5.0M
        };
        var priceAsc = asc.OrderBy(kv => kv.Value).Select(kv => kv.Key).ToArray();

        var newest = new[]
        {
            p8Id, p7Id, p6Id, p5Id, p4Id, p3Id, p2Id, p1Id
        };

        var saleOrder = new[]
        {
            p1Id, // SaleEndDate +20
            p8Id, // +15
            p2Id, // +10
            p4Id, // +5
            p3Id  // null -> last on SQLite DESC
        };

        var allIds = new[] { p1Id, p2Id, p3Id, p4Id, p5Id, p6Id, p7Id, p8Id };
        var namesById = names.Select((name, idx) => (Name: name, Id: allIds[idx]))
            .OrderBy(x => x.Name, StringComparer.Ordinal)
            .Select(x => x.Name)
            .ToArray();

        return new SeededCatalog
        {
            SaleEnd20Id = p1Id,
            SaleEnd15Id = p8Id,
            SaleEnd10Id = p2Id,
            SaleVariantBaseId = p4Id,
            SaleFixedOnlyId = p5Id,
            SaleExpiredId = p6Id,
            NoSaleId = p7Id,
            SalePermanentId = p3Id,
            CategoryId = categoryId,
            AllIds = allIds,
            DefaultOrderIds = allIds.OrderByDescending(id => id).ToArray(),
            SaleOrderIds = saleOrder,
            PriceAscIds = priceAsc,
            PriceDescIds = priceAsc.Reverse().ToArray(),
            NewestIds = newest,
            NameAsc = namesById
        };
    }

    private static async Task<(List<int> Ids, int Count)> QueryRepoAsync(
        Env env,
        string? sort,
        string? keyword = Keyword,
        int? categoryId = null,
        long? minPrice = null,
        long? maxPrice = null,
        string? brand = null)
    {
        await using var db = env.NewContext();
        var repo = new ProductRepository(db);
        var items = (await repo.SearchAsync(keyword, categoryId, minPrice, maxPrice, brand, sort, 1, 100)).ToList();
        var count = await repo.CountAsync(keyword, categoryId, minPrice, maxPrice, brand, sort);
        return (items.Select(p => p.Id).ToList(), count);
    }

    private static object? GetPropertyValue(object value, string name)
    {
        var prop = value.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
        Assert.NotNull(prop);
        return prop!.GetValue(value);
    }

    private static List<object> ReadApiItems(object response)
        => Assert.IsAssignableFrom<IEnumerable>(GetPropertyValue(response, "items")).Cast<object>().ToList();

    private sealed class FakeFileStorage : IFileStorageService
    {
        public Task<string> SaveFileAsync(FileUploadData file, string folderName)
            => Task.FromResult($"/user-uploads/{folderName}/test.jpg");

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
        public string? Action(UrlActionContext actionContext) => $"/{actionContext.Action}";
        public string? Content(string? contentPath) => contentPath ?? "";
        public bool IsLocalUrl(string? url) => !string.IsNullOrEmpty(url) && url.StartsWith('/');
        public string? Link(string? routeName, object? values) => "/";
        public string? RouteUrl(UrlRouteContext routeContext) => "/";
    }

    private static ProductsController CreateStorefrontController(Env env)
    {
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity()),
            RequestServices = env.Services
        };
        http.Request.ContentType = "application/x-www-form-urlencoded";
        http.Request.Body = new MemoryStream();
        var accessor = new HttpContextAccessor { HttpContext = http };
        var controller = new ProductsController(
            new ProductRepository(env.Db),
            new FakeFileStorage(),
            env.Db,
            env.Services.GetRequiredService<UserManager<AppUser>>(),
            new AuditLogger(env.Db, accessor));
        var actionContext = new ActionContext(http, new RouteData(), new ActionDescriptor());
        controller.ControllerContext = new ControllerContext { HttpContext = http };
        controller.TempData = new TempDataDictionary(http, new DummyTempDataProvider());
        controller.Url = new SimpleUrlHelper(actionContext);
        return controller;
    }

    private static string FindRepoFile(string relativePath)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, relativePath);
            if (File.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        throw new FileNotFoundException($"Không tìm thấy file repo: {relativePath}");
    }

    // =========================================================================
    // SSOT helper contract
    // =========================================================================

    [Fact]
    public void ProductSort_Ssot_ExistsInCore_AndNormalizesCaseAndWhitelist()
    {
        var coreAssembly = typeof(Product).Assembly;
        var type = coreAssembly.GetTypes().SingleOrDefault(t => t.Name == "ProductSort");
        Assert.NotNull(type);

        var normalize = type!.GetMethod("Normalize", BindingFlags.Public | BindingFlags.Static, null,
            new[] { typeof(string) }, null);
        Assert.NotNull(normalize);

        string? Normalize(string? raw) => (string?)normalize!.Invoke(null, new object?[] { raw });

        Assert.Equal("price_asc", Normalize("price_asc"));
        Assert.Equal("price_desc", Normalize("PRICE_DESC"));
        Assert.Equal("name", Normalize("Name"));
        Assert.Equal("newest", Normalize(" NEWEST "));
        Assert.Equal("sale", Normalize("sale"));
        Assert.Equal("sale", Normalize("SALE"));
        Assert.Equal("sale", Normalize("Sale"));
        Assert.Equal("sale", Normalize(" sAlE "));
        Assert.Null(Normalize(null));
        Assert.Null(Normalize(""));
        Assert.Null(Normalize("   "));
        Assert.Null(Normalize("bogus"));
        Assert.Null(Normalize("sale2"));

        var isSale = type.GetMethod("IsSale", BindingFlags.Public | BindingFlags.Static, null,
            new[] { typeof(string) }, null);
        Assert.NotNull(isSale);
        bool IsSale(string? raw) => (bool)isSale!.Invoke(null, new object?[] { raw })!;
        Assert.True(IsSale("sale"));
        Assert.True(IsSale("SALE"));
        Assert.True(IsSale(" Sale "));
        Assert.False(IsSale("bogus"));
        Assert.False(IsSale(null));
        Assert.False(IsSale(""));
    }

    // =========================================================================
    // Repository: SearchAsync vs CountAsync must share normalized sort
    // =========================================================================

    [Fact]
    public async Task Repository_SaleSort_CaseVariants_AgreeOnFilterOrderAndCount_WithDb002Semantics()
    {
        await using var env = await CreateEnvAsync();
        var seeded = await SeedCatalogAsync(env);
        var saleIdSet = seeded.SaleOrderIds.ToHashSet();

        foreach (var saleSort in new[] { "sale", "SALE", "Sale", "sALe", " sale " })
        {
            var (ids, count) = await QueryRepoAsync(env, saleSort);

            Assert.Equal(seeded.SaleOrderIds, ids);
            Assert.Equal(seeded.SaleOrderIds.Length, count);
            Assert.Equal(count, ids.Count);
            Assert.All(ids, id => Assert.Contains(id, saleIdSet));
            Assert.DoesNotContain(seeded.SaleFixedOnlyId, ids);
            Assert.DoesNotContain(seeded.SaleExpiredId, ids);
            Assert.DoesNotContain(seeded.NoSaleId, ids);
        }

        // Combined keyword/category/brand/price filters must also agree between sale casing variants.
        var (brandSale, brandSaleCount) = await QueryRepoAsync(env, "SALE", brand: "BrandA");
        var (brandLower, brandLowerCount) = await QueryRepoAsync(env, "sale", brand: "BrandA");
        Assert.Equal(brandLower, brandSale);
        Assert.Equal(brandLowerCount, brandSaleCount);
        Assert.Equal(new[] { seeded.SaleEnd20Id, seeded.SaleVariantBaseId, seeded.SalePermanentId }, brandSale);

        var (catSale, catSaleCount) = await QueryRepoAsync(env, "Sale", categoryId: seeded.CategoryId);
        var (catLower, catLowerCount) = await QueryRepoAsync(env, "sale", categoryId: seeded.CategoryId);
        Assert.Equal(catLower, catSale);
        Assert.Equal(catLowerCount, catSaleCount);
        Assert.Equal(seeded.SaleOrderIds, catSale);

        var (priceSale, priceSaleCount) = await QueryRepoAsync(env, "SALE", minPrice: 1_600_000, maxPrice: 3_000_000);
        var (priceLower, priceLowerCount) = await QueryRepoAsync(env, "sale", minPrice: 1_600_000, maxPrice: 3_000_000);
        Assert.Equal(priceLower, priceSale);
        Assert.Equal(priceLowerCount, priceSaleCount);
        Assert.Equal(new[] { seeded.SaleEnd15Id, seeded.SaleEnd10Id, seeded.SaleVariantBaseId }, priceSale);

        // DB-002 invariants on returned Sale products: EffectiveStock/DisplayPrice/DisplayIsOnSale.
        await using (var verifyDb = env.NewContext())
        {
            var repo = new ProductRepository(verifyDb);
            var items = (await repo.SearchAsync(Keyword, null, null, null, null, "SALE", 1, 100)).ToList();
            var variantProduct = items.Single(p => p.Id == seeded.SaleVariantBaseId);
            Assert.Equal(9, variantProduct.EffectiveStock); // 2 + 3 + 4 despite stale Product.Stock = 0
            Assert.Equal(3_000_000, variantProduct.DisplayPrice);
            Assert.Equal(4_000_000, variantProduct.DisplayOriginalPrice);
            Assert.True(variantProduct.DisplayIsOnSale);
            Assert.Equal(3, variantProduct.Variants.Count);
        }

        await using (var verifyDb = env.NewContext())
        {
            var fixedOnly = await verifyDb.Products.AsNoTracking()
                .Include(p => p.Variants)
                .SingleAsync(p => p.Id == seeded.SaleFixedOnlyId);
            Assert.Equal(4, fixedOnly.EffectiveStock);
            Assert.Equal(5_000_000, fixedOnly.DisplayPrice);
            Assert.False(fixedOnly.DisplayIsOnSale);
        }
    }

    [Fact]
    public async Task Repository_AllSorts_PreserveSemantics_AndNormalizeCaseAndUnknown()
    {
        await using var env = await CreateEnvAsync();
        var seeded = await SeedCatalogAsync(env);

        foreach (var (sort, expected) in new[]
        {
            ("price_asc", seeded.PriceAscIds),
            ("PRICE_ASC", seeded.PriceAscIds),
            (" Price_Asc ", seeded.PriceAscIds),
            ("price_desc", seeded.PriceDescIds),
            ("PRICE_DESC", seeded.PriceDescIds),
            ("newest", seeded.NewestIds),
            ("NEWEST", seeded.NewestIds)
        })
        {
            var (ids, count) = await QueryRepoAsync(env, sort);
            Assert.Equal(expected, ids);
            Assert.Equal(seeded.AllIds.Length, count);
        }

        foreach (var nameSort in new[] { "name", "Name", "NAME" })
        {
            await using var db = env.NewContext();
            var repo = new ProductRepository(db);
            var items = (await repo.SearchAsync(Keyword, null, null, null, null, nameSort, 1, 100)).ToList();
            Assert.Equal(seeded.NameAsc, items.Select(p => p.Name).ToArray());
            Assert.Equal(seeded.AllIds.Length, await repo.CountAsync(Keyword, null, null, null, null, nameSort));
        }

        foreach (var defaultSort in new string?[] { null, "", "   ", "bogus", "price_ascending", "sale2" })
        {
            var (ids, count) = await QueryRepoAsync(env, defaultSort);
            Assert.Equal(seeded.DefaultOrderIds, ids);
            Assert.Equal(seeded.AllIds.Length, count);
        }
    }

    // =========================================================================
    // API: total/totalPages/items must agree for SALE vs sale
    // =========================================================================

    [Fact]
    public async Task Api_List_SaleSort_CaseVariants_AgreeOnTotalTotalPagesAndItems()
    {
        await using var env = await CreateEnvAsync();
        var seeded = await SeedCatalogAsync(env);

        async Task<(int Total, int Page, int TotalPages, bool HasNext, List<int> Ids, List<bool> OnSale, List<int> Stock, List<long> DisplayPrices)> ListAsync(string? sort, int page, int pageSize)
        {
            await using var db = env.NewContext();
            var suggest = new ProductSuggestionService(db, new MemoryCache(new MemoryCacheOptions()));
            var api = new ProductsApiController(new ProductRepository(db), db, suggest);
            var ok = Assert.IsType<OkObjectResult>(await api.List(Keyword, null, null, null, null, sort, page, pageSize));
            var value = ok.Value!;
            var items = ReadApiItems(value);
            return (
                (int)GetPropertyValue(value, "total")!,
                (int)GetPropertyValue(value, "page")!,
                (int)GetPropertyValue(value, "totalPages")!,
                (bool)GetPropertyValue(value, "hasNext")!,
                items.Select(i => (int)GetPropertyValue(i, "Id")!).ToList(),
                items.Select(i => (bool)GetPropertyValue(i, "isOnSale")!).ToList(),
                items.Select(i => (int)GetPropertyValue(i, "Stock")!).ToList(),
                items.Select(i => (long)GetPropertyValue(i, "displayPrice")!).ToList());
        }

        const int pageSize = 2;
        var expectedPages = new[]
        {
            seeded.SaleOrderIds.Take(pageSize).ToArray(),
            seeded.SaleOrderIds.Skip(pageSize).Take(pageSize).ToArray(),
            seeded.SaleOrderIds.Skip(pageSize * 2).Take(pageSize).ToArray()
        };

        foreach (var saleSort in new[] { "sale", "SALE", "Sale" })
        {
            for (var page = 1; page <= 3; page++)
            {
                var result = await ListAsync(saleSort, page, pageSize);
                Assert.Equal(seeded.SaleOrderIds.Length, result.Total);
                Assert.Equal(page, result.Page);
                Assert.Equal(3, result.TotalPages);
                Assert.Equal(page < 3, result.HasNext);
                Assert.Equal(expectedPages[page - 1], result.Ids);
                Assert.All(result.OnSale, Assert.True);
            }
        }

        // Out-of-range page still clamps against the sale-filtered totalPages.
        var clamped = await ListAsync("SALE", 99, pageSize);
        Assert.Equal(3, clamped.Page);
        Assert.Equal(expectedPages[2], clamped.Ids);

        // Unknown sort -> default Id desc across all products.
        var bogus = await ListAsync("bogus", 1, 2);
        Assert.Equal(seeded.AllIds.Length, bogus.Total);
        Assert.Equal(4, bogus.TotalPages);
        Assert.Equal(seeded.DefaultOrderIds.Take(2).ToArray(), bogus.Ids);

        // Non-sale uppercase sorts normalize too (preserve existing semantics).
        var priceUpper = await ListAsync("PRICE_ASC", 1, 50);
        var priceLower = await ListAsync("price_asc", 1, 50);
        Assert.Equal(priceLower.Ids, priceUpper.Ids);
        Assert.Equal(seeded.PriceAscIds, priceUpper.Ids);
        Assert.Equal(seeded.AllIds.Length, priceUpper.Total);
    }

    // =========================================================================
    // Storefront controller + view heading/chip conditions
    // =========================================================================

    [Fact]
    public async Task Storefront_Index_NormalizesSort_ForSaleViewModelAndViewHeading()
    {
        await using var env = await CreateEnvAsync();
        var seeded = await SeedCatalogAsync(env);

        async Task<ProductListViewModel> IndexAsync(string? sort)
        {
            env.Db.ChangeTracker.Clear();
            var controller = CreateStorefrontController(env);
            var result = Assert.IsType<ViewResult>(
                await controller.Index(keyword: Keyword, category: null, minPrice: null, maxPrice: null,
                    brand: null, sort: sort, page: 1, pageSize: 9));
            return Assert.IsType<ProductListViewModel>(result.Model);
        }

        foreach (var saleSort in new[] { "sale", "SALE", "Sale", " sAlE " })
        {
            var vm = await IndexAsync(saleSort);
            Assert.Equal("sale", vm.Sort);
            Assert.Equal(seeded.SaleOrderIds.Length, vm.TotalCount);
            Assert.Equal(1, vm.TotalPages);
            Assert.Equal(seeded.SaleOrderIds, vm.Products.Select(p => p.Id).ToArray());
            Assert.All(vm.Products, p => Assert.True(p.DisplayIsOnSale));
        }

        foreach (var bogus in new[] { "bogus", "sale2" })
        {
            var vm = await IndexAsync(bogus);
            Assert.Null(vm.Sort);
            Assert.Equal(seeded.AllIds.Length, vm.TotalCount);
            Assert.Equal(seeded.DefaultOrderIds, vm.Products.Select(p => p.Id).ToArray());
        }

        var nullSortVm = await IndexAsync(null);
        Assert.Null(nullSortVm.Sort);
        Assert.Equal(seeded.DefaultOrderIds, nullSortVm.Products.Select(p => p.Id).ToArray());

        // View source contract: heading/chip must be driven by the shared SSOT helper on the
        // normalized Model.Sort, never by a raw "sale" comparison independent of repository.
        var view = File.ReadAllText(FindRepoFile(Path.Combine("TaiNgheVN.Web", "Views", "Products", "Index.cshtml")));
        Assert.Contains("var isSaleTab = ProductSort.IsSale(Model.Sort);", view);
        Assert.DoesNotContain("string.Equals(Model.Sort, \"sale\"", view, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("isSaleTab ? \"Ưu đãi đang giảm giá\" : \"Tất cả sản phẩm\"", view);
        Assert.Contains("filter-chip--sale", view);
        Assert.Contains("@if (isSaleTab)", view);
    }

    [Fact]
    public void Layout_NavbarSaleActive_ConsumesSharedProductSort_ForCaseInsensitiveQuery()
    {
        var view = File.ReadAllText(FindRepoFile(Path.Combine("TaiNgheVN.Web", "Views", "Shared", "_Layout.cshtml")));

        // Navbar must normalize the raw query value once and use the shared IsSale helper,
        // not raw case-sensitive "sale" comparisons (which broke /Products?sort=SALE highlight).
        Assert.Contains("ProductSort.Normalize(Context.Request.Query[\"sort\"].ToString())", view);
        Assert.DoesNotContain("currentSort == \"sale\"", view);
        Assert.DoesNotContain("currentSort != \"sale\"", view);
        Assert.Contains("var onProducts = currentController == \"Products\" && currentAction == \"Index\" && !ProductSort.IsSale(currentSort);", view);
        Assert.Contains("var onSale = currentController == \"Products\" && currentAction == \"Index\" && ProductSort.IsSale(currentSort);", view);

        // Behavioral contract of the exact Normalize + IsSale composition the layout consumes:
        // sale/SALE/Sale (and trimmed mixed-case) activate the sale nav; unknown/default do not.
        var coreAssembly = typeof(Product).Assembly;
        var type = coreAssembly.GetTypes().SingleOrDefault(t => t.Name == "ProductSort");
        Assert.NotNull(type);
        var normalize = type!.GetMethod("Normalize", BindingFlags.Public | BindingFlags.Static, null,
            new[] { typeof(string) }, null);
        var isSale = type.GetMethod("IsSale", BindingFlags.Public | BindingFlags.Static, null,
            new[] { typeof(string) }, null);
        Assert.NotNull(normalize);
        Assert.NotNull(isSale);

        bool NavSaleActive(string? rawQueryValue)
        {
            var normalized = (string?)normalize!.Invoke(null, new object?[] { rawQueryValue });
            return (bool)isSale!.Invoke(null, new object?[] { normalized })!;
        }

        Assert.True(NavSaleActive("sale"));
        Assert.True(NavSaleActive("SALE"));
        Assert.True(NavSaleActive("Sale"));
        Assert.True(NavSaleActive(" sAlE "));
        Assert.False(NavSaleActive(null));
        Assert.False(NavSaleActive(""));
        Assert.False(NavSaleActive("   "));
        Assert.False(NavSaleActive("bogus"));
        Assert.False(NavSaleActive("sale2"));
    }
}

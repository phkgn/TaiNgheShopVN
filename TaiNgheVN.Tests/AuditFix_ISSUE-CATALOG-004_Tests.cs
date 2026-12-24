using System.Collections;
using System.Data.Common;
using System.Reflection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Memory;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Infrastructure.Repositories;
using TaiNgheVN.Web.Controllers;
using TaiNgheVN.Web.Controllers.Api;
using TaiNgheVN.Web.Services;

namespace TaiNgheVN.Tests;

/// <summary>
/// Regression tests for ISSUE-CATALOG-004: semantic suggest cache key must be canonical
/// (normalized query, independent of limit) so a low-limit request cannot poison later
/// higher-limit requests, and it must not collide with SearchSuggest's cache key space.
/// </summary>
public class AuditFix_ISSUE_CATALOG_004_Tests
{
    private const string MatchToken = "ZZSuggest";
    private const int ExpectedMatches = 16; // 15 plain + 1 variant product
    private const int MaxSemanticLimit = 12;

    private static DbContextOptions<AppDbContext> Options(string dbPath, DbCommandInterceptor? interceptor = null)
    {
        var builder = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={dbPath};Default Timeout=30");
        if (interceptor is not null) builder.AddInterceptors(interceptor);
        return builder.Options;
    }

    private static string NewDbPath()
        => Path.Combine(Path.GetTempPath(), $"tainghevn-catalog004-{Guid.NewGuid():N}.db");

    private static void DeleteDb(string dbPath)
    {
        SqliteConnection.ClearAllPools();
        foreach (var suffix in new[] { "", "-shm", "-wal" })
        {
            var file = dbPath + suffix;
            if (File.Exists(file)) File.Delete(file);
        }
    }

    private sealed class ReaderCounter : DbCommandInterceptor
    {
        public int Count;

        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
        {
            Count++;
            return result;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Count++;
            return ValueTask.FromResult(result);
        }
    }

    private sealed class SimpleUrlHelper : IUrlHelper
    {
        public ActionContext ActionContext { get; }
        public SimpleUrlHelper(ActionContext ctx) => ActionContext = ctx;
        public string? Action(UrlActionContext actionContext) => $"/{actionContext.Controller}/{actionContext.Action}";
        public string Content(string? contentPath) => contentPath ?? "";
        public bool IsLocalUrl(string? url) => !string.IsNullOrEmpty(url) && url.StartsWith('/');
        public string? Link(string? routeName, object? values) => "/";
        public string? RouteUrl(UrlRouteContext routeContext) => "/";
    }

    private static async Task SeedCatalogueAsync(AppDbContext db)
    {
        var now = DateTime.UtcNow;
        for (var i = 1; i <= 15; i++)
        {
            db.Products.Add(new Product
            {
                Name = $"{MatchToken} Model {i:00}",
                Brand = "TestBrand",
                Price = 1_000_000 + i * 1_000,
                SalePrice = i == 1 ? 900_000 : null,
                Stock = 5,
                CategoryId = 1,
                ImageUrl = $"/images/catalog004-{i:00}.jpg",
                CreatedDate = now
            });
        }

        var variantProduct = new Product
        {
            Name = $"{MatchToken} Variant Special",
            Brand = "TestBrand",
            Price = 2_000_000,
            Stock = 100, // stale aggregate on purpose: effective stock must come from variants (4 + 2 = 6)
            CategoryId = 1,
            ImageUrl = "/images/catalog004-variant.jpg",
            CreatedDate = now
        };
        variantProduct.Variants.Add(new ProductVariant
        {
            Color = "Đen", OptionName = "A", PriceType = "fixed", Price = 2_000_000, Stock = 4, SKU = "CAT004-V1"
        });
        variantProduct.Variants.Add(new ProductVariant
        {
            Color = "Trắng", OptionName = "B", PriceType = "fixed", Price = 2_100_000, Stock = 2, SKU = "CAT004-V2"
        });
        db.Products.Add(variantProduct);

        var uniqueVariantProduct = new Product
        {
            Name = "VariantUniqueHeadphone",
            Brand = "TestBrand",
            Price = 3_000_000,
            Stock = 100, // stale aggregate; effective stock = 4 + 2 = 6
            CategoryId = 1,
            ImageUrl = "/images/catalog004-unique.jpg",
            CreatedDate = now
        };
        uniqueVariantProduct.Variants.Add(new ProductVariant
        {
            Color = "Đen", OptionName = "A", PriceType = "fixed", Price = 3_000_000, Stock = 4, SKU = "CAT004-U1"
        });
        uniqueVariantProduct.Variants.Add(new ProductVariant
        {
            Color = "Trắng", OptionName = "B", PriceType = "fixed", Price = 3_100_000, Stock = 2, SKU = "CAT004-U2"
        });
        db.Products.Add(uniqueVariantProduct);

        await db.SaveChangesAsync();
    }

    private static async Task<string> CreateMigratedDbAsync()
    {
        var dbPath = NewDbPath();
        await using var db = new AppDbContext(Options(dbPath));
        await db.Database.MigrateAsync();
        await SeedCatalogueAsync(db);
        return dbPath;
    }

    private static object? GetProperty(object value, string name)
    {
        var prop = value.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
        Assert.NotNull(prop);
        return prop!.GetValue(value);
    }

    private static void AssertItemContract(List<object> items)
    {
        Assert.NotEmpty(items);
        foreach (var field in new[] { "id", "name", "priceFormatted", "originalPriceFormatted", "url", "imageUrl" })
            Assert.All(items, item => GetProperty(item, field));
        Assert.All(items, item =>
        {
            Assert.NotNull(GetProperty(item, "name"));
            Assert.NotNull(GetProperty(item, "priceFormatted"));
            Assert.NotNull(GetProperty(item, "url"));
            Assert.NotNull(GetProperty(item, "imageUrl"));
        });
        Assert.Contains(items, item => GetProperty(item, "originalPriceFormatted") is string s && s.Length > 0);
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

    [Fact]
    public async Task SuggestAsync_LowLimitFirst_DoesNotTruncateLaterHigherLimitRequest()
    {
        var dbPath = await CreateMigratedDbAsync();
        try
        {
            await using var db = new AppDbContext(Options(dbPath));
            var cache = new MemoryCache(new MemoryCacheOptions());
            var service = new ProductSuggestionService(db, cache);

            var first = await service.SuggestAsync(MatchToken, 1);
            Assert.Single(first);

            var second = await service.SuggestAsync(MatchToken, 8);
            Assert.Equal(8, second.Count);
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    [Fact]
    public async Task SuggestAsync_HighLimitFirst_LaterLowerLimitIsSlicedAndCacheIsImmutable()
    {
        var dbPath = await CreateMigratedDbAsync();
        try
        {
            await using var db = new AppDbContext(Options(dbPath));
            var cache = new MemoryCache(new MemoryCacheOptions());
            var service = new ProductSuggestionService(db, cache);

            var full = await service.SuggestAsync(MatchToken, MaxSemanticLimit);
            Assert.Equal(MaxSemanticLimit, full.Count);

            var sliced = await service.SuggestAsync(MatchToken, 2);
            Assert.Equal(2, sliced.Count);
            Assert.Equal(full.Take(2).Select(x => x.Id), sliced.Select(x => x.Id));

            sliced.Clear();
            var again = await service.SuggestAsync(MatchToken, 2);
            Assert.Equal(2, again.Count);
            Assert.Equal(full.Take(2).Select(x => x.Id), again.Select(x => x.Id));
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    [Fact]
    public async Task SuggestAsync_EquivalentNormalizedQueries_ReuseCanonicalCacheEntry()
    {
        var dbPath = await CreateMigratedDbAsync();
        try
        {
            var counter = new ReaderCounter();
            await using var db = new AppDbContext(Options(dbPath, counter));
            var cache = new MemoryCache(new MemoryCacheOptions());
            var service = new ProductSuggestionService(db, cache);

            var first = await service.SuggestAsync("ZZSuggest", 8);
            Assert.Equal(8, first.Count);
            var readsAfterFirst = counter.Count;
            Assert.True(readsAfterFirst > 0);

            var equivalent = await service.SuggestAsync("  zzsuggest!!   ", 3);
            Assert.Equal(3, equivalent.Count);
            Assert.Equal(readsAfterFirst, counter.Count);
            Assert.Equal(first.Take(3).Select(x => x.Id), equivalent.Select(x => x.Id));
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    [Fact]
    public async Task SuggestAsync_EnforcesSemanticLimitContract()
    {
        var dbPath = await CreateMigratedDbAsync();
        try
        {
            await using var db = new AppDbContext(Options(dbPath));
            var cache = new MemoryCache(new MemoryCacheOptions());
            var service = new ProductSuggestionService(db, cache);

            Assert.Empty(await service.SuggestAsync(MatchToken, 0));

            var clamped = await service.SuggestAsync(MatchToken, 99);
            Assert.Equal(MaxSemanticLimit, clamped.Count);
            Assert.True(ExpectedMatches > MaxSemanticLimit);
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    [Fact]
    public async Task SuggestAsync_SemanticCacheNamespace_DoesNotCollideWithSearchSuggestKey()
    {
        var dbPath = await CreateMigratedDbAsync();
        try
        {
            await using var db = new AppDbContext(Options(dbPath));
            var cache = new MemoryCache(new MemoryCacheOptions());
            var sentinel = new List<object> { new { id = 987654, name = "search-suggest-sentinel" } };
            cache.Set("suggest:zzsuggest:6", sentinel, TimeSpan.FromMinutes(2));

            var service = new ProductSuggestionService(db, cache);
            var items = await service.SuggestAsync("ZZSuggest", 6);
            Assert.Equal(6, items.Count);

            Assert.True(cache.TryGetValue("suggest:zzsuggest:6", out var raw));
            Assert.Same(sentinel, raw);
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    [Fact]
    public async Task SuggestAsync_PreservesEffectiveVariantStockFromDb002()
    {
        var dbPath = await CreateMigratedDbAsync();
        try
        {
            await using var db = new AppDbContext(Options(dbPath));
            var cache = new MemoryCache(new MemoryCacheOptions());
            var service = new ProductSuggestionService(db, cache);

            var items = await service.SuggestAsync("VariantUniqueHeadphone", 8);
            var item = Assert.Single(items);
            Assert.Equal(6, item.Stock);

            var cachedSlice = await service.SuggestAsync("VariantUniqueHeadphone", 1);
            var cachedItem = Assert.Single(cachedSlice);
            Assert.Equal(6, cachedItem.Stock);
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    private static SuggestController CreateSuggestController(ProductSuggestionService service)
    {
        var http = new DefaultHttpContext();
        var actionContext = new ActionContext(http, new RouteData(), new ActionDescriptor());
        return new SuggestController(service)
        {
            ControllerContext = new ControllerContext { HttpContext = http },
            Url = new SimpleUrlHelper(actionContext)
        };
    }

    [Fact]
    public async Task SuggestController_RequestLimitsAreIsolated_AndItemContractMatchesFrontend()
    {
        var dbPath = await CreateMigratedDbAsync();
        try
        {
            await using var db = new AppDbContext(Options(dbPath));
            var cache = new MemoryCache(new MemoryCacheOptions());
            var service = new ProductSuggestionService(db, cache);
            var controller = CreateSuggestController(service);

            var first = Assert.IsType<JsonResult>(await controller.Get(MatchToken, 1));
            Assert.Equal(1, (int)GetProperty(first.Value!, "count")!);

            var second = Assert.IsType<JsonResult>(await controller.Get(MatchToken, 6));
            Assert.Equal(6, (int)GetProperty(second.Value!, "count")!);
            Assert.Equal(MatchToken, (string)GetProperty(second.Value!, "q")!);

            var items = Assert.IsAssignableFrom<IEnumerable>(GetProperty(second.Value!, "items")).Cast<object>().ToList();
            Assert.Equal(6, items.Count);
            AssertItemContract(items);

            var clamped = Assert.IsType<JsonResult>(await controller.Get(MatchToken, 99));
            Assert.Equal(MaxSemanticLimit, (int)GetProperty(clamped.Value!, "count")!);
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    [Fact]
    public async Task ProductsApiSuggest_RequestLimitsAreIsolated_AndItemContractMatchesFrontend()
    {
        var dbPath = await CreateMigratedDbAsync();
        try
        {
            await using var db = new AppDbContext(Options(dbPath));
            var cache = new MemoryCache(new MemoryCacheOptions());
            var service = new ProductSuggestionService(db, cache);
            var http = new DefaultHttpContext();
            var actionContext = new ActionContext(http, new RouteData(), new ActionDescriptor());
            var api = new ProductsApiController(new ProductRepository(db), db, service)
            {
                ControllerContext = new ControllerContext { HttpContext = http },
                Url = new SimpleUrlHelper(actionContext)
            };

            var first = Assert.IsType<OkObjectResult>(await api.Suggest(MatchToken, 1));
            Assert.Single(Assert.IsAssignableFrom<IEnumerable>(first.Value).Cast<object>());

            var second = Assert.IsType<OkObjectResult>(await api.Suggest(MatchToken, 6));
            var items = Assert.IsAssignableFrom<IEnumerable>(second.Value).Cast<object>().ToList();
            Assert.Equal(6, items.Count);
            AssertItemContract(items);

            var clamped = Assert.IsType<OkObjectResult>(await api.Suggest(MatchToken, 99));
            Assert.Equal(MaxSemanticLimit, Assert.IsAssignableFrom<IEnumerable>(clamped.Value).Cast<object>().Count());
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    private static readonly string[] WhitespaceEquivalentQueries =
    {
        "ZZSuggest Model",
        "ZZSuggest\tModel",
        "ZZSuggest\nModel",
        "ZZSuggest\u00A0Model",
        "ZZSuggest  Model",
        "  ZZSuggest!!  Model  "
    };

    [Fact]
    public void CanonicalKey_AndTokens_AgreeAcrossWhitespaceVariants()
    {
        var expectedKey = VietnameseText.CanonicalKey(WhitespaceEquivalentQueries[0]);
        var expectedTokens = VietnameseText.Tokens(WhitespaceEquivalentQueries[0]);
        Assert.Equal("zzsuggest model", expectedKey);
        Assert.Equal(new[] { "zzsuggest", "model" }, expectedTokens);

        foreach (var q in WhitespaceEquivalentQueries)
        {
            Assert.Equal(expectedKey, VietnameseText.CanonicalKey(q));
            Assert.Equal(expectedTokens, VietnameseText.Tokens(q));
            Assert.Equal(expectedTokens, VietnameseText.CanonicalKey(q).Split(' ', StringSplitOptions.RemoveEmptyEntries));
        }

        foreach (var (plain, variant) in new[]
                 {
                     ("sony anc", "sony\tanc"),
                     ("chong on", "chong\non"),
                     ("tai nghe", "tai\u00A0nghe")
                 })
        {
            Assert.Equal(VietnameseText.CanonicalKey(plain), VietnameseText.CanonicalKey(variant));
            Assert.Equal(VietnameseText.Tokens(plain), VietnameseText.Tokens(variant));
        }
    }

    [Theory]
    [InlineData("\t")]
    [InlineData("\n")]
    [InlineData("\u00A0")]
    [InlineData("  ")]
    public async Task SuggestAsync_WhitespaceVariantFirst_DoesNotPoisonNormalSpaceQuery(string separator)
    {
        var dbPath = await CreateMigratedDbAsync();
        try
        {
            await using var db = new AppDbContext(Options(dbPath));
            var cache = new MemoryCache(new MemoryCacheOptions());
            var service = new ProductSuggestionService(db, cache);

            var whitespaceQuery = "ZZSuggest" + separator + "Model";
            var first = await service.SuggestAsync(whitespaceQuery, 1);
            Assert.Single(first);

            var second = await service.SuggestAsync("ZZSuggest Model", 6);
            Assert.Equal(6, second.Count);
            Assert.Equal(first[0].Id, second[0].Id);
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    [Fact]
    public async Task SuggestAsync_AllWhitespaceVariants_ShareOneCacheEntryAndResults()
    {
        var dbPath = await CreateMigratedDbAsync();
        try
        {
            var counter = new ReaderCounter();
            await using var db = new AppDbContext(Options(dbPath, counter));
            var cache = new MemoryCache(new MemoryCacheOptions());
            var service = new ProductSuggestionService(db, cache);

            var baseline = await service.SuggestAsync("ZZSuggest Model", 8);
            Assert.Equal(8, baseline.Count);
            var readsAfterFirst = counter.Count;
            Assert.True(readsAfterFirst > 0);

            foreach (var query in WhitespaceEquivalentQueries.Skip(1))
            {
                var items = await service.SuggestAsync(query, 4);
                Assert.Equal(4, items.Count);
                Assert.Equal(baseline.Take(4).Select(x => x.Id), items.Select(x => x.Id));
                Assert.Equal(readsAfterFirst, counter.Count);
            }
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }
    [Fact]
    public void TokenCounts_AgreeAcrossWhitespaceVariants()
    {
        var expected = VietnameseText.TokenCounts("ZZSuggest Model");
        Assert.Equal(1, expected["zzsuggest"]);
        Assert.Equal(1, expected["model"]);

        foreach (var q in WhitespaceEquivalentQueries)
        {
            var counts = VietnameseText.TokenCounts(q);
            Assert.Equal(expected.Count, counts.Count);
            foreach (var kv in expected)
                Assert.Equal(kv.Value, counts.GetValueOrDefault(kv.Key));

            var canonicalTokens = VietnameseText.CanonicalKey(q)
                .Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var expectedCounts = canonicalTokens
                .GroupBy(t => t)
                .ToDictionary(g => g.Key, g => g.Count());
            Assert.Equal(expectedCounts.Count, counts.Count);
            foreach (var kv in expectedCounts)
                Assert.Equal(kv.Value, counts.GetValueOrDefault(kv.Key));
        }

        foreach (var (plain, variant) in new[]
                 {
                     ("bass bass", "bass\tbass"),
                     ("chong on", "chong\non"),
                     ("tai nghe", "tai\u00A0nghe")
                 })
        {
            var plainCounts = VietnameseText.TokenCounts(plain);
            var variantCounts = VietnameseText.TokenCounts(variant);
            Assert.Equal(plainCounts.Count, variantCounts.Count);
            foreach (var kv in plainCounts)
                Assert.Equal(kv.Value, variantCounts.GetValueOrDefault(kv.Key));
        }
    }

    [Fact]
    public async Task SuggestAsync_DocumentFieldsWithWhitespaceVariants_MatchCanonicalQueryTokens()
    {
        var dbPath = await CreateMigratedDbAsync();
        try
        {
            await using (var db = new AppDbContext(Options(dbPath)))
            {
                var now = DateTime.UtcNow;
                db.Products.AddRange(
                    new Product
                    {
                        Name = "DocWhitespace\tNeedleTab", Brand = "DocBrand", Price = 1_000_000, Stock = 5,
                        CategoryId = 1, Description = "desc", CreatedDate = now
                    },
                    new Product
                    {
                        Name = "DocWhitespace\nNeedleLF", Brand = "DocBrand", Price = 1_000_000, Stock = 5,
                        CategoryId = 1, Description = "desc", CreatedDate = now
                    },
                    new Product
                    {
                        Name = "DocWhitespace\u00A0NeedleNBSP", Brand = "DocBrand", Price = 1_000_000, Stock = 5,
                        CategoryId = 1, Description = "desc", CreatedDate = now
                    },
                    new Product
                    {
                        Name = "DocWhitespace  NeedleDouble", Brand = "DocBrand", Price = 1_000_000, Stock = 5,
                        CategoryId = 1, Description = "desc", CreatedDate = now
                    },
                    new Product
                    {
                        Name = "DocWhitespaceNeedleDescription", Brand = "DocBrand", Price = 1_000_000, Stock = 5,
                        CategoryId = 1, Description = "DocField\tNeedleDesc", CreatedDate = now
                    },
                    new Product
                    {
                        Name = "DocWhitespaceNeedleTechSpecs", Brand = "DocBrand", Price = 1_000_000, Stock = 5,
                        CategoryId = 1, Description = "desc",
                        TechSpecsJson = "{\"Spec\":\"DocField\u00A0NeedleSpecs\"}", CreatedDate = now
                    },
                    new Product
                    {
                        Name = "DocWhitespaceNeedleBrandTarget", Brand = "DocField\nNeedleBrand", Price = 1_000_000, Stock = 5,
                        CategoryId = 1, Description = "desc", CreatedDate = now
                    });
                await db.SaveChangesAsync();
            }

            await using (var db = new AppDbContext(Options(dbPath)))
            {
                var service = new ProductSuggestionService(db, new MemoryCache(new MemoryCacheOptions()));
                var expectations = new Dictionary<string, string>
                {
                    ["NeedleTab"] = "DocWhitespace\tNeedleTab",
                    ["NeedleLF"] = "DocWhitespace\nNeedleLF",
                    ["NeedleNBSP"] = "DocWhitespace\u00A0NeedleNBSP",
                    ["NeedleDouble"] = "DocWhitespace  NeedleDouble",
                    ["NeedleDesc"] = "DocWhitespaceNeedleDescription",
                    ["NeedleSpecs"] = "DocWhitespaceNeedleTechSpecs",
                    ["NeedleBrand"] = "DocWhitespaceNeedleBrandTarget"
                };
                foreach (var (query, expectedName) in expectations)
                {
                    var items = await service.SuggestAsync(query, 8);
                    Assert.True(items.Count > 0, "Không có semantic match cho token trường sản phẩm: " + query);
                    Assert.Contains(items, x => x.Name == expectedName);
                }
            }
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }
    [Fact]
    public void FrontendLiveSearch_ConsumesSemanticSuggestContract()
    {
        var jsPath = FindRepoFile(Path.Combine("TaiNgheVN.Web", "wwwroot", "js", "site.js"));
        var source = File.ReadAllText(jsPath);

        Assert.Contains("/api/suggest?q=${encodeURIComponent(query)}&limit=6", source);
        Assert.Contains("j?.items", source);
        Assert.Contains("p.originalPriceFormatted", source);
        Assert.Contains("escapeHtml(p.name)", source);
    }
}
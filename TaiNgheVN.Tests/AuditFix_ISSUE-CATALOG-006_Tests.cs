using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Memory;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Web.Services;

namespace TaiNgheVN.Tests;

/// <summary>
/// Regression tests for ISSUE-CATALOG-006: semantic suggest must load a deterministic,
/// complete candidate set (no unordered Take(500) truncation, no entity tracking) so
/// scoring is reproducible and products beyond the legacy 500-row cap remain searchable.
/// </summary>
public class AuditFix_ISSUE_CATALOG_006_Tests
{
    private static DbContextOptions<AppDbContext> Options(string dbPath, DbCommandInterceptor? interceptor = null)
    {
        var builder = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={dbPath};Default Timeout=30");
        if (interceptor is not null) builder.AddInterceptors(interceptor);
        return builder.Options;
    }

    private static string NewDbPath()
        => Path.Combine(Path.GetTempPath(), $"tainghevn-catalog006-{Guid.NewGuid():N}.db");

    private static void DeleteDb(string dbPath)
    {
        SqliteConnection.ClearAllPools();
        foreach (var suffix in new[] { "", "-shm", "-wal" })
        {
            var file = dbPath + suffix;
            if (File.Exists(file)) File.Delete(file);
        }
    }

    private sealed class SqlCaptureInterceptor : DbCommandInterceptor
    {
        public List<string> Commands { get; } = new();

        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
        {
            Commands.Add(command.CommandText);
            return result;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Commands.Add(command.CommandText);
            return ValueTask.FromResult(result);
        }
    }

    private static Product NewProduct(string name, string brand, string description)
        => new()
        {
            Name = name,
            Brand = brand,
            Description = description,
            Price = 1_000_000,
            Stock = 5,
            ImageUrl = $"/images/catalog006-{Guid.NewGuid():N}.jpg",
            CreatedDate = DateTime.UtcNow
        };

    private static async Task<string> CreateMigratedDbAsync(params Product[] products)
    {
        var dbPath = NewDbPath();
        await using var db = new AppDbContext(Options(dbPath));
        await db.Database.MigrateAsync();
        if (products.Length > 0)
        {
            db.Products.AddRange(products);
            await db.SaveChangesAsync();
        }
        return dbPath;
    }

    private static async Task<List<SuggestItem>> SuggestOnceAsync(string dbPath, string query, int limit = 12)
    {
        await using var db = new AppDbContext(Options(dbPath));
        var service = new ProductSuggestionService(db, new MemoryCache(new MemoryCacheOptions()));
        return await service.SuggestAsync(query, limit);
    }

    [Fact]
    public async Task SuggestAsync_CatalogBeyond500_FindsProductOutsideLegacyCap()
    {
        const string token = "zzbeyondcap";
        var products = new List<Product>();
        for (var i = 1; i <= 504; i++)
            products.Add(NewProduct($"Catalog Filler {i:000}", "TestBrand", "mo ta chung"));
        // Inserted last -> highest Id, beyond the legacy unordered Take(500) boundary.
        products.Add(NewProduct("ZZBeyondCap Unique Headphone", "TestBrand", "mo ta chung"));

        var dbPath = await CreateMigratedDbAsync(products.ToArray());
        try
        {
            var items = await SuggestOnceAsync(dbPath, token, 12);

            var match = Assert.Single(items, x => x.Name == "ZZBeyondCap Unique Headphone");
            Assert.True(match.Score > 0, "Product beyond row 500 must be scored and match the token.");
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    [Fact]
    public async Task SuggestAsync_RanksProductsBeyond500AndRespectsLimit()
    {
        const string token = "zzranktoken";
        var products = new List<Product>
        {
            // Early match only in Description (weight 1).
            NewProduct("Weak Early Headphone", "TestBrand", "mo ta co " + token)
        };
        for (var i = 1; i <= 500; i++)
            products.Add(NewProduct($"Catalog Filler {i:000}", "TestBrand", "mo ta chung"));
        // Late match in Name (weight 3), beyond legacy 500 cap.
        products.Add(NewProduct("ZzRankToken Late Strong Headphone", "TestBrand", "mo ta chung"));

        var dbPath = await CreateMigratedDbAsync(products.ToArray());
        try
        {
            var items = await SuggestOnceAsync(dbPath, token, 12);
            var weak = Assert.Single(items, x => x.Name == "Weak Early Headphone");
            var strong = Assert.Single(items, x => x.Name == "ZzRankToken Late Strong Headphone");
            Assert.True(strong.Score > weak.Score,
                $"Late Name match ({strong.Score}) must outrank early Description match ({weak.Score}).");
            Assert.Equal("ZzRankToken Late Strong Headphone", items[0].Name);
            Assert.True(items.Count <= ProductSuggestionService.MaxLimit);

            var topOne = await SuggestOnceAsync(dbPath, token, 1);
            var only = Assert.Single(topOne);
            Assert.Equal("ZzRankToken Late Strong Headphone", only.Name);
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    [Fact]
    public async Task SuggestAsync_QueryIsOrderedAndNotTruncatedAt500()
    {
        var products = new[]
        {
            NewProduct("ZZSqlToken Alpha", "TestBrand", "mo ta chung"),
            NewProduct("ZZSqlToken Beta", "TestBrand", "mo ta chung")
        };
        var dbPath = await CreateMigratedDbAsync(products);
        try
        {
            var interceptor = new SqlCaptureInterceptor();
            await using var db = new AppDbContext(Options(dbPath, interceptor));
            var service = new ProductSuggestionService(db, new MemoryCache(new MemoryCacheOptions()));
            await service.SuggestAsync("zzsqltoken", 4);

            var productSql = interceptor.Commands
                .Where(c => c.Contains("Products", StringComparison.OrdinalIgnoreCase))
                .ToList();
            Assert.NotEmpty(productSql);
            var sql = string.Join("\n", productSql);
            Assert.Contains("ORDER BY", sql, StringComparison.OrdinalIgnoreCase);
            Assert.False(sql.Contains("LIMIT", StringComparison.OrdinalIgnoreCase),
                "Product candidate query must not truncate candidates with LIMIT: " + sql);
            Assert.DoesNotContain("ConcurrencyStamp", sql, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("CreatedDate", sql, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    [Fact]
    public async Task SuggestAsync_NoTracking_DoesNotHydrateChangeTracker()
    {
        var product = NewProduct("ZZTrackToken Headphone", "TestBrand", "mo ta chung");
        var dbPath = await CreateMigratedDbAsync(product);
        try
        {
            await using var db = new AppDbContext(Options(dbPath));
            var service = new ProductSuggestionService(db, new MemoryCache(new MemoryCacheOptions()));
            var items = await service.SuggestAsync("zztracktoken", 8);

            Assert.Single(items);
            Assert.Empty(db.ChangeTracker.Entries());
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    [Fact]
    public async Task SuggestAsync_TieScores_AreDeterministicByIdAcrossRunsAndCacheLimits()
    {
        const string token = "zztietoken";
        var products = Enumerable.Range(1, 8)
            .Select(i => NewProduct($"ZZTieToken Model {i:00}", "TestBrand", "mo ta chung"))
            .ToArray();

        var dbPath = await CreateMigratedDbAsync(products);
        try
        {
            // Two independent runs with fresh DbContext + cache must produce the same order.
            var firstRun = await SuggestOnceAsync(dbPath, token, 8);
            var secondRun = await SuggestOnceAsync(dbPath, token, 8);
            Assert.Equal(8, firstRun.Count);
            Assert.Equal(firstRun.Select(x => x.Id), secondRun.Select(x => x.Id));
            Assert.Equal(firstRun.Select(x => x.Id).OrderBy(id => id), firstRun.Select(x => x.Id));

            // Cache limit contract: low-limit caching must not poison a later higher limit,
            // and cached result must keep the same deterministic order.
            await using var db = new AppDbContext(Options(dbPath));
            var service = new ProductSuggestionService(db, new MemoryCache(new MemoryCacheOptions()));
            var one = await service.SuggestAsync(token, 1);
            var eight = await service.SuggestAsync(token, 8);
            var three = await service.SuggestAsync(token, 3);
            Assert.Single(one);
            Assert.Equal(firstRun.Select(x => x.Id), eight.Select(x => x.Id));
            Assert.Equal(firstRun.Select(x => x.Id).Take(3), three.Select(x => x.Id));
            Assert.Equal(one[0].Id, eight[0].Id);
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }
}

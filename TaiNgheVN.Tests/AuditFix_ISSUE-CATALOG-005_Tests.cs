using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Web.Services;

namespace TaiNgheVN.Tests;

/// <summary>
/// Regression tests for ISSUE-CATALOG-005: semantic suggest must honor field weights
/// (Name^3 + Brand^2 + Description + Specs) and term frequency instead of collapsing
/// every document into a flat HashSet where a description/specs-only match scores the
/// same as a Name/Brand match.
/// </summary>
public class AuditFix_ISSUE_CATALOG_005_Tests
{
    private static DbContextOptions<AppDbContext> Options(string dbPath)
        => new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={dbPath};Default Timeout=30")
            .Options;

    private static string NewDbPath()
        => Path.Combine(Path.GetTempPath(), $"tainghevn-catalog005-{Guid.NewGuid():N}.db");

    private static void DeleteDb(string dbPath)
    {
        SqliteConnection.ClearAllPools();
        foreach (var suffix in new[] { "", "-shm", "-wal" })
        {
            var file = dbPath + suffix;
            if (File.Exists(file)) File.Delete(file);
        }
    }

    private static Product NewProduct(string name, string brand, string description, string? specs = null)
        => new()
        {
            Name = name,
            Brand = brand,
            Description = description,
            TechSpecsJson = specs,
            Price = 1_000_000,
            Stock = 5,
            ImageUrl = $"/images/catalog005-{Guid.NewGuid():N}.jpg",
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

    private static SuggestItem ByName(List<SuggestItem> items, string name)
        => items.Single(x => x.Name == name);

    [Fact]
    public async Task SuggestAsync_FieldWeightsRankNameAboveBrandAboveDescription()
    {
        const string token = "zzweighttoken";
        var nameMatch = NewProduct("ZZWeightToken Alpha", "NeutralBrand", "mo ta chung");
        var brandMatch = NewProduct("Alpha Headphone", token, "mo ta chung");
        var descMatch = NewProduct("Beta Headphone", "NeutralBrand", "san pham co " + token + " trong mo ta");
        var specMatch = NewProduct("Gamma Headphone", "NeutralBrand", "mo ta chung", "{\"feature\":\"" + token + "\"}");

        var dbPath = await CreateMigratedDbAsync(nameMatch, brandMatch, descMatch, specMatch);
        try
        {
            var items = await SuggestOnceAsync(dbPath, token, 12);

            var nameItem = ByName(items, "ZZWeightToken Alpha");
            var brandItem = ByName(items, "Alpha Headphone");
            var descItem = ByName(items, "Beta Headphone");
            var specItem = ByName(items, "Gamma Headphone");

            Assert.True(nameItem.Score > brandItem.Score,
                $"Name match ({nameItem.Score}) must outrank Brand match ({brandItem.Score}).");
            Assert.True(brandItem.Score > descItem.Score,
                $"Brand match ({brandItem.Score}) must outrank Description-only match ({descItem.Score}).");
            Assert.True(nameItem.Score > specItem.Score,
                $"Name match ({nameItem.Score}) must outrank Specs-only match ({specItem.Score}).");

            var ordered = items.Select(x => x.Name).ToList();
            Assert.True(ordered.IndexOf("ZZWeightToken Alpha") < ordered.IndexOf("Alpha Headphone"));
            Assert.True(ordered.IndexOf("Alpha Headphone") < ordered.IndexOf("Beta Headphone"));
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    [Fact]
    public async Task SuggestAsync_FieldWeightsMatchName3Brand2Description1Ratios()
    {
        const string token = "zzratiotoken";
        var nameMatch = NewProduct("ZZRatioToken Alpha", "NeutralBrand", "mo ta chung");
        var brandMatch = NewProduct("Alpha Headphone", token, "mo ta chung");
        var descMatch = NewProduct("Beta Headphone", "NeutralBrand", "san pham co " + token);

        var dbPath = await CreateMigratedDbAsync(nameMatch, brandMatch, descMatch);
        try
        {
            var items = await SuggestOnceAsync(dbPath, token, 12);
            var nameItem = ByName(items, "ZZRatioToken Alpha");
            var brandItem = ByName(items, "Alpha Headphone");
            var descItem = ByName(items, "Beta Headphone");

            Assert.True(descItem.Score > 0);
            Assert.InRange(nameItem.Score, 3 * descItem.Score - 0.05, 3 * descItem.Score + 0.05);
            Assert.InRange(brandItem.Score, 2 * descItem.Score - 0.05, 2 * descItem.Score + 0.05);
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    [Fact]
    public async Task SuggestAsync_RepeatedTermInDescriptionIncreasesScore()
    {
        const string token = "zzfreqtoken";
        var repeated = NewProduct("TF One Headphone", "NeutralBrand", $"{token} {token} {token}");
        var single = NewProduct("TF Two Headphone", "NeutralBrand", token);

        var dbPath = await CreateMigratedDbAsync(repeated, single);
        try
        {
            var items = await SuggestOnceAsync(dbPath, token, 12);
            var repeatedItem = ByName(items, "TF One Headphone");
            var singleItem = ByName(items, "TF Two Headphone");

            Assert.True(repeatedItem.Score > singleItem.Score,
                $"Repeated term description ({repeatedItem.Score}) must outrank single occurrence ({singleItem.Score}).");
            Assert.Equal("TF One Headphone", items[0].Name);
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    [Fact]
    public async Task SuggestAsync_SynonymExpansionStillMatchesAncToken()
    {
        var ancestor = NewProduct("Sony ANC Headphone", "Sony", "chong on tot");
        var unrelated = NewProduct("Basic Earbuds", "NeutralBrand", "mo ta chung");

        var dbPath = await CreateMigratedDbAsync(ancestor, unrelated);
        try
        {
            var items = await SuggestOnceAsync(dbPath, "chong on", 12);
            var match = Assert.Single(items, x => x.Name == "Sony ANC Headphone");
            Assert.True(match.Score > 0);
            Assert.DoesNotContain(items, x => x.Name == "Basic Earbuds");
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    [Fact]
    public async Task SuggestAsync_CachedCanonicalQueryPreservesWeightedRankingAndScores()
    {
        const string token = "zzcachetoken";
        var nameMatch = NewProduct("ZZCacheToken Alpha", "NeutralBrand", "mo ta chung");
        var brandMatch = NewProduct("Alpha Headphone", token, "mo ta chung");
        var descMatch = NewProduct("Beta Headphone", "NeutralBrand", "san pham co " + token);

        var dbPath = await CreateMigratedDbAsync(nameMatch, brandMatch, descMatch);
        try
        {
            await using var db = new AppDbContext(Options(dbPath));
            var service = new ProductSuggestionService(db, new MemoryCache(new MemoryCacheOptions()));

            var first = await service.SuggestAsync(token, 1);
            var firstTop = Assert.Single(first);
            Assert.Equal("ZZCacheToken Alpha", firstTop.Name);

            var cached = await service.SuggestAsync("  " + token.ToUpperInvariant() + "!!  ", 3);
            Assert.Equal(3, cached.Count);
            Assert.Equal("ZZCacheToken Alpha", cached[0].Name);

            var nameItem = ByName(cached, "ZZCacheToken Alpha");
            var brandItem = ByName(cached, "Alpha Headphone");
            var descItem = ByName(cached, "Beta Headphone");
            Assert.Equal(firstTop.Score, nameItem.Score);
            Assert.True(nameItem.Score > brandItem.Score && brandItem.Score > descItem.Score,
                "Cached weighted ranking must remain Name > Brand > Description.");
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }
}

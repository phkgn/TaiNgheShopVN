using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Infrastructure.Data;

namespace TaiNgheVN.Tests;

/// <summary>
/// Regression tests for ISSUE-DB-001: HasData seed must be deterministic, the runtime
/// model must match the migrations snapshot (no pending model changes), and a fresh
/// migration-built database must contain exactly the model seed values without churn.
/// </summary>
public class AuditFix_ISSUE_DB_001_Tests
{
    private static AppDbContext CreateModelContext(bool disableServiceProviderCaching)
    {
        var builder = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite("Data Source=:memory:");
        if (disableServiceProviderCaching)
            builder.EnableServiceProviderCaching(false);
        return new AppDbContext(builder.Options);
    }

    private static IModel GetDesignModel(AppDbContext db) =>
        db.GetService<IDesignTimeModel>().Model;

    private static List<Dictionary<string, object>> GetSeedRows(AppDbContext db, Type entityType) =>
        GetDesignModel(db).FindEntityType(entityType)!
            .GetSeedData()
            .Cast<Dictionary<string, object>>()
            .OrderBy(row => Convert.ToInt32(row["Id"]))
            .ToList();

    private static List<(int Id, string Stamp, DateTime Created)> GetSeedProductRows(AppDbContext db) =>
        GetSeedRows(db, typeof(Product))
            .Select(row => (
                Id: Convert.ToInt32(row["Id"]),
                Stamp: (string)row["ConcurrencyStamp"],
                Created: (DateTime)row["CreatedDate"]))
            .ToList();

    private static List<(int Id, string PriceType, long Price, int Stock)> GetSeedVariantRows(AppDbContext db) =>
        GetSeedRows(db, typeof(ProductVariant))
            .Select(row => (
                Id: Convert.ToInt32(row["Id"]),
                PriceType: (string)row["PriceType"],
                Price: Convert.ToInt64(row["Price"]),
                Stock: Convert.ToInt32(row["Stock"])))
            .ToList();

    private static string NewDbPath()
        => Path.Combine(Path.GetTempPath(), $"tainghevn-db001-{Guid.NewGuid():N}.db");

    private static void DeleteDb(string dbPath)
    {
        SqliteConnection.ClearAllPools();
        if (File.Exists(dbPath)) File.Delete(dbPath);
    }

    [Fact]
    public void SeedProducts_AreDeterministicAcrossIndependentModelBuilds()
    {
        List<(int Id, string Stamp, DateTime Created)> first;
        List<(int Id, string Stamp, DateTime Created)> second;

        using (var db = CreateModelContext(disableServiceProviderCaching: true))
        {
            first = GetSeedProductRows(db);
        }

        using (var db = CreateModelContext(disableServiceProviderCaching: true))
        {
            second = GetSeedProductRows(db);
        }

        Assert.NotEmpty(first);
        Assert.Equal(first.Count, second.Count);
        for (var i = 0; i < first.Count; i++)
        {
            Assert.False(string.IsNullOrWhiteSpace(first[i].Stamp));
            Assert.Equal(first[i].Id, second[i].Id);
            Assert.Equal(first[i].Stamp, second[i].Stamp);
            Assert.Equal(first[i].Created, second[i].Created);
        }
    }

    [Fact]
    public void RuntimeModel_MatchesMigrationSnapshot_NoPendingModelChanges()
    {
        using var db = CreateModelContext(disableServiceProviderCaching: true);

        var designTimeModel = db.GetService<IDesignTimeModel>().Model;
        var migrationsAssembly = db.GetService<IMigrationsAssembly>();
        var snapshotModel = migrationsAssembly.ModelSnapshot?.Model;
        Assert.NotNull(snapshotModel);

        var runtimeInitializer = db.GetService<IModelRuntimeInitializer>();
        var initializedSnapshot = runtimeInitializer.Initialize(snapshotModel);
        var differ = db.GetService<IMigrationsModelDiffer>();
        var differences = differ.GetDifferences(
            initializedSnapshot.GetRelationalModel(),
            designTimeModel.GetRelationalModel());

        Assert.Empty(differences);
    }

    [Fact]
    public async Task FreshDatabase_Migrate_SeedsMatchModel_AndSecondMigrateDoesNotChurn()
    {
        var dbPath = NewDbPath();
        try
        {
            List<(int Id, string Stamp, DateTime Created)> modelProducts;
            List<(int Id, string PriceType, long Price, int Stock)> modelVariants;

            using (var modelDb = CreateModelContext(disableServiceProviderCaching: true))
            {
                modelProducts = GetSeedProductRows(modelDb);
                modelVariants = GetSeedVariantRows(modelDb);
            }

            var options = new DbContextOptionsBuilder<AppDbContext>()
                .UseSqlite($"Data Source={dbPath};Default Timeout=30")
                .Options;

            await using (var db = new AppDbContext(options))
            {
                await db.Database.MigrateAsync();

                var dbProducts = await db.Products.AsNoTracking()
                    .Where(p => p.Id <= modelProducts.Count)
                    .OrderBy(p => p.Id)
                    .Select(p => new { p.Id, p.ConcurrencyStamp, p.CreatedDate })
                    .ToListAsync();
                Assert.Equal(
                    modelProducts,
                    dbProducts.Select(p => (p.Id, p.ConcurrencyStamp, p.CreatedDate)).ToList());

                var dbVariants = await db.ProductVariants.AsNoTracking()
                    .Where(v => v.Id <= modelVariants.Count)
                    .OrderBy(v => v.Id)
                    .Select(v => new { v.Id, v.PriceType, v.Price, v.Stock })
                    .ToListAsync();
                Assert.Equal(
                    modelVariants,
                    dbVariants.Select(v => (v.Id, v.PriceType, v.Price, v.Stock)).ToList());

                // Re-running Migrate must be a no-op for seed rows.
                await db.Database.MigrateAsync();
                var afterSecondMigrate = await db.Products.AsNoTracking()
                    .Where(p => p.Id <= modelProducts.Count)
                    .OrderBy(p => p.Id)
                    .Select(p => new { p.Id, p.ConcurrencyStamp, p.CreatedDate })
                    .ToListAsync();
                Assert.Equal(
                    modelProducts,
                    afterSecondMigrate.Select(p => (p.Id, p.ConcurrencyStamp, p.CreatedDate)).ToList());
            }
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }
}

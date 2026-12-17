using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using TaiNgheVN.Infrastructure.Data;

namespace TaiNgheVN.Tests;

/// <summary>
/// Regression tests for ISSUE-DB-011: test harnesses must build their SQLite databases
/// through the real EF Core migrations (Database.Migrate/MigrateAsync) instead of
/// EnsureCreated, so model/snapshot/migration drift fails tests instead of being masked.
/// </summary>
public class AuditFix_ISSUE_DB_011_Tests
{
    private static string ThisFile([CallerFilePath] string path = "") => path;

    [Fact]
    public void TestHarnesses_DoNotUseEnsureCreated_ThatSkipsMigrations()
    {
        var testDir = Path.GetDirectoryName(ThisFile())!;
        var self = Path.GetFullPath(ThisFile());
        var ensureCreated = new Regex(@"\bEnsureCreated(?:Async)?\s*\(", RegexOptions.Compiled);
        var offenders = new List<string>();

        foreach (var file in Directory.GetFiles(testDir, "*.cs", SearchOption.TopDirectoryOnly))
        {
            if (string.Equals(Path.GetFullPath(file), self, StringComparison.OrdinalIgnoreCase))
                continue;

            var lines = File.ReadAllLines(file);
            for (var i = 0; i < lines.Length; i++)
            {
                if (ensureCreated.IsMatch(lines[i]))
                    offenders.Add($"{Path.GetFileName(file)}:{i + 1}: {lines[i].Trim()}");
            }
        }

        Assert.True(offenders.Count == 0,
            "Test harnesses must build SQLite through EF migrations (Database.Migrate/MigrateAsync), " +
            "not EnsureCreated, otherwise migration/model/snapshot drift is masked:\n" +
            string.Join("\n", offenders));
    }

    [Fact]
    public async Task ProductionHardening_Harness_BuildsDatabaseFromMigrations()
    {
        var method = typeof(ProductionHardeningTests).GetMethod(
            "CreateIdentitySqliteEnv", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);

        var tuple = (ITuple)method!.Invoke(null, null)!;
        var connection = (SqliteConnection)tuple[0]!;
        var services = (ServiceProvider)tuple[1]!;
        var db = (AppDbContext)tuple[2]!;
        try
        {
            var applied = (await db.Database.GetAppliedMigrationsAsync()).ToList();
            Assert.NotEmpty(applied);
            var expected = db.GetService<IMigrationsAssembly>().Migrations.Keys.ToList();
            Assert.Equal(
                expected.OrderBy(x => x, StringComparer.Ordinal),
                applied.OrderBy(x => x, StringComparer.Ordinal));
        }
        finally
        {
            await db.DisposeAsync();
            await services.DisposeAsync();
            await connection.DisposeAsync();
        }
    }

    [Fact]
    public async Task SwarmHardening_Harness_BuildsDatabaseFromMigrations()
    {
        var method = typeof(SwarmHardeningTests).GetMethod(
            "CreateSqliteDb", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);

        var tuple = (ITuple)method!.Invoke(null, null)!;
        var connection = (SqliteConnection)tuple[0]!;
        var db = (AppDbContext)tuple[1]!;
        try
        {
            var applied = (await db.Database.GetAppliedMigrationsAsync()).ToList();
            Assert.NotEmpty(applied);
            var expected = db.GetService<IMigrationsAssembly>().Migrations.Keys.ToList();
            Assert.Equal(
                expected.OrderBy(x => x, StringComparer.Ordinal),
                applied.OrderBy(x => x, StringComparer.Ordinal));
        }
        finally
        {
            await db.DisposeAsync();
            await connection.DisposeAsync();
        }
    }

    [Fact]
    public async Task FreshTempSqlite_MigrateAsync_AppliesAllMigrations_MatchesSnapshotModel_AndIsStable()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"tainghevn-db011-{Guid.NewGuid():N}.db");
        try
        {
            var options = new DbContextOptionsBuilder<AppDbContext>()
                .UseSqlite($"Data Source={dbPath};Default Timeout=30")
                .Options;

            await using var db = new AppDbContext(options);

            var expectedMigrations = db.GetService<IMigrationsAssembly>().Migrations.Keys
                .OrderBy(x => x, StringComparer.Ordinal)
                .ToList();
            Assert.NotEmpty(expectedMigrations);

            var snapshotModel = db.GetService<IMigrationsAssembly>().ModelSnapshot?.Model;
            Assert.NotNull(snapshotModel);
            var runtimeModel = db.GetService<IDesignTimeModel>().Model;
            var initializedSnapshot = db.GetService<IModelRuntimeInitializer>().Initialize(snapshotModel!);
            var differences = db.GetService<IMigrationsModelDiffer>().GetDifferences(
                initializedSnapshot.GetRelationalModel(),
                runtimeModel.GetRelationalModel());
            Assert.Empty(differences);

            await db.Database.MigrateAsync();

            var applied = (await db.Database.GetAppliedMigrationsAsync())
                .OrderBy(x => x, StringComparer.Ordinal)
                .ToList();
            Assert.Equal(expectedMigrations, applied);

            // Re-running MigrateAsync on the already-migrated database must be stable.
            await db.Database.MigrateAsync();
            var appliedAgain = (await db.Database.GetAppliedMigrationsAsync())
                .OrderBy(x => x, StringComparer.Ordinal)
                .ToList();
            Assert.Equal(applied, appliedAgain);

            var modelTables = runtimeModel.GetEntityTypes()
                .Select(t => t.GetTableName())
                .Where(name => !string.IsNullOrEmpty(name))
                .Select(name => name!)
                .Distinct()
                .OrderBy(x => x, StringComparer.Ordinal)
                .ToList();

            await db.Database.OpenConnectionAsync();
            try
            {
                using var cmd = db.Database.GetDbConnection().CreateCommand();
                cmd.CommandText =
                    "SELECT name FROM sqlite_master WHERE type = 'table' " +
                    "AND name NOT LIKE 'sqlite_%' AND name <> '__EFMigrationsHistory' ORDER BY name;";
                var dbTables = new List<string>();
                using var reader = await cmd.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                    dbTables.Add(reader.GetString(0));
                Assert.Equal(modelTables, dbTables.OrderBy(x => x, StringComparer.Ordinal).ToList());
            }
            finally
            {
                await db.Database.CloseConnectionAsync();
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            foreach (var suffix in new[] { "", "-shm", "-wal" })
            {
                var file = dbPath + suffix;
                if (File.Exists(file)) File.Delete(file);
            }
        }
    }
}
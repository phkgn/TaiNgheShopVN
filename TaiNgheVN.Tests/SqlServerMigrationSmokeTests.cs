using System.Data;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Web.Data;
using TaiNgheVN.Web.Services;

namespace TaiNgheVN.Tests;

/// <summary>
/// Opt-in SQL Server smoke test for the dedicated <see cref="SqlServerAppDbContext"/>
/// migration set and the production seeders.
///
/// Runs only when environment variable <c>RUN_SQLSERVER_TESTS=true</c> (case-insensitive).
/// When disabled it returns without opening any SQL connection, so CI without SQL Server
/// stays green. When enabled it creates a throwaway database named
/// <c>TaiNgheVN_Smoke_&lt;guid&gt;</c> on the configured server, applies all migrations,
/// asserts the SQL Server-specific schema constraints, runs
/// <see cref="AppDataSeeder.SeedAsync"/> and <see cref="DemoDataSeeder.SeedAsync"/>,
/// and always drops only that temporary database.
///
/// Server resolution order:
/// 1. <c>SQLSERVER_TEST_CONNECTION</c>
/// 2. <c>ConnectionStrings__DefaultConnection</c>
/// 3. Local default: Server=.\SQLEXPRESS;Database=master;Trusted_Connection=True;TrustServerCertificate=True;MultipleActiveResultSets=True
/// </summary>
public class SqlServerMigrationSmokeTests
{
    private const string OptInEnvironmentVariable = "RUN_SQLSERVER_TESTS";
    private const string TestConnectionEnvironmentVariable = "SQLSERVER_TEST_CONNECTION";
    private const string DefaultConnectionEnvironmentVariable = "ConnectionStrings__DefaultConnection";
    private const string TempDatabasePrefix = "TaiNgheVN_Smoke_";

    private const string DefaultMasterConnectionString =
        @"Server=.\SQLEXPRESS;Database=master;Trusted_Connection=True;TrustServerCertificate=True;MultipleActiveResultSets=True";

    private static readonly string[] ExpectedCheckConstraints =
    {
        "CK_AspNetUsers_Points_NonNegative",
        "CK_Products_Price_NonNegative",
        "CK_Products_Stock_NonNegative",
        "CK_ProductVariants_Price_NonNegative",
        "CK_ProductVariants_Stock_NonNegative",
        "CK_Reviews_Rating_Range",
        "CK_OrderItems_Quantity_Positive",
        "CK_OrderItems_ReturnedQuantity_Range",
        "CK_ReturnRequestItems_Quantity_Positive"
    };

    private static readonly string[] ExpectedFilteredIndexes =
    {
        "UX_UserCartItems_Cart_Product_NoVariant",
        "UX_UserCartItems_Cart_Product_Variant",
        "UX_UserAddresses_UserId_Default",
        "IX_Orders_ProviderTransactionId",
        "IX_Orders_ProviderOrderId",
        "IX_Orders_UserId_IdempotencyKey",
        "IX_ReturnRequests_UserId_IdempotencyKey"
    };

    private sealed class FakeWebHostEnvironment : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "TaiNgheVN.Tests";
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = "";
        public string EnvironmentName { get; set; } = "Development";
        public string ContentRootPath { get; set; } = "";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    [Fact]
    public async Task OptIn_SqlServer_Migrations_Schema_And_Seeders_Succeed()
    {
        if (!IsOptInEnabled())
        {
            // Opt-in disabled: do not read connection strings or touch SQL Server.
            return;
        }

        var baseConnectionString = ResolveBaseConnectionString();
        SqlConnectionStringBuilder baseBuilder;
        try
        {
            baseBuilder = new SqlConnectionStringBuilder(baseConnectionString);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"{OptInEnvironmentVariable}=true but the SQL Server connection string from " +
                $"{TestConnectionEnvironmentVariable}/{DefaultConnectionEnvironmentVariable} is invalid: {ex.Message}",
                ex);
        }

        if (string.IsNullOrWhiteSpace(baseBuilder.DataSource))
        {
            throw new InvalidOperationException(
                $"{OptInEnvironmentVariable}=true but the SQL Server connection string has no Server/Data Source. " +
                $"Set {TestConnectionEnvironmentVariable} or {DefaultConnectionEnvironmentVariable}.");
        }

        var tempDatabaseName = TempDatabasePrefix + Guid.NewGuid().ToString("N");
        if (!Regex.IsMatch(tempDatabaseName, @"^[A-Za-z0-9_]+$"))
            throw new InvalidOperationException("Generated temporary database name contains unexpected characters.");

        var masterConnectionString = new SqlConnectionStringBuilder(baseBuilder.ConnectionString)
        {
            InitialCatalog = "master"
        }.ConnectionString;
        var tempConnectionString = new SqlConnectionStringBuilder(baseBuilder.ConnectionString)
        {
            InitialCatalog = tempDatabaseName
        }.ConnectionString;

        var webRoot = Path.Combine(Path.GetTempPath(), "tainghevn-sqlserver-smoke-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(webRoot);

        var databaseCreated = false;
        Exception? primaryFailure = null;
        try
        {
            await CreateTemporaryDatabaseAsync(masterConnectionString, tempDatabaseName);
            databaseCreated = true;

            using (var root = BuildServiceProvider(tempConnectionString, webRoot))
            {
                await VerifyMigrationSchemaAsync(root);
                await RunSeedersAndVerifyDataAsync(root);
            }
        }
        catch (Exception ex)
        {
            primaryFailure = ex;
        }
        finally
        {
            // Always release pooled connections to the throwaway database before dropping it.
            SqlConnection.ClearAllPools();

            Exception? cleanupFailure = null;
            if (databaseCreated)
            {
                try
                {
                    await DropTemporaryDatabaseAsync(masterConnectionString, tempDatabaseName);
                }
                catch (Exception ex)
                {
                    cleanupFailure = ex;
                }
            }

            try
            {
                if (Directory.Exists(webRoot))
                    Directory.Delete(webRoot, recursive: true);
            }
            catch (IOException)
            {
                // Best-effort temp directory cleanup only; never masks test or drop failures.
            }
            catch (UnauthorizedAccessException)
            {
                // Best-effort temp directory cleanup only; never masks test or drop failures.
            }

            SqlConnection.ClearAllPools();

            if (primaryFailure is not null && cleanupFailure is not null)
            {
                throw new InvalidOperationException(
                    $"SQL Server smoke test failed ({primaryFailure.Message}) and cleanup also failed " +
                    $"to drop temporary database '{tempDatabaseName}' ({cleanupFailure.Message}).",
                    new AggregateException(primaryFailure, cleanupFailure));
            }
            if (primaryFailure is not null)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(primaryFailure).Throw();
            if (cleanupFailure is not null)
                throw new InvalidOperationException(
                    $"Failed to drop temporary SQL Server smoke database '{tempDatabaseName}': {cleanupFailure.Message}",
                    cleanupFailure);
        }
    }

    private static bool IsOptInEnabled()
        => string.Equals(
            Environment.GetEnvironmentVariable(OptInEnvironmentVariable)?.Trim(),
            "true",
            StringComparison.OrdinalIgnoreCase);

    private static string ResolveBaseConnectionString()
    {
        var explicitTest = Environment.GetEnvironmentVariable(TestConnectionEnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(explicitTest))
            return explicitTest.Trim();

        var appConnection = Environment.GetEnvironmentVariable(DefaultConnectionEnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(appConnection))
            return appConnection.Trim();

        return DefaultMasterConnectionString;
    }

    private static string BuildActionableConnectionError(string masterConnectionString, Exception ex)
    {
        SqlConnectionStringBuilder? builder = null;
        try { builder = new SqlConnectionStringBuilder(masterConnectionString); } catch { /* best effort for message */ }
        var server = builder?.DataSource ?? "(unknown)";
        return $"{OptInEnvironmentVariable}=true but connecting to SQL Server '{server}' failed. " +
               $"Start the SQL Server service (for the default local target: MSSQL$SQLEXPRESS), or set " +
               $"{TestConnectionEnvironmentVariable} / {DefaultConnectionEnvironmentVariable} to a reachable SQL Server " +
               $"connection string with CREATE DATABASE / DROP DATABASE permission. " +
               $"Underlying error: {ex.Message}";
    }

    private static async Task CreateTemporaryDatabaseAsync(string masterConnectionString, string tempDatabaseName)
    {
        try
        {
            await using var master = new SqlConnection(masterConnectionString);
            await master.OpenAsync();

            await using (var exists = master.CreateCommand())
            {
                exists.CommandText = "SELECT DB_ID(@name);";
                exists.Parameters.Add("@name", SqlDbType.NVarChar, 128).Value = tempDatabaseName;
                var result = await exists.ExecuteScalarAsync();
                if (result is not null && result != DBNull.Value)
                {
                    throw new InvalidOperationException(
                        $"Refusing to overwrite pre-existing database '{tempDatabaseName}'.");
                }
            }

            await using (var create = master.CreateCommand())
            {
                // Identifier is generated locally and validated to [A-Za-z0-9_].
                create.CommandText = $"CREATE DATABASE [{tempDatabaseName}];";
                create.CommandTimeout = 60;
                await create.ExecuteNonQueryAsync();
            }
        }
        catch (InvalidOperationException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(BuildActionableConnectionError(masterConnectionString, ex), ex);
        }
    }

    private static async Task DropTemporaryDatabaseAsync(string masterConnectionString, string tempDatabaseName)
    {
        if (!tempDatabaseName.StartsWith(TempDatabasePrefix, StringComparison.Ordinal))
            throw new InvalidOperationException($"Refusing to drop non-smoke database '{tempDatabaseName}'.");

        await using var master = new SqlConnection(masterConnectionString);
        await master.OpenAsync();
        await using var drop = master.CreateCommand();
        drop.CommandText =
            $"ALTER DATABASE [{tempDatabaseName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; " +
            $"DROP DATABASE [{tempDatabaseName}];";
        drop.CommandTimeout = 60;
        await drop.ExecuteNonQueryAsync();
    }

    private static ServiceProvider BuildServiceProvider(string tempConnectionString, string webRoot)
    {
        var services = new ServiceCollection();
        services.AddLogging(builder => builder.SetMinimumLevel(LogLevel.Warning));

        // Map AppDbContext to the SQL Server derived context, exactly like Program.cs does.
        services.AddDbContext<AppDbContext, SqlServerAppDbContext>(options =>
            options.UseSqlServer(tempConnectionString,
                o => o.UseQuerySplittingBehavior(QuerySplittingBehavior.SplitQuery)));

        services.AddIdentity<AppUser, IdentityRole>(options =>
            {
                options.Password.RequireDigit = true;
                options.Password.RequireLowercase = true;
                options.Password.RequireUppercase = true;
                options.Password.RequireNonAlphanumeric = true;
                options.Password.RequiredLength = 6;
                options.User.RequireUniqueEmail = true;
            })
            .AddEntityFrameworkStores<AppDbContext>()
            .AddDefaultTokenProviders();

        services.AddHttpContextAccessor();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<IWebHostEnvironment>(new FakeWebHostEnvironment
        {
            EnvironmentName = "Development",
            // vn-locations.json is copied to Data/vn-locations.json in the test output directory.
            ContentRootPath = AppContext.BaseDirectory,
            WebRootPath = webRoot
        });
        services.AddSingleton<VnLocationsService>();

        return services.BuildServiceProvider();
    }

    private static async Task VerifyMigrationSchemaAsync(IServiceProvider root)
    {
        using var scope = root.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.True(db is SqlServerAppDbContext,
            $"AppDbContext must resolve to SqlServerAppDbContext for SQL Server tests but resolved {db.GetType().Name}.");
        Assert.True(db.Database.IsSqlServer(), "Test context must be configured for SQL Server.");

        await db.Database.MigrateAsync();

        // Verify the migration set applied all SQL Server migrations (at least the initial one).
        var applied = (await db.Database.GetAppliedMigrationsAsync()).ToList();
        Assert.NotEmpty(applied);
        Assert.All(applied, id => Assert.False(string.IsNullOrWhiteSpace(id)));

        await db.Database.OpenConnectionAsync();
        try
        {
            var fks = await ReadForeignKeysAsync(db);

            // SQL Server error 1785 fixes: secondary cascade branches are demoted to NO_ACTION,
            // while primary branches keep cascade / set-null.
            Assert.Contains(fks, fk => fk.Table == "UserCartItems" && fk.Column == "ProductId"
                && fk.PrincipalTable == "Products" && fk.OnDelete == "CASCADE");
            Assert.Contains(fks, fk => fk.Table == "UserCartItems" && fk.Column == "VariantId"
                && fk.PrincipalTable == "ProductVariants" && fk.OnDelete == "NO_ACTION");
            Assert.Contains(fks, fk => fk.Table == "StockLogs" && fk.Column == "ProductId"
                && fk.PrincipalTable == "Products" && fk.OnDelete == "SET_NULL");
            Assert.Contains(fks, fk => fk.Table == "StockLogs" && fk.Column == "VariantId"
                && fk.PrincipalTable == "ProductVariants" && fk.OnDelete == "NO_ACTION");

            var checks = await ReadCheckConstraintsAsync(db);
            foreach (var expected in ExpectedCheckConstraints)
            {
                Assert.True(checks.ContainsKey(expected), $"Missing SQL Server check constraint '{expected}'.");
                Assert.Contains("[", checks[expected]);
                Assert.DoesNotContain("NOCASE", checks[expected], StringComparison.OrdinalIgnoreCase);
            }

            var filteredIndexes = await ReadFilteredIndexesAsync(db);
            foreach (var expected in ExpectedFilteredIndexes)
            {
                Assert.True(filteredIndexes.ContainsKey(expected),
                    $"Missing SQL Server filtered index '{expected}'.");
                Assert.False(string.IsNullOrWhiteSpace(filteredIndexes[expected]),
                    $"Filtered index '{expected}' has no filter predicate.");
                Assert.Contains("[", filteredIndexes[expected]);
            }

            var legacyTextColumns = await ReadLegacyTextColumnsAsync(db);
            Assert.True(legacyTextColumns.Count == 0,
                "SQL Server migration must not declare legacy TEXT/NTEXT columns: "
                + string.Join(", ", legacyTextColumns));
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    private static async Task RunSeedersAndVerifyDataAsync(IServiceProvider root)
    {
        using (var seedScope = root.CreateScope())
        {
            var sp = seedScope.ServiceProvider;
            await AppDataSeeder.SeedAsync(sp);
            await DemoDataSeeder.SeedAsync(sp);
        }

        using var verifyScope = root.CreateScope();
        var db = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();

        var roles = await db.Roles.AsNoTracking().Select(r => r.Name).ToListAsync();
        foreach (var role in new[] { "Admin", "Manager", "Customer" })
            Assert.Contains(role, roles);

        Assert.True(await db.Users.AsNoTracking().AnyAsync(u => u.Email == "admin@tainghe.vn"),
            "Seeded admin account is missing.");
        Assert.True(await db.Users.AsNoTracking().CountAsync() > 0, "No users were seeded.");
        Assert.True(await db.Categories.AsNoTracking().CountAsync() > 0, "No categories were seeded.");
        Assert.True(await db.Products.AsNoTracking().CountAsync() > 0, "No products were seeded.");
        Assert.True(await db.ProductVariants.AsNoTracking().CountAsync() > 0, "No product variants were seeded.");
        Assert.True(await db.Orders.AsNoTracking().CountAsync() > 0, "No orders were seeded.");
        Assert.True(await db.OrderItems.AsNoTracking().CountAsync() > 0, "No order items were seeded.");
    }

    private static async Task<List<(string Table, string Column, string PrincipalTable, string OnDelete)>> ReadForeignKeysAsync(
        AppDbContext db)
    {
        var result = new List<(string, string, string, string)>();
        await using var cmd = db.Database.GetDbConnection().CreateCommand();
        cmd.CommandText = """
            SELECT OBJECT_NAME(fk.parent_object_id) AS TableName,
                   COL_NAME(fkc.parent_object_id, fkc.parent_column_id) AS ColumnName,
                   OBJECT_NAME(fk.referenced_object_id) AS PrincipalTable,
                   fk.delete_referential_action_desc AS OnDelete
            FROM sys.foreign_keys fk
            JOIN sys.foreign_key_columns fkc ON fkc.constraint_object_id = fk.object_id;
            """;
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            result.Add((
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3)));
        }
        return result;
    }

    private static async Task<Dictionary<string, string>> ReadCheckConstraintsAsync(AppDbContext db)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        await using var cmd = db.Database.GetDbConnection().CreateCommand();
        cmd.CommandText = "SELECT name, definition FROM sys.check_constraints;";
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            result[reader.GetString(0)] = reader.GetString(1);
        return result;
    }

    private static async Task<Dictionary<string, string>> ReadFilteredIndexesAsync(AppDbContext db)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        await using var cmd = db.Database.GetDbConnection().CreateCommand();
        cmd.CommandText = "SELECT name, filter_definition FROM sys.indexes WHERE has_filter = 1 AND name IS NOT NULL;";
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            result[reader.GetString(0)] = reader.IsDBNull(1) ? string.Empty : reader.GetString(1);
        return result;
    }

    private static async Task<List<string>> ReadLegacyTextColumnsAsync(AppDbContext db)
    {
        var result = new List<string>();
        await using var cmd = db.Database.GetDbConnection().CreateCommand();
        cmd.CommandText = """
            SELECT OBJECT_NAME(c.object_id) + '.' + c.name
            FROM sys.columns c
            JOIN sys.types t ON c.user_type_id = t.user_type_id
            WHERE t.name IN ('text', 'ntext');
            """;
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            result.Add(reader.GetString(0));
        return result;
    }
}

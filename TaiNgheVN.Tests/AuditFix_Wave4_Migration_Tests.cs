using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using TaiNgheVN.Infrastructure.Data;

namespace TaiNgheVN.Tests;

/// <summary>
/// Regression tests for Wave 4 migration integrity (B4):
/// SchemaHardeningAndReturnItems must preserve ReturnRequest line items in both directions
/// and must refuse to drop a non-empty legacy ItemsJson payload that cannot be fully migrated.
/// </summary>
public class AuditFix_Wave4_Migration_Tests
{
    private const string BaselineMigration = "20261218222340_AddOrderTransferNotifiedAtUtc";
    private const string HardeningMigration = "20261224074321_SchemaHardeningAndReturnItems";

    private static DbContextOptions<AppDbContext> Options(string dbPath)
        => new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={dbPath};Default Timeout=30")
            .Options;

    private static string ConnectionString(string dbPath)
        => $"Data Source={dbPath};Default Timeout=30";

    private static string NewDbPath()
        => Path.Combine(Path.GetTempPath(), $"tainghevn-wave4-{Guid.NewGuid():N}.db");

    private static void DeleteDb(string dbPath)
    {
        SqliteConnection.ClearAllPools();
        foreach (var suffix in new[] { "", "-journal", "-wal", "-shm" })
        {
            var file = dbPath + suffix;
            if (File.Exists(file)) File.Delete(file);
        }
    }

    private sealed record ReturnRequestPayload(
        string ItemsJson,
        List<(int OrderItemId, int Quantity)> ExpectedItems);

    private sealed record BaselineSeed(
        string UserId,
        int OrderId,
        int[] OrderItemIds,
        int[] ReturnRequestIds,
        Dictionary<int, List<(int OrderItemId, int Quantity)>> ExpectedByRequest);

    private static ReturnRequestPayload Payload(
        string itemsJson,
        params (int OrderItemId, int Quantity)[] expected)
        => new(itemsJson, expected.ToList());

    private static string JsonItems(params (int OrderItemId, int Quantity)[] items)
        => JsonSerializer.Serialize(items.Select(i => new Dictionary<string, int>
        {
            ["OrderItemId"] = i.OrderItemId,
            ["Quantity"] = i.Quantity
        }));

    private static string JsonItemsCamel(params (int OrderItemId, int Quantity)[] items)
        => JsonSerializer.Serialize(items.Select(i => new Dictionary<string, int>
        {
            ["orderItemId"] = i.OrderItemId,
            ["quantity"] = i.Quantity
        }));

    private static ReturnRequestPayload[] BuildFiveValidPayloads(int[] oi) => new[]
    {
        Payload(JsonItems((oi[0], 1)), (oi[0], 1)),
        Payload(JsonItems((oi[1], 1), (oi[0], 2)), (oi[0], 2), (oi[1], 1)),
        Payload(JsonItemsCamel((oi[1], 3)), (oi[1], 3)),
        Payload(JsonItems((oi[1], 1), (oi[2], 2)), (oi[1], 1), (oi[2], 2)),
        Payload(JsonItems((oi[2], 1)), (oi[2], 1)),
    };

    private static async Task ExecuteSqlAsync(
        SqliteConnection conn,
        string sql,
        params (string Name, object Value)[] parameters)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in parameters)
            cmd.Parameters.AddWithValue(name, value);
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<int> InsertAndGetIdAsync(
        SqliteConnection conn,
        string sql,
        params (string Name, object Value)[] parameters)
    {
        await ExecuteSqlAsync(conn, sql, parameters);
        await using var idCmd = conn.CreateCommand();
        idCmd.CommandText = "SELECT last_insert_rowid();";
        return Convert.ToInt32(await idCmd.ExecuteScalarAsync());
    }

    private static async Task<BaselineSeed> SeedBaselineAsync(
        string dbPath,
        int orderItemCount,
        Func<int[], IReadOnlyList<ReturnRequestPayload>> payloadFactory)
    {
        await using (var db = new AppDbContext(Options(dbPath)))
        {
            await db.GetService<IMigrator>().MigrateAsync(BaselineMigration);
        }

        await using var conn = new SqliteConnection(ConnectionString(dbPath));
        await conn.OpenAsync();

        const string userId = "wave4-buyer";
        await ExecuteSqlAsync(conn, """
            INSERT INTO "AspNetUsers" (
                "Id", "FullName", "EmailConfirmed", "PhoneNumberConfirmed",
                "TwoFactorEnabled", "LockoutEnabled", "AccessFailedCount")
            VALUES ($userId, 'Wave4 Buyer', 1, 0, 0, 0, 0);
            """, ("$userId", userId));

        var productId = await InsertAndGetIdAsync(conn, """
            INSERT INTO "Products" ("Name", "Price", "Stock", "ConcurrencyStamp", "CreatedDate")
            VALUES ('Wave4 Product', 100000, 100, 'wave4-stamp', '2026-12-01 00:00:00');
            """);

        var orderId = await InsertAndGetIdAsync(conn, """
            INSERT INTO "Orders" (
                "OrderDate", "Total", "DiscountedTotal", "DiscountPercent", "CouponDiscountPercent",
                "PointsEarned", "Status", "ShippingName", "ShippingAddress", "ShippingPhone",
                "PaymentMethod", "UserId")
            VALUES (
                '2026-12-01 00:00:00', 500000, 500000, 0, 0, 0, 'Pending',
                'Wave4 Buyer', 'Wave4 Address', '0900000000', 'COD', $userId);
            """, ("$userId", userId));

        var orderItemIds = new List<int>();
        for (var i = 0; i < orderItemCount; i++)
        {
            var orderItemId = await InsertAndGetIdAsync(conn, """
                INSERT INTO "OrderItems" ("OrderId", "ProductId", "Quantity", "UnitPrice")
                VALUES ($orderId, $productId, 5, 100000);
                """, ("$orderId", orderId), ("$productId", productId));
            orderItemIds.Add(orderItemId);
        }

        var payloads = payloadFactory(orderItemIds.ToArray());
        var requestIds = new List<int>();
        var expectedByRequest = new Dictionary<int, List<(int OrderItemId, int Quantity)>>();
        foreach (var payload in payloads)
        {
            var requestId = await InsertAndGetIdAsync(conn, """
                INSERT INTO "ReturnRequests" (
                    "OrderId", "UserId", "ItemsJson", "Reason", "RefundAmount", "Status", "RequestedAt")
                VALUES (
                    $orderId, $userId, $itemsJson, 'Wave4 migration test', 100000, 'Pending',
                    '2026-12-01 00:05:00');
                """, ("$orderId", orderId), ("$userId", userId), ("$itemsJson", payload.ItemsJson));
            requestIds.Add(requestId);
            expectedByRequest[requestId] = payload.ExpectedItems;
        }

        return new BaselineSeed(
            userId,
            orderId,
            orderItemIds.ToArray(),
            requestIds.ToArray(),
            expectedByRequest);
    }

    private static async Task<bool> TableExistsAsync(SqliteConnection conn, string table)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = $name;";
        cmd.Parameters.AddWithValue("$name", table);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync()) > 0;
    }

    private static async Task<bool> ColumnExistsAsync(SqliteConnection conn, string table, string column)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"PRAGMA table_info(\"{table}\");";
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            if (string.Equals(reader.GetString(1), column, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static async Task<long> CountAsync(SqliteConnection conn, string table)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT COUNT(*) FROM \"{table}\";";
        return Convert.ToInt64(await cmd.ExecuteScalarAsync());
    }

    private static async Task<long> ScalarLongAsync(SqliteConnection conn, string sql)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(await cmd.ExecuteScalarAsync());
    }

    private static async Task<Dictionary<int, List<(int OrderItemId, int Quantity)>>> ReadReturnRequestItemsAsync(
        SqliteConnection conn)
    {
        var result = new Dictionary<int, List<(int OrderItemId, int Quantity)>>();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT "ReturnRequestId", "OrderItemId", "Quantity"
            FROM "ReturnRequestItems"
            ORDER BY "ReturnRequestId", "OrderItemId";
            """;
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            var requestId = reader.GetInt32(0);
            if (!result.TryGetValue(requestId, out var items))
            {
                items = new List<(int OrderItemId, int Quantity)>();
                result[requestId] = items;
            }
            items.Add((reader.GetInt32(1), reader.GetInt32(2)));
        }
        return result;
    }

    private static async Task<Dictionary<int, string>> ReadItemsJsonAsync(SqliteConnection conn)
    {
        var result = new Dictionary<int, string>();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT \"Id\", \"ItemsJson\" FROM \"ReturnRequests\" ORDER BY \"Id\";";
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            result[reader.GetInt32(0)] = reader.GetString(1);
        return result;
    }

    private static List<(int OrderItemId, int Quantity)> ParseItemsJson(string json)
    {
        using var doc = JsonDocument.Parse(json);
        Assert.Equal(JsonValueKind.Array, doc.RootElement.ValueKind);
        var result = new List<(int OrderItemId, int Quantity)>();
        foreach (var element in doc.RootElement.EnumerateArray())
        {
            result.Add((
                GetIntProperty(element, "OrderItemId", "orderItemId"),
                GetIntProperty(element, "Quantity", "quantity")));
        }
        return result;
    }

    private static int GetIntProperty(JsonElement element, params string[] names)
    {
        foreach (var name in names)
        {
            if (!element.TryGetProperty(name, out var property)) continue;
            if (property.ValueKind == JsonValueKind.Number && property.TryGetInt32(out var number))
                return number;
            if (property.ValueKind == JsonValueKind.String &&
                int.TryParse(property.GetString(), out var parsed))
                return parsed;
        }
        throw new Xunit.Sdk.XunitException(
            $"Expected integer property {string.Join("/", names)} in JSON element: {element}");
    }

    [Fact]
    public async Task Up_Migrates_All_Five_Valid_ReturnRequests_And_Preserves_All_Items()
    {
        var dbPath = NewDbPath();
        try
        {
            var seed = await SeedBaselineAsync(dbPath, 3, oi => BuildFiveValidPayloads(oi));

            await using (var db = new AppDbContext(Options(dbPath)))
            {
                await db.GetService<IMigrator>().MigrateAsync();
            }

            await using var conn = new SqliteConnection(ConnectionString(dbPath));
            await conn.OpenAsync();

            Assert.False(await ColumnExistsAsync(conn, "ReturnRequests", "ItemsJson"));
            Assert.Equal(5L, await CountAsync(conn, "ReturnRequests"));
            Assert.Equal(7L, await CountAsync(conn, "ReturnRequestItems"));
            Assert.Equal(1L, await ScalarLongAsync(conn,
                $"SELECT COUNT(*) FROM \"__EFMigrationsHistory\" WHERE \"MigrationId\" = '{HardeningMigration}';"));

            var actual = await ReadReturnRequestItemsAsync(conn);
            Assert.Equal(seed.ExpectedByRequest.Count, actual.Count);
            foreach (var (requestId, expectedItems) in seed.ExpectedByRequest)
            {
                Assert.True(actual.TryGetValue(requestId, out var actualItems),
                    $"ReturnRequest {requestId} lost all its ReturnRequestItems.");
                Assert.Equal(
                    expectedItems.OrderBy(x => x.OrderItemId).ToList(),
                    actualItems!.OrderBy(x => x.OrderItemId).ToList());
            }
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    [Fact]
    public Task Up_Fails_Loudly_When_ItemsJson_References_Unknown_OrderItemId()
        => AssertUpRejectsInvalidPayloadAsync(
            oi => JsonItems((oi[0] + 999_999, 1)));

    [Fact]
    public Task Up_Fails_Loudly_When_ItemsJson_Is_Missing_OrderItemId()
        => AssertUpRejectsInvalidPayloadAsync(
            _ => "[{\"Quantity\":1}]");

    private static async Task AssertUpRejectsInvalidPayloadAsync(Func<int[], string> payloadFactory)
    {
        var dbPath = NewDbPath();
        try
        {
            await SeedBaselineAsync(
                dbPath,
                1,
                orderItemIds => new[]
                {
                    new ReturnRequestPayload(payloadFactory(orderItemIds), new List<(int, int)>())
                });

            await using (var db = new AppDbContext(Options(dbPath)))
            {
                var migrator = db.GetService<IMigrator>();
                var ex = await Record.ExceptionAsync(() => migrator.MigrateAsync());

                Assert.NotNull(ex);
                var message = ex!.ToString();
                Assert.Contains("SchemaHardeningAndReturnItems", message);
                Assert.Contains("ItemsJson", message);
            }

            // The failed migration must roll back rather than leave a half-migrated schema.
            await using var conn = new SqliteConnection(ConnectionString(dbPath));
            await conn.OpenAsync();
            Assert.True(await ColumnExistsAsync(conn, "ReturnRequests", "ItemsJson"));
            Assert.False(await TableExistsAsync(conn, "ReturnRequestItems"));
            Assert.Equal(1L, await CountAsync(conn, "ReturnRequests"));
            Assert.Equal(0L, await ScalarLongAsync(conn,
                $"SELECT COUNT(*) FROM \"__EFMigrationsHistory\" WHERE \"MigrationId\" = '{HardeningMigration}';"));
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    [Fact]
    public async Task Down_Restores_ItemsJson_From_ReturnRequestItems_For_All_Five_ReturnRequests()
    {
        var dbPath = NewDbPath();
        try
        {
            var seed = await SeedBaselineAsync(dbPath, 3, oi => BuildFiveValidPayloads(oi));

            await using (var db = new AppDbContext(Options(dbPath)))
            {
                await db.GetService<IMigrator>().MigrateAsync();
            }

            await using (var conn = new SqliteConnection(ConnectionString(dbPath)))
            {
                await conn.OpenAsync();
                Assert.Equal(7L, await CountAsync(conn, "ReturnRequestItems"));
            }

            await using (var db = new AppDbContext(Options(dbPath)))
            {
                await db.GetService<IMigrator>().MigrateAsync(BaselineMigration);
            }

            await using var verify = new SqliteConnection(ConnectionString(dbPath));
            await verify.OpenAsync();

            Assert.True(await ColumnExistsAsync(verify, "ReturnRequests", "ItemsJson"));
            Assert.False(await TableExistsAsync(verify, "ReturnRequestItems"));
            Assert.Equal(5L, await CountAsync(verify, "ReturnRequests"));
            Assert.Equal(0L, await ScalarLongAsync(verify,
                $"SELECT COUNT(*) FROM \"__EFMigrationsHistory\" WHERE \"MigrationId\" = '{HardeningMigration}';"));
            Assert.Equal(5L, await ScalarLongAsync(verify, """
                SELECT COUNT(*)
                FROM "ReturnRequests"
                WHERE json_valid("ItemsJson") = 1
                  AND json_type("ItemsJson") = 'array'
                  AND json_array_length("ItemsJson") > 0;
                """));

            var itemsJsonByRequest = await ReadItemsJsonAsync(verify);
            Assert.Equal(5, itemsJsonByRequest.Count);
            foreach (var (requestId, expectedItems) in seed.ExpectedByRequest)
            {
                Assert.True(itemsJsonByRequest.TryGetValue(requestId, out var itemsJson),
                    $"ReturnRequest {requestId} is missing after Down migration.");
                Assert.False(string.IsNullOrWhiteSpace(itemsJson),
                    $"ReturnRequest {requestId}.ItemsJson is empty after Down migration.");

                var parsed = ParseItemsJson(itemsJson!);
                Assert.NotEmpty(parsed);
                // Down() must emit items ordered by OrderItemId as required by the migration contract.
                Assert.Equal(parsed.OrderBy(x => x.OrderItemId).ToList(), parsed);
                Assert.Equal(
                    expectedItems.OrderBy(x => x.OrderItemId).ToList(),
                    parsed);
            }
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }
}

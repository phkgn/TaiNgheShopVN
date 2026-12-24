using System.Collections;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Core.Interfaces;
using TaiNgheVN.Core.Models;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Infrastructure.Repositories;
using TaiNgheVN.Infrastructure.Services;
using TaiNgheVN.Web.Controllers;
using TaiNgheVN.Web.Controllers.Api;
using TaiNgheVN.Web.Services;

namespace TaiNgheVN.Tests;

/// <summary>
/// Regression tests for ISSUE-DB-007: OrderItems.VariantId and PurchaseOrderItems.VariantId
/// must be nullable FKs to ProductVariants (Restrict), legacy orphan/sentinel rows must be
/// cleaned by migration without losing VariantInfo snapshots, and Product Edit must refuse
/// to delete variants still referenced by orders or purchase orders.
/// </summary>
public class AuditFix_ISSUE_DB_007_Tests
{
    private const string PreFixMigration = "20261218075209_AddOrderRefundState";

    private static DbContextOptions<AppDbContext> Options(string dbPath)
        => new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={dbPath};Default Timeout=30")
            .Options;

    private static string NewDbPath()
        => Path.Combine(Path.GetTempPath(), $"tainghevn-db007-{Guid.NewGuid():N}.db");

    private static void DeleteDb(string dbPath)
    {
        SqliteConnection.ClearAllPools();
        foreach (var suffix in new[] { "", "-shm", "-wal" })
        {
            var file = dbPath + suffix;
            if (File.Exists(file)) File.Delete(file);
        }
    }

    private sealed record ForeignKeyInfo(string Table, string From, string To, string OnDelete);

    private static async Task<List<ForeignKeyInfo>> GetForeignKeysAsync(AppDbContext db, string table)
    {
        var result = new List<ForeignKeyInfo>();
        await db.Database.OpenConnectionAsync();
        try
        {
            await using var cmd = db.Database.GetDbConnection().CreateCommand();
            cmd.CommandText = $"PRAGMA foreign_key_list(\"{table}\");";
            await using var reader = await cmd.ExecuteReaderAsync();
            var tableOrd = reader.GetOrdinal("table");
            var fromOrd = reader.GetOrdinal("from");
            var toOrd = reader.GetOrdinal("to");
            var onDeleteOrd = reader.GetOrdinal("on_delete");
            while (await reader.ReadAsync())
            {
                result.Add(new ForeignKeyInfo(
                    reader.GetString(tableOrd),
                    reader.GetString(fromOrd),
                    reader.GetString(toOrd),
                    reader.GetString(onDeleteOrd)));
            }
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
        return result;
    }

    private static async Task<bool> IsColumnNullableAsync(AppDbContext db, string table, string column)
    {
        await db.Database.OpenConnectionAsync();
        try
        {
            await using var cmd = db.Database.GetDbConnection().CreateCommand();
            cmd.CommandText = $"PRAGMA table_info(\"{table}\");";
            await using var reader = await cmd.ExecuteReaderAsync();
            var nameOrd = reader.GetOrdinal("name");
            var notNullOrd = reader.GetOrdinal("notnull");
            while (await reader.ReadAsync())
            {
                if (string.Equals(reader.GetString(nameOrd), column, StringComparison.OrdinalIgnoreCase))
                    return reader.GetInt64(notNullOrd) == 0;
            }
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
        throw new Xunit.Sdk.XunitException($"Column {table}.{column} was not found.");
    }

    private static async Task<bool> HasIndexOnColumnAsync(AppDbContext db, string table, string column)
    {
        var indexNames = new List<string>();
        await db.Database.OpenConnectionAsync();
        try
        {
            await using (var cmd = db.Database.GetDbConnection().CreateCommand())
            {
                cmd.CommandText = $"PRAGMA index_list(\"{table}\");";
                await using var reader = await cmd.ExecuteReaderAsync();
                var nameOrd = reader.GetOrdinal("name");
                while (await reader.ReadAsync())
                    indexNames.Add(reader.GetString(nameOrd));
            }

            foreach (var indexName in indexNames)
            {
                await using var cmd = db.Database.GetDbConnection().CreateCommand();
                cmd.CommandText = $"PRAGMA index_info(\"{indexName.Replace("\"", "\"\"")}\");";
                await using var reader = await cmd.ExecuteReaderAsync();
                var nameOrd = reader.GetOrdinal("name");
                while (await reader.ReadAsync())
                {
                    if (string.Equals(reader.GetString(nameOrd), column, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
        return false;
    }

    private static async Task<long> ScalarLongAsync(AppDbContext db, string sql)
    {
        await db.Database.OpenConnectionAsync();
        try
        {
            await using var cmd = db.Database.GetDbConnection().CreateCommand();
            cmd.CommandText = sql;
            var value = await cmd.ExecuteScalarAsync();
            return Convert.ToInt64(value);
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    private static async Task<int?> ReadNullableVariantIdAsync(AppDbContext db, string table, int id)
    {
        await db.Database.OpenConnectionAsync();
        try
        {
            await using var cmd = db.Database.GetDbConnection().CreateCommand();
            cmd.CommandText = $"SELECT \"VariantId\" FROM \"{table}\" WHERE \"Id\" = {id};";
            var value = await cmd.ExecuteScalarAsync();
            return value is null || value is DBNull ? null : Convert.ToInt32(value);
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    private static async Task<(int ProductA, int VariantA, int ProductB, int VariantB)> SeedTwoVariantProductsAsync(
        AppDbContext db)
    {
        var productA = new Product { Name = "DB007 Product A", Price = 1_000_000, Stock = 5 };
        var variantA = new ProductVariant
        {
            Product = productA, Color = "Đen", OptionName = "Mặc định", PriceType = "fixed",
            Price = 1_000_000, Stock = 5, SKU = $"DB007-A-{Guid.NewGuid():N}"
        };
        productA.Variants.Add(variantA);

        var productB = new Product { Name = "DB007 Product B", Price = 2_000_000, Stock = 7 };
        var variantB = new ProductVariant
        {
            Product = productB, Color = "Bạc", OptionName = "Mặc định", PriceType = "fixed",
            Price = 2_000_000, Stock = 7, SKU = $"DB007-B-{Guid.NewGuid():N}"
        };
        productB.Variants.Add(variantB);

        db.Products.AddRange(productA, productB);
        await db.SaveChangesAsync();
        return (productA.Id, variantA.Id, productB.Id, variantB.Id);
    }

    // =========================================================================
    // 1. Schema: nullable VariantId + index + Restrict FK on both tables
    // =========================================================================

    [Fact]
    public async Task Schema_VariantIdColumns_AreNullable_Indexed_AndRestrictFkToProductVariants()
    {
        var dbPath = NewDbPath();
        try
        {
            await using var db = new AppDbContext(Options(dbPath));
            await db.Database.MigrateAsync();

            foreach (var table in new[] { "OrderItems", "PurchaseOrderItems" })
            {
                Assert.True(await IsColumnNullableAsync(db, table, "VariantId"),
                    $"{table}.VariantId must be nullable so 'no variant' can be represented by NULL.");
                Assert.True(await HasIndexOnColumnAsync(db, table, "VariantId"),
                    $"{table}.VariantId must be indexed for FK enforcement/lookups.");

                var foreignKeys = await GetForeignKeysAsync(db, table);
                Assert.Contains(foreignKeys, fk =>
                    fk.Table == "ProductVariants" &&
                    fk.From == "VariantId" &&
                    fk.To == "Id" &&
                    string.Equals(fk.OnDelete, "RESTRICT", StringComparison.OrdinalIgnoreCase));
            }
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    // =========================================================================
    // 2. Database rejects deletion of variants still referenced by order/PO
    // =========================================================================

    [Fact]
    public async Task DeletingVariantReferencedByOrderItem_IsRejectedByDatabase_AndVariantRemains()
    {
        var dbPath = NewDbPath();
        try
        {
            int variantId;
            await using (var db = new AppDbContext(Options(dbPath)))
            {
                await db.Database.MigrateAsync();
                var product = new Product { Name = "DB007 Order Ref", Price = 1_000_000, Stock = 4 };
                var variant = new ProductVariant
                {
                    Product = product, Color = "Đen", OptionName = "Mặc định", PriceType = "fixed",
                    Price = 1_000_000, Stock = 4, SKU = $"DB007-ORD-{Guid.NewGuid():N}"
                };
                product.Variants.Add(variant);
                db.Products.Add(product);
                await db.SaveChangesAsync();
                variantId = variant.Id;

                var order = new Order
                {
                    ShippingName = "Nguyen Van A",
                    ShippingAddress = "123 Le Loi",
                    ShippingPhone = "0901234567",
                    OrderItems = new List<OrderItem>
                    {
                        new() { ProductId = product.Id, VariantId = variantId, Quantity = 1, UnitPrice = 1_000_000 }
                    }
                };
                db.Orders.Add(order);
                await db.SaveChangesAsync();
            }

            await using (var db = new AppDbContext(Options(dbPath)))
            {
                var variant = await db.ProductVariants.SingleAsync(v => v.Id == variantId);
                db.ProductVariants.Remove(variant);
                await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
            }

            await using (var verify = new AppDbContext(Options(dbPath)))
            {
                Assert.True(await verify.ProductVariants.AnyAsync(v => v.Id == variantId),
                    "Variant referenced by OrderItem must not be deleted.");
            }
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    [Fact]
    public async Task DeletingVariantReferencedByPurchaseOrderItem_IsRejectedByDatabase_AndVariantRemains()
    {
        var dbPath = NewDbPath();
        try
        {
            int variantId;
            await using (var db = new AppDbContext(Options(dbPath)))
            {
                await db.Database.MigrateAsync();
                var product = new Product { Name = "DB007 PO Ref", Price = 1_000_000, Stock = 3 };
                var variant = new ProductVariant
                {
                    Product = product, Color = "Bạc", OptionName = "Mặc định", PriceType = "fixed",
                    Price = 1_000_000, Stock = 3, SKU = $"DB007-PO-{Guid.NewGuid():N}"
                };
                product.Variants.Add(variant);
                db.Products.Add(product);
                await db.SaveChangesAsync();
                variantId = variant.Id;

                var po = new PurchaseOrder
                {
                    SupplierName = "DB007 Supplier",
                    CreatedBy = "tester",
                    TotalQty = 2,
                    TotalCost = 2_000_000,
                    Items = new List<PurchaseOrderItem>
                    {
                        new() { ProductId = product.Id, VariantId = variantId, Quantity = 2, CostPrice = 1_000_000 }
                    }
                };
                db.PurchaseOrders.Add(po);
                await db.SaveChangesAsync();
            }

            await using (var db = new AppDbContext(Options(dbPath)))
            {
                var variant = await db.ProductVariants.SingleAsync(v => v.Id == variantId);
                db.ProductVariants.Remove(variant);
                await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
            }

            await using (var verify = new AppDbContext(Options(dbPath)))
            {
                Assert.True(await verify.ProductVariants.AnyAsync(v => v.Id == variantId),
                    "Variant referenced by PurchaseOrderItem must not be deleted.");
            }
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    // =========================================================================
    // 3. New dangling references are rejected at DB level
    // =========================================================================

    [Fact]
    public async Task NewOrderItem_WithDanglingVariantId_IsRejectedByForeignKey()
    {
        var dbPath = NewDbPath();
        try
        {
            await using var db = new AppDbContext(Options(dbPath));
            await db.Database.MigrateAsync();
            var product = new Product { Name = "DB007 Dangling Order", Price = 1_000_000, Stock = 5 };
            db.Products.Add(product);
            await db.SaveChangesAsync();

            var order = new Order
            {
                ShippingName = "A", ShippingAddress = "B", ShippingPhone = "0901234567",
                OrderItems = new List<OrderItem>
                {
                    new() { ProductId = product.Id, VariantId = 999_999, Quantity = 1, UnitPrice = 1_000_000 }
                }
            };
            db.Orders.Add(order);

            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    [Fact]
    public async Task NewPurchaseOrderItem_WithDanglingVariantId_IsRejectedByForeignKey()
    {
        var dbPath = NewDbPath();
        try
        {
            await using var db = new AppDbContext(Options(dbPath));
            await db.Database.MigrateAsync();
            var product = new Product { Name = "DB007 Dangling PO", Price = 1_000_000, Stock = 5 };
            db.Products.Add(product);
            await db.SaveChangesAsync();

            var po = new PurchaseOrder
            {
                SupplierName = "DB007 Supplier",
                CreatedBy = "tester",
                TotalQty = 1,
                TotalCost = 1_000_000,
                Items = new List<PurchaseOrderItem>
                {
                    new() { ProductId = product.Id, VariantId = 999_999, Quantity = 1, CostPrice = 1_000_000 }
                }
            };
            db.PurchaseOrders.Add(po);

            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    // =========================================================================
    // 4. Migration cleanup/backfill for existing legacy rows
    // =========================================================================

    [Fact]
    public async Task Migration_CleansLegacySentinelDanglingAndMismatchedVariantRefs_ToNull_AndKeepsValidRefs()
    {
        var dbPath = NewDbPath();
        try
        {
            int validOrderItemId, zeroOrderItemId, danglingOrderItemId, mismatchOrderItemId;
            int validPoItemId, zeroPoItemId, danglingPoItemId, mismatchPoItemId;
            int variantAId;

            await using (var db = new AppDbContext(Options(dbPath)))
            {
                await db.GetService<IMigrator>().MigrateAsync(PreFixMigration);
                // Legacy schema at PreFixMigration predates ISSUE-PAYMENT-007's PaymentExpiresAtUtc,
                // ISSUE-PRICING-001's shipping location snapshot columns and ISSUE-PAYMENT-012's
                // TransferNotifiedAtUtc. Temporarily add the nullable columns so the current model
                // can seed legacy rows, then drop them so the real migrations apply cleanly below.
                await db.Database.ExecuteSqlRawAsync("ALTER TABLE \"Orders\" ADD COLUMN \"PaymentExpiresAtUtc\" TEXT NULL;");
                await db.Database.ExecuteSqlRawAsync("ALTER TABLE \"Orders\" ADD COLUMN \"TransferNotifiedAtUtc\" TEXT NULL;");
                await db.Database.ExecuteSqlRawAsync("ALTER TABLE \"Orders\" ADD COLUMN \"ShippingProvince\" TEXT NULL;");
                await db.Database.ExecuteSqlRawAsync("ALTER TABLE \"Orders\" ADD COLUMN \"ShippingDistrict\" TEXT NULL;");
                await db.Database.ExecuteSqlRawAsync("ALTER TABLE \"Orders\" ADD COLUMN \"ShippingZone\" TEXT NULL;");
                await db.Database.ExecuteSqlRawAsync("ALTER TABLE \"Orders\" ADD COLUMN \"ShippingEstimatedDays\" TEXT NULL;");
                await db.Database.ExecuteSqlRawAsync("ALTER TABLE \"Products\" ADD COLUMN \"IsActive\" INTEGER NOT NULL DEFAULT 1;");
                await db.Database.ExecuteSqlRawAsync("ALTER TABLE \"ProductVariants\" ADD COLUMN \"IsActive\" INTEGER NOT NULL DEFAULT 1;");
                await db.Database.ExecuteSqlRawAsync("ALTER TABLE \"OrderItems\" ADD COLUMN \"ProductName\" TEXT NOT NULL DEFAULT '';");
                await db.Database.ExecuteSqlRawAsync("ALTER TABLE \"OrderItems\" ADD COLUMN \"Sku\" TEXT NULL;");
                var (productAId, variantA, productBId, variantB) = await SeedTwoVariantProductsAsync(db);
                variantAId = variantA;

                var order = new Order
                {
                    ShippingName = "Legacy Order",
                    ShippingAddress = "Legacy Address",
                    ShippingPhone = "0901234567",
                    OrderItems = new List<OrderItem>
                    {
                        new() { ProductId = productAId, VariantId = variantAId, VariantInfo = "valid", Quantity = 1, UnitPrice = 1_000_000 },
                        new() { ProductId = productAId, VariantId = 0, VariantInfo = "sentinel", Quantity = 1, UnitPrice = 1_000_000 },
                        new() { ProductId = productAId, VariantId = 999_999, VariantInfo = "dangling-snapshot", Quantity = 1, UnitPrice = 1_000_000 },
                        new() { ProductId = productAId, VariantId = variantB, VariantInfo = "mismatch-snapshot", Quantity = 1, UnitPrice = 1_000_000 }
                    }
                };
                db.Orders.Add(order);

                var po = new PurchaseOrder
                {
                    SupplierName = "Legacy Supplier",
                    CreatedBy = "legacy",
                    TotalQty = 4,
                    TotalCost = 4_000_000,
                    Items = new List<PurchaseOrderItem>
                    {
                        new() { ProductId = productAId, VariantId = variantAId, Quantity = 1, CostPrice = 1_000_000 },
                        new() { ProductId = productAId, VariantId = 0, Quantity = 1, CostPrice = 1_000_000 },
                        new() { ProductId = productAId, VariantId = 999_999, Quantity = 1, CostPrice = 1_000_000 },
                        new() { ProductId = productAId, VariantId = variantB, Quantity = 1, CostPrice = 1_000_000 }
                    }
                };
                db.PurchaseOrders.Add(po);
                await db.SaveChangesAsync();

                validOrderItemId = order.OrderItems.ElementAt(0).Id;
                zeroOrderItemId = order.OrderItems.ElementAt(1).Id;
                danglingOrderItemId = order.OrderItems.ElementAt(2).Id;
                mismatchOrderItemId = order.OrderItems.ElementAt(3).Id;
                validPoItemId = po.Items.ElementAt(0).Id;
                zeroPoItemId = po.Items.ElementAt(1).Id;
                danglingPoItemId = po.Items.ElementAt(2).Id;
                mismatchPoItemId = po.Items.ElementAt(3).Id;

                await db.Database.ExecuteSqlRawAsync("ALTER TABLE \"Orders\" DROP COLUMN \"PaymentExpiresAtUtc\";");
                await db.Database.ExecuteSqlRawAsync("ALTER TABLE \"Orders\" DROP COLUMN \"TransferNotifiedAtUtc\";");
                await db.Database.ExecuteSqlRawAsync("ALTER TABLE \"Orders\" DROP COLUMN \"ShippingProvince\";");
                await db.Database.ExecuteSqlRawAsync("ALTER TABLE \"Orders\" DROP COLUMN \"ShippingDistrict\";");
                await db.Database.ExecuteSqlRawAsync("ALTER TABLE \"Orders\" DROP COLUMN \"ShippingZone\";");
                await db.Database.ExecuteSqlRawAsync("ALTER TABLE \"Orders\" DROP COLUMN \"ShippingEstimatedDays\";");
                await db.Database.ExecuteSqlRawAsync("ALTER TABLE \"Products\" DROP COLUMN \"IsActive\";");
                await db.Database.ExecuteSqlRawAsync("ALTER TABLE \"ProductVariants\" DROP COLUMN \"IsActive\";");
                await db.Database.ExecuteSqlRawAsync("ALTER TABLE \"OrderItems\" DROP COLUMN \"ProductName\";");
                await db.Database.ExecuteSqlRawAsync("ALTER TABLE \"OrderItems\" DROP COLUMN \"Sku\";");
            }

            await using (var db = new AppDbContext(Options(dbPath)))
            {
                await db.Database.MigrateAsync();
                var applied = await db.Database.GetAppliedMigrationsAsync();
                Assert.Contains(PreFixMigration, applied);
            }

            await using (var verify = new AppDbContext(Options(dbPath)))
            {
                Assert.Equal(variantAId, await ReadNullableVariantIdAsync(verify, "OrderItems", validOrderItemId));
                Assert.Null(await ReadNullableVariantIdAsync(verify, "OrderItems", zeroOrderItemId));
                Assert.Null(await ReadNullableVariantIdAsync(verify, "OrderItems", danglingOrderItemId));
                Assert.Null(await ReadNullableVariantIdAsync(verify, "OrderItems", mismatchOrderItemId));

                Assert.Equal(variantAId, await ReadNullableVariantIdAsync(verify, "PurchaseOrderItems", validPoItemId));
                Assert.Null(await ReadNullableVariantIdAsync(verify, "PurchaseOrderItems", zeroPoItemId));
                Assert.Null(await ReadNullableVariantIdAsync(verify, "PurchaseOrderItems", danglingPoItemId));
                Assert.Null(await ReadNullableVariantIdAsync(verify, "PurchaseOrderItems", mismatchPoItemId));

                Assert.Equal("dangling-snapshot",
                    await verify.OrderItems.AsNoTracking().Where(i => i.Id == danglingOrderItemId).Select(i => i.VariantInfo).SingleAsync());
                Assert.Equal("mismatch-snapshot",
                    await verify.OrderItems.AsNoTracking().Where(i => i.Id == mismatchOrderItemId).Select(i => i.VariantInfo).SingleAsync());

                Assert.Equal(0, await ScalarLongAsync(verify,
                    "SELECT COUNT(*) FROM \"OrderItems\" oi WHERE oi.\"VariantId\" IS NOT NULL AND NOT EXISTS " +
                    "(SELECT 1 FROM \"ProductVariants\" v WHERE v.\"Id\" = oi.\"VariantId\" AND v.\"ProductId\" = oi.\"ProductId\");"));
                Assert.Equal(0, await ScalarLongAsync(verify,
                    "SELECT COUNT(*) FROM \"PurchaseOrderItems\" pi WHERE pi.\"VariantId\" IS NOT NULL AND NOT EXISTS " +
                    "(SELECT 1 FROM \"ProductVariants\" v WHERE v.\"Id\" = pi.\"VariantId\" AND v.\"ProductId\" = pi.\"ProductId\");"));

                // Cleanup must not delete business rows.
                Assert.Equal(4, await verify.OrderItems.AsNoTracking().CountAsync());
                Assert.Equal(4, await verify.PurchaseOrderItems.AsNoTracking().CountAsync());
            }
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    // =========================================================================
    // 4b. Down/up migration round-trip with NULL variant references
    // =========================================================================

    [Fact]
    public async Task Migrations_DownToPreFixAndBackUp_WithNullVariantRefs_RoundTripsCleanly()
    {
        var dbPath = NewDbPath();
        try
        {
            int nullOrderItemId, validOrderItemId, nullPoItemId, validPoItemId, variantAId;

            await using (var db = new AppDbContext(Options(dbPath)))
            {
                await db.Database.MigrateAsync();
                var (productAId, variantA, _, _) = await SeedTwoVariantProductsAsync(db);
                variantAId = variantA;

                var order = new Order
                {
                    ShippingName = "Roundtrip", ShippingAddress = "Addr", ShippingPhone = "0901234567",
                    OrderItems = new List<OrderItem>
                    {
                        new() { ProductId = productAId, VariantId = null, Quantity = 1, UnitPrice = 1_000_000 },
                        new() { ProductId = productAId, VariantId = variantAId, Quantity = 1, UnitPrice = 1_000_000 }
                    }
                };
                db.Orders.Add(order);

                var po = new PurchaseOrder
                {
                    SupplierName = "Roundtrip Supplier", CreatedBy = "tester", TotalQty = 2, TotalCost = 2_000_000,
                    Items = new List<PurchaseOrderItem>
                    {
                        new() { ProductId = productAId, VariantId = null, Quantity = 1, CostPrice = 1_000_000 },
                        new() { ProductId = productAId, VariantId = variantAId, Quantity = 1, CostPrice = 1_000_000 }
                    }
                };
                db.PurchaseOrders.Add(po);
                await db.SaveChangesAsync();

                nullOrderItemId = order.OrderItems.First().Id;
                validOrderItemId = order.OrderItems.Last().Id;
                nullPoItemId = po.Items.First().Id;
                validPoItemId = po.Items.Last().Id;
            }

            await using (var db = new AppDbContext(Options(dbPath)))
            {
                var migrator = db.GetService<IMigrator>();
                await migrator.MigrateAsync(PreFixMigration);

                Assert.False(await IsColumnNullableAsync(db, "OrderItems", "VariantId"));
                Assert.False(await IsColumnNullableAsync(db, "PurchaseOrderItems", "VariantId"));
                Assert.Equal<int?>(0, await ReadNullableVariantIdAsync(db, "OrderItems", nullOrderItemId));
                Assert.Equal<int?>(0, await ReadNullableVariantIdAsync(db, "PurchaseOrderItems", nullPoItemId));
                Assert.Equal<int?>(variantAId, await ReadNullableVariantIdAsync(db, "OrderItems", validOrderItemId));
                Assert.Equal<int?>(variantAId, await ReadNullableVariantIdAsync(db, "PurchaseOrderItems", validPoItemId));
                Assert.DoesNotContain(await GetForeignKeysAsync(db, "OrderItems"), fk => fk.Table == "ProductVariants");
                Assert.DoesNotContain(await GetForeignKeysAsync(db, "PurchaseOrderItems"), fk => fk.Table == "ProductVariants");
            }

            await using (var db = new AppDbContext(Options(dbPath)))
            {
                await db.Database.MigrateAsync();

                Assert.True(await IsColumnNullableAsync(db, "OrderItems", "VariantId"));
                Assert.True(await IsColumnNullableAsync(db, "PurchaseOrderItems", "VariantId"));
                Assert.Null(await ReadNullableVariantIdAsync(db, "OrderItems", nullOrderItemId));
                Assert.Null(await ReadNullableVariantIdAsync(db, "PurchaseOrderItems", nullPoItemId));
                Assert.Equal<int?>(variantAId, await ReadNullableVariantIdAsync(db, "OrderItems", validOrderItemId));
                Assert.Equal<int?>(variantAId, await ReadNullableVariantIdAsync(db, "PurchaseOrderItems", validPoItemId));
                Assert.Contains(await GetForeignKeysAsync(db, "OrderItems"), fk =>
                    fk.Table == "ProductVariants" && fk.From == "VariantId" && fk.To == "Id" &&
                    string.Equals(fk.OnDelete, "RESTRICT", StringComparison.OrdinalIgnoreCase));
                Assert.Contains(await GetForeignKeysAsync(db, "PurchaseOrderItems"), fk =>
                    fk.Table == "ProductVariants" && fk.From == "VariantId" && fk.To == "Id" &&
                    string.Equals(fk.OnDelete, "RESTRICT", StringComparison.OrdinalIgnoreCase));
            }
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    // =========================================================================
    // 5. ProductsController.Edit blocks deleting referenced variants
    // =========================================================================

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

    private sealed class NullEmailSender : IEmailSender
    {
        public Task SendEmailAsync(string toEmail, string subject, string htmlBody) => Task.CompletedTask;
    }

    private sealed class CapturingEmailSender : IEmailSender
    {
        public List<(string To, string Subject, string Body)> Sent { get; } = new();
        public Task SendEmailAsync(string toEmail, string subject, string htmlBody)
        {
            Sent.Add((toEmail, subject, htmlBody));
            return Task.CompletedTask;
        }
    }

    private sealed class SimpleUrlHelper : IUrlHelper
    {
        public ActionContext ActionContext { get; }
        public SimpleUrlHelper(ActionContext ctx) => ActionContext = ctx;
        public string? Action(UrlActionContext actionContext) => $"/{actionContext.Action}";
        public string Content(string? contentPath) => contentPath ?? "";
        public bool IsLocalUrl(string? url) => !string.IsNullOrEmpty(url) && url.StartsWith('/');
        public string? Link(string? routeName, object? values) => "/";
        public string? RouteUrl(UrlRouteContext routeContext) => "/";
    }

    private sealed class DisposableEnv : IDisposable
    {
        public SqliteConnection Connection { get; }
        public ServiceProvider Services { get; }
        public AppDbContext Db { get; }

        public DisposableEnv((SqliteConnection Connection, ServiceProvider Services, AppDbContext Db) env)
        {
            Connection = env.Connection;
            Services = env.Services;
            Db = env.Db;
        }

        public void Dispose()
        {
            Db.Dispose();
            Services.Dispose();
            Connection.Dispose();
        }
    }

    private static DisposableEnv CreateEnv()
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<AppDbContext>(o => o.UseSqlite(connection));
        services.AddIdentity<AppUser, IdentityRole>()
            .AddEntityFrameworkStores<AppDbContext>()
            .AddDefaultTokenProviders();
        services.AddHttpContextAccessor();
        var sp = services.BuildServiceProvider();
        var db = sp.GetRequiredService<AppDbContext>();
        db.Database.Migrate();
        return new DisposableEnv((connection, sp, db));
    }

    private static ProductsController CreateProductsController(DisposableEnv env)
    {
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.NameIdentifier, "admin-db007"),
                new Claim(ClaimTypes.Name, "admin-db007@test.vn"),
                new Claim(ClaimTypes.Role, "Admin")
            }, "TestAuth")),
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
        controller.ControllerContext = new ControllerContext { HttpContext = http };
        controller.TempData = new TempDataDictionary(http, new DummyTempDataProvider());
        var actionContext = new ActionContext(http, new RouteData(), new ActionDescriptor());
        controller.Url = new SimpleUrlHelper(actionContext);
        return controller;
    }

    [Fact]
    public async Task ProductEdit_DeletingVariantsReferencedByOrderOrPurchaseOrder_IsBlockedWithValidationError()
    {
        using var env = CreateEnv();
        var product = new Product { Name = "DB007 Edit Guard", Price = 1_000_000, Stock = 0 };
        var orderVariant = new ProductVariant
        {
            Product = product, Color = "OrderRef", OptionName = "Mặc định", PriceType = "fixed",
            Price = 1_000_000, Stock = 0, SKU = "DB007-EDIT-ORDER"
        };
        var poVariant = new ProductVariant
        {
            Product = product, Color = "PoRef", OptionName = "Mặc định", PriceType = "fixed",
            Price = 1_000_000, Stock = 0, SKU = "DB007-EDIT-PO"
        };
        product.Variants.Add(orderVariant);
        product.Variants.Add(poVariant);
        env.Db.Products.Add(product);
        await env.Db.SaveChangesAsync();

        var order = new Order
        {
            ShippingName = "A", ShippingAddress = "B", ShippingPhone = "0901234567",
            OrderItems = new List<OrderItem>
            {
                new() { ProductId = product.Id, VariantId = orderVariant.Id, Quantity = 1, UnitPrice = 1_000_000 }
            }
        };
        env.Db.Orders.Add(order);

        var po = new PurchaseOrder
        {
            SupplierName = "DB007 Supplier",
            CreatedBy = "tester",
            TotalQty = 1,
            TotalCost = 1_000_000,
            Items = new List<PurchaseOrderItem>
            {
                new() { ProductId = product.Id, VariantId = poVariant.Id, Quantity = 1, CostPrice = 1_000_000 }
            }
        };
        env.Db.PurchaseOrders.Add(po);
        await env.Db.SaveChangesAsync();

        int productId = product.Id, orderVariantId = orderVariant.Id, poVariantId = poVariant.Id;
        string stamp = product.ConcurrencyStamp;

        var controller = CreateProductsController(env);
        var edited = new Product
        {
            Id = productId,
            Name = product.Name,
            Price = product.Price,
            Stock = 0,
            ConcurrencyStamp = stamp,
            Variants = new List<ProductVariant>()
        };

        var result = await controller.Edit(productId, edited, null, null);

        Assert.IsType<ViewResult>(result);
        Assert.False(controller.ModelState.IsValid);
        var errors = controller.ModelState.Values.SelectMany(v => v.Errors).Select(e => e.ErrorMessage).ToList();
        Assert.Contains(errors, m => m.Contains("OrderRef", StringComparison.Ordinal));
        Assert.Contains(errors, m => m.Contains("PoRef", StringComparison.Ordinal));

        var verifyDb = env.Services.GetRequiredService<AppDbContext>();
        var remaining = await verifyDb.ProductVariants.AsNoTracking()
            .Where(v => v.Id == orderVariantId || v.Id == poVariantId)
            .Select(v => v.Id)
            .OrderBy(id => id)
            .ToListAsync();
        Assert.Equal(new[] { orderVariantId, poVariantId }.OrderBy(id => id).ToList(), remaining);
    }

    [Fact]
    public async Task ProductEdit_DeletingUnreferencedZeroStockVariant_StillSucceeds()
    {
        using var env = CreateEnv();
        var product = new Product { Name = "DB007 Edit Free", Price = 1_000_000, Stock = 0 };
        var variant = new ProductVariant
        {
            Product = product, Color = "Free", OptionName = "Mặc định", PriceType = "fixed",
            Price = 1_000_000, Stock = 0, SKU = "DB007-EDIT-FREE"
        };
        product.Variants.Add(variant);
        env.Db.Products.Add(product);
        await env.Db.SaveChangesAsync();

        int productId = product.Id, variantId = variant.Id;
        string stamp = product.ConcurrencyStamp;

        var controller = CreateProductsController(env);
        var edited = new Product
        {
            Id = productId,
            Name = product.Name,
            Price = product.Price,
            Stock = 0,
            ConcurrencyStamp = stamp,
            Variants = new List<ProductVariant>()
        };

        var result = await controller.Edit(productId, edited, null, null);

        Assert.IsType<RedirectToActionResult>(result);
        var verifyDb = env.Services.GetRequiredService<AppDbContext>();
        Assert.False(await verifyDb.ProductVariants.AsNoTracking().AnyAsync(v => v.Id == variantId));
    }

    // =========================================================================
    // 6. Null VariantId lifted-comparison regressions (Reorder + confirmation email)
    // =========================================================================

    private static async Task<AppUser> CreateUserAsync(DisposableEnv env, string email)
    {
        var userManager = env.Services.GetRequiredService<UserManager<AppUser>>();
        var user = new AppUser
        {
            UserName = email,
            Email = email,
            FullName = "DB007 Test User",
            EmailConfirmed = true
        };
        var result = await userManager.CreateAsync(user, "Test@123");
        Assert.True(result.Succeeded, string.Join("; ", result.Errors.Select(e => e.Description)));
        return user;
    }

    private static AccountController CreateAccountController(DisposableEnv env, AppUser user)
    {
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.NameIdentifier, user.Id),
                new Claim(ClaimTypes.Name, user.UserName ?? user.Email ?? "user"),
                new Claim(ClaimTypes.Email, user.Email ?? "")
            }, "TestAuth"))
        };
        var accessor = new HttpContextAccessor { HttpContext = http };
        var controller = new AccountController(
            env.Services.GetRequiredService<UserManager<AppUser>>(),
            env.Services.GetRequiredService<SignInManager<AppUser>>(),
            env.Db,
            new DbCartService(accessor, env.Db),
            new StockService(env.Db),
            new NullEmailSender(),
            new ConfigurationBuilder().Build(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<AccountController>.Instance);
        controller.ControllerContext = new ControllerContext { HttpContext = http };
        controller.TempData = new TempDataDictionary(http, new DummyTempDataProvider());
        controller.Url = new SimpleUrlHelper(new ActionContext(http, new RouteData(), new ActionDescriptor()));
        return controller;
    }

    [Fact]
    public async Task Reorder_LegacyDeletedVariantRow_OnVariantProduct_SkipsAndDoesNotPolluteCart()
    {
        using var env = CreateEnv();
        var user = await CreateUserAsync(env, "db007-reorder@test.vn");
        var product = new Product { Name = "DB007 Reorder Headphones", Price = 1_000_000, Stock = 5 };
        var variant = new ProductVariant
        {
            Product = product, Color = "Đen", OptionName = "Mặc định", PriceType = "fixed",
            Price = 1_000_000, Stock = 5, SKU = "DB007-REORDER-VAR"
        };
        product.Variants.Add(variant);
        env.Db.Products.Add(product);
        await env.Db.SaveChangesAsync();

        var order = new Order
        {
            UserId = user.Id,
            ShippingName = "A", ShippingAddress = "B", ShippingPhone = "0901234567",
            OrderItems = new List<OrderItem>
            {
                new()
                {
                    ProductId = product.Id,
                    VariantId = null,
                    VariantInfo = "Đen - Mặc định",
                    Quantity = 1,
                    UnitPrice = 1_000_000
                }
            }
        };
        env.Db.Orders.Add(order);
        await env.Db.SaveChangesAsync();

        var controller = CreateAccountController(env, user);
        var result = await controller.Reorder(order.Id);

        Assert.IsType<RedirectToActionResult>(result);
        Assert.Empty(await env.Db.UserCartItems.AsNoTracking().ToListAsync());
        Assert.Empty(await env.Db.UserCarts.AsNoTracking().ToListAsync());
        Assert.Contains("hết hàng", controller.TempData["Success"] as string ?? string.Empty);
    }

    [Fact]
    public async Task Reorder_LegacyBaseProductRow_OnPlainProduct_StillAddsToCart()
    {
        using var env = CreateEnv();
        var user = await CreateUserAsync(env, "db007-reorder-plain@test.vn");
        var product = new Product { Name = "DB007 Plain Product", Price = 500_000, Stock = 5 };
        env.Db.Products.Add(product);
        await env.Db.SaveChangesAsync();

        var order = new Order
        {
            UserId = user.Id,
            ShippingName = "A", ShippingAddress = "B", ShippingPhone = "0901234567",
            OrderItems = new List<OrderItem>
            {
                new() { ProductId = product.Id, VariantId = null, VariantInfo = null, Quantity = 1, UnitPrice = 500_000 }
            }
        };
        env.Db.Orders.Add(order);
        await env.Db.SaveChangesAsync();

        var controller = CreateAccountController(env, user);
        var result = await controller.Reorder(order.Id);

        Assert.IsType<RedirectToActionResult>(result);
        var cartItem = Assert.Single(await env.Db.UserCartItems.AsNoTracking().ToListAsync());
        Assert.Equal(product.Id, cartItem.ProductId);
        Assert.Null(cartItem.VariantId);
        Assert.Equal(1, cartItem.Quantity);
        Assert.Contains("Đã thêm 1 món", controller.TempData["Success"] as string ?? string.Empty);
    }

    [Fact]
    public async Task OrderConfirmationEmail_BaseProductOrderItemWithNullVariantId_UsesRealProductName()
    {
        var sender = new CapturingEmailSender();
        var controller = new CheckoutController(
            null!, null!, null!, null!, null!, sender, null!,
            null!, Microsoft.Extensions.Logging.Abstractions.NullLogger<CheckoutController>.Instance,
            null!, Microsoft.Extensions.Options.Options.Create(new VietQrOptions()));

        var product = new Product { Id = 501, Name = "DB007 Base Product Name", Price = 1_500_000, Stock = 10 };
        var order = new Order
        {
            Id = 77,
            ShippingName = "A", ShippingAddress = "B", ShippingPhone = "0901234567",
            Total = 3_000_000, DiscountedTotal = 3_000_000,
            OrderItems = new List<OrderItem>
            {
                new() { ProductId = 501, VariantId = null, VariantInfo = null, Quantity = 2, UnitPrice = 1_500_000 }
            }
        };

        var pricedLineType = typeof(CheckoutController).GetNestedType("PricedLine", BindingFlags.NonPublic);
        Assert.NotNull(pricedLineType);
        var ctor = pricedLineType!.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
            .Single(c => c.GetParameters().Length == 5);
        var line = ctor.Invoke(new object?[] { product, 0, null, 2, 1_500_000L });
        var lines = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(pricedLineType))!;
        lines.Add(line);

        var method = typeof(CheckoutController).GetMethod(
            "SendOrderConfirmationEmailAsync", BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(method);
        var task = (Task)method!.Invoke(controller, new object?[] { order, lines, "buyer@example.com" })!;
        await task;

        var email = Assert.Single(sender.Sent);
        Assert.Equal("buyer@example.com", email.To);
        Assert.Contains(product.Name, email.Body);
        Assert.DoesNotContain("<td>SP</td>", email.Body);
    }

    [Fact]
    public async Task OrdersApiDetails_SerializesVariantIdZeroSentinel_ForBaseProductLine_AndRealIdForVariantLine()
    {
        using var env = CreateEnv();
        var user = await CreateUserAsync(env, "db007-api@test.vn");

        var plainProduct = new Product { Name = "DB007 API Plain", Price = 1_000_000, Stock = 5 };
        env.Db.Products.Add(plainProduct);

        var variantProduct = new Product { Name = "DB007 API Variant", Price = 2_000_000, Stock = 3 };
        var variant = new ProductVariant
        {
            Product = variantProduct, Color = "Đen", OptionName = "Mặc định", PriceType = "fixed",
            Price = 2_000_000, Stock = 3, SKU = "DB007-API-VAR"
        };
        variantProduct.Variants.Add(variant);
        env.Db.Products.Add(variantProduct);
        await env.Db.SaveChangesAsync();

        var order = new Order
        {
            UserId = user.Id,
            ShippingName = "A", ShippingAddress = "B", ShippingPhone = "0901234567",
            OrderItems = new List<OrderItem>
            {
                new() { ProductId = plainProduct.Id, VariantId = null, VariantInfo = null, Quantity = 1, UnitPrice = 1_000_000 },
                new() { ProductId = variantProduct.Id, VariantId = variant.Id, VariantInfo = "Đen - Mặc định", Quantity = 1, UnitPrice = 2_000_000 }
            }
        };
        env.Db.Orders.Add(order);
        await env.Db.SaveChangesAsync();

        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.NameIdentifier, user.Id),
                new Claim(ClaimTypes.Name, user.UserName ?? user.Email ?? "user"),
                new Claim("sub", user.Id)
            }, "TestAuth"))
        };
        var api = new OrdersApiController(new OrderRepository(env.Db), env.Db)
        {
            ControllerContext = new ControllerContext { HttpContext = http }
        };

        var result = await api.Details(order.Id);
        var ok = Assert.IsType<OkObjectResult>(result);

        var json = JsonSerializer.Serialize(ok.Value, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        });
        using var doc = JsonDocument.Parse(json);
        var items = doc.RootElement.GetProperty("items").EnumerateArray().ToList();

        var plainItem = items.Single(i => i.GetProperty("productId").GetInt32() == plainProduct.Id);
        Assert.Equal(JsonValueKind.Number, plainItem.GetProperty("variantId").ValueKind);
        Assert.Equal(0, plainItem.GetProperty("variantId").GetInt32());

        var variantItem = items.Single(i => i.GetProperty("productId").GetInt32() == variantProduct.Id);
        Assert.Equal(JsonValueKind.Number, variantItem.GetProperty("variantId").ValueKind);
        Assert.Equal(variant.Id, variantItem.GetProperty("variantId").GetInt32());
    }
}

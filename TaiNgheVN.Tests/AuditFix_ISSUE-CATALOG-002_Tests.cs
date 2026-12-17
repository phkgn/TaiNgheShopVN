using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Infrastructure.Repositories;
using AdminProductsController = TaiNgheVN.Web.Areas.Admin.Controllers.ProductsController;

namespace TaiNgheVN.Tests;

public class AuditFix_ISSUE_CATALOG_002_Tests
{
    private static (SqliteConnection Connection, AppDbContext Db) CreateSqliteDb()
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(connection)
            .Options;
        var db = new AppDbContext(options);
        db.Database.EnsureCreated();
        return (connection, db);
    }

    private static async Task<Product> AddProductAsync(
        AppDbContext db,
        string name,
        long price,
        long? salePrice,
        DateTime? saleEndDate,
        params ProductVariant[] variants)
    {
        var product = new Product
        {
            Name = name,
            Price = price,
            SalePrice = salePrice,
            SaleEndDate = saleEndDate,
            Stock = variants.Sum(v => v.Stock)
        };
        foreach (var variant in variants)
        {
            variant.Product = product;
            variant.SKU = name + "-" + variant.SKU;
            product.Variants.Add(variant);
        }
        db.Products.Add(product);
        await db.SaveChangesAsync();
        return product;
    }

    private static async Task<List<int>> GetAdminSaleIdsAsync(AppDbContext db)
    {
        var controller = new AdminProductsController(db);
        var result = Assert.IsType<ViewResult>(await controller.Index(q: null, categoryId: null, filter: "sale", page: 1));
        var items = Assert.IsAssignableFrom<IEnumerable<Product>>(result.Model);
        return items.Select(p => p.Id).OrderBy(id => id).ToList();
    }

    private static async Task<List<int>> GetStorefrontSaleIdsAsync(AppDbContext db)
    {
        var repo = new ProductRepository(db);
        var items = await repo.SearchAsync(null, null, null, null, null, "sale", 1, 500);
        return items.Select(p => p.Id).OrderBy(id => id).ToList();
    }

    [Fact]
    public async Task AdminSaleFilter_MatchesStorefrontSaleFilter_ForFixedOnlyProduct()
    {
        var (connection, db) = CreateSqliteDb();
        await using var _ = db;
        using var __ = connection;

        var fixedOnly = await AddProductAsync(
            db, "AF-002 Fixed Only", 10_390_000, 9_990_000, DateTime.UtcNow.AddDays(30),
            new ProductVariant { Color = "Đen", OptionName = "Mặc định", PriceType = "fixed", Price = 10_390_000, Stock = 5, SKU = "FIX" });
        var baseVariant = await AddProductAsync(
            db, "AF-002 Base Variant", 6_590_000, 4_990_000, DateTime.UtcNow.AddDays(30),
            new ProductVariant { Color = "Đen", OptionName = "Mặc định", PriceType = "base", Stock = 5, SKU = "BASE" });
        var noVariant = await AddProductAsync(
            db, "AF-002 No Variant", 1_000_000, 900_000, DateTime.UtcNow.AddDays(30));

        var adminIds = await GetAdminSaleIdsAsync(db);
        var storefrontIds = await GetStorefrontSaleIdsAsync(db);

        Assert.Equal(storefrontIds, adminIds);
        Assert.DoesNotContain(fixedOnly.Id, adminIds);
        Assert.Contains(baseVariant.Id, adminIds);
        Assert.Contains(noVariant.Id, adminIds);
    }

    [Fact]
    public async Task SaleFilters_AgreeOnBoundaries_AcrossEntityRepositoryAndAdmin()
    {
        var (connection, db) = CreateSqliteDb();
        await using var _ = db;
        using var __ = connection;

        var active = DateTime.UtcNow.AddDays(30);
        var expired = DateTime.UtcNow.AddMinutes(-1);

        var fixedOnly = await AddProductAsync(
            db, "AF-002 B Fixed", 10_390_000, 9_990_000, active,
            new ProductVariant { Color = "Đen", OptionName = "M", PriceType = "fixed", Price = 10_390_000, Stock = 5, SKU = "F" });
        var fixedExpired = await AddProductAsync(
            db, "AF-002 B Fixed Expired", 10_390_000, 9_990_000, expired,
            new ProductVariant { Color = "Đen", OptionName = "M", PriceType = "fixed", Price = 10_390_000, Stock = 5, SKU = "FE" });
        var baseActive = await AddProductAsync(
            db, "AF-002 B Base", 5_000_000, 4_000_000, active,
            new ProductVariant { Color = "Đen", OptionName = "M", PriceType = "base", Stock = 5, SKU = "B" });
        var extraActive = await AddProductAsync(
            db, "AF-002 B Extra", 5_000_000, 4_000_000, active,
            new ProductVariant { Color = "Đen", OptionName = "M", PriceType = "extra", ExtraPrice = 200_000, Stock = 5, SKU = "E" });
        var mixedActive = await AddProductAsync(
            db, "AF-002 B Mixed", 5_000_000, 4_000_000, active,
            new ProductVariant { Color = "Đen", OptionName = "M", PriceType = "fixed", Price = 5_000_000, Stock = 5, SKU = "M1" },
            new ProductVariant { Color = "Bạc", OptionName = "M", PriceType = "base", Stock = 5, SKU = "M2" });
        var noVariantActive = await AddProductAsync(
            db, "AF-002 B No Variant", 1_000_000, 900_000, active);
        var noVariantExpired = await AddProductAsync(
            db, "AF-002 B No Variant Expired", 1_000_000, 900_000, expired);
        var saleEqualsPrice = await AddProductAsync(
            db, "AF-002 B Sale=Price", 1_000_000, 1_000_000, active,
            new ProductVariant { Color = "Đen", OptionName = "M", PriceType = "base", Stock = 5, SKU = "EQ" });
        var saleAbovePrice = await AddProductAsync(
            db, "AF-002 B Sale>Price", 1_000_000, 1_200_000, active,
            new ProductVariant { Color = "Đen", OptionName = "M", PriceType = "base", Stock = 5, SKU = "GT" });

        var adminIds = await GetAdminSaleIdsAsync(db);
        var storefrontIds = await GetStorefrontSaleIdsAsync(db);
        var repoCount = await new ProductRepository(db).CountAsync(null, null, null, null, null, "sale");

        var expected = new[] { baseActive.Id, extraActive.Id, mixedActive.Id, noVariantActive.Id }
            .OrderBy(id => id)
            .ToList();
        var tracked = new HashSet<int>
        {
            fixedOnly.Id, fixedExpired.Id, baseActive.Id, extraActive.Id, mixedActive.Id,
            noVariantActive.Id, noVariantExpired.Id, saleEqualsPrice.Id, saleAbovePrice.Id
        };

        Assert.Equal(expected, adminIds.Where(tracked.Contains).ToList());
        Assert.Equal(expected, storefrontIds.Where(tracked.Contains).ToList());
        Assert.Equal(adminIds, storefrontIds);
        Assert.Equal(storefrontIds.Count, repoCount);
    }

    [Fact]
    public void SeedCatalog_SaleProductsMapToBaseVariantsAndApplySale()
    {
        var saleItems = ExtendedCatalogSeed.Catalog
            .Where(item => item.Product.SalePrice.HasValue)
            .ToList();
        Assert.NotEmpty(saleItems);

        foreach (var item in saleItems)
        {
            var product = item.Product;
            Assert.True(product.SalePrice < product.Price, $"{product.Name}: SalePrice phải nhỏ hơn Price");
            product.SaleEndDate = null; // kiểm tra tính sale không phụ thuộc đồng hồ hệ thống

            foreach (var seedVariant in item.Variants)
            {
                Assert.Null(seedVariant.Price);
                var variant = ExtendedCatalogSeed.CreateVariant(product, seedVariant, seedVariant.Sku);
                product.Variants.Add(variant);
                Assert.Equal("base", variant.PriceType);
            }

            Assert.True(product.DisplayIsOnSale, $"{product.Name}: sale phải thực sự áp dụng cho variant");
            Assert.Equal(product.SalePrice.Value, product.DisplayPrice);
        }
    }

    [Fact]
    public void SeedVariant_WithExplicitPrice_StaysFixed()
    {
        var product = new Product { Id = 1, Price = 5_000_000, SalePrice = 4_000_000 };
        var seedVariant = new ExtendedCatalogSeed.SeedVariant("Đen", "Bản đặc biệt", 6_000_000, 3, "SKU-FIX");

        var variant = ExtendedCatalogSeed.CreateVariant(product, seedVariant, "SKU-FIX");

        Assert.Equal("fixed", variant.PriceType);
        Assert.Equal(6_000_000, variant.Price);
        Assert.Equal(3, variant.Stock);
        Assert.Equal(1, variant.ProductId);
    }

    [Fact]
    public void LegacyFixedSeedVariants_AreDetectedOnlyForExactSeedFingerprint()
    {
        var legacyProduct = new Product { Price = 10_390_000, SalePrice = 9_990_000 };
        var legacyVariants = new[]
        {
            new ProductVariant { PriceType = "fixed", Price = 10_390_000 },
            new ProductVariant { PriceType = "fixed", Price = 10_390_000 }
        };
        Assert.True(ExtendedCatalogSeed.HasLegacyFixedSaleVariants(legacyProduct, legacyVariants));

        // Admin đã tùy chỉnh giá riêng khác giá gốc → không đụng tới.
        var customizedPrice = new[]
        {
            new ProductVariant { PriceType = "fixed", Price = 10_390_000 },
            new ProductVariant { PriceType = "fixed", Price = 10_490_000 }
        };
        Assert.False(ExtendedCatalogSeed.HasLegacyFixedSaleVariants(legacyProduct, customizedPrice));

        // Đã có variant base/extra → không phải dữ liệu seed cũ.
        var hasBase = new[]
        {
            new ProductVariant { PriceType = "fixed", Price = 10_390_000 },
            new ProductVariant { PriceType = "base", Price = 10_390_000 }
        };
        Assert.False(ExtendedCatalogSeed.HasLegacyFixedSaleVariants(legacyProduct, hasBase));

        // Không có nhu cầu sale / không có variant.
        var noSale = new Product { Price = 10_390_000, SalePrice = 10_390_000 };
        Assert.False(ExtendedCatalogSeed.HasLegacyFixedSaleVariants(noSale, legacyVariants));
        Assert.False(ExtendedCatalogSeed.HasLegacyFixedSaleVariants(new Product { Price = 10_390_000, SalePrice = 9_990_000 }, Array.Empty<ProductVariant>()));
    }

    [Fact]
    public void Product_IsSaleApplicable_MatchesDisplayIsOnSale()
    {
        var cases = new[]
        {
            new Product { Price = 1_000_000, SalePrice = 900_000 },
            new Product
            {
                Price = 1_000_000, SalePrice = 900_000,
                Variants = new List<ProductVariant> { new() { PriceType = "fixed", Price = 1_000_000 } }
            },
            new Product
            {
                Price = 1_000_000, SalePrice = 900_000,
                Variants = new List<ProductVariant> { new() { PriceType = "base" } }
            },
            new Product
            {
                Price = 1_000_000, SalePrice = 900_000,
                Variants = new List<ProductVariant> { new() { PriceType = "extra", ExtraPrice = 100_000 } }
            }
        };

        Assert.All(cases, p => Assert.Equal(p.IsSaleApplicable, p.DisplayIsOnSale));
        Assert.All(cases.Take(1), p => Assert.True(p.IsSaleApplicable));
        Assert.False(cases[1].IsSaleApplicable);
        Assert.True(cases[2].IsSaleApplicable);
        Assert.True(cases[3].IsSaleApplicable);
    }
}

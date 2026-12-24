using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Web.Services.ProductImport;
using C = TaiNgheVN.Web.Services.ProductImport.ProductImportColumns;

namespace TaiNgheVN.Tests.ProductImport;

public class ProductImportValidatorTests
{
    private sealed class DbEnv : IAsyncDisposable
    {
        public required SqliteConnection Connection { get; init; }
        public required AppDbContext Db { get; init; }
        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
            await Connection.DisposeAsync();
        }
    }

    private static async Task<DbEnv> CreateDbAsync()
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options;
        var db = new AppDbContext(options);
        await db.Database.EnsureCreatedAsync();
        await db.Database.ExecuteSqlRawAsync(
            "DELETE FROM ProductImages; DELETE FROM ProductVariants; DELETE FROM Products; DELETE FROM Categories;");
        return new DbEnv { Connection = connection, Db = db };
    }

    private static ParsedImportRow Row(int rowNumber, params (string Column, string Value)[] cells) => new()
    {
        RowNumber = rowNumber,
        Cells = cells.ToDictionary(x => x.Column, x => x.Value, StringComparer.OrdinalIgnoreCase)
    };

    private static (string, string)[] NewProductCells(string sku = "TANCHJIM-ORIGIN-35", string option = "3.5mm", string price = "4990000", string stock = "10")
    {
        return new[]
        {
            (C.Sku, sku), (C.ProductName, "Tai nghe Tanchjim Origin"), (C.Brand, "Tanchjim"),
            (C.CategoryName, "IEM Có dây"), (C.Description, "<p>Âm cân bằng</p>"),
            (C.TechSpecs, "Trở kháng: 32 Ohm; Độ nhạy: 105 dB"), (C.ProductPrice, "4990000"),
            (C.Color, "Bạc"), (C.OptionName, option), (C.PriceType, "fixed"),
            (C.Price, price), (C.ExtraPrice, ""), (C.Stock, stock)
        };
    }

    private static async Task<Category> AddCategoryAsync(AppDbContext db, string name = "IEM Có dây")
    {
        var c = new Category { Name = name, Description = "Test", SortOrder = 1 };
        db.Categories.Add(c);
        await db.SaveChangesAsync();
        return c;
    }

    private static async Task<Product> AddProductAsync(AppDbContext db, string name, string? brand, Category? category, long price, params ProductVariant[] variants)
    {
        var p = new Product
        {
            Name = name, Brand = brand, CategoryId = category?.Id, Price = price,
            Description = "<p>Existing</p>", TechSpecsJson = "{\"Trở kháng\":\"32 Ohm\"}",
            ImageUrl = "/user-uploads/products/old.jpg"
        };
        db.Products.Add(p);
        await db.SaveChangesAsync();
        foreach (var v in variants)
        {
            v.ProductId = p.Id;
            db.ProductVariants.Add(v);
        }
        await db.SaveChangesAsync();
        return p;
    }

    [Fact]
    public async Task New_product_two_variants_are_valid_and_grouped()
    {
        await using var env = await CreateDbAsync();
        await AddCategoryAsync(env.Db);
        var catalog = await ProductImportCatalog.LoadAsync(env.Db);
        var rows = new[]
        {
            Row(2, NewProductCells()),
            Row(3, NewProductCells("TANCHJIM-ORIGIN-44", "4.4mm", "5190000"))
        };

        var result = ProductImportValidator.Validate(rows, catalog, isAdmin: true);

        Assert.All(result.Rows, r => Assert.True(r.IsValid, string.Join("; ", r.Errors)));
        Assert.All(result.Rows, r => Assert.Equal(ImportRowAction.CreateProduct, r.Action));
        Assert.Single(result.NewProducts);
        Assert.Equal(4990000, result.NewProducts.Values.Single().Price);
        Assert.Equal(4990000, result.Rows[0].EffectivePrice);
        Assert.Equal(5190000, result.Rows[1].EffectivePrice);
    }

    [Fact]
    public async Task Missing_required_fields_for_new_product_are_errors()
    {
        await using var env = await CreateDbAsync();
        await AddCategoryAsync(env.Db);
        var catalog = await ProductImportCatalog.LoadAsync(env.Db);
        var row = Row(2, (C.Sku, "SKU-NEW"));

        var result = ProductImportValidator.Validate(new[] { row }, catalog, isAdmin: true);

        var plan = Assert.Single(result.Rows);
        Assert.False(plan.IsValid);
        Assert.Contains(plan.Errors, e => e.Contains("Tên sản phẩm", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(plan.Errors, e => e.Contains("product_price", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(plan.Errors, e => e.Contains("màu", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(plan.Errors, e => e.Contains("tùy chọn", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(plan.Errors, e => e.Contains("giá", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Duplicate_sku_in_file_marks_second_row_error_case_insensitively()
    {
        await using var env = await CreateDbAsync();
        await AddCategoryAsync(env.Db);
        var catalog = await ProductImportCatalog.LoadAsync(env.Db);
        var rows = new[]
        {
            Row(2, NewProductCells("SKU-DUP")),
            Row(3, NewProductCells("sku-dup", "4.4mm"))
        };

        var result = ProductImportValidator.Validate(rows, catalog, isAdmin: true);

        Assert.True(result.Rows[0].IsValid);
        Assert.False(result.Rows[1].IsValid);
        Assert.Contains(result.Rows[1].Errors, e => e.Contains("trùng", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Existing_variant_update_accepts_price_formats_and_stock_only_for_admin()
    {
        await using var env = await CreateDbAsync();
        var cat = await AddCategoryAsync(env.Db);
        var product = await AddProductAsync(env.Db, "Sony Test", "Sony", cat, 8490000,
            new ProductVariant { SKU = "SONY-XM5-BLK", Color = "Đen", OptionName = "Mặc định", PriceType = "fixed", Price = 8490000, Stock = 2 });
        var catalog = await ProductImportCatalog.LoadAsync(env.Db);
        var row = Row(2, (C.Sku, "sony-xm5-blk"), (C.Price, "8.990.000"), (C.Stock, "5"));

        var admin = ProductImportValidator.Validate(new[] { row }, catalog, isAdmin: true);
        var adminPlan = Assert.Single(admin.Rows);
        Assert.True(adminPlan.IsValid, string.Join("; ", adminPlan.Errors));
        Assert.Equal(ImportRowAction.UpdateVariant, adminPlan.Action);
        Assert.Equal(product.Id, adminPlan.ExistingProductId);
        Assert.Equal(8990000, adminPlan.Price);
        Assert.Equal(5, adminPlan.Stock);
        Assert.True(adminPlan.StockChanged);

        var manager = ProductImportValidator.Validate(new[] { row }, catalog, isAdmin: false);
        var managerPlan = Assert.Single(manager.Rows);
        Assert.False(managerPlan.IsValid);
        Assert.Contains(managerPlan.Errors, e => e.Contains("Chỉ Admin được điều chỉnh tồn kho", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Non_admin_can_update_non_stock_fields_when_stock_unchanged()
    {
        await using var env = await CreateDbAsync();
        var cat = await AddCategoryAsync(env.Db);
        await AddProductAsync(env.Db, "Sony Test", "Sony", cat, 8490000,
            new ProductVariant { SKU = "SONY-XM5-BLK", Color = "Đen", OptionName = "Mặc định", PriceType = "fixed", Price = 8490000, Stock = 2 });
        var catalog = await ProductImportCatalog.LoadAsync(env.Db);
        var row = Row(2, (C.Sku, "SONY-XM5-BLK"), (C.Price, "8,490,000"), (C.Stock, "2"));

        var result = ProductImportValidator.Validate(new[] { row }, catalog, isAdmin: false);

        Assert.True(Assert.Single(result.Rows).IsValid);
    }

    [Fact]
    public async Task Existing_product_metadata_mismatch_is_row_error()
    {
        await using var env = await CreateDbAsync();
        var cat = await AddCategoryAsync(env.Db);
        var product = await AddProductAsync(env.Db, "Sony Test", "Sony", cat, 8490000,
            new ProductVariant { SKU = "SONY-XM5-BLK", Color = "Đen", OptionName = "Mặc định", PriceType = "fixed", Price = 8490000, Stock = 2 });
        var catalog = await ProductImportCatalog.LoadAsync(env.Db);
        var cells = NewProductCells("SONY-XM5-BLK");
        cells = cells.Select(c => c.Item1 switch
        {
            C.ProductName => (C.ProductName, "Sai tên sản phẩm"),
            C.Brand => (C.Brand, "JBL"),
            _ => c
        }).ToArray();

        var result = ProductImportValidator.Validate(new[] { Row(2, cells) }, catalog, isAdmin: true);

        var plan = Assert.Single(result.Rows);
        Assert.False(plan.IsValid);
        Assert.Contains(plan.Errors, e => e.Contains("tên sản phẩm", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(plan.Errors, e => e.Contains("Thương hiệu", StringComparison.OrdinalIgnoreCase));
        Assert.NotEqual(0, product.Id);
    }

    [Fact]
    public async Task Ambiguous_product_name_and_sku_in_db_are_errors()
    {
        await using var env = await CreateDbAsync();
        var cat = await AddCategoryAsync(env.Db);
        await AddProductAsync(env.Db, "Trùng Tên", "A", cat, 1000,
            new ProductVariant { SKU = "ABC-1", Color = "Đen", OptionName = "X", PriceType = "fixed", Price = 1000, Stock = 1 });
        await AddProductAsync(env.Db, "Trùng Tên", "B", cat, 2000,
            new ProductVariant { SKU = "ABC-2", Color = "Đen", OptionName = "X", PriceType = "fixed", Price = 2000, Stock = 1 });
        var productC = await AddProductAsync(env.Db, "Khác Tên", "C", cat, 3000,
            new ProductVariant { SKU = "Case-SKU", Color = "Đen", OptionName = "X", PriceType = "fixed", Price = 3000, Stock = 1 });
        var catalog = await ProductImportCatalog.LoadAsync(env.Db);
        // Simulate legacy case-colliding SKU in memory (DB now enforces NOCASE uniqueness on ProductVariants.SKU).
        catalog.VariantsBySku["Case-SKU"].Add((productC, new ProductVariant
        {
            Id = 99999,
            ProductId = productC.Id,
            SKU = "case-sku",
            Color = "Trắng",
            OptionName = "X",
            PriceType = "fixed",
            Price = 3000,
            Stock = 1
        }));

        var rows = new[]
        {
            Row(2, (C.Sku, "NEW-1"), (C.ProductName, "Trùng Tên"), (C.ProductPrice, "1000"), (C.Color, "Đen"), (C.OptionName, "X"), (C.Price, "1000")),
            Row(3, (C.Sku, "Case-sku"), (C.Stock, "1"))
        };
        var result = ProductImportValidator.Validate(rows, catalog, isAdmin: true);

        Assert.False(result.Rows[0].IsValid);
        Assert.Contains(result.Rows[0].Errors, e => e.Contains("nhiều sản phẩm", StringComparison.OrdinalIgnoreCase));
        Assert.False(result.Rows[1].IsValid);
        Assert.Contains(result.Rows[1].Errors, e => e.Contains("nhiều biến thể", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Price_types_base_and_extra_follow_effective_price_rules()
    {
        await using var env = await CreateDbAsync();
        await AddCategoryAsync(env.Db);
        var catalog = await ProductImportCatalog.LoadAsync(env.Db);

        var baseCells = NewProductCells("BASE-1", "3.5mm", "");
        baseCells = baseCells.Select(c => c.Item1 switch
        {
            C.PriceType => (C.PriceType, "base"),
            _ => c
        }).ToArray();
        var extraCells = NewProductCells("EXTRA-1", "4.4mm", "");
        extraCells = extraCells.Select(c => c.Item1 switch
        {
            C.PriceType => (C.PriceType, "extra"),
            C.ExtraPrice => (C.ExtraPrice, "200000"),
            _ => c
        }).ToArray();
        var invalidBaseWithPrice = NewProductCells("BASE-2", "3.5mm", "4990000");
        invalidBaseWithPrice = invalidBaseWithPrice.Select(c => c.Item1 switch
        {
            C.PriceType => (C.PriceType, "base"),
            _ => c
        }).ToArray();

        var result = ProductImportValidator.Validate(
            new[] { Row(2, baseCells), Row(3, extraCells), Row(4, invalidBaseWithPrice) },
            catalog, isAdmin: true);

        Assert.True(result.Rows[0].IsValid, string.Join("; ", result.Rows[0].Errors));
        Assert.Equal(4990000, result.Rows[0].EffectivePrice);
        Assert.True(result.Rows[1].IsValid, string.Join("; ", result.Rows[1].Errors));
        Assert.Equal(5190000, result.Rows[1].EffectivePrice);
        Assert.False(result.Rows[2].IsValid);
        Assert.Contains(result.Rows[2].Errors, e => e.Contains("price", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task New_product_group_conflicting_brand_marks_conflicting_row_error()
    {
        await using var env = await CreateDbAsync();
        await AddCategoryAsync(env.Db);
        var catalog = await ProductImportCatalog.LoadAsync(env.Db);
        var second = NewProductCells("TANCHJIM-ORIGIN-44", "4.4mm");
        second = second.Select(c => c.Item1 == C.Brand ? (C.Brand, "Khác") : c).ToArray();

        var result = ProductImportValidator.Validate(
            new[] { Row(2, NewProductCells()), Row(3, second) }, catalog, isAdmin: true);

        Assert.True(result.Rows[0].IsValid);
        Assert.False(result.Rows[1].IsValid);
        Assert.Contains(result.Rows[1].Errors, e => e.Contains("Thương hiệu", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Existing_product_matches_normalized_vietnamese_name_and_new_variant_is_valid()
    {
        await using var env = await CreateDbAsync();
        var cat = await AddCategoryAsync(env.Db);
        var decomposedName = "Tai nghe Việt".Normalize(NormalizationForm.FormD);
        var product = await AddProductAsync(env.Db, decomposedName, "Sony", cat, 2000000,
            new ProductVariant { SKU = "OLD-1", Color = "Đen", OptionName = "Mặc định", PriceType = "fixed", Price = 2000000, Stock = 1 });
        var catalog = await ProductImportCatalog.LoadAsync(env.Db);
        var row = Row(2, (C.Sku, "NEW-2"), (C.ProductName, "Tai nghe Việt".Normalize(NormalizationForm.FormC)),
            (C.Brand, "Sony"), (C.CategoryName, "IEM Có dây"), (C.Color, "Trắng"), (C.OptionName, "Mặc định"), (C.Price, "2100000"), (C.Stock, "0"));

        var result = ProductImportValidator.Validate(new[] { row }, catalog, isAdmin: true);

        var plan = Assert.Single(result.Rows);
        Assert.True(plan.IsValid, string.Join("; ", plan.Errors));
        Assert.Equal(ImportRowAction.CreateVariant, plan.Action);
        Assert.Equal(product.Id, plan.ExistingProductId);
        Assert.Empty(result.NewProducts);
    }

    [Fact]
    public async Task Fingerprint_changes_when_product_stock_changes()
    {
        await using var env = await CreateDbAsync();
        var cat = await AddCategoryAsync(env.Db);
        var product = await AddProductAsync(env.Db, "Fingerprint Test", "Sony", cat, 1000,
            new ProductVariant { SKU = "FP-1", Color = "Đen", OptionName = "X", PriceType = "fixed", Price = 1000, Stock = 1 });

        var first = await ProductImportCatalog.LoadAsync(env.Db);
        var variant = await env.Db.ProductVariants.SingleAsync(v => v.SKU == "FP-1");
        variant.Stock = 99;
        await env.Db.SaveChangesAsync();
        var second = await ProductImportCatalog.LoadAsync(env.Db);

        Assert.NotEqual(first.Fingerprint, second.Fingerprint);
        Assert.Equal(product.Id, variant.ProductId);
    }
}

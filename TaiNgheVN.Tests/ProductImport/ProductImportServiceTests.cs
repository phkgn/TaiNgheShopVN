using System.IO.Compression;
using System.Text;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.FileProviders;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Core.Interfaces;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Infrastructure.Services;
using TaiNgheVN.Web.Services;
using TaiNgheVN.Web.Services.ProductImport;
using C = TaiNgheVN.Web.Services.ProductImport.ProductImportColumns;

namespace TaiNgheVN.Tests.ProductImport;

public class ProductImportServiceTests
{
    private static readonly byte[] JpegBytes = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0x00, 0x01];
    private static readonly byte[] PngBytes = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x00];

    private const string Header =
        "sku,product_name,brand,category_name,description,tech_specs,product_price,color,option_name,price_type,price,extra_price,stock";

    private sealed class StubWebHostEnvironment : IWebHostEnvironment
    {
        public StubWebHostEnvironment(string webRootPath) => WebRootPath = webRootPath;
        public string ApplicationName { get; set; } = "TaiNgheVN.Tests";
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; }
        public string EnvironmentName { get; set; } = "Development";
        public string ContentRootPath { get; set; } = string.Empty;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class TestEnv : IAsyncDisposable
    {
        public required SqliteConnection Connection { get; init; }
        public required AppDbContext Db { get; init; }
        public required string WebRoot { get; init; }
        public required string PreviewRoot { get; init; }
        public required LocalFileStorageService Storage { get; init; }
        public required ProductImportPreviewStore Store { get; init; }
        public required ProductImportService Service { get; init; }

        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
            await Connection.DisposeAsync();
            foreach (var dir in new[] { WebRoot, PreviewRoot })
            {
                try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { /* best effort */ }
            }
        }
    }

    private static async Task<TestEnv> CreateEnvAsync()
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        await db.Database.ExecuteSqlRawAsync(
            "DELETE FROM ProductImages; DELETE FROM StockLogs; DELETE FROM AuditLogs; DELETE FROM ProductVariants; DELETE FROM Products; DELETE FROM Categories;");

        var webRoot = Path.Combine(Path.GetTempPath(), "tainghevn-import-web-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(webRoot, "user-uploads", "products"));
        var previewRoot = Path.Combine(Path.GetTempPath(), "tainghevn-import-preview-" + Guid.NewGuid().ToString("N"));
        var storage = new LocalFileStorageService(new StubWebHostEnvironment(webRoot));
        var store = new ProductImportPreviewStore(previewRoot);
        var accessor = new HttpContextAccessor();
        var stock = new StockService(db);
        var audit = new AuditLogger(db, accessor);
        var service = new ProductImportService(db, storage, stock, audit, store, accessor, null);
        return new TestEnv
        {
            Connection = connection, Db = db, WebRoot = webRoot, PreviewRoot = previewRoot,
            Storage = storage, Store = store, Service = service
        };
    }

    private static IFormFile UploadFile(string name, byte[] bytes)
        => new FormFile(new MemoryStream(bytes), 0, bytes.Length, "file", name);

    private static IFormFile Csv(string content)
    {
        var text = content.StartsWith('\uFEFF') ? content[1..] : content;
        return UploadFile("data.csv", Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(text)).ToArray());
    }

    private static string CsvLine(params string[] cells)
        => string.Join(",", cells.Select(ProductImportFileCodec.EscapeCsvCell));

    private static byte[] Zip(params (string Name, byte[] Bytes)[] entries)
    {
        using var ms = new MemoryStream();
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, true))
        {
            foreach (var (name, bytes) in entries)
            {
                var entry = archive.CreateEntry(name);
                using var stream = entry.Open();
                stream.Write(bytes);
            }
        }
        return ms.ToArray();
    }

    private static string FullPath(TestEnv env, string url)
        => Path.Combine(env.WebRoot, url.TrimStart('/').Replace('/', Path.DirectorySeparatorChar));

    private static async Task<Category> AddCategoryAsync(TestEnv env, string name = "IEM Test")
    {
        var cat = new Category { Name = name, Description = "Test", SortOrder = 1 };
        env.Db.Categories.Add(cat);
        await env.Db.SaveChangesAsync();
        return cat;
    }

    private static async Task<Product> AddProductWithVariantAsync(
        TestEnv env, Category cat, string productName, string sku, long price = 1000, int stock = 1, string? imageUrl = null,
        string brand = "Brand", string description = "<p>Existing</p>", string techSpecsJson = "{\"Trở kháng\":\"32 Ohm\"}")
    {
        var product = new Product
        {
            Name = productName, Brand = brand, CategoryId = cat.Id, Price = price,
            Description = description, TechSpecsJson = techSpecsJson, ImageUrl = imageUrl, Stock = stock
        };
        env.Db.Products.Add(product);
        await env.Db.SaveChangesAsync();
        env.Db.ProductVariants.Add(new ProductVariant
        {
            ProductId = product.Id, SKU = sku, Color = "Đen", OptionName = "Mặc định",
            PriceType = "fixed", Price = price, Stock = stock
        });
        await env.Db.SaveChangesAsync();
        return product;
    }

    [Fact]
    public async Task Confirm_new_product_creates_variants_images_stock_logs_and_audit()
    {
        await using var env = await CreateEnvAsync();
        var cat = await AddCategoryAsync(env);
        var csv = Header + "\n" +
            CsvLine("NEW-A", "Tai nghe Test", "Tanchjim", "IEM Test", "Mô tả", "Trở kháng: 32 Ohm", "4990000", "Bạc", "3.5mm", "fixed", "4990000", "", "2") + "\n" +
            CsvLine("NEW-B", "Tai nghe Test", "Tanchjim", "IEM Test", "Mô tả", "Trở kháng: 32 Ohm", "4990000", "Bạc", "4.4mm", "fixed", "5190000", "", "3") + "\n";
        var zip = Zip(("NEW-A.jpg", JpegBytes), ("NEW-A_gallery_1.jpg", JpegBytes), ("NEW-B.png", PngBytes));

        var created = await env.Service.CreatePreviewAsync(Csv(csv), UploadFile("images.zip", zip), null, "admin-1", true);
        Assert.True(created.Ok, created.Error);
        var preview = await env.Service.GetPreviewAsync(created.Token!, "admin-1", true);
        Assert.NotNull(preview);
        Assert.Equal(2, preview!.CreateCount);
        Assert.Equal(0, preview.ErrorCount);
        Assert.Empty(preview.Warnings);
        Assert.Equal("NEW-A.jpg", preview.Rows[0].MainImageName);

        var result = await env.Service.ConfirmAsync(created.Token!, "admin-1", true, "admin@test");
        Assert.True(result.Ok, result.Error);
        Assert.Equal(2, result.CreatedRows);
        Assert.Equal(0, result.UpdatedRows);
        Assert.NotNull(result.ResultCsv);

        var product = await env.Db.Products.Include(p => p.Variants).Include(p => p.Images).SingleAsync(p => p.Name == "Tai nghe Test");
        Assert.Equal(4990000, product.Price);
        Assert.Equal(cat.Id, product.CategoryId);
        Assert.Equal("Mô tả", product.Description);
        var specs = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(product.TechSpecsJson!);
        Assert.Equal("32 Ohm", specs!["Trở kháng"]);
        Assert.Equal(5, product.Stock);
        Assert.Equal(2, product.Variants.Count);
        Assert.Equal(2, product.Variants.Single(v => v.SKU == "NEW-A").Stock);
        Assert.Equal(3, product.Variants.Single(v => v.SKU == "NEW-B").Stock);
        Assert.StartsWith("/user-uploads/products/", product.ImageUrl);
        Assert.True(File.Exists(FullPath(env, product.ImageUrl!)));
        Assert.Equal(2, product.Images.Count);
        Assert.All(product.Images, i => Assert.True(File.Exists(FullPath(env, i.ImageUrl))));

        var logs = await env.Db.StockLogs.ToListAsync();
        Assert.True(logs.Count >= 2);
        Assert.All(logs, l => Assert.Equal(StockChangeType.Adjust, l.Type));
        Assert.Equal(2, logs.Where(l => l.VariantId.HasValue).Select(l => l.VariantId!.Value).Distinct().Count());

        var audit = Assert.Single(await env.Db.AuditLogs.ToListAsync());
        Assert.Equal("Import", audit.Action);
        Assert.Equal("Product", audit.EntityName);
        Assert.Null(await env.Store.LoadAsync(created.Token!, "admin-1"));
    }

    [Fact]
    public async Task Confirm_update_existing_variant_price_stock_admin_produces_logs_and_bumps_stamp()
    {
        await using var env = await CreateEnvAsync();
        var cat = await AddCategoryAsync(env);
        var product = await AddProductWithVariantAsync(env, cat, "Sony Update", "OLD-SKU", 1000, 1);
        var oldStamp = product.ConcurrencyStamp;
        var csv = "sku,price,stock\n" + CsvLine("OLD-SKU", "1.500.000", "5") + "\n";

        var created = await env.Service.CreatePreviewAsync(Csv(csv), null, null, "admin-1", true);
        Assert.True(created.Ok, created.Error);
        var preview = await env.Service.GetPreviewAsync(created.Token!, "admin-1", true);
        var row = Assert.Single(preview!.Rows);
        Assert.Equal(ImportRowAction.UpdateVariant, row.Action);
        Assert.Equal(1500000, row.Price);
        Assert.Equal(5, row.Stock);

        var result = await env.Service.ConfirmAsync(created.Token!, "admin-1", true, "admin@test");
        Assert.True(result.Ok, result.Error);
        Assert.Equal(1, result.UpdatedRows);

        var savedProduct = await env.Db.Products.Include(p => p.Variants).SingleAsync(p => p.Id == product.Id);
        var savedVariant = Assert.Single(savedProduct.Variants);
        Assert.Equal(1500000, savedVariant.Price);
        Assert.Equal(5, savedVariant.Stock);
        Assert.Equal(5, savedProduct.Stock);
        Assert.NotEqual(oldStamp, savedProduct.ConcurrencyStamp);
        var logs = await env.Db.StockLogs.Where(l => l.VariantId == savedVariant.Id).ToListAsync();
        Assert.Single(logs);
        Assert.Equal(1, logs[0].OldStock);
        Assert.Equal(5, logs[0].NewStock);
        Assert.Single(await env.Db.AuditLogs.ToListAsync());
    }

    [Fact]
    public async Task Confirm_stale_preview_aborts_when_catalog_changes_and_cleans_snapshot()
    {
        await using var env = await CreateEnvAsync();
        var cat = await AddCategoryAsync(env);
        var product = await AddProductWithVariantAsync(env, cat, "Stale Product", "STALE-1", 1000, 1);
        var csv = "sku,price,stock\n" + CsvLine("STALE-1", "1500000", "5") + "\n";
        var created = await env.Service.CreatePreviewAsync(Csv(csv), null, null, "admin-1", true);
        Assert.True(created.Ok, created.Error);
        Assert.NotNull(await env.Service.GetPreviewAsync(created.Token!, "admin-1", true));

        var variant = await env.Db.ProductVariants.SingleAsync(v => v.ProductId == product.Id);
        variant.Stock = 9;
        await env.Db.SaveChangesAsync();

        var result = await env.Service.ConfirmAsync(created.Token!, "admin-1", true, "admin@test");
        Assert.False(result.Ok);
        Assert.Contains("thay đổi", result.Error, StringComparison.OrdinalIgnoreCase);

        var savedProduct = await env.Db.Products.Include(p => p.Variants).SingleAsync(p => p.Id == product.Id);
        Assert.Equal(1000, savedProduct.Variants.Single().Price);
        Assert.Equal(9, savedProduct.Variants.Single().Stock);
        Assert.Empty(await env.Db.StockLogs.ToListAsync());
        Assert.Null(await env.Store.LoadAsync(created.Token!, "admin-1"));
    }

    [Fact]
    public async Task Confirm_db_failure_rolls_back_and_deletes_new_files()
    {
        await using var env = await CreateEnvAsync();
        var cat = await AddCategoryAsync(env);
        await env.Db.Database.ExecuteSqlRawAsync(
            "CREATE TRIGGER fail_import_product BEFORE INSERT ON Products WHEN NEW.Name = 'DB Fail Product' " +
            "BEGIN SELECT RAISE(ABORT, 'boom'); END;");
        var csv = Header + "\n" +
            CsvLine("FAIL-1", "DB Fail Product", "Brand", "IEM Test", "Mô tả", "", "1000000", "Đen", "Mặc định", "fixed", "1000000", "", "1") + "\n";
        var zip = Zip(("FAIL-1.jpg", JpegBytes));
        var created = await env.Service.CreatePreviewAsync(Csv(csv), UploadFile("images.zip", zip), null, "admin-1", true);
        Assert.True(created.Ok, created.Error);
        Assert.NotNull(await env.Service.GetPreviewAsync(created.Token!, "admin-1", true));

        var result = await env.Service.ConfirmAsync(created.Token!, "admin-1", true, "admin@test");
        Assert.False(result.Ok);
        Assert.Empty(await env.Db.Products.ToListAsync());
        var uploadDir = Path.Combine(env.WebRoot, "user-uploads", "products");
        Assert.Empty(Directory.GetFiles(uploadDir));
        Assert.Null(await env.Store.LoadAsync(created.Token!, "admin-1"));
    }

    [Fact]
    public async Task Manager_stock_change_is_rejected_and_nothing_is_written()
    {
        await using var env = await CreateEnvAsync();
        var cat = await AddCategoryAsync(env);
        var product = await AddProductWithVariantAsync(env, cat, "Manager Product", "MGR-1", 1000, 2);
        var csv = "sku,stock\n" + CsvLine("MGR-1", "5") + "\n";
        var created = await env.Service.CreatePreviewAsync(Csv(csv), null, null, "manager-1", false);
        Assert.True(created.Ok, created.Error);
        var preview = await env.Service.GetPreviewAsync(created.Token!, "manager-1", false);
        var row = Assert.Single(preview!.Rows);
        Assert.False(row.IsValid);
        Assert.Contains(row.Errors, e => e.Contains("Chỉ Admin", StringComparison.Ordinal));

        var result = await env.Service.ConfirmAsync(created.Token!, "manager-1", false, "manager@test");
        Assert.False(result.Ok);
        var saved = await env.Db.ProductVariants.SingleAsync(v => v.SKU == "MGR-1");
        Assert.Equal(2, saved.Stock);
        Assert.Empty(await env.Db.StockLogs.ToListAsync());
        Assert.Equal(product.Id, saved.ProductId);
    }

    [Fact]
    public async Task Roundtrip_export_then_import_unchanged_is_valid_and_does_not_mutate_product()
    {
        await using var env = await CreateEnvAsync();
        var cat = await AddCategoryAsync(env);
        var product = await AddProductWithVariantAsync(env, cat, "Roundtrip Product", "RT-1", 5000000, 4, "/user-uploads/products/existing.jpg");
        var loaded = await env.Db.Products.Include(p => p.Category).Include(p => p.Variants).SingleAsync(p => p.Id == product.Id);
        var initialStamp = loaded.ConcurrencyStamp;

        var exportBytes = ProductImportFileCodec.ExportProducts(new[] { loaded }, xlsx: false);
        var created = await env.Service.CreatePreviewAsync(UploadFile("export.csv", exportBytes), null, null, "admin-1", true);
        Assert.True(created.Ok, created.Error);
        var preview = await env.Service.GetPreviewAsync(created.Token!, "admin-1", true);
        var row = Assert.Single(preview!.Rows);
        Assert.True(row.IsValid, string.Join("; ", row.Errors));
        Assert.Equal(ImportRowAction.UpdateVariant, row.Action);

        var result = await env.Service.ConfirmAsync(created.Token!, "admin-1", true, "admin@test");
        Assert.True(result.Ok, result.Error);
        Assert.Equal(0, result.CreatedRows);
        Assert.Equal(1, result.UpdatedRows);

        var saved = await env.Db.Products.Include(p => p.Variants).SingleAsync(p => p.Id == product.Id);
        Assert.Equal(initialStamp, saved.ConcurrencyStamp);
        Assert.Equal(5000000, saved.Variants.Single().Price);
        Assert.Equal(4, saved.Variants.Single().Stock);
        Assert.Empty(await env.Db.StockLogs.ToListAsync());
    }

    [Fact]
    public async Task Result_csv_contains_error_rows_sanitized_and_reupload_ignores_error_column()
    {
        await using var env = await CreateEnvAsync();
        var cat = await AddCategoryAsync(env);
        var csv = Header + "\n" +
            CsvLine("GOOD-1", "Good Product", "Brand", "IEM Test", "Mô tả", "", "1000000", "Đen", "Mặc định", "fixed", "1000000", "", "1") + "\n" +
            CsvLine("BAD-1", "=HYPERLINK(\"http://evil\",\"x\")", "Brand", "IEM Test", "", "", "abc", "Đen", "", "fixed", "", "", "1") + "\n";
        var zip = Zip(("GOOD-1.jpg", JpegBytes));
        var created = await env.Service.CreatePreviewAsync(Csv(csv), UploadFile("images.zip", zip), null, "admin-1", true);
        Assert.True(created.Ok, created.Error);
        var preview = await env.Service.GetPreviewAsync(created.Token!, "admin-1", true);
        Assert.Equal(1, preview!.CreateCount);
        Assert.Equal(1, preview.ErrorCount);

        var result = await env.Service.ConfirmAsync(created.Token!, "admin-1", true, "admin@test");
        Assert.True(result.Ok, result.Error);
        Assert.Equal(1, result.CreatedRows);
        Assert.Equal(1, result.SkippedRows);
        var text = Encoding.UTF8.GetString(result.ResultCsv!);
        Assert.Contains("\"'=HYPERLINK", text);
        Assert.Contains("Giá sản phẩm", text);

        var parsed = ProductImportFileCodec.ParseDataFile(new MemoryStream(result.ResultCsv!), "result.csv");
        Assert.Null(parsed.FileError);
        Assert.Equal(2, parsed.Rows.Count);

        var reupload = await env.Service.CreatePreviewAsync(
            UploadFile("result.csv", result.ResultCsv!), null, null, "admin-1", true);
        Assert.True(reupload.Ok, reupload.Error);
        var preview2 = await env.Service.GetPreviewAsync(reupload.Token!, "admin-1", true);
        Assert.NotNull(preview2);
        Assert.Equal(1, preview2!.CreateCount + preview2.UpdateCount);
        Assert.Equal(1, preview2.ErrorCount);
    }

    [Fact]
    public async Task Confirm_adds_new_sku_to_existing_product_and_appends_gallery_without_replacing_main_image()
    {
        await using var env = await CreateEnvAsync();
        var cat = await AddCategoryAsync(env);
        var product = await AddProductWithVariantAsync(env, cat, "Existing Product", "OLD-KEEP", 1000, 1,
            "/user-uploads/products/existing-main.jpg");
        var initialStamp = product.ConcurrencyStamp;
        var csv = "sku,product_name,brand,category_name,color,option_name,price_type,price,stock\n" +
            CsvLine("NEW-SKU", "Existing Product", "Brand", "IEM Test", "Trắng", "4.4mm", "fixed", "1500000", "2") + "\n";
        var zip = Zip(("NEW-SKU.jpg", JpegBytes), ("NEW-SKU_gallery_1.jpg", JpegBytes));

        var created = await env.Service.CreatePreviewAsync(Csv(csv), UploadFile("images.zip", zip), null, "admin-1", true);
        Assert.True(created.Ok, created.Error);
        var preview = await env.Service.GetPreviewAsync(created.Token!, "admin-1", true);
        var row = Assert.Single(preview!.Rows);
        Assert.True(row.IsValid, string.Join("; ", row.Errors));
        Assert.Equal(ImportRowAction.CreateVariant, row.Action);
        Assert.Equal(product.Id, row.ExistingProductId);
        Assert.Null(row.MainImageName);

        var result = await env.Service.ConfirmAsync(created.Token!, "admin-1", true, "admin@test");
        Assert.True(result.Ok, result.Error);
        Assert.Equal(1, result.CreatedRows);

        var saved = await env.Db.Products.Include(p => p.Variants).Include(p => p.Images).SingleAsync(p => p.Id == product.Id);
        Assert.Equal(2, saved.Variants.Count);
        var added = saved.Variants.Single(v => v.SKU == "NEW-SKU");
        Assert.Equal(1500000, added.Price);
        Assert.Equal(2, added.Stock);
        Assert.Equal(3, saved.Stock);
        Assert.Equal("/user-uploads/products/existing-main.jpg", saved.ImageUrl);
        Assert.NotEqual(initialStamp, saved.ConcurrencyStamp);
        Assert.Equal(2, saved.Images.Count);
        Assert.All(saved.Images, i => Assert.True(File.Exists(FullPath(env, i.ImageUrl))));
        Assert.True(await env.Db.StockLogs.AnyAsync(l => l.VariantId == added.Id && l.OldStock == 0 && l.NewStock == 2));
    }

    [Fact]
    public async Task Preview_is_owner_scoped_and_cancel_deletes_snapshot()
    {
        await using var env = await CreateEnvAsync();
        var cat = await AddCategoryAsync(env);
        await AddProductWithVariantAsync(env, cat, "Owner Product", "OWN-1", 1000, 1);
        var csv = "sku,price\n" + CsvLine("OWN-1", "1200") + "\n";
        var created = await env.Service.CreatePreviewAsync(Csv(csv), null, null, "admin-1", true);
        Assert.True(created.Ok, created.Error);

        Assert.Null(await env.Service.GetPreviewAsync(created.Token!, "other-user", true));
        Assert.NotNull(await env.Service.GetPreviewAsync(created.Token!, "admin-1", true));
        await env.Service.CancelAsync(created.Token!, "admin-1");
        Assert.Null(await env.Service.GetPreviewAsync(created.Token!, "admin-1", true));
    }
}

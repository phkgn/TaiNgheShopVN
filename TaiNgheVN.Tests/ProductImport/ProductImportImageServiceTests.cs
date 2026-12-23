using System.IO.Compression;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Web.Services.ProductImport;

namespace TaiNgheVN.Tests.ProductImport;

public class ProductImportImageServiceTests
{
    private static readonly byte[] JpegBytes = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0x00, 0x01];
    private static readonly byte[] PngBytes = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x00];

    private static string TempDir() =>
        Path.Combine(Path.GetTempPath(), "tainghevn-import-img-" + Guid.NewGuid().ToString("N"));

    private static IFormFile UploadFile(string name, byte[] bytes)
        => new FormFile(new MemoryStream(bytes), 0, bytes.Length, "file", name);

    private static byte[] Zip(params (string Name, byte[] Bytes)[] entries)
    {
        using var ms = new MemoryStream();
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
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

    [Fact]
    public async Task Reads_zip_main_and_gallery_sorting_without_trusting_names()
    {
        var dir = TempDir();
        try
        {
            var zip = Zip(("SKU-1.jpg", JpegBytes), ("SKU-1_gallery_2.jpg", JpegBytes), ("SKU-1_gallery_1.png", PngBytes));
            var entries = await ProductImportImageService.ReadAndStageAsync(dir, UploadFile("images.zip", zip), null);

            Assert.Equal(3, entries.Count);
            var main = Assert.Single(entries, e => e.IsMain);
            Assert.Equal("SKU-1", main.Sku);
            Assert.Equal(".jpg", main.Extension);
            Assert.Equal(JpegBytes.Length, main.Length);
            Assert.True(File.Exists(Path.Combine(dir, "images", main.TempFileName)));
            Assert.Contains(entries, e => !e.IsMain && e.GalleryOrder == 1 && e.Sku == "SKU-1" && e.Extension == ".png");
            Assert.Contains(entries, e => !e.IsMain && e.GalleryOrder == 2 && e.Sku == "SKU-1");
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task Rejects_zip_entry_with_directory_path()
    {
        var dir = TempDir();
        try
        {
            var zip = Zip(("folder/SKU-1.jpg", JpegBytes));
            var ex = await Assert.ThrowsAsync<ProductImportImageException>(
                () => ProductImportImageService.ReadAndStageAsync(dir, UploadFile("images.zip", zip), null));
            Assert.Contains("thư mục", ex.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task Rejects_duplicate_names_case_insensitively_and_multiple_main_images()
    {
        var dir = TempDir();
        try
        {
            var dup = Zip(("SKU-1.jpg", JpegBytes), ("sku-1.jpg", JpegBytes));
            var ex = await Assert.ThrowsAsync<ProductImportImageException>(
                () => ProductImportImageService.ReadAndStageAsync(dir, UploadFile("images.zip", dup), null));
            Assert.Contains("trùng", ex.Message, StringComparison.OrdinalIgnoreCase);

            var twoMain = Zip(("SKU-1.jpg", JpegBytes), ("SKU-1.png", PngBytes));
            var ex2 = await Assert.ThrowsAsync<ProductImportImageException>(
                () => ProductImportImageService.ReadAndStageAsync(dir, UploadFile("images.zip", twoMain), null));
            Assert.Contains("ảnh chính", ex2.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task Rejects_bad_magic_bytes_and_oversized_actual_file()
    {
        var dir = TempDir();
        try
        {
            var bad = Zip(("SKU-1.jpg", new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12 }));
            var ex = await Assert.ThrowsAsync<ProductImportImageException>(
                () => ProductImportImageService.ReadAndStageAsync(dir, UploadFile("images.zip", bad), null));
            Assert.Contains("định dạng", ex.Message, StringComparison.OrdinalIgnoreCase);

            var huge = new byte[ProductImportLimits.MaxImageBytes + 1];
            JpegBytes.CopyTo(huge, 0);
            var ex2 = await Assert.ThrowsAsync<ProductImportImageException>(
                () => ProductImportImageService.ReadAndStageAsync(dir, null, new[] { UploadFile("SKU-1.jpg", huge) }));
            Assert.Contains("5MB", ex2.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task Direct_images_are_supported_and_duplicate_with_zip_rejected()
    {
        var dir = TempDir();
        try
        {
            var entries = await ProductImportImageService.ReadAndStageAsync(
                dir, null, new[] { UploadFile("SKU-2.JPG", JpegBytes) });
            var entry = Assert.Single(entries);
            Assert.Equal("SKU-2", entry.Sku);
            Assert.True(entry.IsMain);

            var zip = Zip(("SKU-2.jpg", JpegBytes));
            var ex = await Assert.ThrowsAsync<ProductImportImageException>(
                () => ProductImportImageService.ReadAndStageAsync(dir, UploadFile("images.zip", zip), new[] { UploadFile("sku-2.JPG", JpegBytes) }));
            Assert.Contains("trùng", ex.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task Rejects_gallery_count_over_limit()
    {
        var dir = TempDir();
        try
        {
            var files = Enumerable.Range(1, ProductImportLimits.MaxGalleryImagesPerSku + 1)
                .Select(i => UploadFile($"SKU-1_gallery_{i}.jpg", JpegBytes)).ToArray();
            var ex = await Assert.ThrowsAsync<ProductImportImageException>(
                () => ProductImportImageService.ReadAndStageAsync(dir, null, files));
            Assert.Contains("20", ex.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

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
        var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options);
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

    private static (string, string)[] FullNewProduct(string sku, string productName)
    {
        return new[]
        {
            (ProductImportColumns.Sku, sku), (ProductImportColumns.ProductName, productName),
            (ProductImportColumns.ProductPrice, "1000000"), (ProductImportColumns.Color, "Đen"),
            (ProductImportColumns.OptionName, "Mặc định"), (ProductImportColumns.Price, "1000000"),
            (ProductImportColumns.Stock, "1")
        };
    }

    [Fact]
    public async Task Match_marks_new_product_without_main_image_error_and_warns_unmatched_entries()
    {
        await using var env = await CreateDbAsync();
        var catalog = await ProductImportCatalog.LoadAsync(env.Db);
        var rows = new[]
        {
            Row(2, FullNewProduct("SKU-OK", "Sản phẩm A")),
            Row(3, FullNewProduct("SKU-NOIMG", "Sản phẩm B"))
        };
        var validation = ProductImportValidator.Validate(rows, catalog, isAdmin: true);
        var entries = new List<ImageImportEntry>
        {
            new() { Id = "1", OriginalName = "SKU-OK.jpg", TempFileName = "1.jpg", Extension = ".jpg", Sku = "SKU-OK", IsMain = true },
            new() { Id = "2", OriginalName = "UNKNOWN.jpg", TempFileName = "2.jpg", Extension = ".jpg", Sku = "UNKNOWN", IsMain = true }
        };

        var plan = ProductImportImageService.MatchImages(entries, validation, catalog);

        var ok = validation.Rows.Single(r => r.Sku == "SKU-OK");
        var noImg = validation.Rows.Single(r => r.Sku == "SKU-NOIMG");
        Assert.True(ok.IsValid);
        Assert.Equal("SKU-OK.jpg", ok.MainImageName);
        Assert.False(noImg.IsValid);
        Assert.Contains(noImg.Errors, e => e.Contains("ảnh chính", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(plan.Warnings, w => w.Contains("UNKNOWN.jpg", StringComparison.OrdinalIgnoreCase));
        Assert.True(plan.MainByGroupKey.ContainsKey("new:" + ok.NewProductKey));
        Assert.DoesNotContain(validation.NewProducts.Keys, k => noImg.NewProductKey != null && k == noImg.NewProductKey);
    }

    [Fact]
    public async Task Match_ignores_images_for_existing_variant_with_warning()
    {
        await using var env = await CreateDbAsync();
        var cat = new Category { Name = "IEM" };
        env.Db.Categories.Add(cat);
        await env.Db.SaveChangesAsync();
        var product = new Product { Name = "Existing", Price = 1000, CategoryId = cat.Id };
        env.Db.Products.Add(product);
        await env.Db.SaveChangesAsync();
        env.Db.ProductVariants.Add(new ProductVariant
        {
            ProductId = product.Id, SKU = "OLD-SKU", Color = "Đen", OptionName = "X", PriceType = "fixed", Price = 1000, Stock = 1
        });
        await env.Db.SaveChangesAsync();

        var catalog = await ProductImportCatalog.LoadAsync(env.Db);
        var row = Row(2, (ProductImportColumns.Sku, "OLD-SKU"), (ProductImportColumns.Price, "1200"));
        var validation = ProductImportValidator.Validate(new[] { row }, catalog, isAdmin: true);
        var entries = new List<ImageImportEntry>
        {
            new() { Id = "1", OriginalName = "OLD-SKU.jpg", TempFileName = "1.jpg", Extension = ".jpg", Sku = "OLD-SKU", IsMain = true }
        };

        var plan = ProductImportImageService.MatchImages(entries, validation, catalog);

        Assert.Empty(plan.MainByGroupKey);
        Assert.Contains(plan.Warnings, w => w.Contains("chỉ áp dụng", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Match_existing_product_without_main_uses_first_new_sku_main_and_appends_rest_to_gallery()
    {
        await using var env = await CreateDbAsync();
        var cat = new Category { Name = "IEM" };
        env.Db.Categories.Add(cat);
        await env.Db.SaveChangesAsync();
        var product = new Product { Name = "Existing No Image", Price = 1000, CategoryId = cat.Id, ImageUrl = null };
        env.Db.Products.Add(product);
        await env.Db.SaveChangesAsync();
        env.Db.ProductVariants.Add(new ProductVariant
        {
            ProductId = product.Id, SKU = "OLD", Color = "Đen", OptionName = "X", PriceType = "fixed", Price = 1000, Stock = 1
        });
        await env.Db.SaveChangesAsync();

        var catalog = await ProductImportCatalog.LoadAsync(env.Db);
        var rows = new[]
        {
            Row(2, (ProductImportColumns.Sku, "NEW-A"), (ProductImportColumns.ProductName, "Existing No Image"),
                (ProductImportColumns.Color, "Đen"), (ProductImportColumns.OptionName, "X"), (ProductImportColumns.Price, "1000"), (ProductImportColumns.Stock, "0")),
            Row(3, (ProductImportColumns.Sku, "NEW-B"), (ProductImportColumns.ProductName, "Existing No Image"),
                (ProductImportColumns.Color, "Trắng"), (ProductImportColumns.OptionName, "X"), (ProductImportColumns.Price, "1000"), (ProductImportColumns.Stock, "0"))
        };
        var validation = ProductImportValidator.Validate(rows, catalog, isAdmin: true);
        var entries = new List<ImageImportEntry>
        {
            new() { Id = "1", OriginalName = "NEW-B_gallery_1.jpg", TempFileName = "1.jpg", Extension = ".jpg", Sku = "NEW-B", IsMain = false, GalleryOrder = 1 },
            new() { Id = "2", OriginalName = "NEW-A.jpg", TempFileName = "2.jpg", Extension = ".jpg", Sku = "NEW-A", IsMain = true },
            new() { Id = "3", OriginalName = "NEW-B.jpg", TempFileName = "3.jpg", Extension = ".jpg", Sku = "NEW-B", IsMain = true }
        };

        var plan = ProductImportImageService.MatchImages(entries, validation, catalog);

        var key = "id:" + product.Id;
        Assert.Equal("NEW-A.jpg", plan.MainByGroupKey[key].OriginalName);
        Assert.Contains(plan.GalleryByGroupKey[key], e => e.OriginalName == "NEW-B.jpg");
        Assert.Contains(plan.GalleryByGroupKey[key], e => e.OriginalName == "NEW-B_gallery_1.jpg");
    }

    [Fact]
    public async Task Preview_store_enforces_owner_ttl_save_and_delete()
    {
        var root = TempDir();
        var now = new DateTime(2026, 12, 23, 10, 0, 0, DateTimeKind.Utc);
        try
        {
            var store = new ProductImportPreviewStore(root, () => now);
            var snapshot = new ProductImportSnapshot
            {
                UserId = "admin-1",
                DataFileName = "data.csv",
                Rows = new List<ParsedImportRow> { Row(2, (ProductImportColumns.Sku, "SKU-1")) }
            };
            var token = await store.CreateAsync(snapshot);
            Assert.Matches("^[a-f0-9]{32}$", token);
            Assert.True(Directory.Exists(Path.Combine(root, token)));

            Assert.Null(await store.LoadAsync(token, "other-user"));
            Assert.NotNull(await store.LoadAsync(token, "admin-1"));

            snapshot.Fingerprint = "fp-new";
            await store.SaveAsync(snapshot);
            var loaded = await store.LoadAsync(token, "admin-1");
            Assert.Equal("fp-new", loaded!.Fingerprint);

            now = now.AddMinutes(ProductImportLimits.PreviewTtlMinutes + 1);
            Assert.Null(await store.LoadAsync(token, "admin-1"));
            Assert.False(Directory.Exists(Path.Combine(root, token)));

            var token2 = await store.CreateAsync(new ProductImportSnapshot { UserId = "admin-1" });
            await store.DeleteAsync(token2);
            Assert.False(Directory.Exists(Path.Combine(root, token2)));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }
}

using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Core.Interfaces;
using TaiNgheVN.Core.Models;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Infrastructure.Repositories;
using TaiNgheVN.Infrastructure.Services;
using TaiNgheVN.Web.Controllers;
using TaiNgheVN.Web.Services;

namespace TaiNgheVN.Tests;

/// <summary>
/// ISSUE-CATALOG-011: ProductsController upload/delete side effects on disk must never
/// run before the DB commit succeeds. On DB failure new files must be cleaned up and
/// existing files kept; old files are only deleted after a successful commit.
/// Uses real SQLite migrations + real LocalFileStorageService against a temp webroot.
/// </summary>
public class AuditFix_ISSUE_CATALOG_011_Tests
{
    private static readonly byte[] JpegBytes =
    {
        0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0x00, 0x01
    };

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

    private sealed class DummyTempDataProvider : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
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

    private sealed class Env : IAsyncDisposable
    {
        public required SqliteConnection Connection { get; init; }
        public required ServiceProvider Services { get; init; }
        public required AppDbContext Db { get; init; }
        public required string WebRoot { get; init; }
        public required LocalFileStorageService Storage { get; init; }

        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
            Services.Dispose();
            await Connection.DisposeAsync();
            try
            {
                if (Directory.Exists(WebRoot)) Directory.Delete(WebRoot, recursive: true);
            }
            catch
            {
                // Temp directory cleanup must not hide test results.
            }
        }
    }

    private static async Task<Env> CreateEnvAsync()
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<AppDbContext>(o => o.UseSqlite(connection));
        services.AddIdentity<AppUser, IdentityRole>()
            .AddEntityFrameworkStores<AppDbContext>()
            .AddDefaultTokenProviders();
        services.AddHttpContextAccessor();

        var sp = services.BuildServiceProvider();
        var db = sp.GetRequiredService<AppDbContext>();
        await db.Database.MigrateAsync();

        var webRoot = Path.Combine(Path.GetTempPath(), "tainghevn-catalog011-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(webRoot);
        Directory.CreateDirectory(Path.Combine(webRoot, "user-uploads", "products"));

        return new Env
        {
            Connection = connection,
            Services = sp,
            Db = db,
            WebRoot = webRoot,
            Storage = new LocalFileStorageService(new StubWebHostEnvironment(webRoot))
        };
    }

    private static ProductsController CreateController(Env env, IFormCollection? form = null)
    {
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.NameIdentifier, "admin-catalog-011"),
                new Claim(ClaimTypes.Name, "admin-catalog011@test.vn"),
                new Claim(ClaimTypes.Role, "Admin")
            }, "TestAuth")),
            RequestServices = env.Services
        };
        http.Request.ContentType = "application/x-www-form-urlencoded";
        http.Request.Body = new MemoryStream();
        if (form is not null)
            http.Request.Form = form;

        var accessor = new HttpContextAccessor { HttpContext = http };
        var controller = new ProductsController(
            new ProductRepository(env.Db),
            env.Storage,
            env.Db,
            env.Services.GetRequiredService<UserManager<AppUser>>(),
            new AuditLogger(env.Db, accessor));
        var actionContext = new ActionContext(http, new RouteData(), new ActionDescriptor());
        controller.ControllerContext = new ControllerContext { HttpContext = http };
        controller.TempData = new TempDataDictionary(http, new DummyTempDataProvider());
        controller.Url = new SimpleUrlHelper(actionContext);
        return controller;
    }

    private static IFormFile Image(string fileName)
    {
        var stream = new MemoryStream(JpegBytes);
        return new FormFile(stream, 0, JpegBytes.Length, "file", fileName);
    }

    private static string FullPath(Env env, string relativeUrl)
        => Path.Combine(env.WebRoot, relativeUrl.TrimStart('/').Replace('/', Path.DirectorySeparatorChar));

    private static void WriteUpload(Env env, string relativeUrl)
    {
        var full = FullPath(env, relativeUrl);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllBytes(full, JpegBytes);
    }

    private static bool UploadExists(Env env, string relativeUrl) => File.Exists(FullPath(env, relativeUrl));

    private static string[] ProductUploadFiles(Env env)
    {
        var dir = Path.Combine(env.WebRoot, "user-uploads", "products");
        if (!Directory.Exists(dir)) return Array.Empty<string>();
        return Directory.GetFiles(dir)
            .Select(Path.GetFileName)
            .Where(n => !string.IsNullOrEmpty(n))
            .OrderBy(n => n)
            .ToArray()!;
    }

    private static async Task<Product> SeedProductAsync(
        Env env, string name, string? imageUrl = null, params string[] galleryUrls)
    {
        var product = new Product
        {
            Name = name,
            Price = 1_000_000,
            Stock = 5,
            ImageUrl = imageUrl
        };
        for (int i = 0; i < galleryUrls.Length; i++)
            product.Images.Add(new ProductImage { ImageUrl = galleryUrls[i], SortOrder = i });
        env.Db.Products.Add(product);
        await env.Db.SaveChangesAsync();
        return product;
    }

    private static Product BuildEditModel(Product existing, string? newName = null)
    {
        return new Product
        {
            Id = existing.Id,
            Name = newName ?? existing.Name,
            Price = existing.Price,
            SalePrice = existing.SalePrice,
            SaleEndDate = existing.SaleEndDate,
            Brand = existing.Brand,
            Description = existing.Description,
            TechSpecsJson = existing.TechSpecsJson,
            Stock = existing.Stock,
            ImageUrl = existing.ImageUrl,
            CategoryId = existing.CategoryId,
            ConcurrencyStamp = existing.ConcurrencyStamp,
            Variants = new List<ProductVariant>()
        };
    }

    // =========================================================================
    // Create: DB failure after upload must compensate newly written files
    // =========================================================================

    [Fact]
    public async Task Create_ProductInsertFails_DeletesUploadedMainFile()
    {
        await using var env = await CreateEnvAsync();
        await env.Db.Database.ExecuteSqlRawAsync(
            "CREATE TRIGGER fail_product_insert BEFORE INSERT ON Products BEGIN SELECT RAISE(ABORT, 'forced insert failure'); END;");
        var controller = CreateController(env);

        var product = new Product { Name = "AF-011 Create Fail", Price = 1_000_000, Stock = 0 };
        var ex = await Record.ExceptionAsync(() => controller.Create(
            product, Image("main.jpg"), null));

        Assert.IsAssignableFrom<DbUpdateException>(ex);
        env.Db.ChangeTracker.Clear();
        Assert.Equal(0, await env.Db.Products.AsNoTracking().CountAsync(p => p.Name == product.Name));
        Assert.Empty(ProductUploadFiles(env));
    }

    [Fact]
    public async Task Create_GallerySaveFails_RollsBackProductAndCleansAllSavedFiles()
    {
        await using var env = await CreateEnvAsync();
        await env.Db.Database.ExecuteSqlRawAsync(
            "CREATE TRIGGER fail_gallery_insert BEFORE INSERT ON ProductImages BEGIN SELECT RAISE(ABORT, 'forced gallery failure'); END;");
        var controller = CreateController(env);
        var initialImages = await env.Db.ProductImages.AsNoTracking().CountAsync();

        var product = new Product { Name = "AF-011 Create Gallery Fail", Price = 1_000_000, Stock = 0 };
        var ex = await Record.ExceptionAsync(() => controller.Create(
            product,
            Image("main.jpg"),
            new List<IFormFile> { Image("gallery-1.jpg") }));

        Assert.IsAssignableFrom<DbUpdateException>(ex);
        env.Db.ChangeTracker.Clear();
        Assert.Equal(0, await env.Db.Products.AsNoTracking().CountAsync(p => p.Name == product.Name));
        Assert.Equal(initialImages, await env.Db.ProductImages.AsNoTracking().CountAsync());
        Assert.Empty(ProductUploadFiles(env));
    }

    [Fact]
    public async Task Create_Success_SavesMainAndGalleryFilesAndRows()
    {
        await using var env = await CreateEnvAsync();
        var controller = CreateController(env);

        var result = await controller.Create(
            new Product { Name = "AF-011 Create OK", Price = 1_000_000, Stock = 0 },
            Image("main.jpg"),
            new List<IFormFile> { Image("gallery-1.jpg") });

        Assert.IsType<RedirectToActionResult>(result);
        env.Db.ChangeTracker.Clear();
        var product = await env.Db.Products.AsNoTracking()
            .Include(p => p.Images)
            .SingleAsync(p => p.Name == "AF-011 Create OK");
        Assert.False(string.IsNullOrWhiteSpace(product.ImageUrl));
        Assert.True(UploadExists(env, product.ImageUrl!));
        var image = Assert.Single(product.Images);
        Assert.True(UploadExists(env, image.ImageUrl));
        Assert.Equal(2, ProductUploadFiles(env).Length);
    }

    // =========================================================================
    // Edit: DB failure after upload must keep old files and remove new files
    // =========================================================================

    [Fact]
    public async Task Edit_ConcurrencyConflict_KeepsOldMainAndGalleryFiles_AndRemovesNewFile()
    {
        await using var env = await CreateEnvAsync();
        const string oldMain = "/user-uploads/products/old-main.jpg";
        const string oldGallery = "/user-uploads/products/old-gallery.jpg";
        WriteUpload(env, oldMain);
        WriteUpload(env, oldGallery);
        var product = await SeedProductAsync(env, "AF-011 Edit Concurrency", oldMain, oldGallery);
        var galleryId = product.Images.Single().Id;
        await env.Db.Database.ExecuteSqlRawAsync(
            "CREATE TRIGGER fail_product_update_ignore BEFORE UPDATE ON Products BEGIN SELECT RAISE(IGNORE); END;");
        var controller = CreateController(env, new FormCollection(new Dictionary<string, Microsoft.Extensions.Primitives.StringValues>
        {
            ["DeleteGalleryIds"] = galleryId.ToString()
        }));

        var result = await controller.Edit(
            product.Id,
            BuildEditModel(product, "AF-011 Edit Concurrency Changed"),
            Image("new-main.jpg"),
            null);

        Assert.IsType<RedirectToActionResult>(result);
        Assert.NotNull(controller.TempData["Error"]);
        env.Db.ChangeTracker.Clear();
        var reloaded = await env.Db.Products.AsNoTracking()
            .Include(p => p.Images)
            .SingleAsync(p => p.Id == product.Id);
        Assert.Equal(oldMain, reloaded.ImageUrl);
        Assert.Equal(oldGallery, Assert.Single(reloaded.Images).ImageUrl);
        Assert.True(UploadExists(env, oldMain));
        Assert.True(UploadExists(env, oldGallery));
        Assert.Equal(new[] { "old-gallery.jpg", "old-main.jpg" }, ProductUploadFiles(env));
    }

    [Fact]
    public async Task Edit_UpdateFails_KeepsOldFiles_AndRemovesNewMainAndGalleryFiles()
    {
        await using var env = await CreateEnvAsync();
        const string oldMain = "/user-uploads/products/old-main.jpg";
        const string oldGallery = "/user-uploads/products/old-gallery.jpg";
        WriteUpload(env, oldMain);
        WriteUpload(env, oldGallery);
        var product = await SeedProductAsync(env, "AF-011 Edit Fail", oldMain, oldGallery);
        var galleryId = product.Images.Single().Id;
        await env.Db.Database.ExecuteSqlRawAsync(
            "CREATE TRIGGER fail_product_update BEFORE UPDATE ON Products BEGIN SELECT RAISE(ABORT, 'forced update failure'); END;");
        var controller = CreateController(env, new FormCollection(new Dictionary<string, Microsoft.Extensions.Primitives.StringValues>
        {
            ["DeleteGalleryIds"] = galleryId.ToString()
        }));

        var ex = await Record.ExceptionAsync(() => controller.Edit(
            product.Id,
            BuildEditModel(product, "AF-011 Edit Fail Changed"),
            Image("new-main.jpg"),
            new List<IFormFile> { Image("new-gallery.jpg") }));

        Assert.IsAssignableFrom<DbUpdateException>(ex);
        env.Db.ChangeTracker.Clear();
        var reloaded = await env.Db.Products.AsNoTracking()
            .Include(p => p.Images)
            .SingleAsync(p => p.Id == product.Id);
        Assert.Equal("AF-011 Edit Fail", reloaded.Name);
        Assert.Equal(oldMain, reloaded.ImageUrl);
        Assert.Equal(oldGallery, Assert.Single(reloaded.Images).ImageUrl);
        Assert.True(UploadExists(env, oldMain));
        Assert.True(UploadExists(env, oldGallery));
        Assert.Equal(new[] { "old-gallery.jpg", "old-main.jpg" }, ProductUploadFiles(env));
    }

    [Fact]
    public async Task Edit_Success_ReplacesMainAndDeletesGalleryOnlyAfterCommit()
    {
        await using var env = await CreateEnvAsync();
        const string oldMain = "/user-uploads/products/old-main.jpg";
        const string keepGallery = "/user-uploads/products/keep-gallery.jpg";
        const string removeGallery = "/user-uploads/products/remove-gallery.jpg";
        WriteUpload(env, oldMain);
        WriteUpload(env, keepGallery);
        WriteUpload(env, removeGallery);
        var product = await SeedProductAsync(env, "AF-011 Edit OK", oldMain, keepGallery, removeGallery);
        var removeId = product.Images.Single(i => i.ImageUrl == removeGallery).Id;
        var controller = CreateController(env, new FormCollection(new Dictionary<string, Microsoft.Extensions.Primitives.StringValues>
        {
            ["DeleteGalleryIds"] = removeId.ToString()
        }));

        var result = await controller.Edit(
            product.Id,
            BuildEditModel(product, "AF-011 Edit OK Renamed"),
            Image("new-main.jpg"),
            new List<IFormFile> { Image("new-gallery.jpg") });

        Assert.IsType<RedirectToActionResult>(result);
        Assert.True(controller.ModelState.IsValid,
            string.Join("; ", controller.ModelState.Values.SelectMany(v => v.Errors).Select(e => e.ErrorMessage)));
        env.Db.ChangeTracker.Clear();
        var reloaded = await env.Db.Products.AsNoTracking()
            .Include(p => p.Images)
            .SingleAsync(p => p.Id == product.Id);
        Assert.Equal("AF-011 Edit OK Renamed", reloaded.Name);
        Assert.NotEqual(oldMain, reloaded.ImageUrl);
        Assert.NotNull(reloaded.ImageUrl);
        Assert.True(UploadExists(env, reloaded.ImageUrl!));
        Assert.DoesNotContain(reloaded.Images, i => i.ImageUrl == removeGallery);
        Assert.Contains(reloaded.Images, i => i.ImageUrl == keepGallery);
        Assert.Contains(reloaded.Images, i => i.ImageUrl.StartsWith("/user-uploads/products/") && i.ImageUrl != keepGallery);
        Assert.False(UploadExists(env, oldMain));
        Assert.False(UploadExists(env, removeGallery));
        Assert.True(UploadExists(env, keepGallery));
    }

    // =========================================================================
    // Delete: files removed only after successful commit
    // =========================================================================

    [Fact]
    public async Task DeleteConfirmed_DbDeleteFails_KeepsProductAndAllImageFiles()
    {
        await using var env = await CreateEnvAsync();
        const string main = "/user-uploads/products/delete-main.jpg";
        const string gallery = "/user-uploads/products/delete-gallery.jpg";
        WriteUpload(env, main);
        WriteUpload(env, gallery);
        var product = await SeedProductAsync(env, "AF-011 Delete Fail", main, gallery);
        await env.Db.Database.ExecuteSqlRawAsync(
            "CREATE TRIGGER fail_product_delete BEFORE DELETE ON Products BEGIN SELECT RAISE(ABORT, 'forced delete failure'); END;");
        var controller = CreateController(env);

        var ex = await Record.ExceptionAsync(() => controller.DeleteConfirmed(product.Id));

        Assert.IsAssignableFrom<DbUpdateException>(ex);
        env.Db.ChangeTracker.Clear();
        Assert.Equal(1, await env.Db.Products.AsNoTracking().CountAsync(p => p.Id == product.Id));
        Assert.Equal(1, await env.Db.ProductImages.AsNoTracking().CountAsync(i => i.ProductId == product.Id));
        Assert.True(UploadExists(env, main));
        Assert.True(UploadExists(env, gallery));
    }

    [Fact]
    public async Task DeleteConfirmed_Success_DeletesProductRowsAndFiles()
    {
        await using var env = await CreateEnvAsync();
        const string main = "/user-uploads/products/delete-ok-main.jpg";
        const string gallery = "/user-uploads/products/delete-ok-gallery.jpg";
        WriteUpload(env, main);
        WriteUpload(env, gallery);
        var product = await SeedProductAsync(env, "AF-011 Delete OK", main, gallery);
        var controller = CreateController(env);

        var result = await controller.DeleteConfirmed(product.Id);

        Assert.IsType<RedirectToActionResult>(result);
        env.Db.ChangeTracker.Clear();
        Assert.Equal(0, await env.Db.Products.AsNoTracking().CountAsync(p => p.Id == product.Id));
        Assert.Equal(0, await env.Db.ProductImages.AsNoTracking().CountAsync(i => i.ProductId == product.Id));
        Assert.False(UploadExists(env, main));
        Assert.False(UploadExists(env, gallery));
    }

    [Fact]
    public async Task DeleteGalleryImage_DbDeleteFails_KeepsRowAndFile()
    {
        await using var env = await CreateEnvAsync();
        const string gallery = "/user-uploads/products/gallery-del-fail.jpg";
        WriteUpload(env, gallery);
        var product = await SeedProductAsync(env, "AF-011 Gallery Delete Fail", null, gallery);
        var imageId = product.Images.Single().Id;
        await env.Db.Database.ExecuteSqlRawAsync(
            "CREATE TRIGGER fail_image_delete BEFORE DELETE ON ProductImages BEGIN SELECT RAISE(ABORT, 'forced image delete failure'); END;");
        var controller = CreateController(env);

        var ex = await Record.ExceptionAsync(() => controller.DeleteGalleryImage(imageId));

        Assert.IsAssignableFrom<DbUpdateException>(ex);
        env.Db.ChangeTracker.Clear();
        Assert.Equal(1, await env.Db.ProductImages.AsNoTracking().CountAsync(i => i.Id == imageId));
        Assert.True(UploadExists(env, gallery));
    }

    [Fact]
    public async Task DeleteGalleryImage_Success_RemovesRowAndFile()
    {
        await using var env = await CreateEnvAsync();
        const string gallery = "/user-uploads/products/gallery-del-ok.jpg";
        WriteUpload(env, gallery);
        var product = await SeedProductAsync(env, "AF-011 Gallery Delete OK", null, gallery);
        var imageId = product.Images.Single().Id;
        var controller = CreateController(env);

        var result = await controller.DeleteGalleryImage(imageId);

        var json = Assert.IsType<JsonResult>(result);
        Assert.Contains("true", JsonSerializer.Serialize(json.Value));
        env.Db.ChangeTracker.Clear();
        Assert.Equal(0, await env.Db.ProductImages.AsNoTracking().CountAsync(i => i.Id == imageId));
        Assert.False(UploadExists(env, gallery));
    }
}
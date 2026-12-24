using System.Security.Claims;
using System.Text.RegularExpressions;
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
using Microsoft.Extensions.Caching.Memory;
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
/// Regression tests for ISSUE-CATALOG-015: ProductsController Create/Edit must validate
/// that a posted CategoryId (when non-null) references an existing Category before any
/// DB/file/variant/stock mutation, and must catch a race FK DbUpdateException on
/// SaveChanges and re-render the form with a friendly Vietnamese error instead of 500.
/// Uses real EF Core migrations (MigrateAsync) on SQLite + a real LocalFileStorageService
/// against a temp webroot + a real IMemoryCache for CatalogSuggestCache invalidation checks.
/// </summary>
public class AuditFix_ISSUE_CATALOG_015_Tests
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
        public string? Action(UrlActionContext actionContext)
            => $"/{actionContext.Controller}/{actionContext.Action}";
        public string? Content(string? contentPath) => contentPath ?? "";
        public bool IsLocalUrl(string? url) => !string.IsNullOrEmpty(url) && url.StartsWith('/');
        public string? Link(string? routeName, object? values) => "/";
        public string? RouteUrl(UrlRouteContext routeContext) => "/";
    }

    /// <summary>
    /// Real LocalFileStorageService wrapper recording saves/deletes and allowing a hook
    /// that simulates a concurrent DB mutation while an upload is being persisted.
    /// </summary>
    private sealed class RecordingFileStorage : IFileStorageService
    {
        private readonly LocalFileStorageService _inner;
        public RecordingFileStorage(LocalFileStorageService inner) => _inner = inner;
        public List<string> SavedUrls { get; } = new();
        public List<string> DeletedUrls { get; } = new();
        public Func<string, Task>? OnSave { get; set; }

        public async Task<string> SaveFileAsync(FileUploadData file, string folderName)
        {
            var url = await _inner.SaveFileAsync(file, folderName);
            SavedUrls.Add(url);
            if (OnSave is not null) await OnSave(url);
            return url;
        }

        public async Task DeleteFileAsync(string filePath)
        {
            DeletedUrls.Add(filePath);
            await _inner.DeleteFileAsync(filePath);
        }
    }

    private sealed class Env : IAsyncDisposable
    {
        public required SqliteConnection Connection { get; init; }
        public required ServiceProvider Services { get; init; }
        public required AppDbContext Db { get; init; }
        public required string WebRoot { get; init; }
        public required RecordingFileStorage Storage { get; init; }
        public required IMemoryCache Cache { get; init; }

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
        services.AddMemoryCache();
        services.AddDbContext<AppDbContext>(o => o.UseSqlite(connection));
        services.AddIdentity<AppUser, IdentityRole>()
            .AddEntityFrameworkStores<AppDbContext>()
            .AddDefaultTokenProviders();
        services.AddHttpContextAccessor();

        var sp = services.BuildServiceProvider();
        var db = sp.GetRequiredService<AppDbContext>();
        await db.Database.MigrateAsync();
        // Production SQLite enforces FKs; make the test connection explicit as well.
        await db.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys = ON;");

        var webRoot = Path.Combine(Path.GetTempPath(), "tainghevn-catalog015-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(webRoot);
        Directory.CreateDirectory(Path.Combine(webRoot, "user-uploads", "products"));

        return new Env
        {
            Connection = connection,
            Services = sp,
            Db = db,
            WebRoot = webRoot,
            Storage = new RecordingFileStorage(new LocalFileStorageService(new StubWebHostEnvironment(webRoot))),
            Cache = sp.GetRequiredService<IMemoryCache>()
        };
    }

    private static ProductsController CreateController(Env env)
    {
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.NameIdentifier, "admin-catalog-015"),
                new Claim(ClaimTypes.Name, "admin-catalog015@test.vn"),
                new Claim(ClaimTypes.Role, "Admin")
            }, "TestAuth")),
            RequestServices = env.Services
        };
        http.Request.ContentType = "application/x-www-form-urlencoded";
        http.Request.Body = new MemoryStream();

        var accessor = new HttpContextAccessor { HttpContext = http };
        var controller = new ProductsController(
            new ProductRepository(env.Db),
            env.Storage,
            env.Db,
            env.Services.GetRequiredService<UserManager<AppUser>>(),
            new AuditLogger(env.Db, accessor),
            new StockService(env.Db, env.Cache),
            null);
        var actionContext = new ActionContext(http, new RouteData(), new ActionDescriptor());
        controller.ControllerContext = new ControllerContext { HttpContext = http };
        controller.TempData = new TempDataDictionary(http, new DummyTempDataProvider());
        controller.Url = new SimpleUrlHelper(actionContext);
        return controller;
    }

    private static IFormFile JpegFile(string fileName)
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
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToArray()!;
    }

    private static async Task<Category> SeedCategoryAsync(Env env, string name, int sortOrder = 1)
    {
        var category = new Category { Name = name, SortOrder = sortOrder };
        env.Db.Categories.Add(category);
        await env.Db.SaveChangesAsync();
        return category;
    }

    private static async Task<Product> SeedProductAsync(
        Env env, string name, long price, int stock, int? categoryId,
        string? imageUrl = null, string? galleryUrl = null)
    {
        var product = new Product
        {
            Name = name,
            Brand = "CAT015Brand",
            Price = price,
            Stock = stock,
            CategoryId = categoryId,
            ImageUrl = imageUrl,
            Description = "Mô tả gốc CAT015"
        };
        if (galleryUrl is not null)
            product.Images.Add(new ProductImage { ImageUrl = galleryUrl, SortOrder = 0 });
        env.Db.Products.Add(product);
        await env.Db.SaveChangesAsync();
        return product;
    }

    private static (CatalogSuggestSnapshot Snapshot, string Key) WarmSuggestCache(Env env)
    {
        var key = "suggest:cat015:" + Guid.NewGuid().ToString("N");
        var snapshot = CatalogSuggestCache.Capture(env.Cache);
        Assert.True(CatalogSuggestCache.SetIfCurrent(
            env.Cache, snapshot, key, new List<string> { "warm" }, TimeSpan.FromMinutes(2)));
        Assert.True(env.Cache.TryGetValue(key, out _));
        return (snapshot, key);
    }

    private static void AssertCacheStillWarm(Env env, (CatalogSuggestSnapshot Snapshot, string Key) warmed)
    {
        Assert.True(env.Cache.TryGetValue(warmed.Key, out _));
        Assert.False(warmed.Snapshot.Token.IsCancellationRequested);
        Assert.Equal(warmed.Snapshot.Version, CatalogSuggestCache.Capture(env.Cache).Version);
    }

    private static void AssertCacheInvalidated(Env env, (CatalogSuggestSnapshot Snapshot, string Key) warmed)
    {
        Assert.False(env.Cache.TryGetValue(warmed.Key, out _));
        Assert.True(warmed.Snapshot.Token.IsCancellationRequested);
        Assert.Equal(warmed.Snapshot.Version + 1, CatalogSuggestCache.Capture(env.Cache).Version);
    }

    private static string AssertCategoryModelStateError(ProductsController controller, string expectedFragment = "Danh mục không tồn tại")
    {
        Assert.False(controller.ModelState.IsValid);
        Assert.True(controller.ModelState.TryGetValue(nameof(Product.CategoryId), out var entry),
            "Expected a ModelState error keyed on CategoryId.");
        var messages = entry!.Errors.Select(e => e.ErrorMessage).ToList();
        Assert.Contains(messages, m => m.Contains(expectedFragment, StringComparison.Ordinal));
        return string.Join(" | ", messages);
    }

    private static List<Category> ViewDataCategories(Controller controller)
        => Assert.IsAssignableFrom<IEnumerable<Category>>(controller.ViewData["Categories"]).ToList();

    private static async Task DeleteCategoryRowAsync(Env env, int categoryId)
        => await env.Db.Database.ExecuteSqlRawAsync("DELETE FROM Categories WHERE Id = {0}", categoryId);

    private static string ResolveRepoFile(params string[] relativePath)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(new[] { dir.FullName }.Concat(relativePath).ToArray());
            if (File.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        throw new FileNotFoundException("Repo file not found for test: " + string.Join('/', relativePath));
    }

    // =========================================================================
    // Invalid CategoryId on Create: friendly View, no row/files/cache mutation
    // =========================================================================

    [Fact]
    public async Task Create_InvalidCategoryId_ReturnsViewWithError_NoRowNoFilesNoCacheInvalidation()
    {
        await using var env = await CreateEnvAsync();
        var category = await SeedCategoryAsync(env, "CAT015 Valid Category");
        env.Db.ChangeTracker.Clear();
        var warmed = WarmSuggestCache(env);

        var product = new Product
        {
            Name = "CAT015 Invalid Create",
            Brand = "CAT015Brand",
            Price = 1_500_000,
            Stock = 3,
            CategoryId = 999_999,
            Description = "Mô tả giữ nguyên",
            TechSpecsJson = "{\"Driver\":\"40mm\"}"
        };
        var controller = CreateController(env);

        var result = await controller.Create(product, JpegFile("cat015-main.jpg"), new List<IFormFile> { JpegFile("cat015-g1.jpg") });

        var view = Assert.IsType<ViewResult>(result);
        AssertCategoryModelStateError(controller);
        var model = Assert.IsType<Product>(view.Model);
        Assert.Equal("CAT015 Invalid Create", model.Name);
        Assert.Equal("CAT015Brand", model.Brand);
        Assert.Equal(1_500_000, model.Price);
        Assert.Equal(3, model.Stock);
        Assert.Equal(999_999, model.CategoryId);
        Assert.Equal("Mô tả giữ nguyên", model.Description);
        Assert.Equal("{\"Driver\":\"40mm\"}", model.TechSpecsJson);
        Assert.Contains(ViewDataCategories(controller), c => c.Id == category.Id && c.Name == "CAT015 Valid Category");

        Assert.Null(controller.TempData["Success"]);
        Assert.Empty(env.Storage.SavedUrls);
        Assert.Empty(env.Storage.DeletedUrls);
        Assert.Empty(ProductUploadFiles(env));
        Assert.Equal(0, await env.Db.Products.AsNoTracking().CountAsync(p => p.Name == "CAT015 Invalid Create"));
        Assert.Equal(0, await env.Db.ProductImages.AsNoTracking().CountAsync());
        Assert.Equal(0, await env.Db.StockLogs.AsNoTracking().CountAsync());
        AssertCacheStillWarm(env, warmed);
    }

    // =========================================================================
    // Invalid CategoryId on Edit: friendly View, existing row/files untouched
    // =========================================================================

    [Fact]
    public async Task Edit_InvalidCategoryId_ReturnsViewWithError_ExistingRowFilesUnchanged_NoCacheInvalidation()
    {
        await using var env = await CreateEnvAsync();
        var categoryA = await SeedCategoryAsync(env, "CAT015 Cat A");
        var categoryB = await SeedCategoryAsync(env, "CAT015 Cat B", sortOrder: 2);
        const string oldMain = "/user-uploads/products/cat015-old-main.jpg";
        const string oldGallery = "/user-uploads/products/cat015-old-gallery.jpg";
        WriteUpload(env, oldMain);
        WriteUpload(env, oldGallery);
        var seeded = await SeedProductAsync(env, "CAT015 Existing", 1_000_000, 4, categoryA.Id, oldMain, oldGallery);
        var existingId = seeded.Id;
        var stamp = seeded.ConcurrencyStamp;
        env.Db.ChangeTracker.Clear();
        var warmed = WarmSuggestCache(env);

        var posted = new Product
        {
            Id = existingId,
            ConcurrencyStamp = stamp,
            Name = "CAT015 Tampered Name",
            Brand = "CAT015ChangedBrand",
            Price = 1_200_000,
            Stock = 4,
            CategoryId = 999_999,
            Description = "Mô tả mới",
            ImageUrl = oldMain
        };
        var controller = CreateController(env);

        var result = await controller.Edit(existingId, posted, JpegFile("cat015-edit-new.jpg"), new List<IFormFile> { JpegFile("cat015-edit-gallery.jpg") });

        var view = Assert.IsType<ViewResult>(result);
        AssertCategoryModelStateError(controller);
        var model = Assert.IsType<Product>(view.Model);
        Assert.Equal("CAT015 Tampered Name", model.Name);
        Assert.Equal("CAT015ChangedBrand", model.Brand);
        Assert.Equal(1_200_000, model.Price);
        Assert.Equal(999_999, model.CategoryId);
        Assert.Contains(ViewDataCategories(controller), c => c.Id == categoryA.Id);
        Assert.Contains(ViewDataCategories(controller), c => c.Id == categoryB.Id);
        // Existing gallery images must be repopulated for the re-rendered form.
        Assert.Contains(model.Images, i => i.ImageUrl == oldGallery);

        Assert.Null(controller.TempData["Success"]);
        Assert.Empty(env.Storage.SavedUrls);
        Assert.Empty(env.Storage.DeletedUrls);
        Assert.Equal(new[] { "cat015-old-gallery.jpg", "cat015-old-main.jpg" }, ProductUploadFiles(env));
        Assert.True(UploadExists(env, oldMain));
        Assert.True(UploadExists(env, oldGallery));

        env.Db.ChangeTracker.Clear();
        var saved = await env.Db.Products.AsNoTracking().SingleAsync(p => p.Id == existingId);
        Assert.Equal("CAT015 Existing", saved.Name);
        Assert.Equal("CAT015Brand", saved.Brand);
        Assert.Equal(1_000_000, saved.Price);
        Assert.Equal(categoryA.Id, saved.CategoryId);
        Assert.Equal("Mô tả gốc CAT015", saved.Description);
        Assert.Equal(oldMain, saved.ImageUrl);
        Assert.Equal(1, await env.Db.ProductImages.AsNoTracking().CountAsync(i => i.ProductId == existingId));
        Assert.Equal(0, await env.Db.StockLogs.AsNoTracking().CountAsync());
        AssertCacheStillWarm(env, warmed);
    }

    // =========================================================================
    // Race: Category disappears between validation and SaveChanges (Create)
    // =========================================================================

    [Fact]
    public async Task Create_CategoryDeletedRaceOnSaveChanges_ReturnsViewFriendly_CleansFilesAndRollsBack_NoCacheInvalidation()
    {
        await using var env = await CreateEnvAsync();
        var category = await SeedCategoryAsync(env, "CAT015 Race Category");
        var categoryId = category.Id;
        env.Db.ChangeTracker.Clear();
        var warmed = WarmSuggestCache(env);

        var triggered = false;
        env.Storage.OnSave = async _ =>
        {
            if (triggered) return;
            triggered = true;
            // Simulates a concurrent admin deleting the category after validation passed.
            await DeleteCategoryRowAsync(env, categoryId);
        };

        var product = new Product
        {
            Name = "CAT015 Race Create",
            Brand = "CAT015Brand",
            Price = 2_000_000,
            Stock = 5,
            CategoryId = categoryId
        };
        var controller = CreateController(env);

        var result = await controller.Create(product, JpegFile("cat015-race-main.jpg"), new List<IFormFile> { JpegFile("cat015-race-g1.jpg") });

        Assert.True(triggered);
        var view = Assert.IsType<ViewResult>(result);
        AssertCategoryModelStateError(controller);
        var model = Assert.IsType<Product>(view.Model);
        Assert.Equal("CAT015 Race Create", model.Name);
        Assert.Equal(2_000_000, model.Price);
        Assert.Equal(5, model.Stock);
        Assert.Equal(categoryId, model.CategoryId);
        // Upload now runs BEFORE BeginTransactionAsync (so disk I/O never holds SQLite write lock),
        // meaning the concurrent category delete commits outside our transaction and stays deleted.
        Assert.DoesNotContain(ViewDataCategories(controller), c => c.Id == categoryId);
        Assert.Null(controller.TempData["Success"]);

        // Rolled back: product/images/stock not inserted, uploaded files cleaned up.
        Assert.Equal(0, await env.Db.Categories.AsNoTracking().CountAsync(c => c.Id == categoryId));
        Assert.Equal(0, await env.Db.Products.AsNoTracking().CountAsync(p => p.Name == "CAT015 Race Create"));
        Assert.Equal(0, await env.Db.ProductImages.AsNoTracking().CountAsync());
        Assert.Equal(0, await env.Db.StockLogs.AsNoTracking().CountAsync());
        Assert.NotEmpty(env.Storage.SavedUrls);
        Assert.Equal(env.Storage.SavedUrls.OrderBy(x => x), env.Storage.DeletedUrls.OrderBy(x => x));
        Assert.Empty(ProductUploadFiles(env));
        AssertCacheStillWarm(env, warmed);
    }

    // =========================================================================
    // Race: Category disappears between validation and SaveChanges (Edit)
    // =========================================================================

    [Fact]
    public async Task Edit_CategoryDeletedRaceOnSaveChanges_ReturnsViewFriendly_RollsBackCleansFiles_NoCacheInvalidation()
    {
        await using var env = await CreateEnvAsync();
        var categoryA = await SeedCategoryAsync(env, "CAT015 Race A");
        var categoryB = await SeedCategoryAsync(env, "CAT015 Race B", sortOrder: 2);
        const string oldMain = "/user-uploads/products/cat015-race-old-main.jpg";
        const string oldGallery = "/user-uploads/products/cat015-race-old-gallery.jpg";
        WriteUpload(env, oldMain);
        WriteUpload(env, oldGallery);
        // Existing product has no category; admin selects existing Category A.
        // Category A is deleted after validation; UPDATE sets CategoryId=A -> FK violation.
        var seeded = await SeedProductAsync(env, "CAT015 Race Existing", 1_000_000, 5, null, oldMain, oldGallery);
        var existingId = seeded.Id;
        var stamp = seeded.ConcurrencyStamp;
        env.Db.ChangeTracker.Clear();
        var warmed = WarmSuggestCache(env);

        var triggered = false;
        env.Storage.OnSave = async _ =>
        {
            if (triggered) return;
            triggered = true;
            await DeleteCategoryRowAsync(env, categoryA.Id);
        };

        var posted = new Product
        {
            Id = existingId,
            ConcurrencyStamp = stamp,
            Name = "CAT015 Race Edited",
            Brand = "CAT015Brand",
            Price = 1_300_000,
            Stock = 5,
            CategoryId = categoryA.Id,
            Description = "Mô tả race",
            ImageUrl = oldMain
        };
        var controller = CreateController(env);

        var result = await controller.Edit(existingId, posted, JpegFile("cat015-race-edit-main.jpg"), new List<IFormFile> { JpegFile("cat015-race-edit-gallery.jpg") });

        Assert.True(triggered);
        var view = Assert.IsType<ViewResult>(result);
        AssertCategoryModelStateError(controller);
        var model = Assert.IsType<Product>(view.Model);
        Assert.Equal("CAT015 Race Edited", model.Name);
        Assert.Equal(1_300_000, model.Price);
        Assert.Equal(categoryA.Id, model.CategoryId);
        // Upload runs before BeginTransactionAsync, so concurrent delete of categoryA commits outside
        // our transaction while categoryB remains intact and product edits roll back cleanly.
        Assert.DoesNotContain(ViewDataCategories(controller), c => c.Id == categoryA.Id);
        Assert.Contains(ViewDataCategories(controller), c => c.Id == categoryB.Id);
        Assert.Contains(model.Images, i => i.ImageUrl == oldGallery);
        Assert.Null(controller.TempData["Success"]);

        // Rolled back: product unchanged, only old files remain.
        Assert.Equal(0, await env.Db.Categories.AsNoTracking().CountAsync(c => c.Id == categoryA.Id));
        Assert.Equal(1, await env.Db.Categories.AsNoTracking().CountAsync(c => c.Id == categoryB.Id));
        Assert.Equal(2, env.Storage.SavedUrls.Count);
        Assert.Equal(env.Storage.SavedUrls.OrderBy(x => x), env.Storage.DeletedUrls.OrderBy(x => x));
        Assert.Equal(new[] { "cat015-race-old-gallery.jpg", "cat015-race-old-main.jpg" }, ProductUploadFiles(env));
        Assert.True(UploadExists(env, oldMain));
        Assert.True(UploadExists(env, oldGallery));

        env.Db.ChangeTracker.Clear();
        var saved = await env.Db.Products.AsNoTracking().SingleAsync(p => p.Id == existingId);
        Assert.Equal("CAT015 Race Existing", saved.Name);
        Assert.Null(saved.CategoryId);
        Assert.Equal(1_000_000, saved.Price);
        Assert.Equal(oldMain, saved.ImageUrl);
        Assert.Equal(1, await env.Db.ProductImages.AsNoTracking().CountAsync(i => i.ProductId == existingId && i.ImageUrl == oldGallery));
        Assert.Equal(0, await env.Db.StockLogs.AsNoTracking().CountAsync());
        AssertCacheStillWarm(env, warmed);
    }

    // =========================================================================
    // Null category remains accepted (Create + Edit)
    // =========================================================================

    [Fact]
    public async Task Create_NullCategoryId_IsAccepted_AndInvalidatesCache()
    {
        await using var env = await CreateEnvAsync();
        var warmed = WarmSuggestCache(env);
        var product = new Product
        {
            Name = "CAT015 Null Category Create",
            Brand = "CAT015Brand",
            Price = 900_000,
            Stock = 2,
            CategoryId = null
        };
        var controller = CreateController(env);

        var result = await controller.Create(product, null, null);

        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal("Index", redirect.ActionName);
        Assert.Equal("Products", redirect.ControllerName);
        Assert.Equal("Admin", redirect.RouteValues?["area"]);
        Assert.True(controller.ModelState.IsValid);
        Assert.NotNull(controller.TempData["Success"]);
        var saved = await env.Db.Products.AsNoTracking().SingleAsync(p => p.Name == "CAT015 Null Category Create");
        Assert.Null(saved.CategoryId);
        AssertCacheInvalidated(env, warmed);
    }

    [Fact]
    public async Task Create_ValidExistingCategory_IsAccepted_AndInvalidatesCache()
    {
        await using var env = await CreateEnvAsync();
        var category = await SeedCategoryAsync(env, "CAT015 Valid Save Category");
        env.Db.ChangeTracker.Clear();
        var warmed = WarmSuggestCache(env);
        var product = new Product
        {
            Name = "CAT015 Valid Category Create",
            Brand = "CAT015Brand",
            Price = 1_100_000,
            Stock = 4,
            CategoryId = category.Id
        };
        var controller = CreateController(env);

        var result = await controller.Create(product, null, null);

        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal("Index", redirect.ActionName);
        Assert.Equal("Products", redirect.ControllerName);
        Assert.Equal("Admin", redirect.RouteValues?["area"]);
        Assert.True(controller.ModelState.IsValid);
        Assert.NotNull(controller.TempData["Success"]);
        var saved = await env.Db.Products.AsNoTracking().SingleAsync(p => p.Name == "CAT015 Valid Category Create");
        Assert.Equal(category.Id, saved.CategoryId);
        AssertCacheInvalidated(env, warmed);
    }

    [Fact]
    public async Task Edit_NullCategoryId_IsAccepted_AndClearsCategory()
    {
        await using var env = await CreateEnvAsync();
        var category = await SeedCategoryAsync(env, "CAT015 Clear Category");
        var seeded = await SeedProductAsync(env, "CAT015 Edit Clear Category", 1_000_000, 3, category.Id);
        var existingId = seeded.Id;
        var stamp = seeded.ConcurrencyStamp;
        env.Db.ChangeTracker.Clear();
        var warmed = WarmSuggestCache(env);

        var posted = new Product
        {
            Id = existingId,
            ConcurrencyStamp = stamp,
            Name = "CAT015 Edit Clear Category",
            Brand = "CAT015Brand",
            Price = 1_000_000,
            Stock = 3,
            CategoryId = null
        };
        var controller = CreateController(env);

        var result = await controller.Edit(existingId, posted, null, null);

        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal("Index", redirect.ActionName);
        Assert.Equal("Products", redirect.ControllerName);
        Assert.Equal("Admin", redirect.RouteValues?["area"]);
        Assert.True(controller.ModelState.IsValid);
        Assert.NotNull(controller.TempData["Success"]);
        env.Db.ChangeTracker.Clear();
        var saved = await env.Db.Products.AsNoTracking().SingleAsync(p => p.Id == existingId);
        Assert.Null(saved.CategoryId);
        AssertCacheInvalidated(env, warmed);
    }

    [Fact]
    public async Task Edit_ValidExistingCategory_IsAccepted_AndInvalidatesCache()
    {
        await using var env = await CreateEnvAsync();
        var categoryA = await SeedCategoryAsync(env, "CAT015 Edit Cat A");
        var categoryB = await SeedCategoryAsync(env, "CAT015 Edit Cat B", sortOrder: 2);
        var seeded = await SeedProductAsync(env, "CAT015 Edit Valid Category", 1_000_000, 3, categoryA.Id);
        var existingId = seeded.Id;
        var stamp = seeded.ConcurrencyStamp;
        env.Db.ChangeTracker.Clear();
        var warmed = WarmSuggestCache(env);

        var posted = new Product
        {
            Id = existingId,
            ConcurrencyStamp = stamp,
            Name = "CAT015 Edit Valid Category Updated",
            Brand = "CAT015Brand",
            Price = 1_400_000,
            Stock = 3,
            CategoryId = categoryB.Id
        };
        var controller = CreateController(env);

        var result = await controller.Edit(existingId, posted, null, null);

        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal("Index", redirect.ActionName);
        Assert.Equal("Products", redirect.ControllerName);
        Assert.Equal("Admin", redirect.RouteValues?["area"]);
        Assert.True(controller.ModelState.IsValid);
        Assert.NotNull(controller.TempData["Success"]);
        env.Db.ChangeTracker.Clear();
        var saved = await env.Db.Products.AsNoTracking().SingleAsync(p => p.Id == existingId);
        Assert.Equal(categoryB.Id, saved.CategoryId);
        Assert.Equal("CAT015 Edit Valid Category Updated", saved.Name);
        Assert.Equal(1_400_000, saved.Price);
        AssertCacheInvalidated(env, warmed);
    }

    // =========================================================================
    // View contract: CategoryId error is rendered and selected value preserved
    // =========================================================================

    [Fact]
    public void Views_CreateAndEdit_DisplayCategoryValidationError_AndPreserveSelectedOption()
    {
        var createView = File.ReadAllText(ResolveRepoFile("TaiNgheVN.Web", "Views", "Products", "Create.cshtml"));
        var editView = File.ReadAllText(ResolveRepoFile("TaiNgheVN.Web", "Views", "Products", "Edit.cshtml"));

        foreach (var view in new[] { createView, editView })
        {
            Assert.Contains("<select asp-for=\"CategoryId\"", view);
            Assert.Contains("asp-validation-for=\"CategoryId\"", view);
            Assert.Matches("selected=\"@\\(Model\\??\\.CategoryId == c\\.Id\\)\"", view);
            Assert.Contains("foreach (var c in categories)", view);
        }
    }

    [Fact]
    public async Task CreateGet_ReturnsCategories_AndCategorySelectionIsNullModelSafe()
    {
        await using var env = await CreateEnvAsync();
        var category = await SeedCategoryAsync(env, "CAT015 Create GET Category");
        env.Db.ChangeTracker.Clear();
        var controller = CreateController(env);

        var result = await controller.Create();

        var view = Assert.IsType<ViewResult>(result);
        Assert.Contains(ViewDataCategories(controller), c => c.Id == category.Id && c.Name == "CAT015 Create GET Category");

        var createView = File.ReadAllText(ResolveRepoFile("TaiNgheVN.Web", "Views", "Products", "Create.cshtml"));
        if (view.Model is null)
        {
            // GET Create renders with ViewData.Model == null; every Model.CategoryId access must be null-safe.
            Assert.Matches(@"selected=""@\(Model\?\.CategoryId == c\.Id\)""", createView);
            Assert.False(Regex.IsMatch(createView, @"\bModel\s*\.\s*CategoryId\b"),
                "Create.cshtml dereferences Model.CategoryId without null-conditional access while Create() GET passes no model.");
        }
        else
        {
            Assert.IsType<Product>(view.Model);
        }
    }
}

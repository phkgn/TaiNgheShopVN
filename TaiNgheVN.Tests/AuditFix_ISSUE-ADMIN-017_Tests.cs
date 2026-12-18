using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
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
using TaiNgheVN.Infrastructure.Services;
using TaiNgheVN.Web.Areas.Admin.Controllers;
using TaiNgheVN.Web.Services;

namespace TaiNgheVN.Tests;

/// <summary>
/// Regression tests for ISSUE-ADMIN-017:
/// Banner Create/Edit/Delete must not modify disk files before the DB change commits.
/// Edit keeps the old image until after SaveChanges/commit, and compensates by deleting
/// the newly uploaded file if the DB write/audit fails. Create compensates on DB failure.
/// Delete commits row removal first and treats file cleanup as best-effort (logged, non-fatal).
/// Uses real SQLite migrations (MigrateAsync), real LocalFileStorageService against a temp
/// webroot, and real SQLite triggers to force DB failures; never EnsureCreated.
/// </summary>
public class AuditFix_ISSUE_ADMIN_017_Tests
{
    private static readonly byte[] JpegBytes =
    {
        0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0x00, 0x01
    };

    // =========================================================================
    // Create: DB failure must clean up the newly written upload; success keeps it.
    // =========================================================================

    [Fact]
    public async Task Create_BannerInsertFails_DeletesNewlyUploadedFile_AndPersistsNoRow()
    {
        await using var env = await Env.CreateAsync();
        await env.InstallTriggerAsync(
            "CREATE TRIGGER fail_banner_insert BEFORE INSERT ON Banners " +
            "BEGIN SELECT RAISE(ABORT, 'forced banner insert failure'); END;");

        using (var scope = env.Services.CreateScope())
        {
            var controller = env.CreateController(scope.ServiceProvider);
            var ex = await Record.ExceptionAsync(() => controller.Create(
                new Banner { Title = "AF-017 Create Insert Fail", IsActive = true, SortOrder = 1 },
                Image("new-banner.jpg")));

            Assert.IsAssignableFrom<DbUpdateException>(ex);
            Assert.Null(controller.TempData["Success"]);
        }

        Assert.Equal(0, await env.BannerCountAsync());
        Assert.Equal(0, await env.AuditCountAsync());
        Assert.Empty(BannerUploadFiles(env));
        var saved = Assert.Single(env.Storage.SavedUrls);
        Assert.Contains(saved, env.Storage.DeletedUrls);
    }

    [Fact]
    public async Task Create_AuditFailure_RollsBackBanner_AndDeletesNewlyUploadedFile()
    {
        await using var env = await Env.CreateAsync();
        await env.InstallTriggerAsync(AuditFailureTriggerSql);

        using (var scope = env.Services.CreateScope())
        {
            var controller = env.CreateController(scope.ServiceProvider);
            var ex = await Record.ExceptionAsync(() => controller.Create(
                new Banner { Title = "AF-017 Create Audit Fail", IsActive = true, SortOrder = 2 },
                Image("new-audit-fail.jpg")));

            Assert.IsAssignableFrom<DbUpdateException>(ex);
            Assert.Null(controller.TempData["Success"]);
        }

        Assert.Equal(0, await env.BannerCountAsync());
        Assert.Equal(0, await env.AuditCountAsync());
        Assert.Empty(BannerUploadFiles(env));
        var saved = Assert.Single(env.Storage.SavedUrls);
        Assert.Contains(saved, env.Storage.DeletedUrls);
    }

    [Fact]
    public async Task Create_Success_SavesUploadedFileAndRow()
    {
        await using var env = await Env.CreateAsync();

        using (var scope = env.Services.CreateScope())
        {
            var controller = env.CreateController(scope.ServiceProvider);
            var result = await controller.Create(
                new Banner { Title = "AF-017 Create OK", IsActive = true, SortOrder = 3 },
                Image("new-ok.jpg"));

            Assert.IsType<RedirectToActionResult>(result);
            Assert.NotNull(controller.TempData["Success"]);
        }

        var saved = Assert.Single(env.Storage.SavedUrls);
        var stored = await env.GetSingleBannerAsync();
        Assert.Equal(saved, stored.ImageUrl);
        Assert.True(UploadExists(env, saved));
        Assert.Equal(new[] { saved }, env.Storage.SavedUrls);
        Assert.Empty(env.Storage.DeletedUrls);
        Assert.Equal(1, await env.AuditCountAsync());
    }

    // =========================================================================
    // Edit: failures keep old file/DB row and remove the new upload; success
    // deletes the old file only after the new URL is committed.
    // =========================================================================

    [Fact]
    public async Task Edit_UpdateFails_KeepsOldFileAndDbRow_AndDeletesNewlyUploadedFile()
    {
        await using var env = await Env.CreateAsync();
        const string oldUrl = "/user-uploads/banners/old-edit-update.jpg";
        WriteUpload(env, oldUrl);
        var id = await env.SeedBannerAsync("AF-017 Edit Update Fail", oldUrl);
        await env.InstallTriggerAsync(
            "CREATE TRIGGER fail_banner_update BEFORE UPDATE ON Banners " +
            "BEGIN SELECT RAISE(ABORT, 'forced banner update failure'); END;");

        using (var scope = env.Services.CreateScope())
        {
            var controller = env.CreateController(scope.ServiceProvider);
            var ex = await Record.ExceptionAsync(() => controller.Edit(
                id,
                BuildEditBanner(id, "AF-017 Edit Changed", imageUrl: null),
                Image("new-edit-update.jpg")));

            Assert.IsAssignableFrom<DbUpdateException>(ex);
            Assert.Null(controller.TempData["Success"]);
        }

        var reloaded = await env.GetBannerAsync(id);
        Assert.NotNull(reloaded);
        Assert.Equal("AF-017 Edit Update Fail", reloaded!.Title);
        Assert.Equal(oldUrl, reloaded.ImageUrl);
        Assert.Equal(0, await env.AuditCountAsync());

        Assert.True(UploadExists(env, oldUrl));
        Assert.Equal(new[] { "old-edit-update.jpg" }, BannerUploadFiles(env));
        var saved = Assert.Single(env.Storage.SavedUrls);
        Assert.Contains(saved, env.Storage.DeletedUrls);
        Assert.DoesNotContain(oldUrl, env.Storage.DeletedUrls);
    }

    [Fact]
    public async Task Edit_AuditFailure_RollsBackWrite_KeepsOldFile_AndDeletesNewlyUploadedFile()
    {
        await using var env = await Env.CreateAsync();
        const string oldUrl = "/user-uploads/banners/old-edit-audit.jpg";
        WriteUpload(env, oldUrl);
        var id = await env.SeedBannerAsync("AF-017 Edit Audit Fail", oldUrl);
        await env.InstallTriggerAsync(AuditFailureTriggerSql);

        using (var scope = env.Services.CreateScope())
        {
            var controller = env.CreateController(scope.ServiceProvider);
            var ex = await Record.ExceptionAsync(() => controller.Edit(
                id,
                BuildEditBanner(id, "AF-017 Edit Audit Changed", imageUrl: null),
                Image("new-edit-audit.jpg")));

            Assert.IsAssignableFrom<DbUpdateException>(ex);
            Assert.Null(controller.TempData["Success"]);
        }

        var reloaded = await env.GetBannerAsync(id);
        Assert.NotNull(reloaded);
        Assert.Equal("AF-017 Edit Audit Fail", reloaded!.Title);
        Assert.Equal(oldUrl, reloaded.ImageUrl);
        Assert.Equal(0, await env.AuditCountAsync());

        Assert.True(UploadExists(env, oldUrl));
        Assert.Equal(new[] { "old-edit-audit.jpg" }, BannerUploadFiles(env));
        var saved = Assert.Single(env.Storage.SavedUrls);
        Assert.Contains(saved, env.Storage.DeletedUrls);
        Assert.DoesNotContain(oldUrl, env.Storage.DeletedUrls);
    }

    [Fact]
    public async Task Edit_Success_PersistsNewImageBeforeDeletingOldFile()
    {
        await using var env = await Env.CreateAsync();
        const string oldUrl = "/user-uploads/banners/old-edit-ok.jpg";
        WriteUpload(env, oldUrl);
        var id = await env.SeedBannerAsync("AF-017 Edit OK", oldUrl);

        string? observedImageUrlDuringOldDelete = null;
        env.Storage.OnDelete = async _ =>
        {
            var current = await env.GetBannerAsync(id);
            observedImageUrlDuringOldDelete = current?.ImageUrl;
        };

        using (var scope = env.Services.CreateScope())
        {
            var controller = env.CreateController(scope.ServiceProvider);
            var result = await controller.Edit(
                id,
                BuildEditBanner(id, "AF-017 Edit OK Updated", imageUrl: null),
                Image("new-edit-ok.jpg"));

            Assert.IsType<RedirectToActionResult>(result);
            Assert.NotNull(controller.TempData["Success"]);
        }

        var newUrl = Assert.Single(env.Storage.SavedUrls);
        var reloaded = await env.GetBannerAsync(id);
        Assert.NotNull(reloaded);
        Assert.Equal("AF-017 Edit OK Updated", reloaded!.Title);
        Assert.Equal(newUrl, reloaded.ImageUrl);

        Assert.Equal(new[] { oldUrl }, env.Storage.DeletedUrls);
        Assert.Equal(newUrl, observedImageUrlDuringOldDelete);
        Assert.False(UploadExists(env, oldUrl));
        Assert.True(UploadExists(env, newUrl));
        Assert.Equal(new[] { Path.GetFileName(newUrl) }, BannerUploadFiles(env));

        var log = await env.GetSingleAuditLogAsync();
        Assert.Equal("Update", log.Action);
        Assert.Equal("Banner", log.EntityName);
        Assert.Equal(id.ToString(), log.EntityId);
        using var newDoc = JsonDocument.Parse(log.NewValuesJson!);
        Assert.Equal(newUrl, newDoc.RootElement.GetProperty("ImageUrl").GetString());
    }

    [Fact]
    public async Task Edit_OldFileDeleteThrowsAfterCommit_KeepsDbChangeAndStillSucceeds()
    {
        await using var env = await Env.CreateAsync();
        const string oldUrl = "/user-uploads/banners/old-edit-delete-throws.jpg";
        WriteUpload(env, oldUrl);
        var id = await env.SeedBannerAsync("AF-017 Edit Delete Throws", oldUrl);
        env.Storage.ThrowOnDelete = true;

        using (var scope = env.Services.CreateScope())
        {
            var controller = env.CreateController(scope.ServiceProvider);
            var result = await controller.Edit(
                id,
                BuildEditBanner(id, "AF-017 Edit Delete Throws Updated", imageUrl: null),
                Image("new-edit-delete-throws.jpg"));

            Assert.IsType<RedirectToActionResult>(result);
            Assert.NotNull(controller.TempData["Success"]);
        }

        var newUrl = Assert.Single(env.Storage.SavedUrls);
        var reloaded = await env.GetBannerAsync(id);
        Assert.NotNull(reloaded);
        Assert.Equal(newUrl, reloaded!.ImageUrl);
        Assert.True(UploadExists(env, newUrl));
        Assert.Equal(new[] { oldUrl }, env.Storage.DeletedUrls);
        Assert.Equal(1, await env.AuditCountAsync());
    }

    // =========================================================================
    // Delete: row removal commits before file deletion; file cleanup is best-effort.
    // =========================================================================

    [Fact]
    public async Task Delete_DbFailure_KeepsRowAndImageFileUnchanged()
    {
        await using var env = await Env.CreateAsync();
        const string imageUrl = "/user-uploads/banners/delete-db-fail.jpg";
        WriteUpload(env, imageUrl);
        var id = await env.SeedBannerAsync("AF-017 Delete DB Fail", imageUrl);
        await env.InstallTriggerAsync(AuditFailureTriggerSql);

        using (var scope = env.Services.CreateScope())
        {
            var controller = env.CreateController(scope.ServiceProvider);
            var ex = await Record.ExceptionAsync(() => controller.Delete(id));

            Assert.IsAssignableFrom<DbUpdateException>(ex);
            Assert.Null(controller.TempData["Success"]);
        }

        Assert.True(await env.BannerExistsAsync(id));
        Assert.Equal(0, await env.AuditCountAsync());
        Assert.True(UploadExists(env, imageUrl));
        Assert.Equal(new[] { "delete-db-fail.jpg" }, BannerUploadFiles(env));
        Assert.Empty(env.Storage.DeletedUrls);
    }

    [Fact]
    public async Task Delete_Success_RemovesRowBeforeDeletingImageFile()
    {
        await using var env = await Env.CreateAsync();
        const string imageUrl = "/user-uploads/banners/delete-ok.jpg";
        WriteUpload(env, imageUrl);
        var id = await env.SeedBannerAsync("AF-017 Delete OK", imageUrl);

        bool? rowPresentDuringFileDelete = null;
        env.Storage.OnDelete = async _ =>
        {
            rowPresentDuringFileDelete = await env.BannerExistsAsync(id);
        };

        using (var scope = env.Services.CreateScope())
        {
            var controller = env.CreateController(scope.ServiceProvider);
            var result = await controller.Delete(id);

            Assert.IsType<RedirectToActionResult>(result);
            Assert.NotNull(controller.TempData["Success"]);
        }

        Assert.False(await env.BannerExistsAsync(id));
        Assert.False(UploadExists(env, imageUrl));
        Assert.Equal(new[] { imageUrl }, env.Storage.DeletedUrls);
        Assert.False(rowPresentDuringFileDelete);

        var log = await env.GetSingleAuditLogAsync();
        Assert.Equal("Delete", log.Action);
        Assert.Equal("Banner", log.EntityName);
        Assert.Equal(id.ToString(), log.EntityId);
    }

    [Fact]
    public async Task Delete_FileDeleteThrowsAfterCommit_RemovesRowAndStillSucceeds()
    {
        await using var env = await Env.CreateAsync();
        const string imageUrl = "/user-uploads/banners/delete-throws.jpg";
        WriteUpload(env, imageUrl);
        var id = await env.SeedBannerAsync("AF-017 Delete Throws", imageUrl);
        env.Storage.ThrowOnDelete = true;

        using (var scope = env.Services.CreateScope())
        {
            var controller = env.CreateController(scope.ServiceProvider);
            var result = await controller.Delete(id);

            Assert.IsType<RedirectToActionResult>(result);
            Assert.NotNull(controller.TempData["Success"]);
        }

        Assert.False(await env.BannerExistsAsync(id));
        Assert.Equal(new[] { imageUrl }, env.Storage.DeletedUrls);
        Assert.True(UploadExists(env, imageUrl));
        var log = await env.GetSingleAuditLogAsync();
        Assert.Equal("Delete", log.Action);
    }

    // =========================================================================
    // Helpers & real-SQLite test host
    // =========================================================================

    private const string AuditFailureTriggerSql =
        "CREATE TRIGGER fail_audit_insert BEFORE INSERT ON AuditLogs " +
        "BEGIN SELECT RAISE(ABORT, 'forced audit failure'); END;";

    private static Banner BuildEditBanner(int id, string title, string? imageUrl) => new()
    {
        Id = id,
        Title = title,
        Subtitle = "Edited",
        LinkUrl = "/Products",
        ImageUrl = imageUrl,
        IsActive = true,
        SortOrder = 5
    };

    private static IFormFile Image(string fileName)
    {
        var stream = new MemoryStream(JpegBytes);
        return new FormFile(stream, 0, JpegBytes.Length, "imageFile", fileName);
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

    private static string[] BannerUploadFiles(Env env)
    {
        var dir = Path.Combine(env.WebRoot, "user-uploads", "banners");
        if (!Directory.Exists(dir)) return Array.Empty<string>();
        return Directory.GetFiles(dir)
            .Select(Path.GetFileName)
            .Where(n => !string.IsNullOrEmpty(n))
            .OrderBy(n => n)
            .ToArray()!;
    }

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

    /// <summary>
    /// Decorates the real LocalFileStorageService to record operations, allow a
    /// post-delete callback (ordering assertions) and inject a file-delete failure.
    /// </summary>
    private sealed class RecordingFileStorage : IFileStorageService
    {
        private readonly IFileStorageService _inner;

        public RecordingFileStorage(IFileStorageService inner) => _inner = inner;

        public List<string> SavedUrls { get; } = new();
        public List<string> DeletedUrls { get; } = new();
        public Func<string, Task>? OnDelete { get; set; }
        public bool ThrowOnDelete { get; set; }

        public async Task<string> SaveFileAsync(FileUploadData file, string folderName)
        {
            var url = await _inner.SaveFileAsync(file, folderName);
            SavedUrls.Add(url);
            return url;
        }

        public async Task DeleteFileAsync(string filePath)
        {
            DeletedUrls.Add(filePath);
            if (OnDelete is not null) await OnDelete(filePath);
            if (ThrowOnDelete) throw new IOException("forced file delete failure");
            await _inner.DeleteFileAsync(filePath);
        }
    }

    private sealed class Env : IAsyncDisposable
    {
        private readonly SqliteConnection _connection;
        private readonly ServiceProvider _services;
        private readonly IHttpContextAccessor _accessor;

        public string WebRoot { get; }
        public RecordingFileStorage Storage { get; }
        public IServiceProvider Services => _services;

        private Env(
            SqliteConnection connection,
            ServiceProvider services,
            IHttpContextAccessor accessor,
            string webRoot,
            RecordingFileStorage storage)
        {
            _connection = connection;
            _services = services;
            _accessor = accessor;
            WebRoot = webRoot;
            Storage = storage;
        }

        public static async Task<Env> CreateAsync()
        {
            var connection = new SqliteConnection("DataSource=:memory:");
            await connection.OpenAsync();

            var webRoot = Path.Combine(Path.GetTempPath(), "tainghevn-admin017-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(webRoot);
            Directory.CreateDirectory(Path.Combine(webRoot, "user-uploads", "banners"));

            var storage = new RecordingFileStorage(new LocalFileStorageService(new StubWebHostEnvironment(webRoot)));

            var services = new ServiceCollection();
            services.AddLogging();
            services.AddControllersWithViews();
            services.AddDbContext<AppDbContext>(o => o.UseSqlite(connection));
            services.AddMemoryCache();
            services.AddHttpContextAccessor();
            services.AddScoped<AuditLogger>();
            services.AddSingleton<IFileStorageService>(storage);

            var provider = services.BuildServiceProvider();
            using (var scope = provider.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                await db.Database.MigrateAsync();
                // AppDbContext.OnModelCreating seeds demo banners; clear them for deterministic tests.
                db.Banners.RemoveRange(db.Banners);
                await db.SaveChangesAsync();
            }

            var accessor = provider.GetRequiredService<IHttpContextAccessor>();
            return new Env(connection, provider, accessor, webRoot, storage);
        }

        public BannersController CreateController(IServiceProvider sp)
        {
            var http = new DefaultHttpContext { RequestServices = sp };
            http.User = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.NameIdentifier, "admin-admin017"),
                new Claim(ClaimTypes.Name, "admin017@test.vn"),
                new Claim(ClaimTypes.Role, "Admin")
            }, "TestAuth"));
            _accessor.HttpContext = http;

            var controller = ActivatorUtilities.CreateInstance<BannersController>(sp);
            controller.ControllerContext = new ControllerContext { HttpContext = http, RouteData = new RouteData() };
            controller.TempData = new TempDataDictionary(http, new DummyTempDataProvider());
            return controller;
        }

        public async Task<int> SeedBannerAsync(string title, string? imageUrl)
        {
            using var scope = _services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var banner = new Banner
            {
                Title = title,
                ImageUrl = imageUrl,
                IsActive = true,
                SortOrder = 1
            };
            db.Banners.Add(banner);
            await db.SaveChangesAsync();
            return banner.Id;
        }

        public async Task InstallTriggerAsync(string sql)
        {
            using var scope = _services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.Database.ExecuteSqlRawAsync(sql);
        }

        public async Task<Banner?> GetBannerAsync(int id)
        {
            using var scope = _services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            return await db.Banners.AsNoTracking().SingleOrDefaultAsync(b => b.Id == id);
        }

        public async Task<Banner> GetSingleBannerAsync()
        {
            using var scope = _services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            return await db.Banners.AsNoTracking().SingleAsync();
        }

        public async Task<bool> BannerExistsAsync(int id)
        {
            using var scope = _services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            return await db.Banners.AsNoTracking().AnyAsync(b => b.Id == id);
        }

        public async Task<int> BannerCountAsync()
        {
            using var scope = _services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            return await db.Banners.AsNoTracking().CountAsync();
        }

        public async Task<int> AuditCountAsync()
        {
            using var scope = _services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            return await db.AuditLogs.AsNoTracking().CountAsync();
        }

        public async Task<AuditLog> GetSingleAuditLogAsync()
        {
            using var scope = _services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            return await db.AuditLogs.AsNoTracking().SingleAsync();
        }

        public async ValueTask DisposeAsync()
        {
            await _services.DisposeAsync();
            await _connection.DisposeAsync();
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
}

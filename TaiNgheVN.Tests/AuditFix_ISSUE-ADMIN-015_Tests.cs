using System.Reflection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Core.Interfaces;
using TaiNgheVN.Core.Models;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Infrastructure.Repositories;
using TaiNgheVN.Web.Areas.Admin.Controllers;
using TaiNgheVN.Web.Controllers;
using TaiNgheVN.Web.Models;
using TaiNgheVN.Web.Services;

namespace TaiNgheVN.Tests;

/// <summary>
/// Regression tests for ISSUE-ADMIN-015:
/// Active/in-window banners must reach the storefront Home view, and every admin
/// banner mutation must invalidate the cached home page so changes are visible
/// immediately.
/// </summary>
public class AuditFix_ISSUE_ADMIN_015_Tests
{
    private const string HomeCacheKey = "home:index:v1";

    [Fact]
    public async Task HomeIndex_ReturnsActiveScheduledBanners_OrderedBySortOrder()
    {
        await using var host = await BannerTestHost.CreateAsync();
        var now = DateTime.UtcNow;

        await host.SeedBannersAsync(
            new Banner { Title = "Inactive", IsActive = false, SortOrder = 0, StartDate = now.AddDays(-1), EndDate = now.AddDays(1) },
            new Banner { Title = "Future", IsActive = true, SortOrder = 1, StartDate = now.AddDays(1), EndDate = now.AddDays(5) },
            new Banner { Title = "Expired", IsActive = true, SortOrder = 2, StartDate = now.AddDays(-5), EndDate = now.AddDays(-1) },
            new Banner { Title = "Second active", IsActive = true, SortOrder = 20, StartDate = now.AddDays(-1), EndDate = now.AddDays(1) },
            new Banner { Title = "Always on", IsActive = true, SortOrder = 10 });

        var model = await host.GetHomeModelAsync();

        Assert.Equal(
            new[] { "Always on", "Second active" },
            model.Banners.Select(b => b.Title).ToArray());
    }

    [Fact]
    public void HomeIndexView_DoesNotRenderBannerCarousel_AfterStorefrontSimplification()
    {
        // The storefront Home view intentionally no longer renders the banner carousel
        // (#homeBanners / Model.Banners); HomeController still exposes active banners for API/other consumers.
        var view = File.ReadAllText(ResolveRepoFile("TaiNgheVN.Web", "Views", "Home", "Index.cshtml"));

        Assert.DoesNotContain("Model.Banners", view);
        Assert.DoesNotContain("homeBanners", view);
        Assert.DoesNotContain("SafeBannerLink(banner.LinkUrl)", view);
    }

    [Fact]
    public void BannerLinkSanitizer_AllowsOnlyHttpOrRootRelativeLinks()
    {
        var method = typeof(HomeViewModel).GetMethod(
            "SafeBannerLink",
            BindingFlags.Public | BindingFlags.Static);
        Assert.NotNull(method);

        string? Sanitize(string? raw)
            => (string?)method!.Invoke(null, new object?[] { raw });

        Assert.Equal("/Products/Details/1", Sanitize("/Products/Details/1"));
        Assert.Equal("/Products?sort=price_asc", Sanitize("  /Products?sort=price_asc  "));
        Assert.Equal("https://example.com/promo", Sanitize("https://example.com/promo"));
        Assert.Equal("http://example.com/promo", Sanitize("http://example.com/promo"));

        Assert.Null(Sanitize(null));
        Assert.Null(Sanitize(""));
        Assert.Null(Sanitize("   "));
        Assert.Null(Sanitize("javascript:alert(1)"));
        Assert.Null(Sanitize("JaVaScRiPt:alert(1)"));
        Assert.Null(Sanitize("data:text/html,<script>alert(1)</script>"));
        Assert.Null(Sanitize("//evil.example/phish"));
        Assert.Null(Sanitize("/\\evil.example/phish"));
        Assert.Null(Sanitize("/Products\njavascript:alert(1)"));
    }

    [Fact]
    public async Task AdminCreateBanner_InvalidatesHomeCache_AndNewBannerAppearsImmediately()
    {
        await using var host = await BannerTestHost.CreateAsync();
        await host.SeedBannersAsync(
            new Banner { Title = "Existing", IsActive = true, SortOrder = 1, LinkUrl = "/Products" });

        var before = await host.GetHomeModelAsync();
        Assert.Contains(before.Banners, b => b.Title == "Existing");
        Assert.True(host.Cache.TryGetValue(HomeCacheKey, out _));

        await host.CreateBannerAsync(new Banner
        {
            Title = "Created now",
            Subtitle = "Fresh promotion",
            ImageUrl = "/user-uploads/banners/fresh.jpg",
            LinkUrl = "/Products?sort=sale",
            IsActive = true,
            SortOrder = 0
        });

        Assert.False(host.Cache.TryGetValue(HomeCacheKey, out _),
            "Create must evict the cached home page entry.");

        var after = await host.GetHomeModelAsync();
        Assert.Equal(new[] { "Created now", "Existing" }, after.Banners.Select(b => b.Title).ToArray());
    }

    [Fact]
    public async Task AdminEditBanner_InvalidatesHomeCache_AndUpdatedBannerAppearsImmediately()
    {
        await using var host = await BannerTestHost.CreateAsync();
        await host.SeedBannersAsync(
            new Banner { Title = "Old title", Subtitle = "Old subtitle", IsActive = true, SortOrder = 1, LinkUrl = "/Products" });

        var existing = (await host.GetHomeModelAsync()).Banners.Single();
        Assert.Equal("Old title", existing.Title);
        Assert.True(host.Cache.TryGetValue(HomeCacheKey, out _));

        await host.EditBannerAsync(existing.Id, new Banner
        {
            Id = existing.Id,
            Title = "New title",
            Subtitle = "New subtitle",
            LinkUrl = "/Products?sort=new",
            IsActive = true,
            SortOrder = 1
        });

        Assert.False(host.Cache.TryGetValue(HomeCacheKey, out _),
            "Edit must evict the cached home page entry.");

        var after = await host.GetHomeModelAsync();
        var updated = Assert.Single(after.Banners);
        Assert.Equal("New title", updated.Title);
        Assert.Equal("New subtitle", updated.Subtitle);
        Assert.Equal("/Products?sort=new", updated.LinkUrl);
    }

    [Fact]
    public async Task AdminDeleteBanner_InvalidatesHomeCache_AndRemovedBannerDisappearsImmediately()
    {
        await using var host = await BannerTestHost.CreateAsync();
        await host.SeedBannersAsync(
            new Banner { Title = "Keep", IsActive = true, SortOrder = 1 },
            new Banner { Title = "Remove me", IsActive = true, SortOrder = 2 });

        var existing = (await host.GetHomeModelAsync()).Banners.Single(b => b.Title == "Remove me");
        Assert.True(host.Cache.TryGetValue(HomeCacheKey, out _));

        await host.DeleteBannerAsync(existing.Id);

        Assert.False(host.Cache.TryGetValue(HomeCacheKey, out _),
            "Delete must evict the cached home page entry.");

        var after = await host.GetHomeModelAsync();
        Assert.Equal(new[] { "Keep" }, after.Banners.Select(b => b.Title).ToArray());
    }

    [Fact]
    public async Task AdminToggleActive_InvalidatesHomeCache_OnBothHideAndShow()
    {
        await using var host = await BannerTestHost.CreateAsync();
        await host.SeedBannersAsync(
            new Banner { Title = "Toggle target", IsActive = true, SortOrder = 1 });

        var existing = (await host.GetHomeModelAsync()).Banners.Single();
        Assert.True(host.Cache.TryGetValue(HomeCacheKey, out _));

        await host.ToggleBannerAsync(existing.Id);
        Assert.False(host.Cache.TryGetValue(HomeCacheKey, out _),
            "Hiding a banner must evict the cached home page entry.");
        Assert.Empty((await host.GetHomeModelAsync()).Banners);

        Assert.True(host.Cache.TryGetValue(HomeCacheKey, out _));
        await host.ToggleBannerAsync(existing.Id);
        Assert.False(host.Cache.TryGetValue(HomeCacheKey, out _),
            "Showing a banner must evict the cached home page entry.");
        Assert.Equal("Toggle target", Assert.Single((await host.GetHomeModelAsync()).Banners).Title);
    }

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

    private sealed class BannerTestHost : IAsyncDisposable
    {
        private readonly SqliteConnection _connection;
        private readonly ServiceProvider _services;

        public IMemoryCache Cache => _services.GetRequiredService<IMemoryCache>();

        private BannerTestHost(SqliteConnection connection, ServiceProvider services)
        {
            _connection = connection;
            _services = services;
        }

        public static async Task<BannerTestHost> CreateAsync()
        {
            var connection = new SqliteConnection("DataSource=:memory:");
            await connection.OpenAsync();

            var services = new ServiceCollection();
            services.AddLogging();
            services.AddControllersWithViews();
            services.AddDbContext<AppDbContext>(o => o.UseSqlite(connection));
            services.AddMemoryCache();
            services.AddHttpContextAccessor();
            services.AddScoped<AuditLogger>();
            services.AddSingleton<IFileStorageService, FakeFileStorage>();
            services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());

            var provider = services.BuildServiceProvider();
            using var scope = provider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.Database.MigrateAsync();
            // AppDbContext.OnModelCreating seeds demo banners; remove them so each test controls its own data.
            db.Banners.RemoveRange(db.Banners);
            await db.SaveChangesAsync();

            return new BannerTestHost(connection, provider);
        }

        public async Task SeedBannersAsync(params Banner[] banners)
        {
            using var scope = _services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Banners.AddRange(banners);
            await db.SaveChangesAsync();
        }

        public async Task<HomeViewModel> GetHomeModelAsync()
        {
            using var scope = _services.CreateScope();
            var sp = scope.ServiceProvider;
            var db = sp.GetRequiredService<AppDbContext>();
            var controller = new HomeController(
                new ProductRepository(db),
                db,
                sp.GetRequiredService<IMemoryCache>(),
                sp.GetRequiredService<IConfiguration>());
            var http = new DefaultHttpContext { RequestServices = sp };
            controller.ControllerContext = new ControllerContext { HttpContext = http, RouteData = new RouteData() };
            controller.TempData = new TempDataDictionary(http, new DummyTempDataProvider());

            var result = await controller.Index();
            var view = Assert.IsType<ViewResult>(result);
            return Assert.IsType<HomeViewModel>(view.Model);
        }

        public async Task CreateBannerAsync(Banner banner)
        {
            using var scope = _services.CreateScope();
            var controller = CreateBannersController(scope.ServiceProvider);
            var result = await controller.Create(banner, imageFile: null);
            Assert.IsType<RedirectToActionResult>(result);
        }

        public async Task EditBannerAsync(int id, Banner banner)
        {
            using var scope = _services.CreateScope();
            var controller = CreateBannersController(scope.ServiceProvider);
            var result = await controller.Edit(id, banner, imageFile: null);
            Assert.IsType<RedirectToActionResult>(result);
        }

        public async Task DeleteBannerAsync(int id)
        {
            using var scope = _services.CreateScope();
            var controller = CreateBannersController(scope.ServiceProvider);
            var result = await controller.Delete(id);
            Assert.IsType<RedirectToActionResult>(result);
        }

        public async Task ToggleBannerAsync(int id)
        {
            using var scope = _services.CreateScope();
            var controller = CreateBannersController(scope.ServiceProvider);
            var result = await controller.ToggleActive(id);
            Assert.IsType<RedirectToActionResult>(result);
        }

        private static BannersController CreateBannersController(IServiceProvider sp)
        {
            var controller = ActivatorUtilities.CreateInstance<BannersController>(sp);
            var http = new DefaultHttpContext { RequestServices = sp };
            controller.ControllerContext = new ControllerContext { HttpContext = http, RouteData = new RouteData() };
            controller.TempData = new TempDataDictionary(http, new DummyTempDataProvider());
            return controller;
        }

        public async ValueTask DisposeAsync()
        {
            await _services.DisposeAsync();
            await _connection.DisposeAsync();
        }
    }

    private sealed class FakeFileStorage : IFileStorageService
    {
        public Task<string> SaveFileAsync(FileUploadData file, string folderName)
            => Task.FromResult($"/user-uploads/{folderName}/{Guid.NewGuid():N}.jpg");

        public Task DeleteFileAsync(string filePath) => Task.CompletedTask;
    }

    private sealed class DummyTempDataProvider : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }
}

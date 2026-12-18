using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using TaiNgheVN.Core;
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
/// Regression tests for ISSUE-ADMIN-016:
/// Banner StartDate/EndDate are date-only inputs interpreted in the fixed Vietnam business day
/// (UTC+7). StartDate starts at 00:00 VN, EndDate is inclusive through 23:59:59.9999999 VN.
/// Inverted ranges must be rejected with a ModelState error and never persisted; same-day
/// Start=End must remain visible for the whole Vietnam day. Uses real SQLite migrations
/// (MigrateAsync), never EnsureCreated.
/// </summary>
public class AuditFix_ISSUE_ADMIN_016_Tests
{
    // 2026-12-31 00:00 VN (UTC+7) == 2026-12-30 17:00 UTC
    private static readonly DateTime Vn31DecStartUtc = new(2026, 12, 30, 17, 0, 0, DateTimeKind.Utc);
    // 2026-12-31 23:59:59.9999999 VN == 2026-12-31 16:59:59.9999999 UTC
    private static readonly DateTime Vn31DecEndUtc = new DateTime(2026, 12, 31, 17, 0, 0, DateTimeKind.Utc).AddTicks(-1);

    [Fact]
    public async Task Create_InvertedRange_ReturnsViewWithModelStateError_AndDoesNotPersist()
    {
        await using var host = await BannerScheduleHost.CreateAsync();
        using var scope = host.Services.CreateScope();
        var controller = host.CreateBannersController(scope.ServiceProvider);

        var result = await controller.Create(new Banner
        {
            Title = "Inverted range",
            IsActive = true,
            SortOrder = 1,
            StartDate = new DateTime(2026, 12, 31, 0, 0, 0, DateTimeKind.Unspecified),
            EndDate = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Unspecified)
        }, imageFile: null);

        var view = Assert.IsType<ViewResult>(result);
        Assert.IsType<Banner>(view.Model);
        Assert.False(controller.ModelState.IsValid,
            "StartDate > EndDate must produce a ModelState error.");
        Assert.True(controller.ModelState.TryGetValue(nameof(Banner.EndDate), out var endState),
            "ModelState must contain an error on EndDate.");
        Assert.Contains(endState!.Errors, e => e.ErrorMessage.Contains("Ngày kết thúc", StringComparison.Ordinal));

        using var verifyScope = host.Services.CreateScope();
        var db = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.False(await db.Banners.AsNoTracking().AnyAsync(b => b.Title == "Inverted range"));
        Assert.Equal(0, await db.AuditLogs.AsNoTracking().CountAsync());
    }

    [Fact]
    public async Task Edit_InvertedRange_ReturnsViewWithModelStateError_WithoutChangingExistingBanner()
    {
        await using var host = await BannerScheduleHost.CreateAsync();
        int id;
        using (var seed = host.Services.CreateScope())
        {
            var db = seed.ServiceProvider.GetRequiredService<AppDbContext>();
            var banner = new Banner
            {
                Title = "Original schedule",
                IsActive = true,
                SortOrder = 3,
                StartDate = Vn31DecStartUtc,
                EndDate = Vn31DecEndUtc
            };
            db.Banners.Add(banner);
            await db.SaveChangesAsync();
            id = banner.Id;
        }

        using (var scope = host.Services.CreateScope())
        {
            var controller = host.CreateBannersController(scope.ServiceProvider);
            var result = await controller.Edit(id, new Banner
            {
                Id = id,
                Title = "Edited inverted",
                IsActive = true,
                SortOrder = 3,
                StartDate = new DateTime(2026, 12, 31, 0, 0, 0, DateTimeKind.Unspecified),
                EndDate = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Unspecified)
            }, imageFile: null);

            Assert.IsType<ViewResult>(result);
            Assert.False(controller.ModelState.IsValid,
                "Edit with StartDate > EndDate must produce a ModelState error.");
            Assert.True(controller.ModelState.TryGetValue(nameof(Banner.EndDate), out var endState));
            Assert.Contains(endState!.Errors, e => e.ErrorMessage.Contains("Ngày kết thúc", StringComparison.Ordinal));
        }

        using var verifyScope = host.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        var reloaded = await verifyDb.Banners.AsNoTracking().SingleAsync(b => b.Id == id);
        Assert.Equal("Original schedule", reloaded.Title);
        Assert.Equal(Vn31DecStartUtc.Ticks, reloaded.StartDate!.Value.Ticks);
        Assert.Equal(Vn31DecEndUtc.Ticks, reloaded.EndDate!.Value.Ticks);
        Assert.Equal(0, await verifyDb.AuditLogs.AsNoTracking().CountAsync());
    }

    [Fact]
    public async Task Create_SameDayRange_CoversWholeVietnamDay_AtExplicitUtcBoundaries()
    {
        await using var host = await BannerScheduleHost.CreateAsync();
        using (var scope = host.Services.CreateScope())
        {
            var controller = host.CreateBannersController(scope.ServiceProvider);
            var result = await controller.Create(new Banner
            {
                Title = "Only 31/12",
                IsActive = true,
                SortOrder = 1,
                StartDate = new DateTime(2026, 12, 31, 0, 0, 0, DateTimeKind.Unspecified),
                EndDate = new DateTime(2026, 12, 31, 0, 0, 0, DateTimeKind.Unspecified)
            }, imageFile: null);
            Assert.IsType<RedirectToActionResult>(result);
        }

        // 23:59:59 VN on 30/12 (16:59:59Z) — before the VN start day.
        Assert.False(await host.IsBannerVisibleAsync("Only 31/12", new DateTime(2026, 12, 30, 16, 59, 59, DateTimeKind.Utc)),
            "Banner must not be visible before 00:00 VN on StartDate.");

        // 00:00 VN on 31/12 (17:00Z on 30/12) — start boundary.
        Assert.True(await host.IsBannerVisibleAsync("Only 31/12", Vn31DecStartUtc),
            "Banner must be visible from 00:00 VN on StartDate.");

        // 09:00 VN on 31/12 (02:00Z).
        Assert.True(await host.IsBannerVisibleAsync("Only 31/12", new DateTime(2026, 12, 31, 2, 0, 0, DateTimeKind.Utc)),
            "Same-day banner must be visible at 09:00 VN.");

        // 23:59:59 VN on 31/12 (16:59:59Z) — EndDate inclusive through end of day.
        Assert.True(await host.IsBannerVisibleAsync("Only 31/12", new DateTime(2026, 12, 31, 16, 59, 59, DateTimeKind.Utc)),
            "EndDate must be inclusive through 23:59:59 VN.");

        // 00:00 VN on 01/01 (17:00Z on 31/12) — after the VN end day.
        Assert.False(await host.IsBannerVisibleAsync("Only 31/12", new DateTime(2026, 12, 31, 17, 0, 0, DateTimeKind.Utc)),
            "Banner must disappear at 00:00 VN the day after EndDate.");

        using var verifyScope = host.Services.CreateScope();
        var db = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        var stored = await db.Banners.AsNoTracking().SingleAsync(b => b.Title == "Only 31/12");
        Assert.Equal(Vn31DecStartUtc.Ticks, stored.StartDate!.Value.Ticks);
        Assert.Equal(Vn31DecEndUtc.Ticks, stored.EndDate!.Value.Ticks);
    }

    [Fact]
    public async Task Create_PartialRanges_AreAllowed_AndNormalizedToVietnamDayBoundaries()
    {
        await using var host = await BannerScheduleHost.CreateAsync();
        using (var scope = host.Services.CreateScope())
        {
            var controller = host.CreateBannersController(scope.ServiceProvider);
            var endOnly = await controller.Create(new Banner
            {
                Title = "End only",
                IsActive = true,
                SortOrder = 1,
                StartDate = null,
                EndDate = new DateTime(2026, 12, 31, 0, 0, 0, DateTimeKind.Unspecified)
            }, imageFile: null);
            Assert.IsType<RedirectToActionResult>(endOnly);
        }
        using (var scope = host.Services.CreateScope())
        {
            var controller = host.CreateBannersController(scope.ServiceProvider);
            var startOnly = await controller.Create(new Banner
            {
                Title = "Start only",
                IsActive = true,
                SortOrder = 2,
                StartDate = new DateTime(2026, 12, 31, 0, 0, 0, DateTimeKind.Unspecified),
                EndDate = null
            }, imageFile: null);
            Assert.IsType<RedirectToActionResult>(startOnly);
        }

        using var verifyScope = host.Services.CreateScope();
        var db = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        var endOnlyStored = await db.Banners.AsNoTracking().SingleAsync(b => b.Title == "End only");
        Assert.Null(endOnlyStored.StartDate);
        Assert.Equal(Vn31DecEndUtc.Ticks, endOnlyStored.EndDate!.Value.Ticks);

        var startOnlyStored = await db.Banners.AsNoTracking().SingleAsync(b => b.Title == "Start only");
        Assert.Equal(Vn31DecStartUtc.Ticks, startOnlyStored.StartDate!.Value.Ticks);
        Assert.Null(startOnlyStored.EndDate);
    }

    [Fact]
    public async Task Edit_DateOnlyRange_NormalizesToUtc_AndKeepsAtomicAudit()
    {
        await using var host = await BannerScheduleHost.CreateAsync();
        int id;
        using (var seed = host.Services.CreateScope())
        {
            var db = seed.ServiceProvider.GetRequiredService<AppDbContext>();
            var banner = new Banner
            {
                Title = "Before edit",
                IsActive = true,
                SortOrder = 4
            };
            db.Banners.Add(banner);
            await db.SaveChangesAsync();
            id = banner.Id;
        }

        using (var scope = host.Services.CreateScope())
        {
            var controller = host.CreateBannersController(scope.ServiceProvider);
            var result = await controller.Edit(id, new Banner
            {
                Id = id,
                Title = "After edit",
                IsActive = true,
                SortOrder = 4,
                StartDate = new DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Unspecified),
                EndDate = new DateTime(2027, 1, 2, 0, 0, 0, DateTimeKind.Unspecified)
            }, imageFile: null);
            Assert.IsType<RedirectToActionResult>(result);
        }

        var expectedStartUtc = new DateTime(2026, 12, 31, 17, 0, 0, DateTimeKind.Utc); // 2027-01-01 00:00 VN
        var expectedEndUtc = new DateTime(2027, 1, 2, 17, 0, 0, DateTimeKind.Utc).AddTicks(-1); // 2027-01-02 end VN

        using var verifyScope = host.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        var reloaded = await verifyDb.Banners.AsNoTracking().SingleAsync(b => b.Id == id);
        Assert.Equal("After edit", reloaded.Title);
        Assert.Equal(expectedStartUtc.Ticks, reloaded.StartDate!.Value.Ticks);
        Assert.Equal(expectedEndUtc.Ticks, reloaded.EndDate!.Value.Ticks);
        Assert.Equal(DateTimeKind.Utc, reloaded.StartDate.Value.AsUtc().Kind);
        Assert.Equal(expectedStartUtc, reloaded.StartDate.Value.AsUtc());

        var log = await verifyDb.AuditLogs.AsNoTracking().SingleAsync();
        Assert.Equal("Update", log.Action);
        Assert.Equal("Banner", log.EntityName);
        Assert.Equal(id.ToString(), log.EntityId);
        Assert.NotNull(log.OldValuesJson);
        Assert.NotNull(log.NewValuesJson);
    }

    [Fact]
    public void BannerViews_ShowScheduleValidationAndVietnamDayHints_AndFormatStoredUtcAsStoreDate()
    {
        var createView = File.ReadAllText(ResolveRepoFile("TaiNgheVN.Web", "Areas", "Admin", "Views", "Banners", "Create.cshtml"));
        var editView = File.ReadAllText(ResolveRepoFile("TaiNgheVN.Web", "Areas", "Admin", "Views", "Banners", "Edit.cshtml"));
        var indexView = File.ReadAllText(ResolveRepoFile("TaiNgheVN.Web", "Areas", "Admin", "Views", "Banners", "Index.cshtml"));

        foreach (var view in new[] { createView, editView })
        {
            Assert.Contains("asp-validation-for=\"StartDate\"", view);
            Assert.Contains("asp-validation-for=\"EndDate\"", view);
            Assert.Contains("FormatStoreDateInput", view);
            Assert.Contains("UTC+7", view);
            Assert.Contains("Việt Nam", view);
            Assert.Contains("hết ngày", view);
        }

        Assert.Contains("UtcToStoreLocal", indexView);
        Assert.DoesNotContain("b.StartDate?.ToString(\"dd/MM/yyyy\")", indexView);
        Assert.DoesNotContain("b.EndDate?.ToString(\"dd/MM/yyyy\")", indexView);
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

    private sealed class BannerScheduleHost : IAsyncDisposable
    {
        private readonly SqliteConnection _connection;
        private readonly ServiceProvider _services;
        private readonly FixedTimeProvider _time;

        public IServiceProvider Services => _services;
        public IMemoryCache Cache => _services.GetRequiredService<IMemoryCache>();

        private BannerScheduleHost(SqliteConnection connection, ServiceProvider services, FixedTimeProvider time)
        {
            _connection = connection;
            _services = services;
            _time = time;
        }

        public static async Task<BannerScheduleHost> CreateAsync()
        {
            var connection = new SqliteConnection("DataSource=:memory:");
            await connection.OpenAsync();

            var time = new FixedTimeProvider();
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddControllersWithViews();
            services.AddDbContext<AppDbContext>(o => o.UseSqlite(connection));
            services.AddMemoryCache();
            services.AddHttpContextAccessor();
            services.AddScoped<AuditLogger>();
            services.AddScoped<IProductRepository, ProductRepository>();
            services.AddSingleton<IFileStorageService, FakeFileStorage>();
            services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
            services.AddSingleton<TimeProvider>(time);

            var provider = services.BuildServiceProvider();
            using (var scope = provider.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                await db.Database.MigrateAsync();
                // AppDbContext.OnModelCreating seeds demo banners; remove them so each test controls its own data.
                db.Banners.RemoveRange(db.Banners);
                await db.SaveChangesAsync();
            }

            return new BannerScheduleHost(connection, provider, time);
        }

        public BannersController CreateBannersController(IServiceProvider sp)
        {
            var controller = ActivatorUtilities.CreateInstance<BannersController>(sp);
            var http = new DefaultHttpContext { RequestServices = sp };
            http.User = BuildAdminPrincipal();
            controller.ControllerContext = new ControllerContext { HttpContext = http, RouteData = new RouteData() };
            controller.TempData = new TempDataDictionary(http, new DummyTempDataProvider());
            return controller;
        }

        public async Task<bool> IsBannerVisibleAsync(string title, DateTime utcNow)
        {
            _time.SetUtc(utcNow);
            Cache.Remove(HomeCache.IndexKey);
            using var scope = _services.CreateScope();
            var sp = scope.ServiceProvider;
            var controller = ActivatorUtilities.CreateInstance<HomeController>(sp);
            var http = new DefaultHttpContext { RequestServices = sp };
            controller.ControllerContext = new ControllerContext { HttpContext = http, RouteData = new RouteData() };
            controller.TempData = new TempDataDictionary(http, new DummyTempDataProvider());

            var result = await controller.Index();
            var view = Assert.IsType<ViewResult>(result);
            var model = Assert.IsType<HomeViewModel>(view.Model);
            return model.Banners.Any(b => b.Title == title);
        }

        private static ClaimsPrincipal BuildAdminPrincipal()
        {
            var identity = new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.NameIdentifier, "admin-admin016"),
                new Claim(ClaimTypes.Name, "admin016@test.vn"),
                new Claim(ClaimTypes.Role, "Admin")
            }, "TestAuth");
            return new ClaimsPrincipal(identity);
        }

        public async ValueTask DisposeAsync()
        {
            await _services.DisposeAsync();
            await _connection.DisposeAsync();
        }
    }

    private sealed class FixedTimeProvider : TimeProvider
    {
        private DateTimeOffset _utcNow = new(2026, 12, 18, 0, 0, 0, TimeSpan.Zero);

        public void SetUtc(DateTime utc) => _utcNow = new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc));

        public override DateTimeOffset GetUtcNow() => _utcNow;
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

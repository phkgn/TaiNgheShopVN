using System.Reflection;
using System.Security.Claims;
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
using TaiNgheVN.Core;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Core.Interfaces;
using TaiNgheVN.Core.Models;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Infrastructure.Repositories;
using TaiNgheVN.Web.Controllers;
using TaiNgheVN.Web.Controllers.Api;
using TaiNgheVN.Web.Services;
using AdminProductsController = TaiNgheVN.Web.Areas.Admin.Controllers.ProductsController;

namespace TaiNgheVN.Tests;

/// <summary>
/// Regression tests for ISSUE-CATALOG-014: Admin SaleEndDate input is store-local
/// (Vietnam UTC+7, datetime-local) and must be converted to UTC at the write boundary,
/// rendered back to store-local time on Edit, and compared against UTC instants for the
/// sale window (16:59Z = 23:59 VN; 17:00Z = 00:00 VN next day) across entity, predicates,
/// storefront, admin filter and API.
/// </summary>
public class AuditFix_ISSUE_CATALOG_014_Tests
{
    private static async Task<DisposableEnv> CreateEnvAsync()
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
        // DB-011: build the schema through the real EF migration pipeline, never EnsureCreated.
        await db.Database.MigrateAsync();
        return new DisposableEnv(connection, sp, db);
    }

    private sealed class DisposableEnv : IAsyncDisposable
    {
        public SqliteConnection Connection { get; }
        public ServiceProvider Services { get; }
        public AppDbContext Db { get; }

        public DisposableEnv(SqliteConnection connection, ServiceProvider services, AppDbContext db)
        {
            Connection = connection;
            Services = services;
            Db = db;
        }

        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
            await Services.DisposeAsync();
            await Connection.DisposeAsync();
        }
    }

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

    private sealed class SimpleUrlHelper : IUrlHelper
    {
        public ActionContext ActionContext { get; }
        public SimpleUrlHelper(ActionContext ctx) => ActionContext = ctx;
        public string? Action(UrlActionContext actionContext) => $"/{actionContext.Action}";
        public string? Content(string? contentPath) => contentPath ?? "";
        public bool IsLocalUrl(string? url) => !string.IsNullOrEmpty(url) && url.StartsWith('/');
        public string? Link(string? routeName, object? values) => "/";
        public string? RouteUrl(UrlRouteContext routeContext) => "/";
    }

    private static DefaultHttpContext CreateHttpContext(DisposableEnv env)
    {
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.NameIdentifier, "admin-catalog-014"),
                new Claim(ClaimTypes.Name, "admin-catalog014@test.vn"),
                new Claim(ClaimTypes.Role, "Admin")
            }, "TestAuth")),
            RequestServices = env.Services
        };
        http.Request.ContentType = "application/x-www-form-urlencoded";
        http.Request.Body = new MemoryStream();
        return http;
    }

    private static ProductsController CreateProductsController(DisposableEnv env)
    {
        var http = CreateHttpContext(env);
        var accessor = new HttpContextAccessor { HttpContext = http };
        var controller = new ProductsController(
            new ProductRepository(env.Db),
            new FakeFileStorage(),
            env.Db,
            env.Services.GetRequiredService<UserManager<AppUser>>(),
            new AuditLogger(env.Db, accessor));
        var actionContext = new ActionContext(http, new RouteData(), new ActionDescriptor());
        controller.ControllerContext = new ControllerContext { HttpContext = http };
        controller.TempData = new TempDataDictionary(http, new DummyTempDataProvider());
        controller.Url = new SimpleUrlHelper(actionContext);
        return controller;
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

    private static string ReadRepoFile(params string[] relativePath)
        => File.ReadAllText(ResolveRepoFile(relativePath));

    private static object? GetProperty(object value, string name)
    {
        var prop = value.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
        Assert.NotNull(prop);
        return prop!.GetValue(value);
    }

    private static Product NewSaleProduct(string name, DateTime? saleEndUtc) => new()
    {
        Name = name,
        Price = 1_000_000,
        SalePrice = 900_000,
        SaleEndDate = saleEndUtc,
        Stock = 5
    };

    // =========================================================================
    // Conversion boundary: store-local (VN) input <-> UTC
    // =========================================================================

    [Fact]
    public void StoreLocalToUtc_AndFormatStoreLocalInput_RespectVnMidnightBoundary()
    {
        // 23:59 VN on 2026-12-31 == 16:59 UTC; 00:00 VN on 2027-01-01 == 17:00 UTC.
        var endOfDayLocal = new DateTime(2026, 12, 31, 23, 59, 0, DateTimeKind.Unspecified);
        var nextMidnightLocal = new DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Unspecified);

        var endOfDayUtc = endOfDayLocal.StoreLocalToUtc();
        var nextMidnightUtc = nextMidnightLocal.StoreLocalToUtc();

        Assert.Equal(new DateTime(2026, 12, 31, 16, 59, 0, DateTimeKind.Utc), endOfDayUtc);
        Assert.Equal(new DateTime(2026, 12, 31, 17, 0, 0, DateTimeKind.Utc), nextMidnightUtc);
        Assert.Equal("2026-12-31T23:59", endOfDayUtc.FormatStoreLocalInput());
        Assert.Equal("2027-01-01T00:00", nextMidnightUtc.FormatStoreLocalInput());
        Assert.Equal("2026-12-31T23:59", new DateTime(2026, 12, 31, 16, 59, 0).FormatStoreLocalInput());
        Assert.Equal("2027-01-01T00:00", new DateTime(2026, 12, 31, 17, 0, 0).FormatStoreLocalInput());
    }

    [Fact]
    public void StoreLocalToUtc_PreservesExplicitUtcProgrammaticValues()
    {
        var explicitUtc = new DateTime(2026, 12, 31, 16, 59, 30, DateTimeKind.Utc);

        var converted = explicitUtc.StoreLocalToUtc();

        Assert.Equal(DateTimeKind.Utc, converted.Kind);
        Assert.Equal(explicitUtc.Ticks, converted.Ticks);
    }

    [Fact]
    public async Task IsSaleApplicableAt_RespectsUtcSaleEndBoundary_16_59_17_00()
    {
        await using var env = await CreateEnvAsync();
        var endsAtVn2359 = NewSaleProduct("Ends 23:59 VN", new DateTime(2026, 12, 31, 16, 59, 0, DateTimeKind.Utc));
        var endsAtVnNextMidnight = NewSaleProduct("Ends 00:00 VN next day", new DateTime(2026, 12, 31, 17, 0, 0, DateTimeKind.Utc));
        env.Db.Products.AddRange(endsAtVn2359, endsAtVnNextMidnight);
        await env.Db.SaveChangesAsync();

        async Task<List<int>> ActiveIdsAtAsync(DateTime utcInstant)
            => await env.Db.Products
                .Where(Product.IsSaleApplicableAt(utcInstant))
                .Select(p => p.Id)
                .ToListAsync();

        var beforeBoundary = await ActiveIdsAtAsync(new DateTime(2026, 12, 31, 16, 58, 59, DateTimeKind.Utc));
        var atBoundary = await ActiveIdsAtAsync(new DateTime(2026, 12, 31, 16, 59, 0, DateTimeKind.Utc));
        var nextMidnight = await ActiveIdsAtAsync(new DateTime(2026, 12, 31, 17, 0, 0, DateTimeKind.Utc));

        Assert.Contains(endsAtVn2359.Id, beforeBoundary);
        Assert.Contains(endsAtVnNextMidnight.Id, beforeBoundary);
        Assert.DoesNotContain(endsAtVn2359.Id, atBoundary);
        Assert.Contains(endsAtVnNextMidnight.Id, atBoundary);
        Assert.DoesNotContain(endsAtVn2359.Id, nextMidnight);
        Assert.DoesNotContain(endsAtVnNextMidnight.Id, nextMidnight);
    }

    [Fact]
    public async Task Product_IsOnSale_UsesUtcNow_WithNormalizedUtcEndDate()
    {
        await using var env = await CreateEnvAsync();
        var expiredUtc = NewSaleProduct("Expired UTC", DateTime.UtcNow.AddHours(-2));
        var activeUtc = NewSaleProduct("Active UTC", DateTime.UtcNow.AddHours(2));
        var expiredUnspecifiedDbShape = NewSaleProduct("Expired DB shape",
            DateTime.SpecifyKind(DateTime.UtcNow.AddHours(-2), DateTimeKind.Unspecified));
        env.Db.Products.AddRange(expiredUtc, activeUtc, expiredUnspecifiedDbShape);
        await env.Db.SaveChangesAsync();

        var reloaded = await env.Db.Products.AsNoTracking().ToListAsync();

        Assert.False(reloaded.Single(p => p.Name == "Expired UTC").IsOnSale);
        Assert.True(reloaded.Single(p => p.Name == "Active UTC").IsOnSale);
        Assert.False(reloaded.Single(p => p.Name == "Expired DB shape").IsOnSale);
    }

    // =========================================================================
    // Create / Edit bounds and round-trip
    // =========================================================================

    [Fact]
    public async Task Create_StoreLocalSaleEnd_StoresUtc_AndEditFormRendersStoreLocal()
    {
        await using var env = await CreateEnvAsync();
        var controller = CreateProductsController(env);
        var product = NewSaleProduct("Create round-trip", null);
        product.SaleEndDate = new DateTime(2030, 1, 31, 23, 59, 0, DateTimeKind.Unspecified);

        var result = await controller.Create(product, null, null);

        Assert.IsType<RedirectToActionResult>(result);
        Assert.True(controller.ModelState.IsValid,
            string.Join("; ", controller.ModelState.Values.SelectMany(v => v.Errors).Select(e => e.ErrorMessage)));
        var stored = await env.Db.Products.AsNoTracking().SingleAsync(p => p.Name == product.Name);
        Assert.Equal(new DateTime(2030, 1, 31, 16, 59, 0, DateTimeKind.Utc).Ticks, stored.SaleEndDate!.Value.Ticks);
        Assert.Equal("2030-01-31T23:59", stored.SaleEndDate!.Value.FormatStoreLocalInput());
        Assert.True(stored.IsSaleApplicable);
    }

    [Fact]
    public async Task Edit_ChangedStoreLocalSaleEnd_StoresConvertedUtc()
    {
        await using var env = await CreateEnvAsync();
        var existing = NewSaleProduct("Edit changed end", new DateTime(2030, 1, 31, 16, 59, 0, DateTimeKind.Utc));
        env.Db.Products.Add(existing);
        await env.Db.SaveChangesAsync();

        var controller = CreateProductsController(env);
        var edited = new Product
        {
            Id = existing.Id,
            Name = existing.Name,
            Price = existing.Price,
            SalePrice = existing.SalePrice,
            // 00:00 VN on 2030-02-01 == 17:00 UTC on 2030-01-31.
            SaleEndDate = new DateTime(2030, 2, 1, 0, 0, 0, DateTimeKind.Unspecified),
            Stock = existing.Stock,
            ConcurrencyStamp = existing.ConcurrencyStamp
        };

        var result = await controller.Edit(existing.Id, edited, null, null);

        Assert.IsType<RedirectToActionResult>(result);
        Assert.True(controller.ModelState.IsValid,
            string.Join("; ", controller.ModelState.Values.SelectMany(v => v.Errors).Select(e => e.ErrorMessage)));
        var reloaded = await env.Db.Products.AsNoTracking().SingleAsync(p => p.Id == existing.Id);
        Assert.Equal(new DateTime(2030, 1, 31, 17, 0, 0, DateTimeKind.Utc).Ticks, reloaded.SaleEndDate!.Value.Ticks);
    }

    [Fact]
    public async Task Edit_RoundTripWithStoredSubMinuteUtcEnd_PreservesExactTicks()
    {
        await using var env = await CreateEnvAsync();
        var storedUtc = new DateTime(2030, 1, 31, 16, 59, 30, DateTimeKind.Utc);
        var existing = NewSaleProduct("Edit future sub-minute round-trip", storedUtc);
        env.Db.Products.Add(existing);
        await env.Db.SaveChangesAsync();

        // Edit form renders yyyy-MM-ddTHH:mm (minute precision), so the posted value mirrors
        // the DOM value for the stored UTC instant (2030-01-31 23:59 VN).
        var renderedLocal = existing.SaleEndDate!.Value.FormatStoreLocalInput();
        Assert.Equal("2030-01-31T23:59", renderedLocal);

        var controller = CreateProductsController(env);
        var edited = new Product
        {
            Id = existing.Id,
            Name = existing.Name + " renamed",
            Price = existing.Price,
            SalePrice = existing.SalePrice,
            SaleEndDate = new DateTime(2030, 1, 31, 23, 59, 0, DateTimeKind.Unspecified),
            Stock = 3,
            ConcurrencyStamp = existing.ConcurrencyStamp
        };

        var result = await controller.Edit(existing.Id, edited, null, null);

        Assert.IsType<RedirectToActionResult>(result);
        Assert.True(controller.ModelState.IsValid,
            string.Join("; ", controller.ModelState.Values.SelectMany(v => v.Errors).Select(e => e.ErrorMessage)));
        var reloaded = await env.Db.Products.AsNoTracking().SingleAsync(p => p.Id == existing.Id);
        Assert.Equal("Edit future sub-minute round-trip renamed", reloaded.Name);
        Assert.Equal(storedUtc.Ticks, reloaded.SaleEndDate!.Value.Ticks);
    }

    [Fact]
    public async Task Edit_UnchangedExpiredSubMinuteUtcEnd_AllowsUnrelatedEdit_AndPreservesTicks()
    {
        await using var env = await CreateEnvAsync();
        var expiredUtc = new DateTime(2026, 6, 30, 0, 0, 30, DateTimeKind.Utc);
        var existing = NewSaleProduct("Edit expired sub-minute round-trip", expiredUtc);
        env.Db.Products.Add(existing);
        await env.Db.SaveChangesAsync();

        // Rendered Edit input is 2026-06-30T07:00 (VN); admin only edits Name/Stock.
        Assert.Equal("2026-06-30T07:00", existing.SaleEndDate!.Value.FormatStoreLocalInput());

        var controller = CreateProductsController(env);
        var edited = new Product
        {
            Id = existing.Id,
            Name = existing.Name + " renamed",
            Price = existing.Price,
            SalePrice = existing.SalePrice,
            SaleEndDate = new DateTime(2026, 6, 30, 7, 0, 0, DateTimeKind.Unspecified),
            Stock = 4,
            ConcurrencyStamp = existing.ConcurrencyStamp
        };

        var result = await controller.Edit(existing.Id, edited, null, null);

        Assert.IsType<RedirectToActionResult>(result);
        Assert.True(controller.ModelState.IsValid,
            string.Join("; ", controller.ModelState.Values.SelectMany(v => v.Errors).Select(e => e.ErrorMessage)));
        var reloaded = await env.Db.Products.AsNoTracking().SingleAsync(p => p.Id == existing.Id);
        Assert.Equal("Edit expired sub-minute round-trip renamed", reloaded.Name);
        Assert.Equal(4, reloaded.Stock);
        Assert.Equal(expiredUtc.Ticks, reloaded.SaleEndDate!.Value.Ticks);
        Assert.False(reloaded.IsSaleApplicable);
    }

    [Fact]
    public async Task Edit_ExplicitUtcSaleEnd_IsPreserved_NotClippedToRenderedMinute()
    {
        await using var env = await CreateEnvAsync();
        var existing = NewSaleProduct("Edit explicit UTC", new DateTime(2030, 1, 31, 16, 59, 0, DateTimeKind.Utc));
        env.Db.Products.Add(existing);
        await env.Db.SaveChangesAsync();

        var controller = CreateProductsController(env);
        var explicitUtc = new DateTime(2030, 1, 31, 16, 59, 45, DateTimeKind.Utc);
        var edited = new Product
        {
            Id = existing.Id,
            Name = existing.Name,
            Price = existing.Price,
            SalePrice = existing.SalePrice,
            SaleEndDate = explicitUtc,
            Stock = existing.Stock,
            ConcurrencyStamp = existing.ConcurrencyStamp
        };

        var result = await controller.Edit(existing.Id, edited, null, null);

        Assert.IsType<RedirectToActionResult>(result);
        Assert.True(controller.ModelState.IsValid,
            string.Join("; ", controller.ModelState.Values.SelectMany(v => v.Errors).Select(e => e.ErrorMessage)));
        var reloaded = await env.Db.Products.AsNoTracking().SingleAsync(p => p.Id == existing.Id);
        Assert.Equal(explicitUtc.Ticks, reloaded.SaleEndDate!.Value.Ticks);
    }

    // =========================================================================
    // Storefront / admin / API sale window
    // =========================================================================

    [Fact]
    public async Task Storefront_AdminFilter_AndApi_UseConvertedUtcSaleWindow()
    {
        await using var env = await CreateEnvAsync();

        // Create the active sale through the real admin boundary using a VN local input.
        var controller = CreateProductsController(env);
        var localEnd = DateTime.UtcNow.AddHours(2).UtcToStoreLocal();
        localEnd = new DateTime(localEnd.Year, localEnd.Month, localEnd.Day, localEnd.Hour, localEnd.Minute, 0,
            DateTimeKind.Unspecified);
        var activeProduct = NewSaleProduct("API-storefront active sale", null);
        activeProduct.SaleEndDate = localEnd;
        var createResult = await controller.Create(activeProduct, null, null);
        Assert.IsType<RedirectToActionResult>(createResult);

        // Seed a normalized expired sale directly in DB (UTC ticks) for comparison.
        var expiredProduct = NewSaleProduct("API-storefront expired sale", DateTime.UtcNow.AddHours(-2));
        env.Db.Products.Add(expiredProduct);
        await env.Db.SaveChangesAsync();

        var activeId = activeProduct.Id;
        var expiredId = expiredProduct.Id;

        // Storefront sale sort/filter.
        var repo = new ProductRepository(env.Db);
        var saleIds = (await repo.SearchAsync(null, null, null, null, null, "sale", 1, 100)).Select(p => p.Id).ToList();
        Assert.Contains(activeId, saleIds);
        Assert.DoesNotContain(expiredId, saleIds);

        // Admin sale filter.
        var adminController = new AdminProductsController(env.Db);
        var adminResult = Assert.IsType<ViewResult>(await adminController.Index(q: null, categoryId: null, filter: "sale", page: 1));
        var adminIds = Assert.IsAssignableFrom<IEnumerable<Product>>(adminResult.Model).Select(p => p.Id).ToList();
        Assert.Contains(activeId, adminIds);
        Assert.DoesNotContain(expiredId, adminIds);

        // REST API list + details expose correct isOnSale at the UTC boundary.
        var api = new ProductsApiController(repo, env.Db, new ProductSuggestionService(env.Db, env.Services.GetRequiredService<IMemoryCache>()));
        var listResult = Assert.IsType<OkObjectResult>(await api.List(null, null, null, null, null, "sale", 1, 50));
        var items = Assert.IsAssignableFrom<System.Collections.IEnumerable>(GetProperty(listResult.Value!, "items")).Cast<object>().ToList();
        var itemIds = items.Select(i => Convert.ToInt32(GetProperty(i, "Id"))).ToList();
        Assert.Contains(activeId, itemIds);
        Assert.DoesNotContain(expiredId, itemIds);
        var activeItem = items.Single(i => Convert.ToInt32(GetProperty(i, "Id")) == activeId);
        Assert.True((bool)GetProperty(activeItem, "isOnSale")!);

        var activeDetails = Assert.IsType<OkObjectResult>(await api.Details(activeId));
        var expiredDetails = Assert.IsType<OkObjectResult>(await api.Details(expiredId));
        Assert.True((bool)GetProperty(activeDetails.Value!, "isOnSale")!);
        Assert.False((bool)GetProperty(expiredDetails.Value!, "isOnSale")!);
    }

    [Fact]
    public void ProductForms_RenderSaleEndDate_UsingStoreLocalFormatHelper()
    {
        var create = ReadRepoFile("TaiNgheVN.Web", "Views", "Products", "Create.cshtml");
        var edit = ReadRepoFile("TaiNgheVN.Web", "Views", "Products", "Edit.cshtml");

        Assert.Contains("type=\"datetime-local\"", create);
        Assert.Contains("Model?.SaleEndDate.FormatStoreLocalInput()", create);
        Assert.Contains("type=\"datetime-local\"", edit);
        Assert.Contains("Model?.SaleEndDate.FormatStoreLocalInput()", edit);
        // Raw UTC format from DB must not leak into the datetime-local input again.
        Assert.DoesNotContain("asp-format=\"{0:yyyy-MM-ddTHH:mm}\"", edit);
    }
}

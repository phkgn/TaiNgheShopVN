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
using Microsoft.Extensions.DependencyInjection;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Core.Interfaces;
using TaiNgheVN.Core.Models;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Infrastructure.Repositories;
using TaiNgheVN.Web.Controllers;
using TaiNgheVN.Web.Services;
using AdminProductsController = TaiNgheVN.Web.Areas.Admin.Controllers.ProductsController;

namespace TaiNgheVN.Tests;

/// <summary>
/// Regression tests for Wave 3 concurrency issue C2:
/// Admin/ProductsController.ToggleActive must bump Product.ConcurrencyStamp so a stale
/// Edit form (loaded before the toggle) is rejected by the optimistic concurrency check
/// instead of overwriting IsActive back to its old value.
/// </summary>
public class AuditFix_Wave3_Concurrency_Tests
{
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
        public string Content(string? contentPath) => contentPath ?? "";
        public bool IsLocalUrl(string? url) => !string.IsNullOrEmpty(url) && url.StartsWith('/');
        public string? Link(string? routeName, object? values) => "/";
        public string? RouteUrl(UrlRouteContext routeContext) => "/";
    }

    private static readonly Lazy<ServiceProvider> IdentityServices = new(() =>
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<AppDbContext>(o => o.UseSqlite("DataSource=:memory:"));
        services.AddIdentity<AppUser, IdentityRole>()
            .AddEntityFrameworkStores<AppDbContext>()
            .AddDefaultTokenProviders();
        services.AddHttpContextAccessor();
        return services.BuildServiceProvider();
    });

    private static DbContextOptions<AppDbContext> SqliteOptions(string dbPath)
        => new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={dbPath};Default Timeout=30")
            .Options;

    private static string NewDbPath()
        => Path.Combine(Path.GetTempPath(), $"tainghevn-wave3-c2-{Guid.NewGuid():N}.db");

    private static void DeleteDb(string dbPath)
    {
        SqliteConnection.ClearAllPools();
        if (File.Exists(dbPath)) File.Delete(dbPath);
    }

    private static ProductsController BuildStorefrontController(AppDbContext db)
    {
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.NameIdentifier, "wave3-c2-user"),
                new Claim(ClaimTypes.Name, "admin@wave3-c2.test"),
                new Claim(ClaimTypes.Role, "Admin")
            }, "TestAuth"))
        };
        http.Request.ContentType = "application/x-www-form-urlencoded";
        http.Request.Body = new MemoryStream();
        var accessor = new HttpContextAccessor { HttpContext = http };

        var controller = new ProductsController(
            new ProductRepository(db),
            new FakeFileStorage(),
            db,
            IdentityServices.Value.GetRequiredService<UserManager<AppUser>>(),
            new AuditLogger(db, accessor));

        var actionContext = new ActionContext(http, new RouteData(), new ActionDescriptor());
        controller.ControllerContext = new ControllerContext { HttpContext = http };
        controller.TempData = new TempDataDictionary(http, new DummyTempDataProvider());
        controller.Url = new SimpleUrlHelper(actionContext);
        return controller;
    }

    private static AdminProductsController BuildAdminController(AppDbContext db)
    {
        var http = new DefaultHttpContext();
        var controller = new AdminProductsController(db);
        controller.ControllerContext = new ControllerContext { HttpContext = http };
        controller.TempData = new TempDataDictionary(http, new DummyTempDataProvider());
        return controller;
    }

    [Fact]
    public async Task StaleEditFormAfterAdminToggleActive_IsRejectedAndIsActiveRemainsFalse()
    {
        var dbPath = NewDbPath();
        try
        {
            int productId;
            string originalStamp;
            await using (var seedDb = new AppDbContext(SqliteOptions(dbPath)))
            {
                await seedDb.Database.MigrateAsync();
                var product = new Product
                {
                    Name = "Wave3 C2 Product",
                    Price = 1_000_000,
                    Stock = 5,
                    IsActive = true
                };
                seedDb.Products.Add(product);
                await seedDb.SaveChangesAsync();
                productId = product.Id;
                originalStamp = product.ConcurrencyStamp;
            }

            // 1) Load the product in ProductsController.Edit (GET) while IsActive == true.
            Product staleForm;
            await using (var editGetDb = new AppDbContext(SqliteOptions(dbPath)))
            {
                var controller = BuildStorefrontController(editGetDb);
                var result = await controller.Edit(productId);
                var view = Assert.IsType<ViewResult>(result);
                staleForm = Assert.IsType<Product>(view.Model);
            }
            Assert.True(staleForm.IsActive);
            Assert.Equal(originalStamp, staleForm.ConcurrencyStamp);

            // 2) Admin toggles the product inactive: IsActive -> false and stamp changes.
            await using (var toggleDb = new AppDbContext(SqliteOptions(dbPath)))
            {
                var admin = BuildAdminController(toggleDb);
                var result = await admin.ToggleActive(productId);
                Assert.IsType<RedirectToActionResult>(result);
            }

            string toggledStamp;
            await using (var verifyToggleDb = new AppDbContext(SqliteOptions(dbPath)))
            {
                var product = await verifyToggleDb.Products.AsNoTracking().SingleAsync(p => p.Id == productId);
                Assert.False(product.IsActive);
                Assert.NotEqual(originalStamp, product.ConcurrencyStamp);
                toggledStamp = product.ConcurrencyStamp;
            }

            // 3) Submit the stale Edit form (old ConcurrencyStamp, IsActive == true).
            staleForm.Name = "Stale overwrite attempt";
            staleForm.IsActive = true;
            string? editError = null;
            await using (var editPostDb = new AppDbContext(SqliteOptions(dbPath)))
            {
                var controller = BuildStorefrontController(editPostDb);
                var result = await controller.Edit(staleForm.Id, staleForm, null, null);
                Assert.IsType<RedirectToActionResult>(result);
                editError = controller.TempData["Error"] as string;
            }
            Assert.False(string.IsNullOrWhiteSpace(editError));

            await using (var verifyEditDb = new AppDbContext(SqliteOptions(dbPath)))
            {
                var product = await verifyEditDb.Products.AsNoTracking().SingleAsync(p => p.Id == productId);
                Assert.False(product.IsActive);
                Assert.Equal(toggledStamp, product.ConcurrencyStamp);
                Assert.Equal("Wave3 C2 Product", product.Name);
            }
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }
}

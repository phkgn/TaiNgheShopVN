using System.ComponentModel.DataAnnotations;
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
using TaiNgheVN.Core;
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
/// ISSUE-CATALOG-001: Admin Create/Edit phải validate SalePrice/SaleEndDate ở server,
/// chuẩn hóa SaleEndDate từ giờ cửa hàng (UTC+7) sang UTC và không bao giờ để giá sale
/// âm/0 lọt vào hiển thị/giỏ hàng kể cả với dữ liệu cũ.
/// </summary>
public class AuditFix_ISSUE_CATALOG_001_Tests
{
    private static (SqliteConnection Connection, ServiceProvider Services, AppDbContext Db) CreateEnv()
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<AppDbContext>(o => o.UseSqlite(connection));
        services.AddIdentity<AppUser, IdentityRole>()
            .AddEntityFrameworkStores<AppDbContext>()
            .AddDefaultTokenProviders();
        services.AddHttpContextAccessor();
        var sp = services.BuildServiceProvider();
        var db = sp.GetRequiredService<AppDbContext>();
        db.Database.EnsureCreated();
        return (connection, sp, db);
    }

    private sealed class DisposableEnv : IDisposable
    {
        public SqliteConnection Connection { get; }
        public ServiceProvider Services { get; }
        public AppDbContext Db { get; }

        public DisposableEnv((SqliteConnection Connection, ServiceProvider Services, AppDbContext Db) env)
        {
            Connection = env.Connection;
            Services = env.Services;
            Db = env.Db;
        }

        public void Dispose()
        {
            Db.Dispose();
            Services.Dispose();
            Connection.Dispose();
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
        public string Content(string? contentPath) => contentPath ?? "";
        public bool IsLocalUrl(string? url) => !string.IsNullOrEmpty(url) && url.StartsWith('/');
        public string? Link(string? routeName, object? values) => "/";
        public string? RouteUrl(UrlRouteContext routeContext) => "/";
    }

    private static DisposableEnv CreateDisposableEnv() => new(CreateEnv());

    private static ProductsController CreateProductsController(DisposableEnv env)
    {
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.NameIdentifier, "admin-catalog-001"),
                new Claim(ClaimTypes.Name, "admin-catalog@test.vn"),
                new Claim(ClaimTypes.Role, "Admin")
            }, "TestAuth")),
            RequestServices = env.Services
        };
        http.Request.ContentType = "application/x-www-form-urlencoded";
        http.Request.Body = new MemoryStream();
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

    private static bool TryValidate(Product product, out List<ValidationResult> results)
    {
        results = new List<ValidationResult>();
        return Validator.TryValidateObject(product, new ValidationContext(product), results, validateAllProperties: true);
    }

    // =========================================================================
    // Entity-level validation (DataAnnotations + IValidatableObject)
    // =========================================================================

    [Theory]
    [InlineData(-1L)]
    [InlineData(0L)]
    [InlineData(1_000_000L)] // == Price
    [InlineData(1_500_000L)] // > Price
    [InlineData(long.MaxValue)] // huge
    public void Product_Validation_RejectsInvalidSalePrice(long salePrice)
    {
        var product = new Product { Name = "Validate Sale", Price = 1_000_000, SalePrice = salePrice };

        var valid = TryValidate(product, out var results);

        Assert.False(valid, $"SalePrice={salePrice} phải bị từ chối.");
        Assert.Contains(results, r => r.MemberNames.Contains(nameof(Product.SalePrice)));
    }

    [Fact]
    public void Product_Validation_AcceptsValidSale()
    {
        var product = new Product
        {
            Name = "Valid Sale",
            Price = 1_000_000,
            SalePrice = 900_000,
            SaleEndDate = DateTime.UtcNow.AddDays(10)
        };

        Assert.True(TryValidate(product, out var results), string.Join("; ", results.Select(r => r.ErrorMessage)));
    }

    [Fact]
    public void ModelValidation_DoesNotEnforceSaleDateWindow_WithoutPersistenceContext()
    {
        // Cửa sổ SaleEndDate/legacy phụ thuộc giá trị đang lưu nên được kiểm tra ở controller.
        // IValidatableObject chỉ chặn ràng buộc giá không phụ thuộc ngữ cảnh.
        var expired = new Product
        {
            Name = "Legacy Expired Sale",
            Price = 1_000_000,
            SalePrice = 900_000,
            SaleEndDate = new DateTime(2026, 6, 30, 0, 0, 0, DateTimeKind.Utc)
        };
        var endWithoutPrice = new Product
        {
            Name = "Legacy End Date Without Sale Price",
            Price = 1_000_000,
            SaleEndDate = DateTime.UtcNow.AddDays(10)
        };

        Assert.True(TryValidate(expired, out var expiredResults), string.Join("; ", expiredResults.Select(r => r.ErrorMessage)));
        Assert.True(TryValidate(endWithoutPrice, out var endResults), string.Join("; ", endResults.Select(r => r.ErrorMessage)));
    }

    // =========================================================================
    // Read-path defense: legacy invalid SalePrice must never surface as price
    // =========================================================================

    [Theory]
    [InlineData(-100_000L)]
    [InlineData(0L)]
    public void InvalidLegacySalePrice_NeverExposesNegativeOrZeroPrice(long salePrice)
    {
        var product = new Product { Name = "Legacy Invalid", Price = 1_000_000, SalePrice = salePrice };

        Assert.False(product.IsOnSale);
        Assert.False(product.IsSaleApplicable);
        Assert.Equal(1_000_000, product.CurrentPrice);
        Assert.Equal(1_000_000, product.DisplayPrice);
    }

    [Fact]
    public async Task InvalidLegacySalePrice_ExcludedFromAdminAndStorefrontSaleFilters()
    {
        using var env = CreateDisposableEnv();
        var negative = new Product { Name = "AF-001 legacy negative", Price = 1_000_000, SalePrice = -100, Stock = 5 };
        var zero = new Product { Name = "AF-001 legacy zero", Price = 1_000_000, SalePrice = 0, Stock = 5 };
        var valid = new Product
        {
            Name = "AF-001 valid sale",
            Price = 1_000_000,
            SalePrice = 900_000,
            SaleEndDate = DateTime.UtcNow.AddDays(30),
            Stock = 5
        };
        env.Db.Products.AddRange(negative, zero, valid);
        await env.Db.SaveChangesAsync();

        var adminController = new AdminProductsController(env.Db);
        var adminResult = Assert.IsType<ViewResult>(await adminController.Index(q: null, categoryId: null, filter: "sale", page: 1));
        var adminIds = Assert.IsAssignableFrom<IEnumerable<Product>>(adminResult.Model).Select(p => p.Id).ToList();
        var storefrontIds = (await new ProductRepository(env.Db).SearchAsync(null, null, null, null, null, "sale", 1, 100))
            .Select(p => p.Id).ToList();

        Assert.DoesNotContain(negative.Id, adminIds);
        Assert.DoesNotContain(zero.Id, adminIds);
        Assert.DoesNotContain(negative.Id, storefrontIds);
        Assert.DoesNotContain(zero.Id, storefrontIds);
        Assert.Contains(valid.Id, adminIds);
        Assert.Contains(valid.Id, storefrontIds);
    }

    [Fact]
    public async Task InvalidLegacySalePrice_FallsBackToPriceInRepositoryPriceFilterAndSort()
    {
        using var env = CreateDisposableEnv();
        var legacy = new Product { Name = "AF-001 legacy price filter", Price = 1_000_000, SalePrice = -100, Stock = 5 };
        env.Db.Products.Add(legacy);
        await env.Db.SaveChangesAsync();

        var repo = new ProductRepository(env.Db);
        var filtered = (await repo.SearchAsync(null, null, 500_000, 1_500_000, null, "price_asc", 1, 20)).ToList();
        var count = await repo.CountAsync(null, null, 500_000, 1_500_000, null);

        Assert.Contains(filtered, p => p.Id == legacy.Id);
        Assert.Equal(1, count);
        Assert.Equal(1_000_000, filtered.Single(p => p.Id == legacy.Id).DisplayPrice);
    }

    // =========================================================================
    // ProductsController.Create
    // =========================================================================

    [Theory]
    [InlineData(-1L)]
    [InlineData(0L)]
    [InlineData(1_000_000L)]
    [InlineData(2_000_000L)]
    [InlineData(long.MaxValue)]
    public async Task Create_RejectsInvalidSalePrice_WithoutPersisting(long salePrice)
    {
        using var env = CreateDisposableEnv();
        var controller = CreateProductsController(env);
        var product = new Product
        {
            Name = $"AF-001 Create SalePrice {salePrice}",
            Price = 1_000_000,
            SalePrice = salePrice,
            Stock = 1
        };

        var result = await controller.Create(product, null, null);

        Assert.IsType<ViewResult>(result);
        Assert.False(controller.ModelState.IsValid);
        Assert.True(controller.ModelState.TryGetValue(nameof(Product.SalePrice), out var saleState));
        Assert.NotEmpty(saleState!.Errors);
        Assert.Equal(0, await env.Db.Products.CountAsync(p => p.Name == product.Name));
    }

    [Fact]
    public async Task Create_RejectsPastSaleEndDate_WithoutPersisting()
    {
        using var env = CreateDisposableEnv();
        var controller = CreateProductsController(env);
        var product = new Product
        {
            Name = "AF-001 Create Past End",
            Price = 1_000_000,
            SalePrice = 900_000,
            SaleEndDate = DateTime.SpecifyKind(DateTime.UtcNow.AddDays(-1), DateTimeKind.Unspecified),
            Stock = 1
        };

        var result = await controller.Create(product, null, null);

        Assert.IsType<ViewResult>(result);
        Assert.False(controller.ModelState.IsValid);
        Assert.True(controller.ModelState.TryGetValue(nameof(Product.SaleEndDate), out var endState));
        Assert.NotEmpty(endState!.Errors);
        Assert.Equal(0, await env.Db.Products.CountAsync(p => p.Name == product.Name));
    }

    [Fact]
    public async Task Create_RejectsSaleEndDateWithoutSalePrice()
    {
        using var env = CreateDisposableEnv();
        var controller = CreateProductsController(env);
        var product = new Product
        {
            Name = "AF-001 Create End Without Sale",
            Price = 1_000_000,
            SalePrice = null,
            SaleEndDate = new DateTime(2030, 1, 31, 23, 59, 0, DateTimeKind.Unspecified),
            Stock = 1
        };

        var result = await controller.Create(product, null, null);

        Assert.IsType<ViewResult>(result);
        Assert.False(controller.ModelState.IsValid);
        Assert.True(controller.ModelState.TryGetValue(nameof(Product.SaleEndDate), out var endState));
        Assert.NotEmpty(endState!.Errors);
        Assert.Equal(0, await env.Db.Products.CountAsync(p => p.Name == product.Name));
    }

    [Fact]
    public async Task Create_ValidSale_StoresSaleEndDateAsUtc_FromStoreLocalInput()
    {
        using var env = CreateDisposableEnv();
        var controller = CreateProductsController(env);
        var product = new Product
        {
            Name = "AF-001 Create UTC",
            Price = 1_000_000,
            SalePrice = 900_000,
            // datetime-local bind ra Kind=Unspecified theo giờ Việt Nam (UTC+7)
            SaleEndDate = new DateTime(2030, 1, 31, 23, 59, 0, DateTimeKind.Unspecified),
            Stock = 1
        };

        var result = await controller.Create(product, null, null);

        Assert.IsType<RedirectToActionResult>(result);
        Assert.True(controller.ModelState.IsValid);
        var stored = await env.Db.Products.AsNoTracking().SingleAsync(p => p.Name == product.Name);
        Assert.NotNull(stored.SaleEndDate);
        Assert.Equal(new DateTime(2030, 1, 31, 16, 59, 0, DateTimeKind.Utc).Ticks, stored.SaleEndDate!.Value.Ticks);
        Assert.Equal(900_000, stored.CurrentPrice);
        Assert.True(stored.IsSaleApplicable);
    }

    // =========================================================================
    // ProductsController.Edit
    // =========================================================================

    [Theory]
    [InlineData(-1L)]
    [InlineData(0L)]
    [InlineData(1_000_000L)]
    [InlineData(2_000_000L)]
    public async Task Edit_RejectsInvalidSalePrice_WithoutChangingExistingSale(long salePrice)
    {
        using var env = CreateDisposableEnv();
        var existing = new Product
        {
            Name = "AF-001 Edit SalePrice",
            Price = 1_000_000,
            SalePrice = 800_000,
            SaleEndDate = DateTime.UtcNow.AddDays(10),
            Stock = 1
        };
        env.Db.Products.Add(existing);
        await env.Db.SaveChangesAsync();
        var originalSale = existing.SalePrice;
        var originalEnd = existing.SaleEndDate;

        var controller = CreateProductsController(env);
        var edited = new Product
        {
            Id = existing.Id,
            Name = existing.Name,
            Price = 1_000_000,
            SalePrice = salePrice,
            SaleEndDate = new DateTime(2030, 1, 31, 23, 59, 0, DateTimeKind.Unspecified),
            Stock = 1,
            ConcurrencyStamp = existing.ConcurrencyStamp
        };

        var result = await controller.Edit(existing.Id, edited, null, null);

        Assert.IsType<ViewResult>(result);
        Assert.False(controller.ModelState.IsValid);
        Assert.True(controller.ModelState.TryGetValue(nameof(Product.SalePrice), out var saleState));
        Assert.NotEmpty(saleState!.Errors);
        var reloaded = await env.Db.Products.AsNoTracking().SingleAsync(p => p.Id == existing.Id);
        Assert.Equal(originalSale, reloaded.SalePrice);
        Assert.Equal(originalEnd, reloaded.SaleEndDate);
    }

    [Fact]
    public async Task Edit_RejectsPastSaleEndDate_WithoutChangingExistingProduct()
    {
        using var env = CreateDisposableEnv();
        var existing = new Product { Name = "AF-001 Edit Past End", Price = 1_000_000, Stock = 1 };
        env.Db.Products.Add(existing);
        await env.Db.SaveChangesAsync();

        var controller = CreateProductsController(env);
        var edited = new Product
        {
            Id = existing.Id,
            Name = existing.Name,
            Price = 1_000_000,
            SalePrice = 900_000,
            SaleEndDate = DateTime.SpecifyKind(DateTime.UtcNow.AddDays(-1), DateTimeKind.Unspecified),
            Stock = 1,
            ConcurrencyStamp = existing.ConcurrencyStamp
        };

        var result = await controller.Edit(existing.Id, edited, null, null);

        Assert.IsType<ViewResult>(result);
        Assert.False(controller.ModelState.IsValid);
        var reloaded = await env.Db.Products.AsNoTracking().SingleAsync(p => p.Id == existing.Id);
        Assert.Null(reloaded.SalePrice);
        Assert.Null(reloaded.SaleEndDate);
    }

    [Fact]
    public async Task Edit_RejectsSaleEndDateWithoutSalePrice()
    {
        using var env = CreateDisposableEnv();
        var existing = new Product { Name = "AF-001 Edit End Without Sale", Price = 1_000_000, Stock = 1 };
        env.Db.Products.Add(existing);
        await env.Db.SaveChangesAsync();

        var controller = CreateProductsController(env);
        var edited = new Product
        {
            Id = existing.Id,
            Name = existing.Name,
            Price = 1_000_000,
            SalePrice = null,
            SaleEndDate = new DateTime(2030, 1, 31, 23, 59, 0, DateTimeKind.Unspecified),
            Stock = 1,
            ConcurrencyStamp = existing.ConcurrencyStamp
        };

        var result = await controller.Edit(existing.Id, edited, null, null);

        Assert.IsType<ViewResult>(result);
        Assert.False(controller.ModelState.IsValid);
        var reloaded = await env.Db.Products.AsNoTracking().SingleAsync(p => p.Id == existing.Id);
        Assert.Null(reloaded.SaleEndDate);
    }

    [Fact]
    public async Task Create_ValidPermanentSale_WithoutSaleEndDate_Succeeds()
    {
        using var env = CreateDisposableEnv();
        var controller = CreateProductsController(env);
        var product = new Product
        {
            Name = "AF-001 Create Permanent Sale",
            Price = 1_000_000,
            SalePrice = 900_000,
            SaleEndDate = null,
            Stock = 1
        };

        var result = await controller.Create(product, null, null);

        Assert.IsType<RedirectToActionResult>(result);
        var stored = await env.Db.Products.AsNoTracking().SingleAsync(p => p.Name == product.Name);
        Assert.Null(stored.SaleEndDate);
        Assert.Equal(900_000, stored.CurrentPrice);
        Assert.True(stored.IsSaleApplicable);
    }

    [Fact]
    public void StoreLocalDateTime_RoundTripsThroughUtc_AndFormatsForDateTimeLocal()
    {
        var localInput = new DateTime(2030, 1, 31, 23, 59, 0, DateTimeKind.Unspecified);

        var utc = localInput.StoreLocalToUtc();

        Assert.Equal(new DateTime(2030, 1, 31, 16, 59, 0, DateTimeKind.Utc), utc);
        Assert.Equal("2030-01-31T23:59", utc.FormatStoreLocalInput());
        Assert.Null(((DateTime?)null).FormatStoreLocalInput());
    }

    [Fact]
    public async Task Edit_AllowsUnchangedExpiredSaleEndDate_AndUpdatesOtherFields()
    {
        using var env = CreateDisposableEnv();
        var expiredUtc = new DateTime(2026, 6, 30, 0, 0, 0, DateTimeKind.Utc);
        var existing = new Product
        {
            Name = "AF-001 Edit Expired Sale",
            Price = 7_990_000,
            SalePrice = 6_990_000,
            SaleEndDate = expiredUtc,
            Stock = 1
        };
        env.Db.Products.Add(existing);
        await env.Db.SaveChangesAsync();

        var controller = CreateProductsController(env);
        var edited = new Product
        {
            Id = existing.Id,
            Name = "AF-001 Edit Expired Sale Renamed",
            Price = 7_990_000,
            SalePrice = 6_990_000,
            // Giá trị view Edit render lại (UTC -> giờ VN) khi admin chỉ sửa trường khác
            SaleEndDate = existing.SaleEndDate!.Value.UtcToStoreLocal(),
            Stock = 4,
            ConcurrencyStamp = existing.ConcurrencyStamp
        };

        var result = await controller.Edit(existing.Id, edited, null, null);

        Assert.IsType<RedirectToActionResult>(result);
        Assert.True(controller.ModelState.IsValid, string.Join("; ", controller.ModelState.Values.SelectMany(v => v.Errors).Select(e => e.ErrorMessage)));
        var reloaded = await env.Db.Products.AsNoTracking().SingleAsync(p => p.Id == existing.Id);
        Assert.Equal("AF-001 Edit Expired Sale Renamed", reloaded.Name);
        Assert.Equal(4, reloaded.Stock);
        Assert.Equal(6_990_000, reloaded.SalePrice);
        Assert.Equal(expiredUtc.Ticks, reloaded.SaleEndDate!.Value.Ticks);
        Assert.False(reloaded.IsSaleApplicable); // sale đã hết hạn, không tự bật lại
    }

    [Fact]
    public async Task Edit_AllowsUnchangedLegacySaleEndDateWithoutSalePrice_AndUpdatesOtherFields()
    {
        using var env = CreateDisposableEnv();
        var legacyEndUtc = new DateTime(2026, 6, 30, 0, 0, 0, DateTimeKind.Utc);
        var existing = new Product
        {
            Name = "AF-001 Edit Legacy End Only",
            Price = 1_000_000,
            SalePrice = null,
            SaleEndDate = legacyEndUtc,
            Stock = 1
        };
        env.Db.Products.Add(existing);
        await env.Db.SaveChangesAsync();

        var controller = CreateProductsController(env);
        var edited = new Product
        {
            Id = existing.Id,
            Name = "AF-001 Edit Legacy End Only Renamed",
            Price = 1_000_000,
            SalePrice = null,
            SaleEndDate = existing.SaleEndDate!.Value.UtcToStoreLocal(),
            Stock = 2,
            ConcurrencyStamp = existing.ConcurrencyStamp
        };

        var result = await controller.Edit(existing.Id, edited, null, null);

        Assert.IsType<RedirectToActionResult>(result);
        Assert.True(controller.ModelState.IsValid, string.Join("; ", controller.ModelState.Values.SelectMany(v => v.Errors).Select(e => e.ErrorMessage)));
        var reloaded = await env.Db.Products.AsNoTracking().SingleAsync(p => p.Id == existing.Id);
        Assert.Equal("AF-001 Edit Legacy End Only Renamed", reloaded.Name);
        Assert.Equal(2, reloaded.Stock);
        Assert.Null(reloaded.SalePrice);
        Assert.Equal(legacyEndUtc.Ticks, reloaded.SaleEndDate!.Value.Ticks);
    }

    [Fact]
    public async Task Edit_RejectsChangingExpiredSaleEndDateToDifferentPastDate()
    {
        using var env = CreateDisposableEnv();
        var expiredUtc = new DateTime(2026, 6, 30, 0, 0, 0, DateTimeKind.Utc);
        var existing = new Product
        {
            Name = "AF-001 Edit Change Expired Date",
            Price = 1_000_000,
            SalePrice = 900_000,
            SaleEndDate = expiredUtc,
            Stock = 1
        };
        env.Db.Products.Add(existing);
        await env.Db.SaveChangesAsync();

        var controller = CreateProductsController(env);
        var edited = new Product
        {
            Id = existing.Id,
            Name = existing.Name,
            Price = 1_000_000,
            SalePrice = 900_000,
            SaleEndDate = new DateTime(2026, 7, 1, 7, 0, 0, DateTimeKind.Unspecified),
            Stock = 1,
            ConcurrencyStamp = existing.ConcurrencyStamp
        };

        var result = await controller.Edit(existing.Id, edited, null, null);

        Assert.IsType<ViewResult>(result);
        Assert.False(controller.ModelState.IsValid);
        Assert.True(controller.ModelState.TryGetValue(nameof(Product.SaleEndDate), out var endState));
        Assert.NotEmpty(endState!.Errors);
        var reloaded = await env.Db.Products.AsNoTracking().SingleAsync(p => p.Id == existing.Id);
        Assert.Equal(expiredUtc.Ticks, reloaded.SaleEndDate!.Value.Ticks);
    }

    [Fact]
    public async Task Edit_RejectsClearingSalePriceWhileKeepingSaleEndDate()
    {
        using var env = CreateDisposableEnv();
        var futureEndUtc = new DateTime(2030, 1, 31, 0, 0, 0, DateTimeKind.Utc);
        var existing = new Product
        {
            Name = "AF-001 Edit Clear SalePrice",
            Price = 1_000_000,
            SalePrice = 900_000,
            SaleEndDate = futureEndUtc,
            Stock = 1
        };
        env.Db.Products.Add(existing);
        await env.Db.SaveChangesAsync();

        var controller = CreateProductsController(env);
        var edited = new Product
        {
            Id = existing.Id,
            Name = existing.Name,
            Price = 1_000_000,
            SalePrice = null,
            SaleEndDate = existing.SaleEndDate!.Value.UtcToStoreLocal(),
            Stock = 1,
            ConcurrencyStamp = existing.ConcurrencyStamp
        };

        var result = await controller.Edit(existing.Id, edited, null, null);

        Assert.IsType<ViewResult>(result);
        Assert.False(controller.ModelState.IsValid);
        Assert.True(controller.ModelState.TryGetValue(nameof(Product.SaleEndDate), out var endState));
        Assert.NotEmpty(endState!.Errors);
        var reloaded = await env.Db.Products.AsNoTracking().SingleAsync(p => p.Id == existing.Id);
        Assert.Equal(900_000, reloaded.SalePrice);
        Assert.Equal(futureEndUtc.Ticks, reloaded.SaleEndDate!.Value.Ticks);
    }

    [Fact]
    public async Task Edit_ValidSale_ConvertsLocalSaleEndDateToUtc()
    {
        using var env = CreateDisposableEnv();
        var existing = new Product { Name = "AF-001 Edit UTC", Price = 1_000_000, Stock = 1 };
        env.Db.Products.Add(existing);
        await env.Db.SaveChangesAsync();

        var controller = CreateProductsController(env);
        var edited = new Product
        {
            Id = existing.Id,
            Name = existing.Name,
            Price = 1_000_000,
            SalePrice = 900_000,
            SaleEndDate = new DateTime(2030, 1, 31, 23, 59, 0, DateTimeKind.Unspecified),
            Stock = 1,
            ConcurrencyStamp = existing.ConcurrencyStamp
        };

        var result = await controller.Edit(existing.Id, edited, null, null);

        Assert.IsType<RedirectToActionResult>(result);
        Assert.True(controller.ModelState.IsValid);
        var reloaded = await env.Db.Products.AsNoTracking().SingleAsync(p => p.Id == existing.Id);
        Assert.NotNull(reloaded.SaleEndDate);
        Assert.Equal(new DateTime(2030, 1, 31, 16, 59, 0, DateTimeKind.Utc).Ticks, reloaded.SaleEndDate!.Value.Ticks);
        Assert.Equal(900_000, reloaded.CurrentPrice);
        Assert.True(reloaded.IsSaleApplicable);
    }
}

using System.Globalization;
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
using TaiNgheVN.Web.Areas.Admin.Controllers;
using TaiNgheVN.Web.Controllers;
using TaiNgheVN.Web.Models;
using TaiNgheVN.Web.Services;
using StorefrontProductsController = TaiNgheVN.Web.Controllers.ProductsController;

namespace TaiNgheVN.Tests;

/// <summary>
/// Verification tests for ISSUE-STOCK-010: review dates are stored as UTC and must be
/// displayed in the fixed Vietnam store timezone (UTC+7) on both storefront and admin
/// surfaces. The storefront raw-UTC bug was already fixed by DB-012 commit ca063d3
/// (Details.cshtml review date now calls ToLocalFromUtc); this file locks the contract
/// with real SQLite migrations (MigrateAsync, never EnsureCreated).
/// </summary>
public class AuditFix_ISSUE_STOCK_010_Tests
{
    // 2026-12-16 17:30 UTC == 2026-12-17 00:30 Vietnam (UTC+7): crosses the store day boundary.
    private static readonly DateTime BoundaryUtc = new(2026, 12, 16, 17, 30, 0, DateTimeKind.Utc);
    private static readonly DateTime BoundaryStoreLocal = new(2026, 12, 17, 0, 30, 0);
    private static readonly CultureInfo StoreCulture = CultureInfo.GetCultureInfo("vi-VN");

    // =========================================================================
    // Shared helper
    // =========================================================================

    [Fact]
    public void ToLocalFromUtc_BoundaryInstant_1730Utc_IsNextVietnamDay()
    {
        Assert.Equal(BoundaryStoreLocal, BoundaryUtc.ToLocalFromUtc());
        Assert.Equal("17/12/2026", BoundaryUtc.ToLocalFromUtc().ToString("dd/MM/yyyy", StoreCulture));
        Assert.Equal("17/12/2026 00:30", BoundaryUtc.ToLocalFromUtc().ToString("dd/MM/yyyy HH:mm", StoreCulture));
        Assert.Equal("16/12/2026", BoundaryUtc.ToString("dd/MM/yyyy", StoreCulture));

        // EF materializes SQLite DateTime values as Kind=Unspecified; helper must treat them as UTC.
        var unspecified = DateTime.SpecifyKind(BoundaryUtc, DateTimeKind.Unspecified);
        Assert.Equal(BoundaryStoreLocal, unspecified.ToLocalFromUtc());
        Assert.Equal("17/12/2026", unspecified.ToLocalFromUtc().ToString("dd/MM/yyyy", StoreCulture));

        // Just before / at Vietnam midnight boundary (17:00 UTC).
        Assert.Equal("16/12/2026",
            new DateTime(2026, 12, 16, 16, 59, 59, DateTimeKind.Utc)
                .ToLocalFromUtc().ToString("dd/MM/yyyy", StoreCulture));
        Assert.Equal("17/12/2026",
            new DateTime(2026, 12, 16, 17, 0, 0, DateTimeKind.Utc)
                .ToLocalFromUtc().ToString("dd/MM/yyyy", StoreCulture));
    }

    // =========================================================================
    // Persistence: CreatedDate stays UTC unchanged
    // =========================================================================

    [Fact]
    public async Task ReviewCreatedDate_StoredUtcInstant_ReloadsUnchanged()
    {
        await using var env = await Env.CreateAsync();
        var (user, product) = await SeedUserAndProductAsync(env.Db);
        env.Db.Reviews.Add(new Review
        {
            UserId = user.Id,
            ProductId = product.Id,
            Rating = 5,
            Comment = "Boundary review",
            IsApproved = true,
            CreatedDate = BoundaryUtc
        });
        await env.Db.SaveChangesAsync();
        env.Db.ChangeTracker.Clear();

        var stored = await env.Db.Reviews.AsNoTracking()
            .SingleAsync(r => r.UserId == user.Id && r.ProductId == product.Id);
        Assert.Equal(BoundaryUtc.Ticks, stored.CreatedDate.Ticks);
        Assert.Equal(BoundaryUtc, stored.CreatedDate.AsUtc());
        Assert.Equal(BoundaryStoreLocal, stored.CreatedDate.ToLocalFromUtc());
    }

    [Fact]
    public void ReviewEntity_DefaultCreatedDate_IsUtcNow()
    {
        var before = DateTime.UtcNow.AddSeconds(-1);
        var review = new Review();
        var after = DateTime.UtcNow.AddSeconds(1);
        Assert.Equal(DateTimeKind.Utc, review.CreatedDate.Kind);
        Assert.InRange(review.CreatedDate, before, after);
    }

    // =========================================================================
    // Controllers: both surfaces expose the same store-local day
    // =========================================================================

    [Fact]
    public async Task DetailsAndAdminReviews_Boundary1730Utc_DisplaySameVietnamDay()
    {
        await using var env = await Env.CreateAsync();
        var (user, product) = await SeedUserAndProductAsync(env.Db);
        env.Db.Reviews.Add(new Review
        {
            UserId = user.Id,
            ProductId = product.Id,
            Rating = 5,
            Comment = "Boundary review",
            IsApproved = true,
            CreatedDate = BoundaryUtc
        });
        await env.Db.SaveChangesAsync();
        env.Db.ChangeTracker.Clear();

        // Storefront: Products/Details returns the approved review for the view.
        var storeHttp = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity()),
            RequestServices = env.Services
        };
        var storeAccessor = new HttpContextAccessor { HttpContext = storeHttp };
        var storefront = new StorefrontProductsController(
            new ProductRepository(env.Db),
            new FakeFileStorage(),
            env.Db,
            env.UserManager,
            new AuditLogger(env.Db, storeAccessor))
        {
            ControllerContext = new ControllerContext { HttpContext = storeHttp },
            TempData = new TempDataDictionary(storeHttp, new DummyTempDataProvider()),
            Url = new SimpleUrlHelper(new ActionContext(storeHttp, new RouteData(), new ActionDescriptor()))
        };

        var storefrontView = Assert.IsType<ViewResult>(await storefront.Details(product.Id));
        var vm = Assert.IsType<ProductDetailViewModel>(storefrontView.Model);
        var storefrontReview = Assert.Single(vm.Reviews);
        Assert.Equal(BoundaryUtc.Ticks, storefrontReview.CreatedDate.Ticks);
        Assert.Equal("17/12/2026",
            storefrontReview.CreatedDate.ToLocalFromUtc().ToString("dd/MM/yyyy", StoreCulture));
        Assert.Equal("2026-12-17",
            storefrontReview.CreatedDate.ToLocalFromUtc().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));

        // Admin: Admin/Reviews/Index returns the review for moderation.
        var adminHttp = new DefaultHttpContext();
        var admin = new ReviewsController(
            env.Db,
            new AuditLogger(env.Db, new HttpContextAccessor { HttpContext = adminHttp }))
        {
            ControllerContext = new ControllerContext { HttpContext = adminHttp }
        };
        var adminView = Assert.IsType<ViewResult>(await admin.Index(null, 1));
        var adminReviews = Assert.IsAssignableFrom<IEnumerable<Review>>(adminView.Model).ToList();
        var adminReview = Assert.Single(adminReviews, r => r.Id == storefrontReview.Id);
        Assert.Equal(BoundaryUtc.Ticks, adminReview.CreatedDate.Ticks);
        Assert.Equal("17/12/2026 00:30",
            adminReview.CreatedDate.ToLocalFromUtc().ToString("dd/MM/yyyy HH:mm", StoreCulture));
        Assert.Equal(
            storefrontReview.CreatedDate.ToLocalFromUtc().Date,
            adminReview.CreatedDate.ToLocalFromUtc().Date);
    }

    [Fact]
    public async Task AddReview_PersistsCreatedDateAsUtc_Unchanged()
    {
        await using var env = await Env.CreateAsync();
        var (user, product) = await SeedUserAndProductAsync(env.Db);
        var order = new Order
        {
            UserId = user.Id,
            OrderDate = DateTime.UtcNow,
            Status = OrderStatus.Confirmed,
            Total = 100_000,
            DiscountedTotal = 100_000,
            ShippingName = "STOCK010 Buyer",
            ShippingAddress = "1 Test Street",
            ShippingPhone = "0901234567"
        };
        order.OrderItems.Add(new OrderItem { ProductId = product.Id, Quantity = 1, UnitPrice = 100_000 });
        env.Db.Orders.Add(order);
        await env.Db.SaveChangesAsync();

        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.NameIdentifier, user.Id),
                new Claim(ClaimTypes.Name, user.UserName ?? user.Email ?? "buyer")
            }, "TestAuth")),
            RequestServices = env.Services
        };
        var accessor = new HttpContextAccessor { HttpContext = http };
        var controller = new StorefrontProductsController(
            new ProductRepository(env.Db),
            new FakeFileStorage(),
            env.Db,
            env.UserManager,
            new AuditLogger(env.Db, accessor))
        {
            ControllerContext = new ControllerContext { HttpContext = http },
            TempData = new TempDataDictionary(http, new DummyTempDataProvider()),
            Url = new SimpleUrlHelper(new ActionContext(http, new RouteData(), new ActionDescriptor()))
        };

        var beforeUtc = DateTime.UtcNow;
        var result = await controller.AddReview(product.Id, 5, "UTC storage check");
        var afterUtc = DateTime.UtcNow;

        Assert.IsType<RedirectToActionResult>(result);
        env.Db.ChangeTracker.Clear();
        var saved = await env.Db.Reviews.AsNoTracking()
            .SingleAsync(r => r.UserId == user.Id && r.ProductId == product.Id);
        Assert.Equal(5, saved.Rating);
        Assert.False(saved.IsApproved);
        // SQLite stores UTC ticks without kind; the stored instant must stay within the UTC window.
        Assert.InRange(saved.CreatedDate.AsUtc(), beforeUtc.AddSeconds(-1), afterUtc.AddSeconds(1));
        Assert.Equal(DateTimeKind.Utc, saved.CreatedDate.AsUtc().Kind);
        Assert.Equal(saved.CreatedDate.Ticks, saved.CreatedDate.AsUtc().Ticks);
    }

    // =========================================================================
    // Source contracts: every review date display converts UTC -> store local
    // =========================================================================

    [Fact]
    public void ReviewViews_UseStoreLocalConversion_NoRawUtcSurface()
    {
        var details = ReadRepoFile("TaiNgheVN.Web", "Views", "Products", "Details.cshtml");
        Assert.Contains(
            "@review.CreatedDate.ToLocalFromUtc().ToString(\"dd/MM/yyyy\")",
            details);
        Assert.DoesNotContain("review.CreatedDate.ToString(", details);

        var adminIndex = ReadRepoFile(
            "TaiNgheVN.Web", "Components", "Admin", "ReviewModeration.razor");
        Assert.Contains(
            "@r.CreatedDate.ToLocalFromUtc().ToString(\"dd/MM/yyyy HH:mm\")",
            adminIndex);
        Assert.DoesNotContain("r.CreatedDate.ToString(", adminIndex);

        // Full audit: no Razor view or Blazor component renders a review CreatedDate without UTC -> store-local conversion.
        var detailsDir = Path.GetDirectoryName(ResolveRepoFile(
            "TaiNgheVN.Web", "Views", "Products", "Details.cshtml"))!;
        var webRoot = Directory.GetParent(Directory.GetParent(detailsDir)!.FullName)!.FullName;
        var viewFiles = Directory.EnumerateFiles(
                Path.Combine(webRoot, "Views"), "*.cshtml", SearchOption.AllDirectories)
            .Concat(Directory.EnumerateFiles(
                Path.Combine(webRoot, "Areas", "Admin", "Views"), "*.cshtml", SearchOption.AllDirectories))
            .Concat(Directory.EnumerateFiles(
                Path.Combine(webRoot, "Components"), "*.razor", SearchOption.AllDirectories))
            .ToList();
        Assert.NotEmpty(viewFiles);

        var rawReviewDateLines = new List<string>();
        var convertedReviewDateLines = new List<string>();
        foreach (var file in viewFiles)
        {
            var relative = Path.GetRelativePath(webRoot, file);
            foreach (var line in File.ReadLines(file))
            {
                if (!line.Contains("CreatedDate", StringComparison.Ordinal)) continue;
                if (!line.Contains("ToString", StringComparison.Ordinal)
                    && !line.Contains("@", StringComparison.Ordinal)) continue;
                if (!line.Contains("review", StringComparison.OrdinalIgnoreCase)
                    && !relative.Contains("Review", StringComparison.OrdinalIgnoreCase)) continue;

                if (line.Contains("ToLocalFromUtc", StringComparison.Ordinal)
                    || line.Contains("UtcToStoreLocal", StringComparison.Ordinal))
                    convertedReviewDateLines.Add(relative + ": " + line.Trim());
                else
                    rawReviewDateLines.Add(relative + ": " + line.Trim());
            }
        }

        Assert.Empty(rawReviewDateLines);
        Assert.Contains(convertedReviewDateLines, l => l.Contains("Products\\Details.cshtml")
            || l.Contains("Products/Details.cshtml"));
        Assert.Contains(convertedReviewDateLines, l => l.Contains("ReviewModeration.razor"));

        // No JSON/API controller exposes a review date field that could bypass the store-local UI contract.
        var apiDir = Path.Combine(webRoot, "Controllers", "Api");
        foreach (var apiFile in Directory.EnumerateFiles(apiDir, "*.cs", SearchOption.AllDirectories))
        {
            var source = File.ReadAllText(apiFile);
            Assert.DoesNotContain("Review", source, StringComparison.Ordinal);
        }
    }

    // =========================================================================
    // Helpers
    // =========================================================================

    private static async Task<(AppUser User, Product Product)> SeedUserAndProductAsync(AppDbContext db)
    {
        var suffix = Guid.NewGuid().ToString("N");
        var user = new AppUser
        {
            Id = "stock010-user-" + suffix,
            UserName = $"stock010-{suffix}@test.local",
            NormalizedUserName = $"STOCK010-{suffix}@TEST.LOCAL",
            Email = $"stock010-{suffix}@test.local",
            NormalizedEmail = $"STOCK010-{suffix}@TEST.LOCAL",
            EmailConfirmed = true,
            FullName = "STOCK010 Reviewer",
            SecurityStamp = Guid.NewGuid().ToString("N"),
            ConcurrencyStamp = Guid.NewGuid().ToString("N")
        };
        var product = new Product
        {
            Name = "STOCK010 Boundary Headphone",
            Price = 1_000_000,
            Stock = 5
        };
        db.Users.Add(user);
        db.Products.Add(product);
        await db.SaveChangesAsync();
        return (user, product);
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

    private sealed class DummyTempDataProvider : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }

    private sealed class Env : IAsyncDisposable
    {
        private readonly SqliteConnection _connection;
        private readonly ServiceProvider _services;
        public AppDbContext Db { get; }
        public ServiceProvider Services => _services;
        public UserManager<AppUser> UserManager { get; }

        private Env(SqliteConnection connection, ServiceProvider services, AppDbContext db, UserManager<AppUser> userManager)
        {
            _connection = connection;
            _services = services;
            Db = db;
            UserManager = userManager;
        }

        public static async Task<Env> CreateAsync()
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
            var userManager = sp.GetRequiredService<UserManager<AppUser>>();
            return new Env(connection, sp, db, userManager);
        }

        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
            _services.Dispose();
            await _connection.DisposeAsync();
        }
    }
}

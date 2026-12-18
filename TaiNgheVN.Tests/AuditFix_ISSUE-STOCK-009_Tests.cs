using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TaiNgheVN.Core;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Core.Interfaces;
using TaiNgheVN.Core.Models;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Infrastructure.Repositories;
using TaiNgheVN.Web.Controllers;
using TaiNgheVN.Web.Services;

namespace TaiNgheVN.Tests;

/// <summary>
/// Regression tests for ISSUE-STOCK-009: ProductsController.AddReview must verify the target
/// product exists before any purchased/duplicate check or Review insert. A tampered, cached or
/// orphaned productId must yield the same NotFound contract as Products/Details (no FK
/// DbUpdateException / HTTP 500 and no Review row). Uses a real file-backed SQLite database
/// with real MigrateAsync (never EnsureCreated).
/// </summary>
public class AuditFix_ISSUE_STOCK_009_Tests
{
    private const string DuplicateReviewMessage = "Bạn đã đánh giá sản phẩm này rồi.";

    // =========================================================================
    // Missing product must be rejected before purchase guard / DB write
    // =========================================================================

    [Fact]
    public async Task AddReview_NonexistentProductWithOrphanedOrderItem_ReturnsNotFound_NoReview()
    {
        await using var env = await FileDbEnv.CreateAsync();
        string buyerId;
        string buyerEmail;
        int orderItemId;

        await using (var seedDb = env.CreateContext())
        {
            var (buyer, _, order) = SeedPurchasedOrder(seedDb);
            buyerId = buyer.Id;
            buyerEmail = buyer.Email!;
            orderItemId = await seedDb.OrderItems.AsNoTracking()
                .Where(i => i.OrderId == order.Id)
                .Select(i => i.Id)
                .SingleAsync();
        }

        // Simulate inconsistent data: an OrderItem still pointing at product 999999 that no
        // longer exists (e.g. bulk/manual DB edit or failed import outside FK enforcement).
        // This is the exact path that previously reached SaveChanges and failed the FK.
        await using (var raw = new SqliteConnection($"Data Source={env.DbPath};Foreign Keys=False;Default Timeout=30"))
        {
            await raw.OpenAsync();
            await using (var pragma = raw.CreateCommand())
            {
                pragma.CommandText = "PRAGMA foreign_keys = OFF;";
                await pragma.ExecuteNonQueryAsync();
            }
            await using var update = raw.CreateCommand();
            update.CommandText = "UPDATE OrderItems SET ProductId = 999999 WHERE Id = @id;";
            update.Parameters.AddWithValue("@id", orderItemId);
            Assert.Equal(1, await update.ExecuteNonQueryAsync());
        }

        await using var db = env.CreateContext();
        await db.Database.OpenConnectionAsync();
        try
        {
            await db.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys = ON;");
            var controller = BuildProductsController(db, BuildHttp(buyerId, buyerEmail));

            var result = await controller.AddReview(999999, 5, "Orphaned purchase must not cause 500");

            Assert.IsType<NotFoundResult>(result);
            Assert.Null(controller.TempData["Error"]);
            Assert.Null(controller.TempData["Success"]);
            Assert.False(db.ChangeTracker.HasChanges());
            Assert.Empty(db.ChangeTracker.Entries<Review>());

            await using var verify = env.CreateContext();
            Assert.Empty(await verify.Reviews.AsNoTracking()
                .Where(r => r.ProductId == 999999)
                .ToListAsync());

            // Contract consistency: Details keeps returning NotFound for the same missing product.
            await using var detailsDb = env.CreateContext();
            var detailsController = BuildProductsController(detailsDb, BuildHttp(buyerId, buyerEmail));
            Assert.IsType<NotFoundResult>(await detailsController.Details(999999));
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(int.MinValue)]
    [InlineData(999999)]
    [InlineData(int.MaxValue)]
    public async Task AddReview_GarbageProductId_ReturnsNotFound_NoReview(int productId)
    {
        await using var env = await FileDbEnv.CreateAsync();
        string userId;
        string userEmail;

        await using (var seedDb = env.CreateContext())
        {
            var user = NewUser(NewId("garbage-user"), "Người Dùng Rác");
            seedDb.Users.Add(user);
            await seedDb.SaveChangesAsync();
            userId = user.Id;
            userEmail = user.Email!;
        }

        await using var db = env.CreateContext();
        var controller = BuildProductsController(db, BuildHttp(userId, userEmail));

        var result = await controller.AddReview(productId, 5, "Garbage product id");

        // Must be the same 404 contract as Details, not a redirect and never a 500.
        Assert.IsType<NotFoundResult>(result);
        Assert.Null(controller.TempData["Error"]);
        Assert.Null(controller.TempData["Success"]);
        Assert.False(db.ChangeTracker.HasChanges());
        Assert.Empty(db.ChangeTracker.Entries<Review>());

        await using var verify = env.CreateContext();
        Assert.Empty(await verify.Reviews.AsNoTracking().ToListAsync());
    }

    // =========================================================================
    // Existing behavior preserved for a real product
    // =========================================================================

    [Fact]
    public async Task AddReview_ValidProduct_StillPersistsPendingReview()
    {
        await using var env = await FileDbEnv.CreateAsync();
        string buyerId;
        string buyerEmail;
        int productId;

        await using (var seedDb = env.CreateContext())
        {
            var (buyer, product, _) = SeedPurchasedOrder(seedDb);
            buyerId = buyer.Id;
            buyerEmail = buyer.Email!;
            productId = product.Id;
        }

        await using var db = env.CreateContext();
        var controller = BuildProductsController(db, BuildHttp(buyerId, buyerEmail));

        var beforeUtc = DateTime.UtcNow;
        var result = await controller.AddReview(productId, 5, "  Sản phẩm hợp lệ  ");
        var afterUtc = DateTime.UtcNow;

        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal(nameof(ProductsController.Details), redirect.ActionName);
        Assert.Equal(productId, redirect.RouteValues?["id"]);
        Assert.Null(controller.TempData["Error"]);
        Assert.Equal("Cảm ơn bạn đã đánh giá! Đánh giá sẽ hiển thị sau khi được duyệt.", controller.TempData["Success"]);

        db.ChangeTracker.Clear();
        var saved = await db.Reviews.AsNoTracking().SingleAsync(r => r.ProductId == productId);
        Assert.Equal(buyerId, saved.UserId);
        Assert.Equal(5, saved.Rating);
        Assert.Equal("Sản phẩm hợp lệ", saved.Comment);
        Assert.False(saved.IsApproved);
        Assert.Equal(DateTimeKind.Utc, saved.CreatedDate.AsUtc().Kind);
        Assert.InRange(saved.CreatedDate.AsUtc(), beforeUtc.AddSeconds(-1), afterUtc.AddSeconds(1));
    }

    [Fact]
    public async Task AddReview_ExistingReviewForValidProduct_StillReturnsDuplicateError()
    {
        await using var env = await FileDbEnv.CreateAsync();
        string buyerId;
        string buyerEmail;
        int productId;

        await using (var seedDb = env.CreateContext())
        {
            var (buyer, product, _) = SeedPurchasedOrder(seedDb);
            buyerId = buyer.Id;
            buyerEmail = buyer.Email!;
            productId = product.Id;
        }

        await using var db = env.CreateContext();
        var firstController = BuildProductsController(db, BuildHttp(buyerId, buyerEmail));
        Assert.IsType<RedirectToActionResult>(await firstController.AddReview(productId, 4, "Lần đầu"));

        await using var db2 = env.CreateContext();
        var secondController = BuildProductsController(db2, BuildHttp(buyerId, buyerEmail));
        var result = await secondController.AddReview(productId, 5, "Lần hai");

        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal(nameof(ProductsController.Details), redirect.ActionName);
        Assert.Equal(productId, redirect.RouteValues?["id"]);
        Assert.Equal(DuplicateReviewMessage, secondController.TempData["Error"]);
        Assert.Null(secondController.TempData["Success"]);

        await using var verify = env.CreateContext();
        Assert.Equal(1, await verify.Reviews.AsNoTracking().CountAsync(r => r.ProductId == productId));
    }

    // =========================================================================
    // Helpers
    // =========================================================================

    private static string NewId(string prefix) => $"{prefix}-{Guid.NewGuid():N}";

    private static AppUser NewUser(string id, string fullName)
    {
        var email = $"{id}@stock009.test";
        return new AppUser
        {
            Id = id,
            UserName = email,
            NormalizedUserName = email.ToUpperInvariant(),
            Email = email,
            NormalizedEmail = email.ToUpperInvariant(),
            EmailConfirmed = true,
            FullName = fullName,
            SecurityStamp = Guid.NewGuid().ToString("N"),
            ConcurrencyStamp = Guid.NewGuid().ToString("N")
        };
    }

    private static (AppUser Buyer, Product Product, Order Order) SeedPurchasedOrder(AppDbContext db)
    {
        var buyer = NewUser(NewId("buyer"), "Người Mua");
        var product = new Product { Name = "Tai nghe STOCK009", Price = 1_000_000, Stock = 5 };
        db.Users.Add(buyer);
        db.Products.Add(product);
        db.SaveChanges();

        var order = new Order
        {
            UserId = buyer.Id,
            Status = OrderStatus.Delivered,
            Total = 1_000_000,
            DiscountedTotal = 1_000_000,
            ShippingName = "Người Mua",
            ShippingAddress = "123 Đường Test",
            ShippingPhone = "0901234567",
            OrderDate = DateTime.UtcNow.AddDays(-1)
        };
        order.OrderItems.Add(new OrderItem
        {
            ProductId = product.Id,
            Quantity = 1,
            UnitPrice = 1_000_000
        });
        db.Orders.Add(order);
        db.SaveChanges();
        return (buyer, product, order);
    }

    private static DefaultHttpContext BuildHttp(string userId, string userName)
    {
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.NameIdentifier, userId),
                new Claim(ClaimTypes.Name, userName)
            }, "TestAuth"))
        };
        http.Request.ContentType = "application/x-www-form-urlencoded";
        http.Request.Body = new MemoryStream();
        return http;
    }

    private static UserManager<AppUser> CreateUserManager(AppDbContext db)
    {
        var store = new UserStore<AppUser, IdentityRole, AppDbContext>(db);
        return new UserManager<AppUser>(
            store,
            Options.Create(new IdentityOptions()),
            new PasswordHasher<AppUser>(),
            Array.Empty<IUserValidator<AppUser>>(),
            Array.Empty<IPasswordValidator<AppUser>>(),
            new UpperInvariantLookupNormalizer(),
            new IdentityErrorDescriber(),
            new ServiceCollection().BuildServiceProvider(),
            NullLogger<UserManager<AppUser>>.Instance);
    }

    private static ProductsController BuildProductsController(AppDbContext db, DefaultHttpContext http)
    {
        var audit = new AuditLogger(db, new HttpContextAccessor { HttpContext = http });
        var controller = new ProductsController(
            new ProductRepository(db),
            new FakeFileStorage(),
            db,
            CreateUserManager(db),
            audit,
            new StockService(db),
            NullLogger<ProductsController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = http },
            TempData = new TempDataDictionary(http, new DummyTempDataProvider())
        };
        controller.Url = new SimpleUrlHelper(new ActionContext(http, new RouteData(), new ActionDescriptor()));
        return controller;
    }

    private sealed class FakeFileStorage : IFileStorageService
    {
        public Task<string> SaveFileAsync(FileUploadData file, string folderName)
            => Task.FromResult($"/user-uploads/{folderName}/stock009.jpg");
        public Task DeleteFileAsync(string filePath) => Task.CompletedTask;
    }

    private sealed class SimpleUrlHelper : IUrlHelper
    {
        public ActionContext ActionContext { get; }
        public SimpleUrlHelper(ActionContext context) => ActionContext = context;
        public string? Action(UrlActionContext actionContext) => $"/{actionContext.Action}";
        public string? Content(string? contentPath) => contentPath ?? string.Empty;
        public bool IsLocalUrl(string? url) => !string.IsNullOrEmpty(url) && url.StartsWith('/');
        public string? Link(string? routeName, object? values) => "/";
        public string? RouteUrl(UrlRouteContext routeContext) => "/";
    }

    private sealed class DummyTempDataProvider : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }

    private sealed class FileDbEnv : IAsyncDisposable
    {
        private readonly string _directory;
        public string DbPath { get; }
        public string ConnectionString { get; }

        private FileDbEnv(string directory, string dbPath)
        {
            _directory = directory;
            DbPath = dbPath;
            ConnectionString = $"Data Source={dbPath};Default Timeout=30";
        }

        public AppDbContext CreateContext()
        {
            var builder = new DbContextOptionsBuilder<AppDbContext>()
                .UseSqlite(ConnectionString);
            return new AppDbContext(builder.Options);
        }

        public static async Task<FileDbEnv> CreateAsync()
        {
            var directory = Path.Combine(
                Path.GetTempPath(),
                "tnv-stock009-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            var env = new FileDbEnv(directory, Path.Combine(directory, "review-product.db"));
            await using var db = env.CreateContext();
            await db.Database.MigrateAsync();
            return env;
        }

        public ValueTask DisposeAsync()
        {
            SqliteConnection.ClearAllPools();
            try
            {
                if (Directory.Exists(_directory))
                    Directory.Delete(_directory, recursive: true);
            }
            catch (IOException)
            {
                // Best-effort temp cleanup; leftover temp folder does not affect test results.
            }
            catch (UnauthorizedAccessException)
            {
                // Best-effort temp cleanup; leftover temp folder does not affect test results.
            }
            return ValueTask.CompletedTask;
        }
    }
}

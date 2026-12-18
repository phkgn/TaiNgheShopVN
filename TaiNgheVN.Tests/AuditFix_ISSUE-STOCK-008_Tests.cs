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
using Microsoft.EntityFrameworkCore.Diagnostics;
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
/// Regression tests for ISSUE-STOCK-008: ProductsController.AddReview does a check-then-insert
/// against the unique Reviews(UserId, ProductId) index. Two concurrent requests can both pass
/// the pre-check; the losing SaveChanges must map the SQLite unique-constraint violation to the
/// friendly "already reviewed" message instead of HTTP 500, without swallowing other DB errors.
/// Uses a real file-backed SQLite database with real MigrateAsync (never EnsureCreated).
/// </summary>
public class AuditFix_ISSUE_STOCK_008_Tests
{
    private const string DuplicateReviewMessage = "Bạn đã đánh giá sản phẩm này rồi.";

    // =========================================================================
    // Concurrent duplicate race (deterministic check-then-insert interleaving)
    // =========================================================================

    [Fact]
    public async Task AddReview_ConcurrentDuplicateRace_ReturnsFriendlyError_AndKeepsSingleReview()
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

        // Context B pauses at SavingChanges AFTER its AnyAsync pre-check returned false and
        // BEFORE its INSERT executes. Context A then commits the winning review first.
        var gate = new SaveChangesGateInterceptor();
        await using var dbB = env.CreateContext(gate);
        await using var dbA = env.CreateContext();

        var controllerB = BuildProductsController(dbB, BuildHttp(buyerId, buyerEmail));
        var controllerA = BuildProductsController(dbA, BuildHttp(buyerId, buyerEmail));

        var taskB = controllerB.AddReview(productId, 4, "From tab B");
        await gate.ReachedSaveChanges.WaitAsync(TimeSpan.FromSeconds(10));

        var resultA = await controllerA.AddReview(productId, 5, "From tab A");
        var redirectA = Assert.IsType<RedirectToActionResult>(resultA);
        Assert.Equal(nameof(ProductsController.Details), redirectA.ActionName);
        Assert.Equal(productId, redirectA.RouteValues?["id"]);
        Assert.Null(controllerA.TempData["Error"]);
        Assert.False(string.IsNullOrWhiteSpace(controllerA.TempData["Success"] as string));

        gate.Release();
        var resultB = await taskB.WaitAsync(TimeSpan.FromSeconds(15));

        var redirectB = Assert.IsType<RedirectToActionResult>(resultB);
        Assert.Equal(nameof(ProductsController.Details), redirectB.ActionName);
        Assert.Equal(productId, redirectB.RouteValues?["id"]);
        Assert.Equal(DuplicateReviewMessage, controllerB.TempData["Error"]);
        Assert.Null(controllerB.TempData["Success"]);
        // ChangeTracker must be cleared after the constraint failure so no dangling Added Review remains.
        Assert.False(dbB.ChangeTracker.HasChanges());
        Assert.Empty(dbB.ChangeTracker.Entries<Review>());

        await using var verifyDb = env.CreateContext();
        var rows = await verifyDb.Reviews.AsNoTracking()
            .Where(r => r.ProductId == productId)
            .ToListAsync();
        var saved = Assert.Single(rows);
        Assert.Equal(buyerId, saved.UserId);
        Assert.Equal(5, saved.Rating);
        Assert.Equal("From tab A", saved.Comment);
        Assert.False(saved.IsApproved);
    }

    // =========================================================================
    // Precision: non-duplicate DB failures must still propagate (no swallowing)
    // =========================================================================

    [Fact]
    public async Task AddReview_ForeignKeyConstraintFailure_PropagatesDbUpdateException()
    {
        await using var env = await FileDbEnv.CreateAsync();
        string buyerId;
        string buyerEmail;
        int productId;

        await using (var seedDb = env.CreateContext())
        {
            var (buyer, product, order) = SeedPurchasedOrder(seedDb);
            buyerId = buyer.Id;
            buyerEmail = buyer.Email!;
            productId = product.Id;

            // ISSUE-STOCK-009 rejects nonexistent products before SaveChanges, so a missing
            // productId can no longer reach the Reviews.ProductId FK. Keep proving FK violations
            // are not swallowed using the equivalent inconsistent-data case: the product exists
            // (passes the early guard) but the Order link points to a user row that does not exist
            // (inserted outside FK enforcement), so Review.UserId FK fails at INSERT.
            await using var raw = new SqliteConnection($"Data Source={env.DbPath};Foreign Keys=False;Default Timeout=30");
            await raw.OpenAsync();
            await using (var pragma = raw.CreateCommand())
            {
                pragma.CommandText = "PRAGMA foreign_keys = OFF;";
                await pragma.ExecuteNonQueryAsync();
            }
            await using (var update = raw.CreateCommand())
            {
                update.CommandText = "UPDATE Orders SET UserId = @ghost WHERE Id = @id;";
                update.Parameters.AddWithValue("@ghost", "ghost-user-stock008");
                update.Parameters.AddWithValue("@id", order.Id);
                Assert.Equal(1, await update.ExecuteNonQueryAsync());
            }
            buyerId = "ghost-user-stock008";
            buyerEmail = "ghost@stock008.test";
        }

        await using var db = env.CreateContext();
        await db.Database.OpenConnectionAsync();
        try
        {
            await db.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys = ON;");
            var controller = BuildProductsController(db, BuildHttp(buyerId, buyerEmail));

            var ex = await Assert.ThrowsAsync<DbUpdateException>(
                () => controller.AddReview(productId, 5, "FK failure should not be swallowed"));

            var sqlite = Assert.IsType<SqliteException>(ex.InnerException);
            Assert.Equal(19, sqlite.SqliteErrorCode);
            Assert.Contains("FOREIGN KEY constraint failed", sqlite.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Null(controller.TempData["Error"]);
            Assert.Null(controller.TempData["Success"]);
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    [Fact]
    public async Task AddReview_UniqueConstraintOnOtherColumns_PropagatesDbUpdateException()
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
            await seedDb.Database.ExecuteSqlRawAsync(
                "CREATE TRIGGER trg_test_other_unique BEFORE INSERT ON Reviews " +
                "BEGIN SELECT RAISE(ABORT, 'UNIQUE constraint failed: Reviews.Id'); END;");
        }

        await using var db = env.CreateContext();
        var controller = BuildProductsController(db, BuildHttp(buyerId, buyerEmail));

        var ex = await Assert.ThrowsAsync<DbUpdateException>(
            () => controller.AddReview(productId, 5, "Wrong unique constraint must not be swallowed"));

        var sqlite = Assert.IsType<SqliteException>(ex.InnerException);
        Assert.Equal(19, sqlite.SqliteErrorCode);
        Assert.Contains("UNIQUE constraint failed", sqlite.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Null(controller.TempData["Error"]);
        Assert.Null(controller.TempData["Success"]);
    }

    // =========================================================================
    // Existing guards / happy path remain unchanged
    // =========================================================================

    [Fact]
    public async Task AddReview_ExistingReview_PrecheckStillReturnsFriendlyError()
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
            seedDb.Reviews.Add(new Review
            {
                UserId = buyerId,
                ProductId = productId,
                Rating = 3,
                Comment = "Old review",
                IsApproved = false
            });
            await seedDb.SaveChangesAsync();
        }

        await using var db = env.CreateContext();
        var controller = BuildProductsController(db, BuildHttp(buyerId, buyerEmail));

        var result = await controller.AddReview(productId, 5, "Second review");

        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal(nameof(ProductsController.Details), redirect.ActionName);
        Assert.Equal(productId, redirect.RouteValues?["id"]);
        Assert.Equal(DuplicateReviewMessage, controller.TempData["Error"]);
        Assert.Null(controller.TempData["Success"]);
        Assert.False(db.ChangeTracker.HasChanges());
        Assert.Equal(1, await db.Reviews.AsNoTracking().CountAsync(r => r.ProductId == productId));
    }

    [Fact]
    public async Task AddReview_HappyPath_TrimsComment_SetsPendingApproval()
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

        var result = await controller.AddReview(productId, 5, "  Rất tốt  ");

        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal(nameof(ProductsController.Details), redirect.ActionName);
        Assert.Equal(productId, redirect.RouteValues?["id"]);
        Assert.Null(controller.TempData["Error"]);
        Assert.Equal("Cảm ơn bạn đã đánh giá! Đánh giá sẽ hiển thị sau khi được duyệt.", controller.TempData["Success"]);

        db.ChangeTracker.Clear();
        var saved = await db.Reviews.AsNoTracking().SingleAsync(r => r.ProductId == productId);
        Assert.Equal(buyerId, saved.UserId);
        Assert.Equal(5, saved.Rating);
        Assert.Equal("Rất tốt", saved.Comment);
        Assert.False(saved.IsApproved);
    }

    [Fact]
    public async Task AddReview_PurchaseAndRatingGuards_StillRejectWithoutPersisting()
    {
        await using var env = await FileDbEnv.CreateAsync();
        string nonBuyerId;
        string nonBuyerEmail;
        string buyerId;
        string buyerEmail;
        int productId;

        await using (var seedDb = env.CreateContext())
        {
            var (buyer, product, _) = SeedPurchasedOrder(seedDb);
            buyerId = buyer.Id;
            buyerEmail = buyer.Email!;
            productId = product.Id;
            var nonBuyer = NewUser(NewId("nonbuyer"), "Người Chưa Mua");
            seedDb.Users.Add(nonBuyer);
            await seedDb.SaveChangesAsync();
            nonBuyerId = nonBuyer.Id;
            nonBuyerEmail = nonBuyer.Email!;
        }

        await using (var db = env.CreateContext())
        {
            var controller = BuildProductsController(db, BuildHttp(nonBuyerId, nonBuyerEmail));
            var result = await controller.AddReview(productId, 5, "Chưa mua");
            var redirect = Assert.IsType<RedirectToActionResult>(result);
            Assert.Equal(nameof(ProductsController.Details), redirect.ActionName);
            Assert.Equal("Chỉ khách hàng đã mua sản phẩm mới có thể đánh giá.", controller.TempData["Error"]);
        }

        await using (var db = env.CreateContext())
        {
            var controller = BuildProductsController(db, BuildHttp(buyerId, buyerEmail));
            var result = await controller.AddReview(productId, 6, "Sai số sao");
            var redirect = Assert.IsType<RedirectToActionResult>(result);
            Assert.Equal(nameof(ProductsController.Details), redirect.ActionName);
            Assert.Equal("Đánh giá phải từ 1 đến 5 sao.", controller.TempData["Error"]);
        }

        await using var verify = env.CreateContext();
        Assert.Empty(await verify.Reviews.AsNoTracking().Where(r => r.ProductId == productId).ToListAsync());
    }

    // =========================================================================
    // Helpers
    // =========================================================================

    private static string NewId(string prefix) => $"{prefix}-{Guid.NewGuid():N}";

    private static AppUser NewUser(string id, string fullName)
    {
        var email = $"{id}@stock008.test";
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
        var product = new Product { Name = "Tai nghe STOCK008", Price = 1_000_000, Stock = 5 };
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
            => Task.FromResult($"/user-uploads/{folderName}/stock008.jpg");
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

    /// <summary>
    /// Pauses SaveChangesAsync of the losing request after its pre-check and before its INSERT,
    /// letting the test deterministically commit the winning request first.
    /// </summary>
    private sealed class SaveChangesGateInterceptor : SaveChangesInterceptor
    {
        private readonly TaskCompletionSource _reached =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task ReachedSaveChanges => _reached.Task;
        public void Release() => _release.TrySetResult();

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            _reached.TrySetResult();
            await _release.Task.WaitAsync(cancellationToken);
            return result;
        }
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

        public AppDbContext CreateContext(SaveChangesInterceptor? interceptor = null)
        {
            var builder = new DbContextOptionsBuilder<AppDbContext>()
                .UseSqlite(ConnectionString);
            if (interceptor is not null)
                builder.AddInterceptors(interceptor);
            return new AppDbContext(builder.Options);
        }

        public static async Task<FileDbEnv> CreateAsync()
        {
            var directory = Path.Combine(
                Path.GetTempPath(),
                "tnv-stock008-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            var env = new FileDbEnv(directory, Path.Combine(directory, "review-race.db"));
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

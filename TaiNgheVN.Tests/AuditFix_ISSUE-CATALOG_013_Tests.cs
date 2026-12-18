using System.Data.Common;
using System.Security.Claims;
using System.Text.Json;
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
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Web.Controllers;

namespace TaiNgheVN.Tests;

/// <summary>
/// Regression tests for ISSUE-CATALOG-013: WishlistController.Toggle / ToggleJson
/// check-then-add (and sibling check-then-remove) races must converge idempotently
/// instead of surfacing DbUpdateException/DbUpdateConcurrencyException as HTTP 500.
/// Uses real EF migrations on a real SQLite file with separate connections and a
/// deterministic TaskCompletionSource barrier (no sleeps).
/// </summary>
public class AuditFix_ISSUE_CATALOG_013_Tests
{
    // ---------------------------------------------------------------------
    // Test infrastructure
    // ---------------------------------------------------------------------

    private sealed class DummyTempDataProvider : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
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

    /// <summary>
    /// Deterministic rendezvous: each of N participating requests signals arrival and
    /// blocks before its first WishlistItems write (INSERT/DELETE/UPDATE), guaranteeing
    /// that all requests execute their read against the same pre-write state before
    /// any of them mutates the row.
    /// </summary>
    private sealed class BarrierGate
    {
        private readonly TaskCompletionSource _allArrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly int _expected;
        private int _arrivals;

        public BarrierGate(int expected) => _expected = expected;

        public async Task ArriveAsync(CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref _arrivals) == _expected)
                _allArrived.TrySetResult();
            await _allArrived.Task.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);
        }
    }

    /// <summary>One interceptor instance per DbContext/request; gates only its first WishlistItems write.</summary>
    private sealed class FirstWishlistWriteBarrier : DbCommandInterceptor
    {
        private readonly BarrierGate _gate;
        private int _gated;

        public FirstWishlistWriteBarrier(BarrierGate gate) => _gate = gate;

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            await GateIfWishlistWriteAsync(command, cancellationToken);
            return result;
        }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            await GateIfWishlistWriteAsync(command, cancellationToken);
            return result;
        }

        private async Task GateIfWishlistWriteAsync(DbCommand command, CancellationToken cancellationToken)
        {
            var sql = command.CommandText;
            var isWishlistWrite = sql.Contains("WishlistItems", StringComparison.OrdinalIgnoreCase)
                && (sql.Contains("INSERT", StringComparison.OrdinalIgnoreCase)
                    || sql.Contains("DELETE", StringComparison.OrdinalIgnoreCase)
                    || sql.Contains("UPDATE", StringComparison.OrdinalIgnoreCase));
            if (isWishlistWrite && Interlocked.Exchange(ref _gated, 1) == 0)
                await _gate.ArriveAsync(cancellationToken);
        }
    }

    private static string NewDbPath()
        => Path.Combine(Path.GetTempPath(), $"tainghevn-catalog013-{Guid.NewGuid():N}.db");

    private static DbContextOptions<AppDbContext> BuildOptions(string dbPath, params IInterceptor[] interceptors)
    {
        var builder = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={dbPath};Default Timeout=30;Pooling=False");
        foreach (var interceptor in interceptors)
            builder.AddInterceptors(interceptor);
        return builder.Options;
    }

    private static void CleanupDb(string dbPath)
    {
        SqliteConnection.ClearAllPools();
        foreach (var suffix in new[] { "", "-shm", "-wal" })
        {
            var file = dbPath + suffix;
            try
            {
                if (File.Exists(file)) File.Delete(file);
            }
            catch
            {
                // Best-effort temp cleanup only; never mask test assertions.
            }
        }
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

    private static ClaimsPrincipal PrincipalFor(AppUser user) => new(
        new ClaimsIdentity(new[]
        {
            new Claim(ClaimTypes.NameIdentifier, user.Id),
            new Claim(ClaimTypes.Name, user.UserName ?? user.Email ?? user.Id)
        }, "TestAuth"));

    private static AppUser NewUser(string email, string fullName) => new()
    {
        Id = Guid.NewGuid().ToString("N"),
        UserName = email,
        NormalizedUserName = email.ToUpperInvariant(),
        Email = email,
        NormalizedEmail = email.ToUpperInvariant(),
        EmailConfirmed = true,
        FullName = fullName
    };

    private static Product NewProduct(string name) => new()
    {
        Name = name,
        Price = 1_000_000,
        Stock = 5,
        ConcurrencyStamp = Guid.NewGuid().ToString()
    };

    private static WishlistController CreateController(AppDbContext db, AppUser user)
    {
        var controller = new WishlistController(db, CreateUserManager(db));
        var http = new DefaultHttpContext { User = PrincipalFor(user) };
        controller.ControllerContext = new ControllerContext { HttpContext = http };
        controller.TempData = new TempDataDictionary(http, new DummyTempDataProvider());
        controller.Url = new SimpleUrlHelper(new ActionContext { HttpContext = http, RouteData = new RouteData() });
        return controller;
    }

    private static async Task<(string DbPath, AppUser User, Product Product)> SeedEnvironmentAsync(
        bool seedWishlist, AppUser? extraUser = null)
    {
        var dbPath = NewDbPath();
        await using var db = new AppDbContext(BuildOptions(dbPath));
        await db.Database.MigrateAsync();

        var user = NewUser($"cat013-{Guid.NewGuid():N}@test.vn", "Wishlist Race User");
        var product = NewProduct($"CAT013 Product {Guid.NewGuid():N}");
        product.ConcurrencyStamp = Guid.NewGuid().ToString();
        db.Users.Add(user);
        if (extraUser is not null) db.Users.Add(extraUser);
        db.Products.Add(product);
        await db.SaveChangesAsync();

        if (seedWishlist)
        {
            db.WishlistItems.Add(new WishlistItem
            {
                UserId = user.Id,
                ProductId = product.Id,
                AddedDate = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
        }

        return (dbPath, user, product);
    }

    private static async Task<List<WishlistItem>> ReadWishlistRowsAsync(string dbPath, string userId)
    {
        await using var verify = new AppDbContext(BuildOptions(dbPath));
        return await verify.WishlistItems.AsNoTracking()
            .Where(w => w.UserId == userId)
            .OrderBy(w => w.Id)
            .ToListAsync();
    }

    private static JsonElement JsonOf(IActionResult result)
    {
        var json = Assert.IsType<JsonResult>(result);
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(json.Value));
        return doc.RootElement.Clone();
    }

    // ---------------------------------------------------------------------
    // 1. Concurrent ToggleJson adds: both converge on "added", exactly one row.
    // ---------------------------------------------------------------------

    [Fact]
    public async Task Concurrent_ToggleJson_Adds_SameUserAndProduct_NoExceptionAndSingleRow()
    {
        var (dbPath, user, product) = await SeedEnvironmentAsync(seedWishlist: false);
        try
        {
            var gate = new BarrierGate(2);
            await using var db1 = new AppDbContext(BuildOptions(dbPath, new FirstWishlistWriteBarrier(gate)));
            await using var db2 = new AppDbContext(BuildOptions(dbPath, new FirstWishlistWriteBarrier(gate)));
            var c1 = CreateController(db1, user);
            var c2 = CreateController(db2, user);

            var results = await Task.WhenAll(
                Task.Run(() => c1.ToggleJson(product.Id)),
                Task.Run(() => c2.ToggleJson(product.Id)));

            foreach (var result in results)
            {
                var json = JsonOf(result);
                Assert.True(json.GetProperty("success").GetBoolean());
                Assert.True(json.GetProperty("added").GetBoolean());
                Assert.Equal("Đã thêm vào yêu thích.", json.GetProperty("message").GetString());
            }

            var rows = await ReadWishlistRowsAsync(dbPath, user.Id);
            var row = Assert.Single(rows);
            Assert.Equal(user.Id, row.UserId);
            Assert.Equal(product.Id, row.ProductId);
        }
        finally
        {
            CleanupDb(dbPath);
        }
    }

    // ---------------------------------------------------------------------
    // 2. Concurrent form Toggle adds: both redirect (no 500), one row + matching TempData.
    // ---------------------------------------------------------------------

    [Fact]
    public async Task Concurrent_Toggle_Adds_SameUserAndProduct_NoExceptionAndSingleRow()
    {
        var (dbPath, user, product) = await SeedEnvironmentAsync(seedWishlist: false);
        try
        {
            var gate = new BarrierGate(2);
            await using var db1 = new AppDbContext(BuildOptions(dbPath, new FirstWishlistWriteBarrier(gate)));
            await using var db2 = new AppDbContext(BuildOptions(dbPath, new FirstWishlistWriteBarrier(gate)));
            var c1 = CreateController(db1, user);
            var c2 = CreateController(db2, user);

            var results = await Task.WhenAll(
                Task.Run(() => c1.Toggle(product.Id, null)),
                Task.Run(() => c2.Toggle(product.Id, null)));

            foreach (var result in results)
                Assert.IsType<RedirectToActionResult>(result);

            var addedMessage = $"Đã thêm \"{product.Name}\" vào danh sách yêu thích.";
            Assert.Equal(addedMessage, c1.TempData["Success"]);
            Assert.Equal(addedMessage, c2.TempData["Success"]);

            var rows = await ReadWishlistRowsAsync(dbPath, user.Id);
            var row = Assert.Single(rows);
            Assert.Equal(user.Id, row.UserId);
            Assert.Equal(product.Id, row.ProductId);
        }
        finally
        {
            CleanupDb(dbPath);
        }
    }

    // ---------------------------------------------------------------------
    // 3. Concurrent ToggleJson removes: both converge on "removed", zero rows.
    // ---------------------------------------------------------------------

    [Fact]
    public async Task Concurrent_ToggleJson_Removes_ExistingItem_NoExceptionAndZeroRows()
    {
        var (dbPath, user, product) = await SeedEnvironmentAsync(seedWishlist: true);
        try
        {
            var gate = new BarrierGate(2);
            await using var db1 = new AppDbContext(BuildOptions(dbPath, new FirstWishlistWriteBarrier(gate)));
            await using var db2 = new AppDbContext(BuildOptions(dbPath, new FirstWishlistWriteBarrier(gate)));
            var c1 = CreateController(db1, user);
            var c2 = CreateController(db2, user);

            var results = await Task.WhenAll(
                Task.Run(() => c1.ToggleJson(product.Id)),
                Task.Run(() => c2.ToggleJson(product.Id)));

            foreach (var result in results)
            {
                var json = JsonOf(result);
                Assert.True(json.GetProperty("success").GetBoolean());
                Assert.False(json.GetProperty("added").GetBoolean());
                Assert.Equal("Đã xóa khỏi yêu thích.", json.GetProperty("message").GetString());
            }

            Assert.Empty(await ReadWishlistRowsAsync(dbPath, user.Id));
        }
        finally
        {
            CleanupDb(dbPath);
        }
    }

    // ---------------------------------------------------------------------
    // 4. Concurrent form Toggle removes: both redirect (no 500), zero rows + TempData.
    // ---------------------------------------------------------------------

    [Fact]
    public async Task Concurrent_Toggle_Removes_ExistingItem_NoExceptionAndZeroRows()
    {
        var (dbPath, user, product) = await SeedEnvironmentAsync(seedWishlist: true);
        try
        {
            var gate = new BarrierGate(2);
            await using var db1 = new AppDbContext(BuildOptions(dbPath, new FirstWishlistWriteBarrier(gate)));
            await using var db2 = new AppDbContext(BuildOptions(dbPath, new FirstWishlistWriteBarrier(gate)));
            var c1 = CreateController(db1, user);
            var c2 = CreateController(db2, user);

            var results = await Task.WhenAll(
                Task.Run(() => c1.Toggle(product.Id, null)),
                Task.Run(() => c2.Toggle(product.Id, null)));

            foreach (var result in results)
                Assert.IsType<RedirectToActionResult>(result);

            var removedMessage = $"Đã xóa \"{product.Name}\" khỏi danh sách yêu thích.";
            Assert.Equal(removedMessage, c1.TempData["Success"]);
            Assert.Equal(removedMessage, c2.TempData["Success"]);

            Assert.Empty(await ReadWishlistRowsAsync(dbPath, user.Id));
        }
        finally
        {
            CleanupDb(dbPath);
        }
    }

    // ---------------------------------------------------------------------
    // 5. Sibling action Wishlist/Remove: duplicate concurrent deletes converge without 500.
    // ---------------------------------------------------------------------

    [Fact]
    public async Task Concurrent_Remove_DuplicateDeletes_NoExceptionAndZeroRows()
    {
        var (dbPath, user, product) = await SeedEnvironmentAsync(seedWishlist: true);
        try
        {
            var gate = new BarrierGate(2);
            await using var db1 = new AppDbContext(BuildOptions(dbPath, new FirstWishlistWriteBarrier(gate)));
            await using var db2 = new AppDbContext(BuildOptions(dbPath, new FirstWishlistWriteBarrier(gate)));
            var c1 = CreateController(db1, user);
            var c2 = CreateController(db2, user);

            var results = await Task.WhenAll(
                Task.Run(() => c1.Remove(product.Id)),
                Task.Run(() => c2.Remove(product.Id)));

            foreach (var result in results)
                Assert.IsType<RedirectToActionResult>(result);

            Assert.Equal("Đã xóa khỏi danh sách yêu thích.", c1.TempData["Success"]);
            Assert.Equal("Đã xóa khỏi danh sách yêu thích.", c2.TempData["Success"]);

            Assert.Empty(await ReadWishlistRowsAsync(dbPath, user.Id));
        }
        finally
        {
            CleanupDb(dbPath);
        }
    }

    // ---------------------------------------------------------------------
    // 6. Ownership/validation/redirect/JSON-shape regressions preserved.
    // ---------------------------------------------------------------------

    [Fact]
    public async Task Toggle_SequentialAddRemove_PreservesRedirectTempDataAndOwnership()
    {
        var other = NewUser($"cat013-other-{Guid.NewGuid():N}@test.vn", "Other User");
        var (dbPath, user, product) = await SeedEnvironmentAsync(seedWishlist: false, extraUser: other);
        try
        {
            await using var seed = new AppDbContext(BuildOptions(dbPath));
            seed.WishlistItems.Add(new WishlistItem
            {
                UserId = other.Id,
                ProductId = product.Id,
                AddedDate = DateTime.UtcNow
            });
            await seed.SaveChangesAsync();

            await using var db = new AppDbContext(BuildOptions(dbPath));
            var controller = CreateController(db, user);

            var addResult = await controller.Toggle(product.Id, "/Products/Details/1");
            var redirect = Assert.IsType<RedirectResult>(addResult);
            Assert.Equal("/Products/Details/1", redirect.Url);
            Assert.Equal($"Đã thêm \"{product.Name}\" vào danh sách yêu thích.", controller.TempData["Success"]);

            var removeResult = await controller.Toggle(product.Id, "/Products/Details/1");
            Assert.IsType<RedirectResult>(removeResult);
            Assert.Equal($"Đã xóa \"{product.Name}\" khỏi danh sách yêu thích.", controller.TempData["Success"]);

            // Ownership preserved: the other user's wishlist row was never touched.
            await using var verify = new AppDbContext(BuildOptions(dbPath));
            var ownerRows = await verify.WishlistItems.AsNoTracking().Where(w => w.UserId == user.Id).ToListAsync();
            Assert.Empty(ownerRows);
            var otherRow = Assert.Single(await verify.WishlistItems.AsNoTracking().Where(w => w.UserId == other.Id).ToListAsync());
            Assert.Equal(product.Id, otherRow.ProductId);
        }
        finally
        {
            CleanupDb(dbPath);
        }
    }

    [Fact]
    public async Task ToggleJson_UnknownProduct_ReturnsFriendlyFailureWithoutInsert()
    {
        var (dbPath, user, _) = await SeedEnvironmentAsync(seedWishlist: false);
        try
        {
            await using var db = new AppDbContext(BuildOptions(dbPath));
            var controller = CreateController(db, user);

            var json = JsonOf(await controller.ToggleJson(987654321));

            Assert.False(json.GetProperty("success").GetBoolean());
            Assert.Equal("Sản phẩm không tồn tại.", json.GetProperty("message").GetString());
            Assert.Empty(await ReadWishlistRowsAsync(dbPath, user.Id));
        }
        finally
        {
            CleanupDb(dbPath);
        }
    }

    [Fact]
    public async Task ToggleJson_NonUniqueDatabaseFailure_IsNotSwallowed()
    {
        var (dbPath, user, product) = await SeedEnvironmentAsync(seedWishlist: false);
        try
        {
            await using (var setup = new AppDbContext(BuildOptions(dbPath)))
            {
                await setup.Database.ExecuteSqlRawAsync(
                    "CREATE TRIGGER fail_wishlist_insert BEFORE INSERT ON WishlistItems " +
                    "BEGIN SELECT RAISE(ABORT, 'forced wishlist insert failure'); END;");
            }

            await using var db = new AppDbContext(BuildOptions(dbPath));
            var controller = CreateController(db, user);

            var ex = await Record.ExceptionAsync(() => controller.ToggleJson(product.Id));
            Assert.IsAssignableFrom<DbUpdateException>(ex);
        }
        finally
        {
            CleanupDb(dbPath);
        }
    }
}

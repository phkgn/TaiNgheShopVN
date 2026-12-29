using System.ComponentModel.DataAnnotations;
using System.Reflection;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TaiNgheVN.Core;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Infrastructure.Repositories;
using TaiNgheVN.Web.Areas.Admin.Controllers;
using TaiNgheVN.Web.Controllers.Api;
using TaiNgheVN.Web.Data;
using TaiNgheVN.Web.Hubs;
using TaiNgheVN.Web.Services;
using AdminOrdersController = TaiNgheVN.Web.Areas.Admin.Controllers.OrdersController;

namespace TaiNgheVN.Tests;

/// <summary>
/// Regression tests for ISSUE-DB-012 (canonical) and aliases ADMIN-011 / PRICING-003:
/// date-only admin inputs (Coupon.ExpiryDate) are interpreted as the inclusive Vietnam
/// business day (UTC+7) and stored as UTC instants; display, CSV exports and API output
/// use the same fixed store timezone; Admin Orders CSV no longer leaks raw UTC; and
/// existing SaleEndDate / Banner schedule / analytics boundaries remain UTC-correct.
/// Uses real SQLite migrations (MigrateAsync), never EnsureCreated.
/// </summary>
public class AuditFix_ISSUE_DB_012_Tests
{
    // 2030-12-31 16:59:59.9999999 UTC == 2030-12-31 23:59:59.9999999 Vietnam (UTC+7).
    private static readonly DateTime Vn31Dec2030EndUtc =
        new DateTime(2030, 12, 31, 17, 0, 0, DateTimeKind.Utc).AddTicks(-1);
    // 2031-01-01 00:00:00 Vietnam == 2030-12-31 17:00:00 UTC.
    private static readonly DateTime Vn01Jan2031StartUtc =
        new DateTime(2030, 12, 31, 17, 0, 0, DateTimeKind.Utc);

    // =========================================================================
    // Coupon.ExpiryDate: date-only input -> UTC end of Vietnam business day
    // =========================================================================

    [Fact]
    public async Task Coupons_Create_DateOnlyExpiry_NormalizesToEndOfVietnamDayUtc()
    {
        await using var env = await Env.CreateAsync();
        var controller = CreateCouponsController(env.Db);
        var coupon = ValidCoupon("TZCREATE");
        coupon.IsActive = true;
        coupon.ExpiryDate = new DateTime(2030, 12, 31, 0, 0, 0, DateTimeKind.Unspecified);

        var result = await controller.Create(coupon);

        Assert.IsType<RedirectToActionResult>(result);
        var stored = await env.Db.Coupons.AsNoTracking().SingleAsync(c => c.Code == "TZCREATE");
        Assert.NotNull(stored.ExpiryDate);
        Assert.Equal(Vn31Dec2030EndUtc.Ticks, stored.ExpiryDate!.Value.Ticks);
        Assert.True(stored.ExpiryDate.Value.Ticks > new DateTime(2030, 12, 31, 16, 59, 0, DateTimeKind.Utc).Ticks,
            "Coupon must remain valid at 23:59 Vietnam (16:59 UTC) on its expiry date.");
        Assert.True(stored.ExpiryDate.Value.Ticks < Vn01Jan2031StartUtc.Ticks,
            "Coupon must expire before 00:00 Vietnam the next day (17:00 UTC).");
    }

    [Fact]
    public async Task Coupons_Edit_DateOnlyExpiry_NormalizesToEndOfVietnamDayUtc()
    {
        await using var env = await Env.CreateAsync();
        var existing = await SeedCouponAsync(env.Db, "TZEDIT", active: true, expiry: null);
        var controller = CreateCouponsController(env.Db);
        var coupon = ValidCoupon("TZEDIT");
        coupon.Id = existing.Id;
        coupon.Code = existing.Code;
        coupon.IsActive = true;
        coupon.ExpiryDate = new DateTime(2030, 12, 31, 0, 0, 0, DateTimeKind.Unspecified);

        var result = await controller.Edit(existing.Id, coupon);

        Assert.IsType<RedirectToActionResult>(result);
        var reloaded = await env.Db.Coupons.AsNoTracking().SingleAsync(c => c.Id == existing.Id);
        Assert.NotNull(reloaded.ExpiryDate);
        Assert.Equal(Vn31Dec2030EndUtc.Ticks, reloaded.ExpiryDate!.Value.Ticks);
    }

    [Fact]
    public async Task Coupons_Create_ExplicitUtcExpiry_PreservesExactInstant()
    {
        await using var env = await Env.CreateAsync();
        var controller = CreateCouponsController(env.Db);
        var coupon = ValidCoupon("TZUTC");
        coupon.IsActive = true;
        var explicitUtc = new DateTime(2030, 12, 31, 10, 20, 30, DateTimeKind.Utc);
        coupon.ExpiryDate = explicitUtc;

        var result = await controller.Create(coupon);

        Assert.IsType<RedirectToActionResult>(result);
        var stored = await env.Db.Coupons.AsNoTracking().SingleAsync(c => c.Code == "TZUTC");
        Assert.Equal(explicitUtc.Ticks, stored.ExpiryDate!.Value.Ticks);
    }

    [Fact]
    public async Task Coupons_ExportCsv_UsesVietnamBusinessDate_ForStoredUtcInstant()
    {
        await using var env = await Env.CreateAsync();
        // 2030-12-31 17:30 UTC == 2031-01-01 00:30 Vietnam.
        await SeedCouponAsync(env.Db, "TZCSV", active: true,
            expiry: new DateTime(2030, 12, 31, 17, 30, 0, DateTimeKind.Utc));
        var controller = CreateCouponsController(env.Db);

        var result = await controller.ExportCsv();

        var file = Assert.IsType<FileContentResult>(result);
        var csv = Encoding.UTF8.GetString(file.FileContents).TrimStart('\uFEFF');
        var line = csv.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.TrimEnd('\r'))
            .Single(l => l.Contains("TZCSV", StringComparison.Ordinal));
        Assert.Contains(",2031-01-01,", line);
        Assert.DoesNotContain("2030-12-31", line);
    }

    [Fact]
    public void Coupons_Views_UseStoreDateInputAndVietnamLocalDisplay()
    {
        var create = ReadRepoFile("TaiNgheVN.Web", "Areas", "Admin", "Views", "Coupons", "Create.cshtml");
        var edit = ReadRepoFile("TaiNgheVN.Web", "Areas", "Admin", "Views", "Coupons", "Edit.cshtml");
        var index = ReadRepoFile("TaiNgheVN.Web", "Areas", "Admin", "Views", "Coupons", "Index.cshtml");

        foreach (var view in new[] { create, edit })
        {
            Assert.Contains("FormatStoreDateInput", view);
            Assert.Contains("UTC+7", view);
            Assert.Contains("hết ngày", view);
        }

        Assert.Contains("UtcToStoreLocal", index);
        Assert.DoesNotContain("c.ExpiryDate?.ToString(\"dd/MM/yyyy\")", index);
    }

    // =========================================================================
    // Admin Orders CSV / notifications / API UTC contract
    // =========================================================================

    [Fact]
    public async Task AdminOrders_ExportCsv_UsesVietnamLocalTimeLikeUi()
    {
        await using var env = await Env.CreateAsync();
        env.Db.Orders.Add(new Order
        {
            OrderDate = new DateTime(2030, 12, 31, 17, 30, 0, DateTimeKind.Utc), // 2031-01-01 00:30 VN
            Status = OrderStatus.Confirmed,
            Total = 100_000,
            DiscountedTotal = 100_000,
            ShippingName = "Timezone CSV",
            ShippingAddress = "1 Test Street",
            ShippingPhone = "0901234567"
        });
        await env.Db.SaveChangesAsync();
        var controller = CreateAdminOrdersController(env.Db);

        var result = await controller.ExportCsv(null, null);

        var file = Assert.IsType<FileContentResult>(result);
        var csv = Encoding.UTF8.GetString(file.FileContents).TrimStart('\uFEFF');
        Assert.Contains("2031-01-01 00:30", csv);
        Assert.DoesNotContain("2030-12-31 17:30", csv);
    }

    [Fact]
    public void StoreTimeControllers_DoNotUseHostLocalDateTimeNow()
    {
        var orders = ReadRepoFile("TaiNgheVN.Web", "Areas", "Admin", "Controllers", "OrdersController.cs");
        Assert.DoesNotContain("DateTime.Now", orders);
        Assert.Contains("o.OrderDate.UtcToStoreLocal()", orders);
        Assert.Contains("UtcToStoreLocal():yyyyMMdd", orders);

        var checkout = ReadRepoFile("TaiNgheVN.Web", "Controllers", "CheckoutController.cs");
        var checkoutNotification = ReadRepoFile("TaiNgheVN.Web", "Services", "Checkout", "CheckoutNotificationService.cs");
        Assert.DoesNotContain("DateTime.Now", checkout);
        Assert.DoesNotContain("DateTime.Now", checkoutNotification);
        Assert.Contains("UtcToStoreLocal().ToString(\"HH:mm dd/MM\")", checkoutNotification);
    }

    [Fact]
    public async Task OrdersApi_OrderDateAndPaidAt_SerializeAsExplicitUtc()
    {
        await using var env = await Env.CreateAsync();
        var user = new AppUser
        {
            Id = Guid.NewGuid().ToString("N"),
            UserName = "tz-api@test.local",
            NormalizedUserName = "TZ-API@TEST.LOCAL",
            Email = "tz-api@test.local",
            NormalizedEmail = "TZ-API@TEST.LOCAL",
            EmailConfirmed = true,
            FullName = "TZ API",
            SecurityStamp = Guid.NewGuid().ToString("N"),
            ConcurrencyStamp = Guid.NewGuid().ToString("N")
        };
        env.Db.Users.Add(user);
        var product = new Product { Name = "TZ API Product", Price = 100_000, Stock = 5 };
        env.Db.Products.Add(product);
        await env.Db.SaveChangesAsync();
        var order = new Order
        {
            UserId = user.Id,
            OrderDate = new DateTime(2030, 12, 31, 17, 30, 0, DateTimeKind.Utc),
            PaidAtUtc = new DateTime(2030, 12, 31, 18, 0, 0, DateTimeKind.Utc),
            Status = OrderStatus.Confirmed,
            PaymentStatus = PaymentStatus.Paid,
            Total = 100_000,
            DiscountedTotal = 100_000,
            ShippingName = "TZ API",
            ShippingAddress = "1 Test Street",
            ShippingPhone = "0901234567"
        };
        order.OrderItems.Add(new OrderItem { ProductId = product.Id, Quantity = 1, UnitPrice = 100_000 });
        env.Db.Orders.Add(order);
        await env.Db.SaveChangesAsync();
        env.Db.ChangeTracker.Clear();

        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.NameIdentifier, user.Id),
                new Claim("sub", user.Id)
            }, "TestAuth"))
        };
        var api = new OrdersApiController(new OrderRepository(env.Db), env.Db)
        {
            ControllerContext = new ControllerContext { HttpContext = http }
        };
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);

        var mine = Assert.IsType<OkObjectResult>(await api.Mine());
        using (var mineDoc = JsonDocument.Parse(JsonSerializer.Serialize(mine.Value, options)))
        {
            var row = mineDoc.RootElement.EnumerateArray().Single();
            Assert.Equal("2030-12-31T17:30:00Z", row.GetProperty("orderDate").GetString());
            Assert.Equal("2030-12-31T18:00:00Z", row.GetProperty("paidAtUtc").GetString());
        }

        var details = Assert.IsType<OkObjectResult>(await api.Details(order.Id));
        using (var detailsDoc = JsonDocument.Parse(JsonSerializer.Serialize(details.Value, options)))
        {
            Assert.Equal("2030-12-31T17:30:00Z", detailsDoc.RootElement.GetProperty("orderDate").GetString());
            Assert.Equal("2030-12-31T18:00:00Z", detailsDoc.RootElement.GetProperty("paidAtUtc").GetString());
        }
    }

    [Fact]
    public void ProductsDetails_ReviewDate_UsesStoreLocalDisplay()
    {
        var details = ReadRepoFile("TaiNgheVN.Web", "Views", "Products", "Details.cshtml");
        Assert.Contains("review.CreatedDate.ToLocalFromUtc()", details);
        Assert.DoesNotContain("review.CreatedDate.ToString(\"dd/MM/yyyy\")", details);
    }

    // =========================================================================
    // Demo seeders use the same coupon / banner Vietnam day boundaries
    // =========================================================================

    [Fact]
    public async Task DemoSeeder_CouponsAndBanners_UseVietnamDayBoundaries()
    {
        await using var env = await Env.CreateAsync();
        env.Db.Banners.RemoveRange(env.Db.Banners);
        env.Db.Products.Add(new Product { Name = "TZ Seed Headphone", Price = 100_000, Stock = 5 });
        await env.Db.SaveChangesAsync();

        var ensureCoupons = typeof(DemoDataSeeder).GetMethod(
            "EnsureCouponsAsync", BindingFlags.NonPublic | BindingFlags.Static)!;
        await (Task)ensureCoupons.Invoke(null, new object[] { env.Db })!;

        var seededCoupon = await env.Db.Coupons.AsNoTracking().SingleAsync(c => c.Code == "AUDIO15");
        Assert.NotNull(seededCoupon.ExpiryDate);
        var endOfDayVn = TimeSpan.FromTicks(TimeSpan.TicksPerDay - 1);
        Assert.Equal(endOfDayVn, seededCoupon.ExpiryDate!.Value.UtcToStoreLocal().TimeOfDay);

        var ensureBanners = typeof(DemoDataSeeder).GetMethod(
            "EnsureBannersAsync", BindingFlags.NonPublic | BindingFlags.Static)!;
        await (Task)ensureBanners.Invoke(null, new object[] { env.Db })!;

        var banners = await env.Db.Banners.AsNoTracking().ToListAsync();
        Assert.NotEmpty(banners);
        foreach (var banner in banners)
        {
            Assert.NotNull(banner.StartDate);
            Assert.NotNull(banner.EndDate);
            Assert.Equal(TimeSpan.Zero, banner.StartDate!.Value.UtcToStoreLocal().TimeOfDay);
            Assert.Equal(endOfDayVn, banner.EndDate!.Value.UtcToStoreLocal().TimeOfDay);
        }
    }

    // =========================================================================
    // Shared boundaries: VN midnight, expiry, sale, banner helpers, Dashboard
    // =========================================================================

    [Fact]
    public void DateHelpers_AndSalePredicate_UseVietnamMidnightBoundary()
    {
        var storeStart = new DateTime(2030, 12, 31, 0, 0, 0, DateTimeKind.Unspecified).StoreDateStartUtc();
        Assert.Equal(new DateTime(2030, 12, 30, 17, 0, 0, DateTimeKind.Utc), storeStart);
        Assert.Equal(Vn31Dec2030EndUtc,
            new DateTime(2030, 12, 31, 0, 0, 0, DateTimeKind.Unspecified).StoreDateEndUtc());
        Assert.Equal("2030-12-31", Vn31Dec2030EndUtc.FormatStoreDateInput());
        Assert.Equal("2031-01-01", Vn01Jan2031StartUtc.FormatStoreDateInput());
        Assert.Equal(new DateTime(2030, 12, 31, 16, 59, 0, DateTimeKind.Utc),
            new DateTime(2030, 12, 31, 23, 59, 0, DateTimeKind.Unspecified).StoreLocalToUtc());
        Assert.Equal("2030-12-31T23:59",
            new DateTime(2030, 12, 31, 16, 59, 0, DateTimeKind.Utc).FormatStoreLocalInput());

        var product = new Product
        {
            Price = 100_000,
            SalePrice = 80_000,
            SaleEndDate = Vn31Dec2030EndUtc
        };
        Assert.True(Product.IsSaleApplicableAt(new DateTime(2030, 12, 31, 16, 59, 0, DateTimeKind.Utc)).Compile()(product));
        Assert.False(Product.IsSaleApplicableAt(Vn01Jan2031StartUtc).Compile()(product));
    }

    [Fact]
    public async Task Dashboard_ActiveCoupons_UsesActiveUnexpiredUsageAvailablePredicate()
    {
        await using var env = await Env.CreateAsync();
        env.Db.Coupons.RemoveRange(env.Db.Coupons);
        await env.Db.SaveChangesAsync();
        var now = DateTime.UtcNow;
        await SeedCouponAsync(env.Db, "TZACTIVE", active: true, expiry: now.AddHours(1), maxUsage: 0, timesUsed: 0);
        await SeedCouponAsync(env.Db, "TZEXPIRED", active: true, expiry: now.AddHours(-1), maxUsage: 0, timesUsed: 0);
        await SeedCouponAsync(env.Db, "TZINACTIVE", active: false, expiry: now.AddHours(1), maxUsage: 0, timesUsed: 0);
        await SeedCouponAsync(env.Db, "TZUSEDUP", active: true, expiry: now.AddHours(1), maxUsage: 3, timesUsed: 3);

        var controller = CreateDashboardController(env.Db);
        var result = await controller.Index();

        var view = Assert.IsType<ViewResult>(result);
        var vm = Assert.IsType<TaiNgheVN.Web.Areas.Admin.Models.DashboardViewModel>(view.Model);
        Assert.Equal(1, vm.ActiveCoupons);
    }

    // =========================================================================
    // Helpers
    // =========================================================================

    private static Coupon ValidCoupon(string code) => new()
    {
        Code = code,
        DiscountPercent = 10,
        MaxDiscountAmount = 0,
        MinOrderAmount = 0,
        MaxUsage = 0,
        TimesUsed = 0,
        IsActive = true,
        ExpiryDate = null
    };

    private static async Task<Coupon> SeedCouponAsync(
        AppDbContext db,
        string code,
        bool active,
        DateTime? expiry,
        int maxUsage = 0,
        int timesUsed = 0)
    {
        var coupon = new Coupon
        {
            Code = code,
            DiscountPercent = 10,
            MaxDiscountAmount = 0,
            MinOrderAmount = 0,
            MaxUsage = maxUsage,
            TimesUsed = timesUsed,
            IsActive = active,
            ExpiryDate = expiry
        };
        db.Coupons.Add(coupon);
        await db.SaveChangesAsync();
        return coupon;
    }

    private static CouponsController CreateCouponsController(AppDbContext db)
    {
        var http = new DefaultHttpContext();
        var controller = new CouponsController(db, new AuditLogger(db, new HttpContextAccessor { HttpContext = http }))
        {
            ControllerContext = new ControllerContext { HttpContext = http }
        };
        controller.TempData = new TempDataDictionary(http, new DummyTempDataProvider());
        return controller;
    }

    private static AdminOrdersController CreateAdminOrdersController(AppDbContext db)
    {
        var http = new DefaultHttpContext();
        return new AdminOrdersController(
            db,
            null!,
            new StockService(db),
            new AuditLogger(db, new HttpContextAccessor { HttpContext = http }))
        {
            ControllerContext = new ControllerContext { HttpContext = http }
        };
    }

    private static DashboardController CreateDashboardController(AppDbContext db)
    {
        var store = new UserStore<AppUser, IdentityRole, AppDbContext>(db);
        var userManager = new UserManager<AppUser>(
            store,
            Options.Create(new IdentityOptions()),
            new PasswordHasher<AppUser>(),
            Array.Empty<IUserValidator<AppUser>>(),
            Array.Empty<IPasswordValidator<AppUser>>(),
            new UpperInvariantLookupNormalizer(),
            new IdentityErrorDescriber(),
            new ServiceCollection().BuildServiceProvider(),
            NullLogger<UserManager<AppUser>>.Instance);
        return new DashboardController(db, userManager, new NoopAdminHubContext(), new StockService(db));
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

    private sealed class DummyTempDataProvider : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }

    private sealed class NoopClientProxy : IClientProxy
    {
        public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }

    private sealed class NoopHubClients : IHubClients
    {
        private static readonly NoopClientProxy Proxy = new();
        public IClientProxy All => Proxy;
        public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => Proxy;
        public IClientProxy Client(string connectionId) => Proxy;
        public IClientProxy Clients(IReadOnlyList<string> connectionIds) => Proxy;
        public IClientProxy Group(string groupName) => Proxy;
        public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => Proxy;
        public IClientProxy Groups(IReadOnlyList<string> groupNames) => Proxy;
        public IClientProxy User(string userId) => Proxy;
        public IClientProxy Users(IReadOnlyList<string> userIds) => Proxy;
    }

    private sealed class NoopGroupManager : IGroupManager
    {
        public Task AddToGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
        public Task RemoveFromGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }

    private sealed class NoopAdminHubContext : IHubContext<AdminHub>
    {
        public IHubClients Clients { get; } = new NoopHubClients();
        public IGroupManager Groups { get; } = new NoopGroupManager();
    }

    private sealed class Env : IAsyncDisposable
    {
        private readonly SqliteConnection _connection;
        public AppDbContext Db { get; }

        private Env(SqliteConnection connection, AppDbContext db)
        {
            _connection = connection;
            Db = db;
        }

        public static async Task<Env> CreateAsync()
        {
            var connection = new SqliteConnection("DataSource=:memory:");
            await connection.OpenAsync();
            var options = new DbContextOptionsBuilder<AppDbContext>()
                .UseSqlite(connection)
                .Options;
            var db = new AppDbContext(options);
            await db.Database.MigrateAsync();
            return new Env(connection, db);
        }

        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
            await _connection.DisposeAsync();
        }
    }
}

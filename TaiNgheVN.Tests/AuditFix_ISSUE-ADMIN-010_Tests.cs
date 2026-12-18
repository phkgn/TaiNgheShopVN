using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using TaiNgheVN.Core;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Web.Areas.Admin.Controllers;
using TaiNgheVN.Web.Services;

namespace TaiNgheVN.Tests;

/// <summary>
/// Regression tests for ISSUE-ADMIN-010 (canonical root for ISSUE-PRICING-002):
/// Admin Coupon Create/Edit/Toggle must enforce the same bounds as Coupon validity
/// rules (BR-PRICING-03 / BR-ADMIN-04): MinOrderAmount >= 0, MaxUsage >= 0,
/// ExpiryDate not in the past while the coupon is (or becomes) active, and
/// TimesUsed is server-owned. Invalid payloads must be rejected before DB writes.
/// </summary>
public class AuditFix_ISSUE_ADMIN_010_Tests
{
    private static DateTime LocalToday() => DateTime.UtcNow.UtcToStoreLocal().Date;

    // =========================================================================
    // Entity annotations (SSOT for MVC model validation)
    // =========================================================================

    [Fact]
    public void Coupon_EntityAnnotations_RejectNegativeMinOrderAmount()
    {
        var coupon = ValidCoupon();
        coupon.MinOrderAmount = -1;

        var results = ValidateEntity(coupon);

        Assert.Contains(results, r => r.MemberNames.Contains(nameof(Coupon.MinOrderAmount)));
    }

    [Fact]
    public void Coupon_EntityAnnotations_RejectNegativeMaxUsage()
    {
        var coupon = ValidCoupon();
        coupon.MaxUsage = -1;

        var results = ValidateEntity(coupon);

        Assert.Contains(results, r => r.MemberNames.Contains(nameof(Coupon.MaxUsage)));
    }

    [Fact]
    public void Coupon_EntityAnnotations_RejectNegativeTimesUsed()
    {
        var coupon = ValidCoupon();
        coupon.TimesUsed = -1;

        var results = ValidateEntity(coupon);

        Assert.Contains(results, r => r.MemberNames.Contains(nameof(Coupon.TimesUsed)));
    }

    [Fact]
    public void Coupon_EntityAnnotations_AcceptZeroBounds()
    {
        var coupon = ValidCoupon();
        coupon.MinOrderAmount = 0;
        coupon.MaxUsage = 0;
        coupon.MaxDiscountAmount = 0;
        coupon.TimesUsed = 0;

        Assert.Empty(ValidateEntity(coupon));
    }

    // =========================================================================
    // Create
    // =========================================================================

    [Fact]
    public async Task Create_WithNegativeMinOrderAmount_ReturnsViewWithError_AndDoesNotPersist()
    {
        await using var env = await CouponTestEnv.CreateAsync();
        var controller = CreateController(env.Db);
        var coupon = ValidCoupon();
        coupon.Code = "NEGMIN";
        coupon.MinOrderAmount = -1;

        var result = await controller.Create(coupon);

        Assert.IsType<ViewResult>(result);
        Assert.False(controller.ModelState.IsValid);
        Assert.True(controller.ModelState.ContainsKey(nameof(Coupon.MinOrderAmount)));
        Assert.Null(controller.TempData["Success"]);
        Assert.False(await env.Db.Coupons.AsNoTracking().AnyAsync(c => c.Code == "NEGMIN"));
    }

    [Fact]
    public async Task Create_WithNegativeMaxUsage_ReturnsViewWithError_AndDoesNotPersist()
    {
        await using var env = await CouponTestEnv.CreateAsync();
        var controller = CreateController(env.Db);
        var coupon = ValidCoupon();
        coupon.Code = "NEGUSE";
        coupon.MaxUsage = -1;

        var result = await controller.Create(coupon);

        Assert.IsType<ViewResult>(result);
        Assert.False(controller.ModelState.IsValid);
        Assert.True(controller.ModelState.ContainsKey(nameof(Coupon.MaxUsage)));
        Assert.Null(controller.TempData["Success"]);
        Assert.False(await env.Db.Coupons.AsNoTracking().AnyAsync(c => c.Code == "NEGUSE"));
    }

    [Fact]
    public async Task Create_WithPastExpiryDateAndActive_ReturnsViewWithError_AndDoesNotPersist()
    {
        await using var env = await CouponTestEnv.CreateAsync();
        var controller = CreateController(env.Db);
        var coupon = ValidCoupon();
        coupon.Code = "PASTACTIVE";
        coupon.IsActive = true;
        coupon.ExpiryDate = LocalToday().AddDays(-1);

        var result = await controller.Create(coupon);

        Assert.IsType<ViewResult>(result);
        Assert.False(controller.ModelState.IsValid);
        Assert.True(controller.ModelState.ContainsKey(nameof(Coupon.ExpiryDate)));
        Assert.Null(controller.TempData["Success"]);
        Assert.False(await env.Db.Coupons.AsNoTracking().AnyAsync(c => c.Code == "PASTACTIVE"));
    }

    [Fact]
    public async Task Create_WithPastExpiryDateButInactive_PersistsDraft()
    {
        await using var env = await CouponTestEnv.CreateAsync();
        var controller = CreateController(env.Db);
        var coupon = ValidCoupon();
        coupon.Code = "PASTDRAFT";
        coupon.IsActive = false;
        coupon.ExpiryDate = LocalToday().AddDays(-1);

        var result = await controller.Create(coupon);

        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal(nameof(CouponsController.Index), redirect.ActionName);
        Assert.NotNull(controller.TempData["Success"]);
        Assert.True(await env.Db.Coupons.AsNoTracking().AnyAsync(c => c.Code == "PASTDRAFT"));
    }

    [Fact]
    public async Task Create_WithZeroBoundsAndNoExpiry_Persists()
    {
        await using var env = await CouponTestEnv.CreateAsync();
        var controller = CreateController(env.Db);
        var coupon = ValidCoupon();
        coupon.Code = "ZEROBOUND";
        coupon.MinOrderAmount = 0;
        coupon.MaxUsage = 0;
        coupon.ExpiryDate = null;
        coupon.IsActive = true;

        var result = await controller.Create(coupon);

        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal(nameof(CouponsController.Index), redirect.ActionName);
        Assert.NotNull(controller.TempData["Success"]);
        var saved = await env.Db.Coupons.AsNoTracking().SingleAsync(c => c.Code == "ZEROBOUND");
        Assert.Equal(0L, saved.MinOrderAmount);
        Assert.Equal(0, saved.MaxUsage);
        Assert.Equal(0, saved.TimesUsed);
    }

    [Fact]
    public async Task Create_IgnoresClientSuppliedTimesUsed_AndPersistsZero()
    {
        await using var env = await CouponTestEnv.CreateAsync();
        var controller = CreateController(env.Db);
        var coupon = ValidCoupon();
        coupon.Code = "SMUGGLEUSE";
        coupon.TimesUsed = 99;

        var result = await controller.Create(coupon);

        Assert.IsType<RedirectToActionResult>(result);
        var saved = await env.Db.Coupons.AsNoTracking().SingleAsync(c => c.Code == "SMUGGLEUSE");
        Assert.Equal(0, saved.TimesUsed);
    }

    // =========================================================================
    // Edit
    // =========================================================================

    [Fact]
    public async Task Edit_WithNegativeMinOrderAmount_ReturnsViewWithError_AndKeepsExisting()
    {
        await using var env = await CouponTestEnv.CreateAsync();
        var existing = await SeedCouponAsync(env.Db, "EDITNEG", minOrderAmount: 100_000L, maxUsage: 10, timesUsed: 2);
        var controller = CreateController(env.Db);
        var coupon = ValidCoupon();
        coupon.Id = existing.Id;
        coupon.Code = existing.Code;
        coupon.MinOrderAmount = -1;
        coupon.MaxUsage = 10;

        var result = await controller.Edit(existing.Id, coupon);

        Assert.IsType<ViewResult>(result);
        Assert.False(controller.ModelState.IsValid);
        Assert.True(controller.ModelState.ContainsKey(nameof(Coupon.MinOrderAmount)));
        var reloaded = await env.Db.Coupons.AsNoTracking().SingleAsync(c => c.Id == existing.Id);
        Assert.Equal(100_000L, reloaded.MinOrderAmount);
    }

    [Fact]
    public async Task Edit_WithNegativeMaxUsage_ReturnsViewWithError_AndKeepsExisting()
    {
        await using var env = await CouponTestEnv.CreateAsync();
        var existing = await SeedCouponAsync(env.Db, "EDITNEGUSE", minOrderAmount: 0L, maxUsage: 10, timesUsed: 2);
        var controller = CreateController(env.Db);
        var coupon = ValidCoupon();
        coupon.Id = existing.Id;
        coupon.Code = existing.Code;
        coupon.MinOrderAmount = 0;
        coupon.MaxUsage = -1;

        var result = await controller.Edit(existing.Id, coupon);

        Assert.IsType<ViewResult>(result);
        Assert.False(controller.ModelState.IsValid);
        Assert.True(controller.ModelState.ContainsKey(nameof(Coupon.MaxUsage)));
        var reloaded = await env.Db.Coupons.AsNoTracking().SingleAsync(c => c.Id == existing.Id);
        Assert.Equal(10, reloaded.MaxUsage);
    }

    [Fact]
    public async Task Edit_WithPastExpiryDateAndActive_ReturnsViewWithError_AndKeepsExisting()
    {
        await using var env = await CouponTestEnv.CreateAsync();
        var existing = await SeedCouponAsync(env.Db, "EDITPAST", minOrderAmount: 0L, maxUsage: 10, timesUsed: 2, active: true);
        var controller = CreateController(env.Db);
        var coupon = ValidCoupon();
        coupon.Id = existing.Id;
        coupon.Code = existing.Code;
        coupon.IsActive = true;
        coupon.ExpiryDate = LocalToday().AddDays(-1);

        var result = await controller.Edit(existing.Id, coupon);

        Assert.IsType<ViewResult>(result);
        Assert.False(controller.ModelState.IsValid);
        Assert.True(controller.ModelState.ContainsKey(nameof(Coupon.ExpiryDate)));
        Assert.Null(controller.TempData["Success"]);
        var reloaded = await env.Db.Coupons.AsNoTracking().SingleAsync(c => c.Id == existing.Id);
        Assert.Null(reloaded.ExpiryDate);
        Assert.True(reloaded.IsActive);
    }

    [Fact]
    public async Task Edit_WithMaxUsageBelowTimesUsed_ReturnsViewWithError_AndKeepsExisting()
    {
        await using var env = await CouponTestEnv.CreateAsync();
        var existing = await SeedCouponAsync(env.Db, "EDITUSED", minOrderAmount: 0L, maxUsage: 10, timesUsed: 5);
        var controller = CreateController(env.Db);
        var coupon = ValidCoupon();
        coupon.Id = existing.Id;
        coupon.Code = existing.Code;
        coupon.MinOrderAmount = 0;
        coupon.MaxUsage = 3;

        var result = await controller.Edit(existing.Id, coupon);

        Assert.IsType<ViewResult>(result);
        Assert.False(controller.ModelState.IsValid);
        Assert.True(controller.ModelState.ContainsKey(nameof(Coupon.MaxUsage)));
        Assert.Null(controller.TempData["Success"]);
        var reloaded = await env.Db.Coupons.AsNoTracking().SingleAsync(c => c.Id == existing.Id);
        Assert.Equal(10, reloaded.MaxUsage);
    }

    [Fact]
    public async Task Edit_WithPastExpiryDateButInactive_Succeeds()
    {
        await using var env = await CouponTestEnv.CreateAsync();
        var pastDate = LocalToday().AddDays(-1);
        var existing = await SeedCouponAsync(env.Db, "EDITDRAFT", minOrderAmount: 0L, maxUsage: 10, timesUsed: 0, active: false);
        var controller = CreateController(env.Db);
        var coupon = ValidCoupon();
        coupon.Id = existing.Id;
        coupon.Code = existing.Code;
        coupon.MinOrderAmount = 0;
        coupon.MaxUsage = 10;
        coupon.IsActive = false;
        coupon.ExpiryDate = pastDate;

        var result = await controller.Edit(existing.Id, coupon);

        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal(nameof(CouponsController.Index), redirect.ActionName);
        var reloaded = await env.Db.Coupons.AsNoTracking().SingleAsync(c => c.Id == existing.Id);
        Assert.False(reloaded.IsActive);
        Assert.Equal(pastDate, reloaded.ExpiryDate!.Value.Date);
    }

    [Fact]
    public async Task Edit_WithValidBoundsAndFutureExpiry_Updates()
    {
        await using var env = await CouponTestEnv.CreateAsync();
        var existing = await SeedCouponAsync(env.Db, "EDITOK", minOrderAmount: 0L, maxUsage: 10, timesUsed: 3);
        var controller = CreateController(env.Db);
        var coupon = ValidCoupon();
        coupon.Id = existing.Id;
        coupon.Code = existing.Code;
        coupon.MinOrderAmount = 0;
        coupon.MaxUsage = 3;
        coupon.IsActive = true;
        coupon.ExpiryDate = LocalToday().AddDays(5);

        var result = await controller.Edit(existing.Id, coupon);

        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal(nameof(CouponsController.Index), redirect.ActionName);
        var reloaded = await env.Db.Coupons.AsNoTracking().SingleAsync(c => c.Id == existing.Id);
        Assert.Equal(3, reloaded.MaxUsage);
        Assert.Equal(3, reloaded.TimesUsed);
        Assert.True(reloaded.IsActive);
    }

    // =========================================================================
    // Toggle
    // =========================================================================

    [Fact]
    public async Task Toggle_EnablingExpiredCoupon_IsRejected_AndRemainsInactive()
    {
        await using var env = await CouponTestEnv.CreateAsync();
        var existing = await SeedCouponAsync(env.Db, "TOGGLEPAST", minOrderAmount: 0L, maxUsage: 10, timesUsed: 0, active: false);
        existing.ExpiryDate = LocalToday().AddDays(-1);
        await env.Db.SaveChangesAsync();
        var controller = CreateController(env.Db);

        var result = await controller.Toggle(existing.Id);

        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal(nameof(CouponsController.Index), redirect.ActionName);
        Assert.NotNull(controller.TempData["Error"]);
        var reloaded = await env.Db.Coupons.AsNoTracking().SingleAsync(c => c.Id == existing.Id);
        Assert.False(reloaded.IsActive);
    }

    [Fact]
    public async Task Toggle_DisablingActiveExpiredCoupon_IsAllowed()
    {
        await using var env = await CouponTestEnv.CreateAsync();
        var existing = await SeedCouponAsync(env.Db, "TOGGLEOFF", minOrderAmount: 0L, maxUsage: 10, timesUsed: 0, active: true);
        existing.ExpiryDate = LocalToday().AddDays(-1);
        await env.Db.SaveChangesAsync();
        var controller = CreateController(env.Db);

        var result = await controller.Toggle(existing.Id);

        Assert.IsType<RedirectToActionResult>(result);
        var reloaded = await env.Db.Coupons.AsNoTracking().SingleAsync(c => c.Id == existing.Id);
        Assert.False(reloaded.IsActive);
    }

    // =========================================================================
    // Helpers
    // =========================================================================

    private static Coupon ValidCoupon() => new()
    {
        Code = "VALID10",
        DiscountPercent = 10,
        MaxDiscountAmount = 0,
        MinOrderAmount = 0,
        MaxUsage = 0,
        TimesUsed = 0,
        IsActive = true,
        ExpiryDate = null
    };

    private static List<ValidationResult> ValidateEntity(Coupon coupon)
    {
        var results = new List<ValidationResult>();
        Validator.TryValidateObject(coupon, new ValidationContext(coupon), results, validateAllProperties: true);
        return results;
    }

    private static async Task<Coupon> SeedCouponAsync(
        AppDbContext db,
        string code,
        long minOrderAmount,
        int maxUsage,
        int timesUsed,
        bool active = true)
    {
        var coupon = new Coupon
        {
            Code = code,
            DiscountPercent = 10,
            MaxDiscountAmount = 0,
            MinOrderAmount = minOrderAmount,
            MaxUsage = maxUsage,
            TimesUsed = timesUsed,
            IsActive = active,
            ExpiryDate = null
        };
        db.Coupons.Add(coupon);
        await db.SaveChangesAsync();
        return coupon;
    }

    private static CouponsController CreateController(AppDbContext db)
    {
        var http = new DefaultHttpContext();
        var controller = new CouponsController(db, new AuditLogger(db, new HttpContextAccessor { HttpContext = http }))
        {
            ControllerContext = new ControllerContext { HttpContext = http }
        };
        controller.TempData = new TempDataDictionary(http, new DummyTempDataProvider());
        return controller;
    }

    private sealed class DummyTempDataProvider : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }

    private sealed class CouponTestEnv : IAsyncDisposable
    {
        private readonly SqliteConnection _connection;
        public AppDbContext Db { get; }

        private CouponTestEnv(SqliteConnection connection, AppDbContext db)
        {
            _connection = connection;
            Db = db;
        }

        public static async Task<CouponTestEnv> CreateAsync()
        {
            var connection = new SqliteConnection("DataSource=:memory:");
            await connection.OpenAsync();
            var options = new DbContextOptionsBuilder<AppDbContext>()
                .UseSqlite(connection)
                .Options;
            var db = new AppDbContext(options);
            await db.Database.MigrateAsync();
            return new CouponTestEnv(connection, db);
        }

        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
            await _connection.DisposeAsync();
        }
    }
}

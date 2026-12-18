using System.Net;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Core.Interfaces;
using TaiNgheVN.Core.Models;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Web.Areas.Admin.Controllers;
using TaiNgheVN.Web.Areas.Admin.Models;
using TaiNgheVN.Web.Services;

namespace TaiNgheVN.Tests;

/// <summary>
/// Regression tests for ISSUE-ADMIN-014 (and its siblings ISSUE-MSG-013 / ISSUE-STOCK-012):
/// every sensitive admin CRUD mutation (Users, Coupons, Banners, Categories, Subscribers,
/// Reviews) must stage an AuditLog inside the same SaveChanges/transaction as the business
/// change, with actor, IP, UTC timestamp, real entity id (including generated ids on create),
/// and old/new JSON values. If the audit insert fails, the whole business mutation rolls back.
/// Uses real SQLite migrations (MigrateAsync), never EnsureCreated.
/// </summary>
public class AuditFix_ISSUE_ADMIN_014_Tests
{
    private const string ValidPassword = "Test@123";
    private const string ActorId = "admin-admin014";
    private const string ActorName = "admin014@test.vn";
    private const string ActorIp = "203.0.113.14";

    // =========================================================================
    // Users: Create / EditRole / ToggleLock / Delete
    // =========================================================================

    [Fact]
    public async Task Users_Create_WritesAuditLog_WithActorAndNewValues()
    {
        await using var host = await AuditTestHost.CreateAsync(seedRoles: true);
        var actor = await host.SeedUserAsync("actor-create@test.vn", "Admin");
        var http = host.BuildHttp(actor.Id, actor.Email!, "203.0.113.21");

        var beforeUtc = DateTime.UtcNow.AddSeconds(-1);
        using (var scope = host.Services.CreateScope())
        {
            var controller = host.CreateController<UsersController>(scope.ServiceProvider, http);
            var model = new CreateUserViewModel
            {
                FullName = "Audit Created User",
                Email = "audit-created@test.vn",
                Password = ValidPassword,
                ConfirmPassword = ValidPassword,
                Role = "Customer"
            };
            var result = await controller.Create(model);
            Assert.IsType<RedirectToActionResult>(result);
            Assert.NotNull(controller.TempData["Success"]);
        }
        var afterUtc = DateTime.UtcNow.AddSeconds(1);

        using var verifyScope = host.Services.CreateScope();
        var db = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        var created = await db.Users.AsNoTracking().SingleAsync(u => u.Email == "audit-created@test.vn");
        var log = await db.AuditLogs.AsNoTracking().SingleAsync();
        Assert.Equal("Create", log.Action);
        Assert.Equal("User", log.EntityName);
        Assert.Equal(created.Id, log.EntityId);
        Assert.Equal(actor.Id, log.UserId);
        Assert.Equal(actor.Email, log.UserName);
        Assert.Equal("203.0.113.21", log.IpAddress);
        Assert.InRange(log.Timestamp, beforeUtc, afterUtc);
        Assert.Null(log.OldValuesJson);
        using var doc = JsonDocument.Parse(log.NewValuesJson!);
        Assert.Equal("audit-created@test.vn", doc.RootElement.GetProperty("Email").GetString());
        Assert.Equal("Customer", doc.RootElement.GetProperty("Role").GetString());
    }

    [Fact]
    public async Task Users_EditRole_WritesAuditLog_WithOldAndNewRoles()
    {
        await using var host = await AuditTestHost.CreateAsync(seedRoles: true);
        var actor = await host.SeedUserAsync("actor-role@test.vn", "Admin");
        var target = await host.SeedUserAsync("target-role@test.vn", "Manager");
        var http = host.BuildHttp(actor.Id, actor.Email!, "203.0.113.22");

        var beforeUtc = DateTime.UtcNow.AddSeconds(-1);
        using (var scope = host.Services.CreateScope())
        {
            var controller = host.CreateController<UsersController>(scope.ServiceProvider, http);
            var model = new EditRoleViewModel
            {
                UserId = target.Id,
                Email = target.Email!,
                FullName = target.FullName,
                Roles = new List<RoleCheckboxItem>
                {
                    new() { RoleName = "Customer", IsSelected = true }
                }
            };
            var result = await controller.EditRole(model);
            Assert.IsType<RedirectToActionResult>(result);
        }
        var afterUtc = DateTime.UtcNow.AddSeconds(1);

        using var verifyScope = host.Services.CreateScope();
        var db = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        var log = await db.AuditLogs.AsNoTracking().SingleAsync();
        Assert.Equal("Update", log.Action);
        Assert.Equal("User", log.EntityName);
        Assert.Equal(target.Id, log.EntityId);
        Assert.Equal(actor.Id, log.UserId);
        Assert.Equal(actor.Email, log.UserName);
        Assert.Equal("203.0.113.22", log.IpAddress);
        Assert.InRange(log.Timestamp, beforeUtc, afterUtc);

        using var oldDoc = JsonDocument.Parse(log.OldValuesJson!);
        var oldRoles = oldDoc.RootElement.GetProperty("Roles").EnumerateArray().Select(x => x.GetString()).ToList();
        Assert.Contains("Manager", oldRoles);

        using var newDoc = JsonDocument.Parse(log.NewValuesJson!);
        var newRoles = newDoc.RootElement.GetProperty("Roles").EnumerateArray().Select(x => x.GetString()).ToList();
        Assert.Contains("Customer", newRoles);
        Assert.DoesNotContain("Manager", newRoles);
    }

    [Fact]
    public async Task Users_ToggleLock_WritesAuditLog_WithOldAndNewLockState()
    {
        await using var host = await AuditTestHost.CreateAsync(seedRoles: true);
        var actor = await host.SeedUserAsync("actor-lock@test.vn", "Admin");
        var target = await host.SeedUserAsync("target-lock@test.vn", "Customer");
        var http = host.BuildHttp(actor.Id, actor.Email!, "203.0.113.23");

        var beforeUtc = DateTime.UtcNow.AddSeconds(-1);
        using (var scope = host.Services.CreateScope())
        {
            var controller = host.CreateController<UsersController>(scope.ServiceProvider, http);
            var result = await controller.ToggleLock(target.Id);
            Assert.IsType<RedirectToActionResult>(result);
        }
        var afterUtc = DateTime.UtcNow.AddSeconds(1);

        using var verifyScope = host.Services.CreateScope();
        var db = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        var reloaded = await db.Users.AsNoTracking().SingleAsync(u => u.Id == target.Id);
        Assert.True(reloaded.LockoutEnd.HasValue && reloaded.LockoutEnd > DateTimeOffset.UtcNow);

        var log = await db.AuditLogs.AsNoTracking().SingleAsync();
        Assert.Equal("Update", log.Action);
        Assert.Equal("User", log.EntityName);
        Assert.Equal(target.Id, log.EntityId);
        Assert.Equal(actor.Id, log.UserId);
        Assert.Equal(actor.Email, log.UserName);
        Assert.Equal("203.0.113.23", log.IpAddress);
        Assert.InRange(log.Timestamp, beforeUtc, afterUtc);
        using var oldDoc = JsonDocument.Parse(log.OldValuesJson!);
        Assert.False(oldDoc.RootElement.GetProperty("IsLocked").GetBoolean());
        using var newDoc = JsonDocument.Parse(log.NewValuesJson!);
        Assert.True(newDoc.RootElement.GetProperty("IsLocked").GetBoolean());
    }

    [Fact]
    public async Task Users_Delete_WritesAuditLog_WithEmailAndRolesSnapshot()
    {
        await using var host = await AuditTestHost.CreateAsync(seedRoles: true);
        var actor = await host.SeedUserAsync("actor-delete@test.vn", "Admin");
        var target = await host.SeedUserAsync("target-delete@test.vn", "Customer");
        var http = host.BuildHttp(actor.Id, actor.Email!, "203.0.113.24");

        var beforeUtc = DateTime.UtcNow.AddSeconds(-1);
        using (var scope = host.Services.CreateScope())
        {
            var controller = host.CreateController<UsersController>(scope.ServiceProvider, http);
            var result = await controller.Delete(target.Id);
            Assert.IsType<RedirectToActionResult>(result);
        }
        var afterUtc = DateTime.UtcNow.AddSeconds(1);

        using var verifyScope = host.Services.CreateScope();
        var db = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.False(await db.Users.AsNoTracking().AnyAsync(u => u.Id == target.Id));
        var log = await db.AuditLogs.AsNoTracking().SingleAsync();
        Assert.Equal("Delete", log.Action);
        Assert.Equal("User", log.EntityName);
        Assert.Equal(target.Id, log.EntityId);
        Assert.Equal(actor.Id, log.UserId);
        Assert.Equal(actor.Email, log.UserName);
        Assert.Equal("203.0.113.24", log.IpAddress);
        Assert.InRange(log.Timestamp, beforeUtc, afterUtc);
        Assert.Null(log.NewValuesJson);
        using var oldDoc = JsonDocument.Parse(log.OldValuesJson!);
        Assert.Equal("target-delete@test.vn", oldDoc.RootElement.GetProperty("Email").GetString());
        var roles = oldDoc.RootElement.GetProperty("Roles").EnumerateArray().Select(x => x.GetString()).ToList();
        Assert.Contains("Customer", roles);
    }

    [Fact]
    public async Task Users_Create_AuditFailure_RollsBackCreatedUserAndRole()
    {
        await using var host = await AuditTestHost.CreateAsync(seedRoles: true);
        var actor = await host.SeedUserAsync("actor-rb-create@test.vn", "Admin");
        var http = host.BuildHttp(actor.Id, actor.Email!);
        await host.InstallAuditFailureTriggerAsync();

        using (var scope = host.Services.CreateScope())
        {
            var controller = host.CreateController<UsersController>(scope.ServiceProvider, http);
            var model = new CreateUserViewModel
            {
                FullName = "Rollback User",
                Email = "rollback-create@test.vn",
                Password = ValidPassword,
                ConfirmPassword = ValidPassword,
                Role = "Customer"
            };
            var ex = await Record.ExceptionAsync(async () => { await controller.Create(model); });
            Assert.NotNull(ex);
            Assert.Null(controller.TempData["Success"]);
        }

        using var verifyScope = host.Services.CreateScope();
        var db = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.False(await db.Users.AsNoTracking().AnyAsync(u => u.Email == "rollback-create@test.vn"));
        Assert.Equal(0, await db.AuditLogs.AsNoTracking().CountAsync());
    }

    [Fact]
    public async Task Users_EditRole_AuditFailure_RollsBackRolesAndSecurityStamp()
    {
        await using var host = await AuditTestHost.CreateAsync(seedRoles: true);
        var actor = await host.SeedUserAsync("actor-rb-role@test.vn", "Admin");
        var target = await host.SeedUserAsync("target-rb-role@test.vn", "Manager");
        var http = host.BuildHttp(actor.Id, actor.Email!);
        string stampBefore;
        using (var s = host.Services.CreateScope())
        {
            var stampDb = s.ServiceProvider.GetRequiredService<AppDbContext>();
            stampBefore = (await stampDb.Users.AsNoTracking().SingleAsync(u => u.Id == target.Id)).SecurityStamp!;
        }
        await host.InstallAuditFailureTriggerAsync();

        using (var scope = host.Services.CreateScope())
        {
            var controller = host.CreateController<UsersController>(scope.ServiceProvider, http);
            var model = new EditRoleViewModel
            {
                UserId = target.Id,
                Email = target.Email!,
                FullName = target.FullName,
                Roles = new List<RoleCheckboxItem>
                {
                    new() { RoleName = "Customer", IsSelected = true }
                }
            };
            var ex = await Record.ExceptionAsync(async () => { await controller.EditRole(model); });
            Assert.NotNull(ex);
        }

        using var verifyScope = host.Services.CreateScope();
        var verifySp = verifyScope.ServiceProvider;
        var verifyUm = verifySp.GetRequiredService<UserManager<AppUser>>();
        var reloaded = await verifyUm.FindByIdAsync(target.Id);
        Assert.NotNull(reloaded);
        Assert.Equal(new[] { "Manager" }, await verifyUm.GetRolesAsync(reloaded!));
        var verifyDb = verifySp.GetRequiredService<AppDbContext>();
        Assert.Equal(stampBefore, (await verifyDb.Users.AsNoTracking().SingleAsync(u => u.Id == target.Id)).SecurityStamp);
        Assert.Equal(0, await verifyDb.AuditLogs.AsNoTracking().CountAsync());
    }

    [Fact]
    public async Task Users_ToggleLock_AuditFailure_RollsBackLockoutAndSecurityStamp()
    {
        await using var host = await AuditTestHost.CreateAsync(seedRoles: true);
        var actor = await host.SeedUserAsync("actor-rb-lock@test.vn", "Admin");
        var target = await host.SeedUserAsync("target-rb-lock@test.vn", "Customer");
        var http = host.BuildHttp(actor.Id, actor.Email!);
        string stampBefore;
        using (var s = host.Services.CreateScope())
        {
            var stampDb = s.ServiceProvider.GetRequiredService<AppDbContext>();
            stampBefore = (await stampDb.Users.AsNoTracking().SingleAsync(u => u.Id == target.Id)).SecurityStamp!;
        }
        await host.InstallAuditFailureTriggerAsync();

        using (var scope = host.Services.CreateScope())
        {
            var controller = host.CreateController<UsersController>(scope.ServiceProvider, http);
            var ex = await Record.ExceptionAsync(async () => { await controller.ToggleLock(target.Id); });
            Assert.NotNull(ex);
            Assert.Null(controller.TempData["Success"]);
        }

        using var verifyScope = host.Services.CreateScope();
        var db = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        var reloaded = await db.Users.AsNoTracking().SingleAsync(u => u.Id == target.Id);
        Assert.Null(reloaded.LockoutEnd);
        Assert.Equal(stampBefore, reloaded.SecurityStamp);
        Assert.Equal(0, await db.AuditLogs.AsNoTracking().CountAsync());
    }

    [Fact]
    public async Task Users_Delete_AuditFailure_RollsBackUserDeletion()
    {
        await using var host = await AuditTestHost.CreateAsync(seedRoles: true);
        var actor = await host.SeedUserAsync("actor-rb-delete@test.vn", "Admin");
        var target = await host.SeedUserAsync("target-rb-delete@test.vn", "Customer");
        var http = host.BuildHttp(actor.Id, actor.Email!);
        await host.InstallAuditFailureTriggerAsync();

        using (var scope = host.Services.CreateScope())
        {
            var controller = host.CreateController<UsersController>(scope.ServiceProvider, http);
            var ex = await Record.ExceptionAsync(async () => { await controller.Delete(target.Id); });
            Assert.NotNull(ex);
            Assert.Null(controller.TempData["Success"]);
        }

        using var verifyScope = host.Services.CreateScope();
        var verifySp = verifyScope.ServiceProvider;
        var verifyUm = verifySp.GetRequiredService<UserManager<AppUser>>();
        var reloaded = await verifyUm.FindByIdAsync(target.Id);
        Assert.NotNull(reloaded);
        Assert.Equal(new[] { "Customer" }, await verifyUm.GetRolesAsync(reloaded!));
        var db = verifySp.GetRequiredService<AppDbContext>();
        Assert.Equal(0, await db.AuditLogs.AsNoTracking().CountAsync());
    }

    // =========================================================================
    // Coupons: Create / Edit / Toggle / Delete
    // =========================================================================

    [Fact]
    public async Task Coupons_Create_WritesAuditLog_WithGeneratedCouponId()
    {
        await using var host = await AuditTestHost.CreateAsync();
        var http = host.BuildHttp();
        var beforeUtc = DateTime.UtcNow.AddSeconds(-1);

        using (var scope = host.Services.CreateScope())
        {
            var controller = host.CreateController<CouponsController>(scope.ServiceProvider, http);
            var result = await controller.Create(new Coupon
            {
                Code = "audit15",
                DiscountPercent = 15,
                MaxDiscountAmount = 50_000,
                MinOrderAmount = 100_000,
                MaxUsage = 5,
                IsActive = true,
                ExpiryDate = DateTime.UtcNow.AddDays(10)
            });
            Assert.IsType<RedirectToActionResult>(result);
            Assert.NotNull(controller.TempData["Success"]);
        }
        var afterUtc = DateTime.UtcNow.AddSeconds(1);

        using var verifyScope = host.Services.CreateScope();
        var db = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        var saved = await db.Coupons.AsNoTracking().SingleAsync(c => c.Code == "AUDIT15");
        Assert.True(saved.Id > 0);
        var log = await db.AuditLogs.AsNoTracking().SingleAsync();
        Assert.Equal("Create", log.Action);
        Assert.Equal("Coupon", log.EntityName);
        Assert.Equal(saved.Id.ToString(), log.EntityId);
        Assert.NotEqual("0", log.EntityId);
        Assert.Equal(ActorId, log.UserId);
        Assert.Equal(ActorName, log.UserName);
        Assert.Equal(ActorIp, log.IpAddress);
        Assert.InRange(log.Timestamp, beforeUtc, afterUtc);
        Assert.Null(log.OldValuesJson);
        using var doc = JsonDocument.Parse(log.NewValuesJson!);
        Assert.Equal("AUDIT15", doc.RootElement.GetProperty("Code").GetString());
        Assert.Equal(15, doc.RootElement.GetProperty("DiscountPercent").GetInt32());
        Assert.Equal(50_000, doc.RootElement.GetProperty("MaxDiscountAmount").GetInt64());
        Assert.Equal(100_000, doc.RootElement.GetProperty("MinOrderAmount").GetInt64());
        Assert.Equal(5, doc.RootElement.GetProperty("MaxUsage").GetInt32());
        Assert.True(doc.RootElement.GetProperty("IsActive").GetBoolean());
    }

    [Fact]
    public async Task Coupons_Edit_Toggle_Delete_WriteAuditLogsWithOldAndNewValues()
    {
        await using var host = await AuditTestHost.CreateAsync();
        var http = host.BuildHttp();
        int id;
        using (var seed = host.Services.CreateScope())
        {
            var seedDb = seed.ServiceProvider.GetRequiredService<AppDbContext>();
            var coupon = new Coupon
            {
                Code = "EDIT20",
                DiscountPercent = 10,
                MaxDiscountAmount = 10_000,
                MinOrderAmount = 0,
                MaxUsage = 3,
                IsActive = true
            };
            seedDb.Coupons.Add(coupon);
            await seedDb.SaveChangesAsync();
            id = coupon.Id;
        }

        using (var scope = host.Services.CreateScope())
        {
            var controller = host.CreateController<CouponsController>(scope.ServiceProvider, http);
            var result = await controller.Edit(id, new Coupon
            {
                Id = id,
                Code = "IGNORED",
                DiscountPercent = 25,
                MaxDiscountAmount = 20_000,
                MinOrderAmount = 50_000,
                MaxUsage = 4,
                IsActive = true,
                ExpiryDate = DateTime.UtcNow.AddDays(5)
            });
            Assert.IsType<RedirectToActionResult>(result);
        }
        using (var scope = host.Services.CreateScope())
        {
            var controller = host.CreateController<CouponsController>(scope.ServiceProvider, http);
            var result = await controller.Toggle(id);
            Assert.IsType<RedirectToActionResult>(result);
        }
        using (var scope = host.Services.CreateScope())
        {
            var controller = host.CreateController<CouponsController>(scope.ServiceProvider, http);
            var result = await controller.Delete(id);
            Assert.IsType<RedirectToActionResult>(result);
        }

        using var verifyScope = host.Services.CreateScope();
        var db = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.False(await db.Coupons.AsNoTracking().AnyAsync(c => c.Id == id));
        var logs = await db.AuditLogs.AsNoTracking().OrderBy(l => l.Id).ToListAsync();
        Assert.Equal(3, logs.Count);
        Assert.All(logs, l =>
        {
            Assert.Equal("Coupon", l.EntityName);
            Assert.Equal(id.ToString(), l.EntityId);
            Assert.Equal(ActorId, l.UserId);
            Assert.Equal(ActorName, l.UserName);
            Assert.Equal(ActorIp, l.IpAddress);
        });

        var edit = logs[0];
        Assert.Equal("Update", edit.Action);
        using (var oldDoc = JsonDocument.Parse(edit.OldValuesJson!))
        {
            Assert.Equal(10, oldDoc.RootElement.GetProperty("DiscountPercent").GetInt32());
            Assert.Equal(3, oldDoc.RootElement.GetProperty("MaxUsage").GetInt32());
            Assert.Equal(0, oldDoc.RootElement.GetProperty("MinOrderAmount").GetInt64());
        }
        using (var newDoc = JsonDocument.Parse(edit.NewValuesJson!))
        {
            Assert.Equal(25, newDoc.RootElement.GetProperty("DiscountPercent").GetInt32());
            Assert.Equal(4, newDoc.RootElement.GetProperty("MaxUsage").GetInt32());
            Assert.Equal(50_000, newDoc.RootElement.GetProperty("MinOrderAmount").GetInt64());
        }

        var toggle = logs[1];
        Assert.Equal("Update", toggle.Action);
        using (var oldDoc = JsonDocument.Parse(toggle.OldValuesJson!))
            Assert.True(oldDoc.RootElement.GetProperty("IsActive").GetBoolean());
        using (var newDoc = JsonDocument.Parse(toggle.NewValuesJson!))
            Assert.False(newDoc.RootElement.GetProperty("IsActive").GetBoolean());

        var delete = logs[2];
        Assert.Equal("Delete", delete.Action);
        Assert.Null(delete.NewValuesJson);
        using (var oldDoc = JsonDocument.Parse(delete.OldValuesJson!))
        {
            Assert.Equal("EDIT20", oldDoc.RootElement.GetProperty("Code").GetString());
            Assert.Equal(25, oldDoc.RootElement.GetProperty("DiscountPercent").GetInt32());
            Assert.False(oldDoc.RootElement.GetProperty("IsActive").GetBoolean());
        }
    }

    [Fact]
    public async Task Coupons_Create_AuditFailure_RollsBackCoupon()
    {
        await using var host = await AuditTestHost.CreateAsync();
        var http = host.BuildHttp();
        await host.InstallAuditFailureTriggerAsync();

        using (var scope = host.Services.CreateScope())
        {
            var controller = host.CreateController<CouponsController>(scope.ServiceProvider, http);
            var ex = await Record.ExceptionAsync(async () =>
            {
                await controller.Create(new Coupon
                {
                    Code = "ROLLBACK",
                    DiscountPercent = 10,
                    IsActive = true
                });
            });
            Assert.NotNull(ex);
            Assert.Null(controller.TempData["Success"]);
        }

        using var verifyScope = host.Services.CreateScope();
        var db = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.False(await db.Coupons.AsNoTracking().AnyAsync(c => c.Code == "ROLLBACK"));
        Assert.Equal(0, await db.AuditLogs.AsNoTracking().CountAsync());
    }

    [Fact]
    public async Task Coupons_Delete_AuditFailure_RollsBackDeletion()
    {
        await using var host = await AuditTestHost.CreateAsync();
        var http = host.BuildHttp();
        int id;
        using (var seed = host.Services.CreateScope())
        {
            var seedDb = seed.ServiceProvider.GetRequiredService<AppDbContext>();
            var coupon = new Coupon { Code = "KEEP10", DiscountPercent = 10, IsActive = true };
            seedDb.Coupons.Add(coupon);
            await seedDb.SaveChangesAsync();
            id = coupon.Id;
        }
        await host.InstallAuditFailureTriggerAsync();

        using (var scope = host.Services.CreateScope())
        {
            var controller = host.CreateController<CouponsController>(scope.ServiceProvider, http);
            var ex = await Record.ExceptionAsync(async () => { await controller.Delete(id); });
            Assert.NotNull(ex);
            Assert.Null(controller.TempData["Success"]);
        }

        using var verifyScope = host.Services.CreateScope();
        var db = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.True(await db.Coupons.AsNoTracking().AnyAsync(c => c.Id == id));
        Assert.Equal(0, await db.AuditLogs.AsNoTracking().CountAsync());
    }

    // =========================================================================
    // Banners: Create / Edit / ToggleActive / Delete
    // =========================================================================

    [Fact]
    public async Task Banners_Create_WritesAuditLog_WithGeneratedBannerId()
    {
        await using var host = await AuditTestHost.CreateAsync();
        var http = host.BuildHttp();
        var beforeUtc = DateTime.UtcNow.AddSeconds(-1);

        using (var scope = host.Services.CreateScope())
        {
            var controller = host.CreateController<BannersController>(scope.ServiceProvider, http);
            var result = await controller.Create(new Banner
            {
                Title = "Audit Banner",
                Subtitle = "Fresh promo",
                LinkUrl = "/Products",
                IsActive = true,
                SortOrder = 7,
                StartDate = DateTime.UtcNow.AddDays(-1),
                EndDate = DateTime.UtcNow.AddDays(7)
            }, imageFile: null);
            Assert.IsType<RedirectToActionResult>(result);
        }
        var afterUtc = DateTime.UtcNow.AddSeconds(1);

        using var verifyScope = host.Services.CreateScope();
        var db = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        var saved = await db.Banners.AsNoTracking().SingleAsync(b => b.Title == "Audit Banner");
        Assert.True(saved.Id > 0);
        var log = await db.AuditLogs.AsNoTracking().SingleAsync();
        Assert.Equal("Create", log.Action);
        Assert.Equal("Banner", log.EntityName);
        Assert.Equal(saved.Id.ToString(), log.EntityId);
        Assert.NotEqual("0", log.EntityId);
        Assert.Equal(ActorId, log.UserId);
        Assert.Equal(ActorName, log.UserName);
        Assert.Equal(ActorIp, log.IpAddress);
        Assert.InRange(log.Timestamp, beforeUtc, afterUtc);
        Assert.Null(log.OldValuesJson);
        using var doc = JsonDocument.Parse(log.NewValuesJson!);
        Assert.Equal("Audit Banner", doc.RootElement.GetProperty("Title").GetString());
        Assert.Equal("Fresh promo", doc.RootElement.GetProperty("Subtitle").GetString());
        Assert.Equal("/Products", doc.RootElement.GetProperty("LinkUrl").GetString());
        Assert.True(doc.RootElement.GetProperty("IsActive").GetBoolean());
        Assert.Equal(7, doc.RootElement.GetProperty("SortOrder").GetInt32());
    }

    [Fact]
    public async Task Banners_Edit_ToggleActive_Delete_WriteAuditLogsWithOldAndNewValues()
    {
        await using var host = await AuditTestHost.CreateAsync();
        var http = host.BuildHttp();
        int id;
        using (var seed = host.Services.CreateScope())
        {
            var seedDb = seed.ServiceProvider.GetRequiredService<AppDbContext>();
            var banner = new Banner
            {
                Title = "Original Banner",
                Subtitle = "Old",
                LinkUrl = "/Old",
                ImageUrl = "/user-uploads/banners/old.jpg",
                IsActive = true,
                SortOrder = 1
            };
            seedDb.Banners.Add(banner);
            await seedDb.SaveChangesAsync();
            id = banner.Id;
        }

        using (var scope = host.Services.CreateScope())
        {
            var controller = host.CreateController<BannersController>(scope.ServiceProvider, http);
            var result = await controller.Edit(id, new Banner
            {
                Id = id,
                Title = "Updated Banner",
                Subtitle = "New",
                LinkUrl = "/New",
                IsActive = false,
                SortOrder = 9
            }, imageFile: null);
            Assert.IsType<RedirectToActionResult>(result);
        }
        using (var scope = host.Services.CreateScope())
        {
            var controller = host.CreateController<BannersController>(scope.ServiceProvider, http);
            var result = await controller.ToggleActive(id);
            Assert.IsType<RedirectToActionResult>(result);
        }
        using (var scope = host.Services.CreateScope())
        {
            var controller = host.CreateController<BannersController>(scope.ServiceProvider, http);
            var result = await controller.Delete(id);
            Assert.IsType<RedirectToActionResult>(result);
        }

        using var verifyScope = host.Services.CreateScope();
        var db = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.False(await db.Banners.AsNoTracking().AnyAsync(b => b.Id == id));
        var logs = await db.AuditLogs.AsNoTracking().OrderBy(l => l.Id).ToListAsync();
        Assert.Equal(3, logs.Count);
        Assert.All(logs, l =>
        {
            Assert.Equal("Banner", l.EntityName);
            Assert.Equal(id.ToString(), l.EntityId);
            Assert.Equal(ActorId, l.UserId);
            Assert.Equal(ActorName, l.UserName);
            Assert.Equal(ActorIp, l.IpAddress);
        });

        var edit = logs[0];
        Assert.Equal("Update", edit.Action);
        using (var oldDoc = JsonDocument.Parse(edit.OldValuesJson!))
        {
            Assert.Equal("Original Banner", oldDoc.RootElement.GetProperty("Title").GetString());
            Assert.Equal(1, oldDoc.RootElement.GetProperty("SortOrder").GetInt32());
            Assert.True(oldDoc.RootElement.GetProperty("IsActive").GetBoolean());
        }
        using (var newDoc = JsonDocument.Parse(edit.NewValuesJson!))
        {
            Assert.Equal("Updated Banner", newDoc.RootElement.GetProperty("Title").GetString());
            Assert.Equal(9, newDoc.RootElement.GetProperty("SortOrder").GetInt32());
            Assert.False(newDoc.RootElement.GetProperty("IsActive").GetBoolean());
        }

        var toggle = logs[1];
        Assert.Equal("Update", toggle.Action);
        using (var oldDoc = JsonDocument.Parse(toggle.OldValuesJson!))
            Assert.False(oldDoc.RootElement.GetProperty("IsActive").GetBoolean());
        using (var newDoc = JsonDocument.Parse(toggle.NewValuesJson!))
            Assert.True(newDoc.RootElement.GetProperty("IsActive").GetBoolean());

        var delete = logs[2];
        Assert.Equal("Delete", delete.Action);
        Assert.Null(delete.NewValuesJson);
        using (var oldDoc = JsonDocument.Parse(delete.OldValuesJson!))
        {
            Assert.Equal("Updated Banner", oldDoc.RootElement.GetProperty("Title").GetString());
            Assert.Equal("/user-uploads/banners/old.jpg", oldDoc.RootElement.GetProperty("ImageUrl").GetString());
            Assert.True(oldDoc.RootElement.GetProperty("IsActive").GetBoolean());
        }
    }

    [Fact]
    public async Task Banners_Create_AuditFailure_RollsBackBanner()
    {
        await using var host = await AuditTestHost.CreateAsync();
        var http = host.BuildHttp();
        await host.InstallAuditFailureTriggerAsync();

        using (var scope = host.Services.CreateScope())
        {
            var controller = host.CreateController<BannersController>(scope.ServiceProvider, http);
            var ex = await Record.ExceptionAsync(async () =>
            {
                await controller.Create(new Banner
                {
                    Title = "Rollback Banner",
                    IsActive = true,
                    SortOrder = 2
                }, imageFile: null);
            });
            Assert.NotNull(ex);
            Assert.Null(controller.TempData["Success"]);
        }

        using var verifyScope = host.Services.CreateScope();
        var db = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.False(await db.Banners.AsNoTracking().AnyAsync(b => b.Title == "Rollback Banner"));
        Assert.Equal(0, await db.AuditLogs.AsNoTracking().CountAsync());
    }

    [Fact]
    public async Task Banners_Delete_AuditFailure_RollsBackDeletion()
    {
        await using var host = await AuditTestHost.CreateAsync();
        var http = host.BuildHttp();
        int id;
        using (var seed = host.Services.CreateScope())
        {
            var seedDb = seed.ServiceProvider.GetRequiredService<AppDbContext>();
            var banner = new Banner { Title = "Keep Banner", IsActive = true, SortOrder = 3 };
            seedDb.Banners.Add(banner);
            await seedDb.SaveChangesAsync();
            id = banner.Id;
        }
        await host.InstallAuditFailureTriggerAsync();

        using (var scope = host.Services.CreateScope())
        {
            var controller = host.CreateController<BannersController>(scope.ServiceProvider, http);
            var ex = await Record.ExceptionAsync(async () => { await controller.Delete(id); });
            Assert.NotNull(ex);
            Assert.Null(controller.TempData["Success"]);
        }

        using var verifyScope = host.Services.CreateScope();
        var db = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.True(await db.Banners.AsNoTracking().AnyAsync(b => b.Id == id));
        Assert.Equal(0, await db.AuditLogs.AsNoTracking().CountAsync());
    }

    // =========================================================================
    // Categories: Create / Edit / Delete
    // =========================================================================

    [Fact]
    public async Task Categories_Create_WritesAuditLog_WithGeneratedCategoryId()
    {
        await using var host = await AuditTestHost.CreateAsync();
        var http = host.BuildHttp();
        var beforeUtc = DateTime.UtcNow.AddSeconds(-1);

        using (var scope = host.Services.CreateScope())
        {
            var controller = host.CreateController<CategoriesController>(scope.ServiceProvider, http);
            var result = await controller.Create(new Category
            {
                Name = "Audit Category",
                Description = "Danh mục kiểm toán",
                ImageUrl = "/img/cat.jpg",
                SortOrder = 5
            });
            Assert.IsType<RedirectToActionResult>(result);
        }
        var afterUtc = DateTime.UtcNow.AddSeconds(1);

        using var verifyScope = host.Services.CreateScope();
        var db = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        var saved = await db.Categories.AsNoTracking().SingleAsync(c => c.Name == "Audit Category");
        Assert.True(saved.Id > 0);
        var log = await db.AuditLogs.AsNoTracking().SingleAsync();
        Assert.Equal("Create", log.Action);
        Assert.Equal("Category", log.EntityName);
        Assert.Equal(saved.Id.ToString(), log.EntityId);
        Assert.NotEqual("0", log.EntityId);
        Assert.Equal(ActorId, log.UserId);
        Assert.Equal(ActorName, log.UserName);
        Assert.Equal(ActorIp, log.IpAddress);
        Assert.InRange(log.Timestamp, beforeUtc, afterUtc);
        Assert.Null(log.OldValuesJson);
        using var doc = JsonDocument.Parse(log.NewValuesJson!);
        Assert.Equal("Audit Category", doc.RootElement.GetProperty("Name").GetString());
        Assert.Equal("Danh mục kiểm toán", doc.RootElement.GetProperty("Description").GetString());
        Assert.Equal("/img/cat.jpg", doc.RootElement.GetProperty("ImageUrl").GetString());
        Assert.Equal(5, doc.RootElement.GetProperty("SortOrder").GetInt32());
    }

    [Fact]
    public async Task Categories_Edit_Delete_WriteAuditLogsWithOldAndNewValues()
    {
        await using var host = await AuditTestHost.CreateAsync();
        var http = host.BuildHttp();
        int id;
        using (var seed = host.Services.CreateScope())
        {
            var seedDb = seed.ServiceProvider.GetRequiredService<AppDbContext>();
            var category = new Category { Name = "Old Cat", Description = "Old desc", SortOrder = 1 };
            seedDb.Categories.Add(category);
            await seedDb.SaveChangesAsync();
            id = category.Id;
        }

        using (var scope = host.Services.CreateScope())
        {
            var controller = host.CreateController<CategoriesController>(scope.ServiceProvider, http);
            var result = await controller.Edit(id, new Category
            {
                Id = id,
                Name = "New Cat",
                Description = "New desc",
                SortOrder = 4
            });
            Assert.IsType<RedirectToActionResult>(result);
        }
        using (var scope = host.Services.CreateScope())
        {
            var controller = host.CreateController<CategoriesController>(scope.ServiceProvider, http);
            var result = await controller.Delete(id);
            Assert.IsType<RedirectToActionResult>(result);
        }

        using var verifyScope = host.Services.CreateScope();
        var db = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.False(await db.Categories.AsNoTracking().AnyAsync(c => c.Id == id));
        var logs = await db.AuditLogs.AsNoTracking().OrderBy(l => l.Id).ToListAsync();
        Assert.Equal(2, logs.Count);
        Assert.All(logs, l =>
        {
            Assert.Equal("Category", l.EntityName);
            Assert.Equal(id.ToString(), l.EntityId);
            Assert.Equal(ActorId, l.UserId);
            Assert.Equal(ActorName, l.UserName);
            Assert.Equal(ActorIp, l.IpAddress);
        });

        var edit = logs[0];
        Assert.Equal("Update", edit.Action);
        using (var oldDoc = JsonDocument.Parse(edit.OldValuesJson!))
            Assert.Equal("Old Cat", oldDoc.RootElement.GetProperty("Name").GetString());
        using (var newDoc = JsonDocument.Parse(edit.NewValuesJson!))
        {
            Assert.Equal("New Cat", newDoc.RootElement.GetProperty("Name").GetString());
            Assert.Equal("New desc", newDoc.RootElement.GetProperty("Description").GetString());
            Assert.Equal(4, newDoc.RootElement.GetProperty("SortOrder").GetInt32());
        }

        var delete = logs[1];
        Assert.Equal("Delete", delete.Action);
        Assert.Null(delete.NewValuesJson);
        using (var oldDoc = JsonDocument.Parse(delete.OldValuesJson!))
        {
            Assert.Equal("New Cat", oldDoc.RootElement.GetProperty("Name").GetString());
            Assert.Equal(4, oldDoc.RootElement.GetProperty("SortOrder").GetInt32());
        }
    }

    [Fact]
    public async Task Categories_Create_AuditFailure_RollsBackCategory()
    {
        await using var host = await AuditTestHost.CreateAsync();
        var http = host.BuildHttp();
        await host.InstallAuditFailureTriggerAsync();

        using (var scope = host.Services.CreateScope())
        {
            var controller = host.CreateController<CategoriesController>(scope.ServiceProvider, http);
            var ex = await Record.ExceptionAsync(async () =>
            {
                await controller.Create(new Category { Name = "Rollback Cat", SortOrder = 1 });
            });
            Assert.NotNull(ex);
            Assert.Null(controller.TempData["Success"]);
        }

        using var verifyScope = host.Services.CreateScope();
        var db = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.False(await db.Categories.AsNoTracking().AnyAsync(c => c.Name == "Rollback Cat"));
        Assert.Equal(0, await db.AuditLogs.AsNoTracking().CountAsync());
    }

    // =========================================================================
    // Subscribers: Toggle / Delete (ISSUE-MSG-013)
    // =========================================================================

    [Fact]
    public async Task Subscribers_Toggle_Delete_WriteAuditLogs()
    {
        await using var host = await AuditTestHost.CreateAsync();
        var http = host.BuildHttp();
        int id;
        using (var seed = host.Services.CreateScope())
        {
            var seedDb = seed.ServiceProvider.GetRequiredService<AppDbContext>();
            var subscriber = new Subscriber { Email = "subscriber@test.vn", IsActive = true };
            seedDb.Subscribers.Add(subscriber);
            await seedDb.SaveChangesAsync();
            id = subscriber.Id;
        }

        using (var scope = host.Services.CreateScope())
        {
            var controller = host.CreateController<SubscribersController>(scope.ServiceProvider, http);
            var result = await controller.Toggle(id);
            Assert.IsType<RedirectToActionResult>(result);
        }
        using (var scope = host.Services.CreateScope())
        {
            var controller = host.CreateController<SubscribersController>(scope.ServiceProvider, http);
            var result = await controller.Delete(id);
            Assert.IsType<RedirectToActionResult>(result);
        }

        using var verifyScope = host.Services.CreateScope();
        var db = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.False(await db.Subscribers.AsNoTracking().AnyAsync(s => s.Id == id));
        var logs = await db.AuditLogs.AsNoTracking().OrderBy(l => l.Id).ToListAsync();
        Assert.Equal(2, logs.Count);
        Assert.All(logs, l =>
        {
            Assert.Equal("Subscriber", l.EntityName);
            Assert.Equal(id.ToString(), l.EntityId);
            Assert.Equal(ActorId, l.UserId);
            Assert.Equal(ActorName, l.UserName);
            Assert.Equal(ActorIp, l.IpAddress);
        });

        var toggle = logs[0];
        Assert.Equal("Update", toggle.Action);
        using (var oldDoc = JsonDocument.Parse(toggle.OldValuesJson!))
            Assert.True(oldDoc.RootElement.GetProperty("IsActive").GetBoolean());
        using (var newDoc = JsonDocument.Parse(toggle.NewValuesJson!))
            Assert.False(newDoc.RootElement.GetProperty("IsActive").GetBoolean());

        var delete = logs[1];
        Assert.Equal("Delete", delete.Action);
        Assert.Null(delete.NewValuesJson);
        using (var oldDoc = JsonDocument.Parse(delete.OldValuesJson!))
        {
            Assert.Equal("subscriber@test.vn", oldDoc.RootElement.GetProperty("Email").GetString());
            Assert.False(oldDoc.RootElement.GetProperty("IsActive").GetBoolean());
        }
    }

    [Fact]
    public async Task Subscribers_Toggle_AuditFailure_RollsBackIsActive()
    {
        await using var host = await AuditTestHost.CreateAsync();
        var http = host.BuildHttp();
        int id;
        using (var seed = host.Services.CreateScope())
        {
            var seedDb = seed.ServiceProvider.GetRequiredService<AppDbContext>();
            var subscriber = new Subscriber { Email = "rollback-sub@test.vn", IsActive = true };
            seedDb.Subscribers.Add(subscriber);
            await seedDb.SaveChangesAsync();
            id = subscriber.Id;
        }
        await host.InstallAuditFailureTriggerAsync();

        using (var scope = host.Services.CreateScope())
        {
            var controller = host.CreateController<SubscribersController>(scope.ServiceProvider, http);
            var ex = await Record.ExceptionAsync(async () => { await controller.Toggle(id); });
            Assert.NotNull(ex);
        }

        using var verifyScope = host.Services.CreateScope();
        var db = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.True((await db.Subscribers.AsNoTracking().SingleAsync(s => s.Id == id)).IsActive);
        Assert.Equal(0, await db.AuditLogs.AsNoTracking().CountAsync());
    }

    [Fact]
    public async Task Subscribers_Delete_AuditFailure_RollsBackDeletion()
    {
        await using var host = await AuditTestHost.CreateAsync();
        var http = host.BuildHttp();
        int id;
        using (var seed = host.Services.CreateScope())
        {
            var seedDb = seed.ServiceProvider.GetRequiredService<AppDbContext>();
            var subscriber = new Subscriber { Email = "keep-sub@test.vn", IsActive = true };
            seedDb.Subscribers.Add(subscriber);
            await seedDb.SaveChangesAsync();
            id = subscriber.Id;
        }
        await host.InstallAuditFailureTriggerAsync();

        using (var scope = host.Services.CreateScope())
        {
            var controller = host.CreateController<SubscribersController>(scope.ServiceProvider, http);
            var ex = await Record.ExceptionAsync(async () => { await controller.Delete(id); });
            Assert.NotNull(ex);
        }

        using var verifyScope = host.Services.CreateScope();
        var db = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.True(await db.Subscribers.AsNoTracking().AnyAsync(s => s.Id == id));
        Assert.Equal(0, await db.AuditLogs.AsNoTracking().CountAsync());
    }

    // =========================================================================
    // Reviews: ToggleApprove / Delete (ISSUE-STOCK-012)
    // =========================================================================

    [Fact]
    public async Task Reviews_ToggleApprove_Delete_WriteAuditLogs()
    {
        await using var host = await AuditTestHost.CreateAsync();
        var http = host.BuildHttp();
        int reviewId;
        var longComment = new string('x', 300);
        using (var seed = host.Services.CreateScope())
        {
            var seedDb = seed.ServiceProvider.GetRequiredService<AppDbContext>();
            var user = NewUser("review-user-014", "reviewer@test.vn");
            var product = new Product { Name = "Review Audit Product", Price = 100_000, Stock = 1 };
            seedDb.Users.Add(user);
            seedDb.Products.Add(product);
            await seedDb.SaveChangesAsync();
            var review = new Review
            {
                UserId = user.Id,
                ProductId = product.Id,
                Rating = 4,
                Comment = longComment,
                IsApproved = true,
                CreatedDate = DateTime.UtcNow
            };
            seedDb.Reviews.Add(review);
            await seedDb.SaveChangesAsync();
            reviewId = review.Id;
        }

        using (var scope = host.Services.CreateScope())
        {
            var controller = host.CreateController<ReviewsController>(scope.ServiceProvider, http);
            var result = await controller.ToggleApprove(reviewId);
            Assert.IsType<RedirectToActionResult>(result);
        }
        using (var scope = host.Services.CreateScope())
        {
            var controller = host.CreateController<ReviewsController>(scope.ServiceProvider, http);
            var result = await controller.Delete(reviewId);
            Assert.IsType<RedirectToActionResult>(result);
        }

        using var verifyScope = host.Services.CreateScope();
        var db = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.False(await db.Reviews.AsNoTracking().AnyAsync(r => r.Id == reviewId));
        var logs = await db.AuditLogs.AsNoTracking().OrderBy(l => l.Id).ToListAsync();
        Assert.Equal(2, logs.Count);
        Assert.All(logs, l =>
        {
            Assert.Equal("Review", l.EntityName);
            Assert.Equal(reviewId.ToString(), l.EntityId);
            Assert.Equal(ActorId, l.UserId);
            Assert.Equal(ActorName, l.UserName);
            Assert.Equal(ActorIp, l.IpAddress);
        });

        var toggle = logs[0];
        Assert.Equal("Update", toggle.Action);
        using (var oldDoc = JsonDocument.Parse(toggle.OldValuesJson!))
            Assert.True(oldDoc.RootElement.GetProperty("IsApproved").GetBoolean());
        using (var newDoc = JsonDocument.Parse(toggle.NewValuesJson!))
            Assert.False(newDoc.RootElement.GetProperty("IsApproved").GetBoolean());

        var delete = logs[1];
        Assert.Equal("Delete", delete.Action);
        Assert.Null(delete.NewValuesJson);
        using (var oldDoc = JsonDocument.Parse(delete.OldValuesJson!))
        {
            Assert.Equal(4, oldDoc.RootElement.GetProperty("Rating").GetInt32());
            Assert.False(oldDoc.RootElement.GetProperty("IsApproved").GetBoolean());
            Assert.Equal("review-user-014", oldDoc.RootElement.GetProperty("UserId").GetString());
            var comment = oldDoc.RootElement.GetProperty("Comment").GetString()!;
            Assert.Equal(200, comment.Length);
            Assert.StartsWith(new string('x', 200), comment);
        }
    }

    [Fact]
    public async Task Reviews_ToggleApprove_AuditFailure_RollsBackIsApproved()
    {
        await using var host = await AuditTestHost.CreateAsync();
        var http = host.BuildHttp();
        int reviewId;
        using (var seed = host.Services.CreateScope())
        {
            var seedDb = seed.ServiceProvider.GetRequiredService<AppDbContext>();
            reviewId = await SeedReviewAsync(seedDb, IsApproved: true);
        }
        await host.InstallAuditFailureTriggerAsync();

        using (var scope = host.Services.CreateScope())
        {
            var controller = host.CreateController<ReviewsController>(scope.ServiceProvider, http);
            var ex = await Record.ExceptionAsync(async () => { await controller.ToggleApprove(reviewId); });
            Assert.NotNull(ex);
        }

        using var verifyScope = host.Services.CreateScope();
        var db = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.True((await db.Reviews.AsNoTracking().SingleAsync(r => r.Id == reviewId)).IsApproved);
        Assert.Equal(0, await db.AuditLogs.AsNoTracking().CountAsync());
    }

    [Fact]
    public async Task Reviews_Delete_AuditFailure_RollsBackDeletion()
    {
        await using var host = await AuditTestHost.CreateAsync();
        var http = host.BuildHttp();
        int reviewId;
        using (var seed = host.Services.CreateScope())
        {
            var seedDb = seed.ServiceProvider.GetRequiredService<AppDbContext>();
            reviewId = await SeedReviewAsync(seedDb, IsApproved: false);
        }
        await host.InstallAuditFailureTriggerAsync();

        using (var scope = host.Services.CreateScope())
        {
            var controller = host.CreateController<ReviewsController>(scope.ServiceProvider, http);
            var ex = await Record.ExceptionAsync(async () => { await controller.Delete(reviewId); });
            Assert.NotNull(ex);
            Assert.Null(controller.TempData["Success"]);
        }

        using var verifyScope = host.Services.CreateScope();
        var db = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.True(await db.Reviews.AsNoTracking().AnyAsync(r => r.Id == reviewId));
        Assert.Equal(0, await db.AuditLogs.AsNoTracking().CountAsync());
    }

    // =========================================================================
    // Helpers
    // =========================================================================

    private static async Task<int> SeedReviewAsync(AppDbContext db, bool IsApproved)
    {
        var user = NewUser("review-seed-" + Guid.NewGuid().ToString("N"), $"review-{Guid.NewGuid():N}@test.vn");
        var product = new Product { Name = "Review Seed Product " + Guid.NewGuid().ToString("N"), Price = 100_000, Stock = 1 };
        db.Users.Add(user);
        db.Products.Add(product);
        await db.SaveChangesAsync();
        var review = new Review
        {
            UserId = user.Id,
            ProductId = product.Id,
            Rating = 5,
            Comment = "Seed review",
            IsApproved = IsApproved,
            CreatedDate = DateTime.UtcNow
        };
        db.Reviews.Add(review);
        await db.SaveChangesAsync();
        return review.Id;
    }

    private static AppUser NewUser(string id, string email) => new()
    {
        Id = id,
        UserName = email,
        NormalizedUserName = email.ToUpperInvariant(),
        Email = email,
        NormalizedEmail = email.ToUpperInvariant(),
        EmailConfirmed = true,
        FullName = "Review Audit User",
        SecurityStamp = Guid.NewGuid().ToString("N"),
        ConcurrencyStamp = Guid.NewGuid().ToString("N")
    };

    private sealed class DummyTempDataProvider : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }

    private sealed class FakeFileStorage : IFileStorageService
    {
        public Task<string> SaveFileAsync(FileUploadData file, string folderName)
            => Task.FromResult($"/user-uploads/{folderName}/admin014.jpg");
        public Task DeleteFileAsync(string filePath) => Task.CompletedTask;
    }

    private sealed class AuditTestHost : IAsyncDisposable
    {
        private readonly ServiceProvider _services;
        private readonly IHttpContextAccessor _accessor;
        private readonly string _dbPath;

        public IServiceProvider Services => _services;

        private AuditTestHost(ServiceProvider services, IHttpContextAccessor accessor, string dbPath)
        {
            _services = services;
            _accessor = accessor;
            _dbPath = dbPath;
        }

        public static async Task<AuditTestHost> CreateAsync(bool seedRoles = false)
        {
            var dbPath = Path.Combine(Path.GetTempPath(), $"tainghevn-admin014-{Guid.NewGuid():N}.db");
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddDbContext<AppDbContext>(o =>
                o.UseSqlite($"Data Source={dbPath};Default Timeout=30"));
            services.AddIdentity<AppUser, IdentityRole>(o =>
            {
                o.Password.RequireDigit = true;
                o.Password.RequireLowercase = true;
                o.Password.RequireUppercase = true;
                o.Password.RequireNonAlphanumeric = true;
                o.Password.RequiredLength = 6;
                o.User.RequireUniqueEmail = true;
            })
                .AddEntityFrameworkStores<AppDbContext>()
                .AddDefaultTokenProviders();
            services.AddHttpContextAccessor();
            services.AddScoped<AuditLogger>();
            services.AddMemoryCache();
            services.AddSingleton<IFileStorageService, FakeFileStorage>();
            services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());

            var provider = services.BuildServiceProvider();
            using (var scope = provider.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                await db.Database.MigrateAsync();
                if (seedRoles)
                {
                    var roleManager = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole>>();
                    foreach (var role in new[] { "Admin", "Manager", "Customer" })
                    {
                        if (!await roleManager.RoleExistsAsync(role))
                        {
                            var created = await roleManager.CreateAsync(new IdentityRole(role));
                            Assert.True(created.Succeeded,
                                string.Join("; ", created.Errors.Select(e => e.Description)));
                        }
                    }
                }
            }

            var accessor = provider.GetRequiredService<IHttpContextAccessor>();
            return new AuditTestHost(provider, accessor, dbPath);
        }

        public DefaultHttpContext BuildHttp(
            string userId = ActorId,
            string userName = ActorName,
            string remoteIp = ActorIp)
        {
            var http = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(new[]
                {
                    new Claim(ClaimTypes.NameIdentifier, userId),
                    new Claim(ClaimTypes.Name, userName),
                    new Claim(ClaimTypes.Role, "Admin")
                }, "TestAuth"))
            };
            http.Connection.RemoteIpAddress = IPAddress.Parse(remoteIp);
            return http;
        }

        public T CreateController<T>(IServiceProvider sp, DefaultHttpContext http) where T : Controller
        {
            _accessor.HttpContext = http;
            var controller = ActivatorUtilities.CreateInstance<T>(sp);
            controller.ControllerContext = new ControllerContext { HttpContext = http };
            controller.TempData = new TempDataDictionary(http, new DummyTempDataProvider());
            return controller;
        }

        public async Task<AppUser> SeedUserAsync(string email, string role, string fullName = "Test User")
        {
            using var scope = _services.CreateScope();
            var userManager = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
            var user = new AppUser
            {
                UserName = email,
                Email = email,
                FullName = fullName,
                EmailConfirmed = true
            };
            var create = await userManager.CreateAsync(user, ValidPassword);
            Assert.True(create.Succeeded, string.Join("; ", create.Errors.Select(e => e.Description)));
            var addRole = await userManager.AddToRoleAsync(user, role);
            Assert.True(addRole.Succeeded, string.Join("; ", addRole.Errors.Select(e => e.Description)));
            return user;
        }

        public async Task InstallAuditFailureTriggerAsync()
        {
            using var scope = _services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.Database.ExecuteSqlRawAsync(
                "CREATE TRIGGER fail_audit_insert BEFORE INSERT ON AuditLogs " +
                "BEGIN SELECT RAISE(ABORT, 'forced audit failure'); END;");
        }

        public async ValueTask DisposeAsync()
        {
            await _services.DisposeAsync();
            SqliteConnection.ClearAllPools();
            foreach (var suffix in new[] { "", "-shm", "-wal" })
            {
                var path = _dbPath + suffix;
                if (File.Exists(path)) File.Delete(path);
            }
        }
    }
}

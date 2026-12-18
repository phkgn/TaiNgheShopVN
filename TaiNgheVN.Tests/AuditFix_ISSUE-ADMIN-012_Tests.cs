using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Web.Areas.Admin.Controllers;
using TaiNgheVN.Web.Areas.Admin.Models;
using TaiNgheVN.Web.Services;

namespace TaiNgheVN.Tests;

/// <summary>
/// Regression tests for ISSUE-ADMIN-012:
/// UsersController role assignment/update must validate roles, honor every IdentityResult,
/// keep role changes atomic, and serialize last-admin demotions.
/// </summary>
public class AuditFix_ISSUE_ADMIN_012_Tests
{
    private const string ValidPassword = "Test@123";

    private static readonly string[] SeededRoles = { "Admin", "Manager", "Customer" };

    // =========================================================================
    // Create tests
    // =========================================================================

    [Fact]
    public async Task Create_WithUnknownRole_ReturnsValidationError_AndDoesNotPersistUser()
    {
        await using var host = await IdentityTestHost.CreateInMemoryAsync();
        using var scope = host.Services.CreateScope();
        var sp = scope.ServiceProvider;

        var actor = await SeedUserAsync(sp, "actor-admin@test.vn", "Admin");
        var controller = CreateController(sp, actor.Id);

        var model = new CreateUserViewModel
        {
            FullName = "New User",
            Email = "new-user@test.vn",
            Password = ValidPassword,
            ConfirmPassword = ValidPassword,
            Role = "SuperAdmin"
        };

        var result = await controller.Create(model);

        var view = Assert.IsType<ViewResult>(result);
        Assert.Same(model, view.Model);
        Assert.False(controller.ModelState.IsValid);
        Assert.Null(controller.TempData["Success"]);

        using var verifyScope = host.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.False(await verifyDb.Users.AsNoTracking().AnyAsync(u => u.Email == "new-user@test.vn"));
    }

    [Fact]
    public async Task Create_WithValidRole_CreatesUserAndAssignsCanonicalRole()
    {
        await using var host = await IdentityTestHost.CreateInMemoryAsync();
        using var scope = host.Services.CreateScope();
        var sp = scope.ServiceProvider;

        var actor = await SeedUserAsync(sp, "actor-admin@test.vn", "Admin");
        var controller = CreateController(sp, actor.Id);

        var model = new CreateUserViewModel
        {
            FullName = "New Customer",
            Email = "new-customer@test.vn",
            Password = ValidPassword,
            ConfirmPassword = ValidPassword,
            Role = "customer"
        };

        var result = await controller.Create(model);

        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal(nameof(UsersController.Index), redirect.ActionName);
        Assert.NotNull(controller.TempData["Success"]);

        using var verifyScope = host.Services.CreateScope();
        var verifyUm = verifyScope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
        var created = await verifyUm.FindByEmailAsync("new-customer@test.vn");
        Assert.NotNull(created);
        Assert.Equal(new[] { "Customer" }, await verifyUm.GetRolesAsync(created!));
    }

    [Fact]
    public async Task Create_WhenAddToRoleReturnsFailed_RollsBackUser_AndReturnsErrorView()
    {
        await using var host = await IdentityTestHost.CreateInMemoryAsync();
        using var scope = host.Services.CreateScope();
        var sp = scope.ServiceProvider;

        var actor = await SeedUserAsync(sp, "actor-admin@test.vn", "Admin");

        var failableUserManager = CreateFailableUserManager(sp);
        failableUserManager.AddToRoleHandler = (_, _) =>
            Task.FromResult(IdentityResult.Failed(new IdentityError
            {
                Code = "SimulatedFailure",
                Description = "Simulated role assignment failure."
            }));

        var controller = CreateController(sp, actor.Id, failableUserManager);

        var model = new CreateUserViewModel
        {
            FullName = "New User",
            Email = "new-user@test.vn",
            Password = ValidPassword,
            ConfirmPassword = ValidPassword,
            Role = "Customer"
        };

        var result = await controller.Create(model);

        var view = Assert.IsType<ViewResult>(result);
        Assert.Same(model, view.Model);
        Assert.False(controller.ModelState.IsValid);
        Assert.Null(controller.TempData["Success"]);

        using var verifyScope = host.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.False(await verifyDb.Users.AsNoTracking().AnyAsync(u => u.Email == "new-user@test.vn"));
    }

    // =========================================================================
    // EditRole tests
    // =========================================================================

    [Fact]
    public async Task EditRole_WithUnknownSelectedRole_ReturnsValidationError_AndKeepsExistingRolesAndSecurityStamp()
    {
        await using var host = await IdentityTestHost.CreateInMemoryAsync();
        using var scope = host.Services.CreateScope();
        var sp = scope.ServiceProvider;

        var actor = await SeedUserAsync(sp, "actor-admin@test.vn", "Admin");
        var target = await SeedUserAsync(sp, "manager@test.vn", "Manager");
        var stampBefore = target.SecurityStamp;

        var controller = CreateController(sp, actor.Id);

        var model = new EditRoleViewModel
        {
            UserId = target.Id,
            Roles = new List<RoleCheckboxItem>
            {
                new() { RoleName = "Manager", IsSelected = false },
                new() { RoleName = "SuperAdmin", IsSelected = true }
            }
        };

        var result = await controller.EditRole(model);

        var view = Assert.IsType<ViewResult>(result);
        Assert.False(controller.ModelState.IsValid);
        Assert.Null(controller.TempData["Success"]);

        using var verifyScope = host.Services.CreateScope();
        var verifySp = verifyScope.ServiceProvider;
        var verifyUm = verifySp.GetRequiredService<UserManager<AppUser>>();
        var reloaded = await verifyUm.FindByIdAsync(target.Id);
        Assert.NotNull(reloaded);
        Assert.Equal(new[] { "Manager" }, await verifyUm.GetRolesAsync(reloaded!));
        Assert.Equal(stampBefore, reloaded!.SecurityStamp);
    }

    [Fact]
    public async Task EditRole_WithNullRolesModel_ReturnsValidationError_WithoutThrowing()
    {
        await using var host = await IdentityTestHost.CreateInMemoryAsync();
        using var scope = host.Services.CreateScope();
        var sp = scope.ServiceProvider;

        var actor = await SeedUserAsync(sp, "actor-admin@test.vn", "Admin");
        var target = await SeedUserAsync(sp, "manager@test.vn", "Manager");

        var controller = CreateController(sp, actor.Id);
        var model = new EditRoleViewModel
        {
            UserId = target.Id,
            Roles = null!
        };

        var result = await controller.EditRole(model);

        Assert.IsType<ViewResult>(result);
        Assert.False(controller.ModelState.IsValid);
        Assert.Null(controller.TempData["Success"]);

        using var verifyScope = host.Services.CreateScope();
        var verifyUm = verifyScope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
        var reloaded = await verifyUm.FindByIdAsync(target.Id);
        Assert.Equal(new[] { "Manager" }, await verifyUm.GetRolesAsync(reloaded!));
    }

    [Fact]
    public async Task EditRole_WithNoSelectedRole_RejectsWithoutRemovingExistingRoles()
    {
        await using var host = await IdentityTestHost.CreateInMemoryAsync();
        using var scope = host.Services.CreateScope();
        var sp = scope.ServiceProvider;

        var actor = await SeedUserAsync(sp, "actor-admin@test.vn", "Admin");
        var target = await SeedUserAsync(sp, "manager@test.vn", "Manager");

        var controller = CreateController(sp, actor.Id);
        var model = new EditRoleViewModel
        {
            UserId = target.Id,
            Roles = new List<RoleCheckboxItem>
            {
                new() { RoleName = "Manager", IsSelected = false },
                new() { RoleName = "Customer", IsSelected = false }
            }
        };

        var result = await controller.EditRole(model);

        Assert.IsType<ViewResult>(result);
        Assert.False(controller.ModelState.IsValid);
        Assert.Null(controller.TempData["Success"]);

        using var verifyScope = host.Services.CreateScope();
        var verifyUm = verifyScope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
        var reloaded = await verifyUm.FindByIdAsync(target.Id);
        Assert.Equal(new[] { "Manager" }, await verifyUm.GetRolesAsync(reloaded!));
    }

    [Fact]
    public async Task EditRole_WithValidRoleChange_UpdatesRolesAndSecurityStamp()
    {
        await using var host = await IdentityTestHost.CreateInMemoryAsync();
        using var scope = host.Services.CreateScope();
        var sp = scope.ServiceProvider;

        var actor = await SeedUserAsync(sp, "actor-admin@test.vn", "Admin");
        var target = await SeedUserAsync(sp, "manager@test.vn", "Manager");
        var stampBefore = target.SecurityStamp;

        var controller = CreateController(sp, actor.Id);
        var model = new EditRoleViewModel
        {
            UserId = target.Id,
            Roles = new List<RoleCheckboxItem>
            {
                new() { RoleName = "Manager", IsSelected = false },
                new() { RoleName = "Customer", IsSelected = true }
            }
        };

        var result = await controller.EditRole(model);

        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal(nameof(UsersController.Index), redirect.ActionName);
        Assert.NotNull(controller.TempData["Success"]);

        using var verifyScope = host.Services.CreateScope();
        var verifyUm = verifyScope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
        var reloaded = await verifyUm.FindByIdAsync(target.Id);
        Assert.NotNull(reloaded);
        Assert.Equal(new[] { "Customer" }, await verifyUm.GetRolesAsync(reloaded!));
        Assert.NotEqual(stampBefore, reloaded!.SecurityStamp);
    }

    [Fact]
    public async Task EditRole_WhenAddToRolesReturnsFailed_RollsBackAndReportsError()
    {
        await using var host = await IdentityTestHost.CreateInMemoryAsync();
        using var scope = host.Services.CreateScope();
        var sp = scope.ServiceProvider;

        var actor = await SeedUserAsync(sp, "actor-admin@test.vn", "Admin");
        var target = await SeedUserAsync(sp, "manager@test.vn", "Manager");
        var stampBefore = target.SecurityStamp;

        var failableUserManager = CreateFailableUserManager(sp);
        failableUserManager.AddToRolesHandler = (_, _) =>
            Task.FromResult(IdentityResult.Failed(new IdentityError
            {
                Code = "SimulatedFailure",
                Description = "Simulated add roles failure."
            }));

        var controller = CreateController(sp, actor.Id, failableUserManager);
        var model = new EditRoleViewModel
        {
            UserId = target.Id,
            Roles = new List<RoleCheckboxItem>
            {
                new() { RoleName = "Manager", IsSelected = false },
                new() { RoleName = "Customer", IsSelected = true }
            }
        };

        var result = await controller.EditRole(model);

        Assert.IsType<ViewResult>(result);
        Assert.False(controller.ModelState.IsValid);
        Assert.Null(controller.TempData["Success"]);

        using var verifyScope = host.Services.CreateScope();
        var verifyUm = verifyScope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
        var reloaded = await verifyUm.FindByIdAsync(target.Id);
        Assert.Equal(new[] { "Manager" }, await verifyUm.GetRolesAsync(reloaded!));
        Assert.Equal(stampBefore, reloaded!.SecurityStamp);
    }

    [Fact]
    public async Task EditRole_WhenRemoveFromRolesReturnsFailed_RollsBackAddedRolesAndReportsError()
    {
        await using var host = await IdentityTestHost.CreateInMemoryAsync();
        using var scope = host.Services.CreateScope();
        var sp = scope.ServiceProvider;

        var actor = await SeedUserAsync(sp, "actor-admin@test.vn", "Admin");
        var target = await SeedUserAsync(sp, "manager@test.vn", "Manager");
        var stampBefore = target.SecurityStamp;

        var failableUserManager = CreateFailableUserManager(sp);
        failableUserManager.RemoveFromRolesHandler = (_, _) =>
            Task.FromResult(IdentityResult.Failed(new IdentityError
            {
                Code = "SimulatedFailure",
                Description = "Simulated remove roles failure."
            }));

        var controller = CreateController(sp, actor.Id, failableUserManager);
        var model = new EditRoleViewModel
        {
            UserId = target.Id,
            Roles = new List<RoleCheckboxItem>
            {
                new() { RoleName = "Manager", IsSelected = false },
                new() { RoleName = "Customer", IsSelected = true }
            }
        };

        var result = await controller.EditRole(model);

        Assert.IsType<ViewResult>(result);
        Assert.False(controller.ModelState.IsValid);
        Assert.Null(controller.TempData["Success"]);

        using var verifyScope = host.Services.CreateScope();
        var verifyUm = verifyScope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
        var reloaded = await verifyUm.FindByIdAsync(target.Id);
        Assert.Equal(new[] { "Manager" }, await verifyUm.GetRolesAsync(reloaded!));
        Assert.Equal(stampBefore, reloaded!.SecurityStamp);
    }

    [Fact]
    public async Task EditRole_WhenUpdateSecurityStampReturnsFailed_RollsBackRolesAndReportsError()
    {
        await using var host = await IdentityTestHost.CreateInMemoryAsync();
        using var scope = host.Services.CreateScope();
        var sp = scope.ServiceProvider;

        var actor = await SeedUserAsync(sp, "actor-admin@test.vn", "Admin");
        var target = await SeedUserAsync(sp, "manager@test.vn", "Manager");
        var stampBefore = target.SecurityStamp;

        var failableUserManager = CreateFailableUserManager(sp);
        failableUserManager.UpdateSecurityStampHandler = _ =>
            Task.FromResult(IdentityResult.Failed(new IdentityError
            {
                Code = "SimulatedFailure",
                Description = "Simulated security stamp failure."
            }));

        var controller = CreateController(sp, actor.Id, failableUserManager);
        var model = new EditRoleViewModel
        {
            UserId = target.Id,
            Roles = new List<RoleCheckboxItem>
            {
                new() { RoleName = "Manager", IsSelected = false },
                new() { RoleName = "Customer", IsSelected = true }
            }
        };

        var result = await controller.EditRole(model);

        Assert.IsType<ViewResult>(result);
        Assert.False(controller.ModelState.IsValid);
        Assert.Null(controller.TempData["Success"]);

        using var verifyScope = host.Services.CreateScope();
        var verifyUm = verifyScope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
        var reloaded = await verifyUm.FindByIdAsync(target.Id);
        Assert.Equal(new[] { "Manager" }, await verifyUm.GetRolesAsync(reloaded!));
        Assert.Equal(stampBefore, reloaded!.SecurityStamp);
    }

    [Fact]
    public async Task EditRole_ConcurrentDemotionOfTwoAdmins_NeverLeavesZeroAdmins()
    {
        await using var host = await IdentityTestHost.CreateFileBackedAsync();

        string adminAId;
        string adminBId;
        using (var seedScope = host.Services.CreateScope())
        {
            var adminA = await SeedUserAsync(seedScope.ServiceProvider, "admin-a@test.vn", "Admin");
            var adminB = await SeedUserAsync(seedScope.ServiceProvider, "admin-b@test.vn", "Admin");
            adminAId = adminA.Id;
            adminBId = adminB.Id;
        }

        var secondCheckArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var arrivals = 0;

        async Task<IActionResult> DemoteAsync(string actorId, string targetUserId)
        {
            using var scope = host.Services.CreateScope();
            var sp = scope.ServiceProvider;
            var userManager = CreateFailableUserManager(sp);
            userManager.AfterGetUsersInRole = async (_, admins) =>
            {
                var arrival = Interlocked.Increment(ref arrivals);
                if (arrival == 1)
                {
                    // Let the second request read the admin list too (reproducing the
                    // check-then-act race). Bounded so a serialized implementation
                    // that blocks the second request cannot deadlock.
                    await Task.WhenAny(secondCheckArrived.Task, Task.Delay(TimeSpan.FromSeconds(2)));
                }
                else
                {
                    secondCheckArrived.TrySetResult();
                }
                return admins;
            };

            var controller = CreateController(sp, actorId, userManager);
            var model = new EditRoleViewModel
            {
                UserId = targetUserId,
                Roles = new List<RoleCheckboxItem>
                {
                    new() { RoleName = "Admin", IsSelected = false },
                    new() { RoleName = "Customer", IsSelected = true }
                }
            };
            return await controller.EditRole(model);
        }

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var taskA = Task.Run(async () =>
        {
            await gate.Task;
            return await DemoteAsync(adminAId, adminBId);
        });
        var taskB = Task.Run(async () =>
        {
            await gate.Task;
            return await DemoteAsync(adminBId, adminAId);
        });

        gate.SetResult();
        await Task.WhenAll(taskA, taskB);

        using var verifyScope = host.Services.CreateScope();
        var verifySp = verifyScope.ServiceProvider;
        var verifyUm = verifySp.GetRequiredService<UserManager<AppUser>>();
        var admins = await verifyUm.GetUsersInRoleAsync("Admin");

        Assert.True(admins.Count >= 1,
            "At least one Admin must remain after concurrent demotion requests (found " + admins.Count + ").");
        Assert.Contains(admins, a => a.Id == adminAId || a.Id == adminBId);
    }

    // =========================================================================
    // Helpers
    // =========================================================================

    private static async Task<AppUser> SeedUserAsync(IServiceProvider sp, string email, string role, string fullName = "Test User")
    {
        var userManager = sp.GetRequiredService<UserManager<AppUser>>();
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

    private static UsersController CreateController(IServiceProvider sp, string actorId, UserManager<AppUser>? userManager = null)
    {
        var db = sp.GetRequiredService<AppDbContext>();
        var roleManager = sp.GetRequiredService<RoleManager<IdentityRole>>();
        userManager ??= sp.GetRequiredService<UserManager<AppUser>>();

        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.NameIdentifier, actorId),
                new Claim(ClaimTypes.Name, "actor-admin@test.vn"),
                new Claim(ClaimTypes.Role, "Admin")
            }, "TestAuth"))
        };

        var controller = new UsersController(userManager, roleManager, db,
            new AuditLogger(db, new HttpContextAccessor { HttpContext = http }))
        {
            ControllerContext = new ControllerContext { HttpContext = http }
        };
        controller.TempData = new TempDataDictionary(http, new DummyTempDataProvider());
        return controller;
    }

    private static FailableUserManager CreateFailableUserManager(IServiceProvider sp)
    {
        return new FailableUserManager(
            sp.GetRequiredService<IUserStore<AppUser>>(),
            sp.GetRequiredService<IOptions<IdentityOptions>>(),
            sp.GetRequiredService<IPasswordHasher<AppUser>>(),
            sp.GetServices<IUserValidator<AppUser>>(),
            sp.GetServices<IPasswordValidator<AppUser>>(),
            sp.GetRequiredService<ILookupNormalizer>(),
            sp.GetRequiredService<IdentityErrorDescriber>(),
            sp,
            sp.GetRequiredService<ILogger<UserManager<AppUser>>>());
    }

    private sealed class FailableUserManager : UserManager<AppUser>
    {
        public Func<AppUser, string, Task<IdentityResult>>? AddToRoleHandler { get; set; }
        public Func<AppUser, IEnumerable<string>, Task<IdentityResult>>? AddToRolesHandler { get; set; }
        public Func<AppUser, IEnumerable<string>, Task<IdentityResult>>? RemoveFromRolesHandler { get; set; }
        public Func<AppUser, Task<IdentityResult>>? UpdateSecurityStampHandler { get; set; }
        public Func<string, IList<AppUser>, Task<IList<AppUser>>>? AfterGetUsersInRole { get; set; }

        public FailableUserManager(
            IUserStore<AppUser> store,
            IOptions<IdentityOptions> optionsAccessor,
            IPasswordHasher<AppUser> passwordHasher,
            IEnumerable<IUserValidator<AppUser>> userValidators,
            IEnumerable<IPasswordValidator<AppUser>> passwordValidators,
            ILookupNormalizer keyNormalizer,
            IdentityErrorDescriber errors,
            IServiceProvider services,
            ILogger<UserManager<AppUser>> logger)
            : base(store, optionsAccessor, passwordHasher, userValidators, passwordValidators, keyNormalizer, errors, services, logger)
        {
        }

        public override Task<IdentityResult> AddToRoleAsync(AppUser user, string role)
            => AddToRoleHandler is not null ? AddToRoleHandler(user, role) : base.AddToRoleAsync(user, role);

        public override Task<IdentityResult> AddToRolesAsync(AppUser user, IEnumerable<string> roles)
            => AddToRolesHandler is not null ? AddToRolesHandler(user, roles) : base.AddToRolesAsync(user, roles);

        public override Task<IdentityResult> RemoveFromRolesAsync(AppUser user, IEnumerable<string> roles)
            => RemoveFromRolesHandler is not null ? RemoveFromRolesHandler(user, roles) : base.RemoveFromRolesAsync(user, roles);

        public override Task<IdentityResult> UpdateSecurityStampAsync(AppUser user)
            => UpdateSecurityStampHandler is not null ? UpdateSecurityStampHandler(user) : base.UpdateSecurityStampAsync(user);

        public override async Task<IList<AppUser>> GetUsersInRoleAsync(string roleName)
        {
            var result = await base.GetUsersInRoleAsync(roleName);
            if (AfterGetUsersInRole is not null)
                result = await AfterGetUsersInRole(roleName, result);
            return result;
        }
    }

    private sealed class DummyTempDataProvider : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }

    private sealed class IdentityTestHost : IAsyncDisposable
    {
        private readonly SqliteConnection? _anchorConnection;
        private readonly string? _dbPath;
        public ServiceProvider Services { get; }

        private IdentityTestHost(ServiceProvider services, SqliteConnection? anchorConnection, string? dbPath)
        {
            Services = services;
            _anchorConnection = anchorConnection;
            _dbPath = dbPath;
        }

        public static async Task<IdentityTestHost> CreateInMemoryAsync()
        {
            var connection = new SqliteConnection("DataSource=:memory:");
            await connection.OpenAsync();
            var provider = BuildServices(o => o.UseSqlite(connection));
            await InitializeAsync(provider);
            return new IdentityTestHost(provider, connection, null);
        }

        public static async Task<IdentityTestHost> CreateFileBackedAsync()
        {
            var dbPath = Path.Combine(Path.GetTempPath(), $"tainghevn-admin012-{Guid.NewGuid():N}.db");
            var connectionString = new SqliteConnectionStringBuilder { DataSource = dbPath }.ToString();
            var provider = BuildServices(o => o.UseSqlite(connectionString));
            await InitializeAsync(provider);
            return new IdentityTestHost(provider, null, dbPath);
        }

        private static ServiceProvider BuildServices(Action<DbContextOptionsBuilder> configureDb)
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddDbContext<AppDbContext>(configureDb);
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
            return services.BuildServiceProvider();
        }

        private static async Task InitializeAsync(ServiceProvider provider)
        {
            using var scope = provider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.Database.MigrateAsync();
            var roleManager = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole>>();
            foreach (var roleName in SeededRoles)
            {
                if (!await roleManager.RoleExistsAsync(roleName))
                {
                    var create = await roleManager.CreateAsync(new IdentityRole(roleName));
                    Assert.True(create.Succeeded, string.Join("; ", create.Errors.Select(e => e.Description)));
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            await Services.DisposeAsync();
            if (_anchorConnection is not null)
                await _anchorConnection.DisposeAsync();
            if (_dbPath is not null)
            {
                SqliteConnection.ClearAllPools();
                foreach (var suffix in new[] { "", "-shm", "-wal" })
                {
                    var path = _dbPath + suffix;
                    if (File.Exists(path))
                        File.Delete(path);
                }
            }
        }
    }
}

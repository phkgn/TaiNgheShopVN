using System.Collections;
using System.Reflection;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Infrastructure.Repositories;
using TaiNgheVN.Web.Areas.Admin.Controllers;
using TaiNgheVN.Web.Controllers.Api;
using TaiNgheVN.Web.Services;

namespace TaiNgheVN.Tests;

public class AuditFix_Wave5_ApiUsers_Tests
{
    private const string ValidPassword = "Test@123";

    [Fact]
    public async Task ProductsApi_Details_Returns404_ForInactiveProduct()
    {
        await using var host = await TestHost.CreateAsync();
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var hidden = new Product
        {
            Name = "Hidden Product",
            Price = 1_000_000,
            Stock = 10,
            IsActive = false
        };
        db.Products.Add(hidden);
        await db.SaveChangesAsync();

        var api = CreateProductsApi(scope.ServiceProvider, db);
        var result = await api.Details(hidden.Id);

        var notFound = Assert.IsType<NotFoundObjectResult>(result);
        var message = GetProperty(notFound.Value!, "message") as string;
        Assert.Equal("Không tìm thấy sản phẩm.", message);
    }

    [Fact]
    public async Task ProductsApi_Details_ExcludesInactiveVariants_AndUsesActiveStock()
    {
        await using var host = await TestHost.CreateAsync();
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var product = new Product
        {
            Name = "Active Product",
            Price = 1_000_000,
            Stock = 999,
            IsActive = true
        };
        product.Variants.Add(new ProductVariant
        {
            Color = "Đen",
            OptionName = "Mặc định",
            PriceType = "fixed",
            Price = 1_000_000,
            Stock = 5,
            SKU = "WAVE5-ACTIVE",
            IsActive = true
        });
        product.Variants.Add(new ProductVariant
        {
            Color = "Trắng",
            OptionName = "Mặc định",
            PriceType = "fixed",
            Price = 1_000_000,
            Stock = 100,
            SKU = "WAVE5-INACTIVE",
            IsActive = false
        });
        db.Products.Add(product);
        await db.SaveChangesAsync();

        var api = CreateProductsApi(scope.ServiceProvider, db);
        var result = await api.Details(product.Id);

        var ok = Assert.IsType<OkObjectResult>(result);
        Assert.Equal(5, (int)GetProperty(ok.Value!, "Stock")!);

        var variants = Assert.IsAssignableFrom<IEnumerable>(GetProperty(ok.Value!, "variants"))
            .Cast<object>().ToList();
        var variant = Assert.Single(variants);
        Assert.Equal(5, (int)GetProperty(variant, "Stock")!);
        Assert.Equal("WAVE5-ACTIVE", GetProperty(variant, "SKU"));
    }

    [Fact]
    public async Task ProductsApi_List_ExcludesInactiveProduct_AndUsesActiveVariantStock()
    {
        await using var host = await TestHost.CreateAsync();
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var hidden = new Product
        {
            Name = "Hidden Product",
            Price = 1_000_000,
            Stock = 10,
            IsActive = false
        };
        var active = new Product
        {
            Name = "Active Product",
            Price = 1_000_000,
            Stock = 999,
            IsActive = true
        };
        active.Variants.Add(new ProductVariant
        {
            Color = "Đen",
            OptionName = "Mặc định",
            PriceType = "fixed",
            Price = 1_000_000,
            Stock = 5,
            SKU = "WAVE5-LIST-ACTIVE",
            IsActive = true
        });
        active.Variants.Add(new ProductVariant
        {
            Color = "Trắng",
            OptionName = "Mặc định",
            PriceType = "fixed",
            Price = 1_000_000,
            Stock = 100,
            SKU = "WAVE5-LIST-INACTIVE",
            IsActive = false
        });
        db.Products.AddRange(hidden, active);
        await db.SaveChangesAsync();

        var api = CreateProductsApi(scope.ServiceProvider, db);
        var result = await api.List(null, null, null, null, null, null, 1, 50);

        var ok = Assert.IsType<OkObjectResult>(result);
        var items = Assert.IsAssignableFrom<IEnumerable>(GetProperty(ok.Value!, "items"))
            .Cast<object>().ToList();
        var item = Assert.Single(items);
        Assert.Equal(active.Id, (int)GetProperty(item, "Id")!);
        Assert.Equal(5, (int)GetProperty(item, "Stock")!);
    }

    [Fact]
    public async Task AdminUsers_Delete_WithReturnRequest_RedirectsWithError_AndKeepsUser()
    {
        await using var host = await TestHost.CreateAsync(seedRoles: true);
        var actor = await host.SeedUserAsync("actor-rma@test.vn", "Admin");
        var target = await host.SeedUserAsync("target-rma@test.vn", "Customer");

        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var order = new Order
            {
                UserId = target.Id,
                Total = 1_000_000,
                DiscountedTotal = 1_000_000,
                ShippingName = "Target User",
                ShippingAddress = "123 Test Street",
                ShippingPhone = "0901234567",
                OrderDate = DateTime.UtcNow
            };
            db.Orders.Add(order);
            await db.SaveChangesAsync();
            db.ReturnRequests.Add(new ReturnRequest
            {
                OrderId = order.Id,
                UserId = target.Id,
                Reason = "Sản phẩm bị lỗi.",
                Status = ReturnStatus.Pending
            });
            await db.SaveChangesAsync();

            var controller = CreateUsersController(scope.ServiceProvider, actor.Id);
            var result = await controller.Delete(target.Id);

            var redirect = Assert.IsType<RedirectToActionResult>(result);
            Assert.Equal(nameof(UsersController.Index), redirect.ActionName);
            Assert.False(string.IsNullOrWhiteSpace(controller.TempData["Error"] as string));
        }

        using var verifyScope = host.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.True(await verifyDb.Users.AsNoTracking().AnyAsync(u => u.Id == target.Id));
    }

    [Fact]
    public async Task AdminUsers_Delete_WithPointTransaction_RedirectsWithError_AndKeepsUser()
    {
        await using var host = await TestHost.CreateAsync(seedRoles: true);
        var actor = await host.SeedUserAsync("actor-points@test.vn", "Admin");
        var target = await host.SeedUserAsync("target-points@test.vn", "Customer");

        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.PointTransactions.Add(new PointTransaction
            {
                UserId = target.Id,
                Type = PointTransactionType.Earned,
                Reference = $"Wave5Test:{target.Id}",
                RequestedPoints = 10,
                PointsDelta = 10,
                BalanceAfter = 10,
                DebtAfter = 0
            });
            await db.SaveChangesAsync();

            var controller = CreateUsersController(scope.ServiceProvider, actor.Id);
            var result = await controller.Delete(target.Id);

            var redirect = Assert.IsType<RedirectToActionResult>(result);
            Assert.Equal(nameof(UsersController.Index), redirect.ActionName);
            Assert.False(string.IsNullOrWhiteSpace(controller.TempData["Error"] as string));
        }

        using var verifyScope = host.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.True(await verifyDb.Users.AsNoTracking().AnyAsync(u => u.Id == target.Id));
    }

    [Fact]
    public async Task AdminUsers_Delete_WhenDeleteThrowsDbUpdateException_RedirectsWithError_AndKeepsUser()
    {
        await using var host = await TestHost.CreateAsync(seedRoles: true);
        var actor = await host.SeedUserAsync("actor-fk@test.vn", "Admin");
        var target = await host.SeedUserAsync("target-fk@test.vn", "Customer");

        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.Database.ExecuteSqlRawAsync(
                "CREATE TRIGGER wave5_block_user_delete BEFORE DELETE ON AspNetUsers " +
                "BEGIN SELECT RAISE(ABORT, 'forced foreign key failure'); END;");

            var controller = CreateUsersController(scope.ServiceProvider, actor.Id);
            var result = await controller.Delete(target.Id);

            var redirect = Assert.IsType<RedirectToActionResult>(result);
            Assert.Equal(nameof(UsersController.Index), redirect.ActionName);
            Assert.False(string.IsNullOrWhiteSpace(controller.TempData["Error"] as string));
        }

        using var verifyScope = host.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.True(await verifyDb.Users.AsNoTracking().AnyAsync(u => u.Id == target.Id));
    }

    private static ProductsApiController CreateProductsApi(IServiceProvider sp, AppDbContext db)
    {
        var suggest = new ProductSuggestionService(db, sp.GetRequiredService<IMemoryCache>());
        return new ProductsApiController(new ProductRepository(db), db, suggest);
    }

    private static UsersController CreateUsersController(IServiceProvider sp, string actorId)
    {
        var db = sp.GetRequiredService<AppDbContext>();
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.NameIdentifier, actorId),
                new Claim(ClaimTypes.Name, "actor-admin@test.vn"),
                new Claim(ClaimTypes.Role, "Admin")
            }, "TestAuth"))
        };

        var controller = new UsersController(
            sp.GetRequiredService<UserManager<AppUser>>(),
            sp.GetRequiredService<RoleManager<IdentityRole>>(),
            db,
            new AuditLogger(db, new HttpContextAccessor { HttpContext = http }))
        {
            ControllerContext = new ControllerContext { HttpContext = http }
        };
        controller.TempData = new TempDataDictionary(http, new DummyTempDataProvider());
        return controller;
    }

    private static object? GetProperty(object value, string name)
    {
        var prop = value.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
        Assert.NotNull(prop);
        return prop!.GetValue(value);
    }

    private sealed class DummyTempDataProvider : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }

    private sealed class TestHost : IAsyncDisposable
    {
        private readonly ServiceProvider _services;
        private readonly string _dbPath;

        public IServiceProvider Services => _services;

        private TestHost(ServiceProvider services, string dbPath)
        {
            _services = services;
            _dbPath = dbPath;
        }

        public static async Task<TestHost> CreateAsync(bool seedRoles = false)
        {
            var dbPath = Path.Combine(Path.GetTempPath(), $"tainghevn-wave5-{Guid.NewGuid():N}.db");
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
            services.AddMemoryCache();
            services.AddScoped<AuditLogger>();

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

            return new TestHost(provider, dbPath);
        }

        public async Task<AppUser> SeedUserAsync(string email, string role)
        {
            using var scope = _services.CreateScope();
            var userManager = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
            var user = new AppUser
            {
                UserName = email,
                Email = email,
                FullName = "Test User",
                EmailConfirmed = true
            };
            var create = await userManager.CreateAsync(user, ValidPassword);
            Assert.True(create.Succeeded, string.Join("; ", create.Errors.Select(e => e.Description)));
            var addRole = await userManager.AddToRoleAsync(user, role);
            Assert.True(addRole.Succeeded, string.Join("; ", addRole.Errors.Select(e => e.Description)));
            return user;
        }

        public async ValueTask DisposeAsync()
        {
            await _services.DisposeAsync();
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

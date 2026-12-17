using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Core.Interfaces;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Infrastructure.Repositories;
using TaiNgheVN.Web.Controllers;
using TaiNgheVN.Web.Controllers.Api;
using TaiNgheVN.Web.Services;
using LegacyOrdersController = TaiNgheVN.Web.Controllers.OrdersController;

namespace TaiNgheVN.Tests;

/// <summary>
/// Regression tests for ISSUE-DB-009 (canonical) / ISSUE-ORDER-006 (alias):
/// - OrderRepository.GetAllAsync used to be declared with `new` while Repository&lt;T&gt;.GetAllAsync
///   was non-virtual, so calls through IOrderRepository dispatched to the base method and lost
///   OrderItems/Product Include and ordering.
/// - The legacy non-area /Orders controller/view exposed the broken list and a redirect that sent
///   Admin/Manager to the owner-only Account/OrderDetails action (404); Views/Orders/Details.cshtml
///   was dead code with a drifted manual discount formula.
/// API and Account owner-scoped order flows must remain intact.
/// </summary>
public class AuditFix_ISSUE_DB_009_Tests
{
    // ---------------------------------------------------------------------
    // Test infrastructure (real SQLite + real EF migrations, no shortcuts)
    // ---------------------------------------------------------------------

    private sealed class NullEmailSender : IEmailSender
    {
        public Task SendEmailAsync(string toEmail, string subject, string htmlBody) => Task.CompletedTask;
    }

    private sealed class TestEnv : IDisposable
    {
        public required SqliteConnection Connection { get; init; }
        public required ServiceProvider RootServices { get; init; }
        public required IServiceScope Scope { get; init; }
        public required AppDbContext Db { get; init; }
        public required IServiceProvider Services { get; init; }

        public void Dispose()
        {
            Scope.Dispose();
            RootServices.Dispose();
            Connection.Dispose();
        }
    }

    private static async Task<TestEnv> CreateEnvAsync()
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<AppDbContext>(o => o.UseSqlite(connection));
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

        var root = services.BuildServiceProvider();
        var scope = root.CreateScope();
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<AppDbContext>();

        // Real migrations are the schema source of truth (DB-011 guard contract).
        await db.Database.MigrateAsync();

        return new TestEnv
        {
            Connection = connection,
            RootServices = root,
            Scope = scope,
            Db = db,
            Services = sp
        };
    }

    private static async Task<AppUser> CreateUserAsync(TestEnv env, string email, string fullName = "DB009 User")
    {
        var user = new AppUser
        {
            Id = Guid.NewGuid().ToString("N"),
            UserName = email,
            NormalizedUserName = email.ToUpperInvariant(),
            Email = email,
            NormalizedEmail = email.ToUpperInvariant(),
            EmailConfirmed = true,
            FullName = fullName,
            SecurityStamp = Guid.NewGuid().ToString("N"),
            ConcurrencyStamp = Guid.NewGuid().ToString("N")
        };
        env.Db.Users.Add(user);
        await env.Db.SaveChangesAsync();
        return user;
    }

    private static DefaultHttpContext CreateHttp(AppUser? user, params string[] roles)
    {
        var claims = new List<Claim>();
        if (user is not null)
        {
            claims.Add(new Claim(ClaimTypes.NameIdentifier, user.Id));
            claims.Add(new Claim(ClaimTypes.Name, user.Email ?? user.UserName ?? "tester"));
        }
        claims.AddRange(roles.Select(r => new Claim(ClaimTypes.Role, r)));
        return new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(claims, "TestAuth"))
        };
    }

    private static async Task<Product> AddProductAsync(TestEnv env, string name, long price = 2_000_000)
    {
        var product = new Product { Name = name, Price = price, Stock = 20 };
        env.Db.Products.Add(product);
        await env.Db.SaveChangesAsync();
        return product;
    }

    private static async Task<Order> AddOrderAsync(
        TestEnv env,
        AppUser? user,
        int productId,
        DateTime orderDateUtc,
        long total,
        int quantity = 1)
    {
        var order = new Order
        {
            UserId = user?.Id,
            OrderDate = orderDateUtc,
            Total = total,
            DiscountedTotal = total,
            ShippingName = user?.FullName ?? "Guest Buyer",
            ShippingAddress = "1 Test Street",
            ShippingPhone = "0901234567",
            Status = OrderStatus.Pending,
            PaymentMethod = PaymentMethod.COD
        };
        order.OrderItems.Add(new OrderItem
        {
            ProductId = productId,
            Quantity = quantity,
            UnitPrice = total / Math.Max(quantity, 1)
        });
        env.Db.Orders.Add(order);
        await env.Db.SaveChangesAsync();
        return order;
    }

    private static AccountController BuildAccountController(TestEnv env, AppUser user)
    {
        var http = CreateHttp(user);
        var accessor = new HttpContextAccessor { HttpContext = http };
        return new AccountController(
            env.Services.GetRequiredService<UserManager<AppUser>>(),
            env.Services.GetRequiredService<SignInManager<AppUser>>(),
            env.Db,
            new DbCartService(accessor, env.Db),
            new StockService(env.Db),
            new NullEmailSender(),
            new ConfigurationBuilder().Build(),
            NullLogger<AccountController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = http }
        };
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "TaiNgheVN.sln")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate repository root (TaiNgheVN.sln) above " + AppContext.BaseDirectory);
    }

    // ---------------------------------------------------------------------
    // 1. Repository contract: real override (dispatch through interface works)
    // ---------------------------------------------------------------------

    [Fact]
    public void OrderRepository_GetAllAsync_OverridesVirtualBase_InsteadOfHidingWithNew()
    {
        var baseMethod = typeof(Repository<Order>).GetMethod(
            nameof(Repository<Order>.GetAllAsync), Type.EmptyTypes);
        Assert.NotNull(baseMethod);
        Assert.True(baseMethod!.IsVirtual,
            "Repository<T>.GetAllAsync must be virtual so derived repositories can override it.");

        var derivedMethod = typeof(OrderRepository).GetMethod(
            nameof(OrderRepository.GetAllAsync), Type.EmptyTypes);
        Assert.NotNull(derivedMethod);
        Assert.Equal(baseMethod, derivedMethod!.GetBaseDefinition());
    }

    [Fact]
    public async Task OrderRepository_GetAllAsync_ViaInterface_LoadsItemsAndProduct_SortsNewestFirst_WithIdTieBreaker()
    {
        using var env = await CreateEnvAsync();
        var product = await AddProductAsync(env, "DB009 Sorted Headphone");

        var older = await AddOrderAsync(env, null, product.Id, new DateTime(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc), 100_000);
        var newest = await AddOrderAsync(env, null, product.Id, new DateTime(2026, 1, 3, 10, 0, 0, DateTimeKind.Utc), 200_000);
        var middle = await AddOrderAsync(env, null, product.Id, new DateTime(2026, 1, 2, 10, 0, 0, DateTimeKind.Utc), 300_000);
        var tieFirst = await AddOrderAsync(env, null, product.Id, new DateTime(2026, 1, 4, 10, 0, 0, DateTimeKind.Utc), 400_000);
        var tieSecond = await AddOrderAsync(env, null, product.Id, new DateTime(2026, 1, 4, 10, 0, 0, DateTimeKind.Utc), 500_000);

        env.Db.ChangeTracker.Clear();

        // Call through the interface exactly like the legacy controller does.
        IOrderRepository repo = new OrderRepository(env.Db);
        var orders = (await repo.GetAllAsync()).ToList();

        var expectedIds = new[] { tieSecond.Id, tieFirst.Id, newest.Id, middle.Id, older.Id };
        Assert.Equal(expectedIds, orders.Select(o => o.Id).ToArray());

        Assert.All(orders, o =>
        {
            Assert.Single(o.OrderItems);
            Assert.NotNull(o.OrderItems.Single().Product);
            Assert.Equal("DB009 Sorted Headphone", o.OrderItems.Single().Product!.Name);
        });
    }

    // ---------------------------------------------------------------------
    // 2. Legacy /Orders controller consumes the real repository contract
    // ---------------------------------------------------------------------

    [Fact]
    public async Task LegacyOrdersController_Index_ReturnsOrdersWithItems_AndNewestFirst()
    {
        using var env = await CreateEnvAsync();
        var product = await AddProductAsync(env, "DB009 Legacy Index Headphone");
        var older = await AddOrderAsync(env, null, product.Id, new DateTime(2026, 2, 1, 8, 0, 0, DateTimeKind.Utc), 100_000);
        var newer = await AddOrderAsync(env, null, product.Id, new DateTime(2026, 2, 5, 8, 0, 0, DateTimeKind.Utc), 250_000);
        env.Db.ChangeTracker.Clear();

        var controller = new LegacyOrdersController(new OrderRepository(env.Db));
        var result = await controller.Index();

        var view = Assert.IsType<ViewResult>(result);
        var orders = Assert.IsAssignableFrom<IEnumerable<Order>>(view.Model).ToList();
        Assert.Equal(new[] { newer.Id, older.Id }, orders.Select(o => o.Id).ToArray());
        Assert.All(orders, o =>
        {
            Assert.Single(o.OrderItems);
            Assert.Equal("DB009 Legacy Index Headphone", o.OrderItems.Single().Product.Name);
        });
    }

    [Theory]
    [InlineData("Admin")]
    [InlineData("Manager")]
    public async Task LegacyOrdersController_Details_RedirectsStaff_ToAdminOrderDetails(string role)
    {
        using var env = await CreateEnvAsync();
        var controller = new LegacyOrdersController(new OrderRepository(env.Db))
        {
            ControllerContext = new ControllerContext { HttpContext = CreateHttp(null, role) }
        };

        var result = controller.Details(42);

        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal("Details", redirect.ActionName);
        Assert.Equal("Orders", redirect.ControllerName);
        Assert.NotNull(redirect.RouteValues);
        Assert.Equal("Admin", redirect.RouteValues!["area"]);
        Assert.Equal(42, redirect.RouteValues["id"]);
    }

    [Fact]
    public async Task LegacyOrdersController_Details_StillRedirectsCustomer_ToAccountOrderDetails()
    {
        using var env = await CreateEnvAsync();
        var customer = await CreateUserAsync(env, "customer-db009@test.local");
        var controller = new LegacyOrdersController(new OrderRepository(env.Db))
        {
            ControllerContext = new ControllerContext { HttpContext = CreateHttp(customer, "Customer") }
        };

        var result = controller.Details(42);

        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal("OrderDetails", redirect.ActionName);
        Assert.Equal("Account", redirect.ControllerName);
        Assert.NotNull(redirect.RouteValues);
        Assert.Equal(42, redirect.RouteValues!["id"]);
        Assert.False(redirect.RouteValues.TryGetValue("area", out var area) && Equals(area, "Admin"));
    }

    [Fact]
    public void LegacyOrdersController_KeepsSecurityGuards_StaffIndexAndProtectedDetails()
    {
        var type = typeof(LegacyOrdersController);
        Assert.NotNull(type.GetCustomAttribute<AuthorizeAttribute>());

        var indexAuth = type.GetMethod(nameof(LegacyOrdersController.Index))!
            .GetCustomAttribute<AuthorizeAttribute>();
        Assert.NotNull(indexAuth);
        Assert.Equal("Admin,Manager", indexAuth!.Roles);

        var detailsMethod = type.GetMethod(nameof(LegacyOrdersController.Details))!;
        Assert.Null(detailsMethod.GetCustomAttribute<AllowAnonymousAttribute>());

        // Stealth routing contract from SecurityGuards: listing is staff-only, Details is not hidden.
        Assert.True(SecurityGuards.ShouldStealthHideAs404(new PathString("/Orders"), null));
        Assert.True(SecurityGuards.ShouldStealthHideAs404(new PathString("/Orders/Index"), CreateHttp(null, "Customer").User));
        Assert.False(SecurityGuards.ShouldStealthHideAs404(new PathString("/Orders"), CreateHttp(null, "Admin").User));
        Assert.False(SecurityGuards.ShouldStealthHideAs404(new PathString("/Orders"), CreateHttp(null, "Manager").User));
        Assert.False(SecurityGuards.ShouldStealthHideAs404(new PathString("/Orders/Details/42"), CreateHttp(null, "Customer").User));
    }

    // ---------------------------------------------------------------------
    // 3. Legacy views: final total + dead view removed
    // ---------------------------------------------------------------------

    [Fact]
    public void LegacyOrdersIndexView_UsesDiscountedTotal_NotRawSubtotal()
    {
        var root = FindRepoRoot();
        var indexPath = Path.Combine(root, "TaiNgheVN.Web", "Views", "Orders", "Index.cshtml");
        Assert.True(File.Exists(indexPath), "Legacy /Orders index view must exist.");
        var content = File.ReadAllText(indexPath);

        Assert.Contains("DiscountedTotal", content);
        Assert.DoesNotContain("@order.Total.ToString", content);
    }

    [Fact]
    public void LegacyOrdersDetailsView_DeadFileIsRemoved()
    {
        var root = FindRepoRoot();
        var deadDetailsPath = Path.Combine(root, "TaiNgheVN.Web", "Views", "Orders", "Details.cshtml");
        Assert.False(File.Exists(deadDetailsPath),
            "Views/Orders/Details.cshtml is dead code (legacy Details redirects); it must not keep a drifted manual discount formula.");
    }

    // ---------------------------------------------------------------------
    // 4. API + Account order flows preserved
    // ---------------------------------------------------------------------

    [Fact]
    public async Task OrdersApi_DetailsAndMine_KeepOwnerIsolation_AndReturnItemsFromRepository()
    {
        using var env = await CreateEnvAsync();
        var owner = await CreateUserAsync(env, "owner-api-db009@test.local", "API Owner");
        var other = await CreateUserAsync(env, "other-api-db009@test.local", "API Other");
        var product = await AddProductAsync(env, "DB009 API Headphone", 3_000_000);
        var order = await AddOrderAsync(env, owner, product.Id, new DateTime(2026, 3, 1, 9, 0, 0, DateTimeKind.Utc), 3_000_000);
        env.Db.ChangeTracker.Clear();

        var api = new OrdersApiController(new OrderRepository(env.Db), env.Db)
        {
            ControllerContext = new ControllerContext { HttpContext = CreateHttp(owner) }
        };

        var mine = Assert.IsType<OkObjectResult>(await api.Mine());
        var mineJson = JsonSerializer.Serialize(mine.Value);
        Assert.Contains($"\"Id\":{order.Id}", mineJson);
        Assert.Contains("DB009 API Headphone", mineJson);

        var details = Assert.IsType<OkObjectResult>(await api.Details(order.Id));
        var detailsJson = JsonSerializer.Serialize(details.Value);
        Assert.Contains("DB009 API Headphone", detailsJson);
        Assert.Contains("API Owner", detailsJson);

        api.ControllerContext = new ControllerContext { HttpContext = CreateHttp(other) };
        var hidden = await api.Details(order.Id);
        Assert.IsType<NotFoundObjectResult>(hidden);
    }

    [Fact]
    public async Task AccountOrderDetails_RemainsOwnerOnly_AndLoadsOwnOrderItems()
    {
        using var env = await CreateEnvAsync();
        var owner = await CreateUserAsync(env, "owner-acct-db009@test.local", "Account Owner");
        var other = await CreateUserAsync(env, "other-acct-db009@test.local", "Account Other");
        var product = await AddProductAsync(env, "DB009 Account Headphone", 1_500_000);
        var order = await AddOrderAsync(env, owner, product.Id, DateTime.UtcNow.AddHours(-2), 1_500_000);
        env.Db.ChangeTracker.Clear();

        var ownerController = BuildAccountController(env, owner);
        var ownResult = await ownerController.OrderDetails(order.Id);
        var ownView = Assert.IsType<ViewResult>(ownResult);
        var model = Assert.IsType<Order>(ownView.Model);
        Assert.Equal(order.Id, model.Id);
        Assert.Single(model.OrderItems);
        Assert.Equal("DB009 Account Headphone", model.OrderItems.Single().Product.Name);
        Assert.True(ownerController.ViewData.ContainsKey("ReturnEligibility"));

        var otherController = BuildAccountController(env, other);
        var otherResult = await otherController.OrderDetails(order.Id);
        Assert.IsType<NotFoundResult>(otherResult);
    }
}

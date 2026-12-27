using System.Security.Claims;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Core.Interfaces;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Infrastructure.Repositories;
using TaiNgheVN.Web.Controllers;
using TaiNgheVN.Web.Hubs;
using TaiNgheVN.Web.Models;
using TaiNgheVN.Web.Services;
using AdminOrdersController = TaiNgheVN.Web.Areas.Admin.Controllers.OrdersController;

namespace TaiNgheVN.Tests;

public class ProductionHardeningTests
{
    private static (SqliteConnection Connection, ServiceProvider Services, AppDbContext Db) CreateIdentitySqliteEnv()
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();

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
        var sp = services.BuildServiceProvider();
        var db = sp.GetRequiredService<AppDbContext>();
        db.Database.Migrate();
        BaselineCatalogSeed.Seed(db);
        return (connection, sp, db);
    }

    private sealed class CapturingEmailSender : IEmailSender
    {
        public List<(string To, string Subject, string Body)> Sent { get; } = new();
        public Task SendEmailAsync(string toEmail, string subject, string htmlBody)
        {
            Sent.Add((toEmail, subject, htmlBody));
            return Task.CompletedTask;
        }
    }

    private sealed class DummyTempDataProvider : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }

    private sealed class FakeSession : ISession
    {
        private readonly Dictionary<string, byte[]> _store = new();
        public bool IsAvailable => true;
        public string Id => "test-session";
        public IEnumerable<string> Keys => _store.Keys;
        public void Clear() => _store.Clear();
        public Task CommitAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task LoadAsync(CancellationToken ct = default) => Task.CompletedTask;
        public void Remove(string key) => _store.Remove(key);
        public void Set(string key, byte[] value) => _store[key] = value;
        public bool TryGetValue(string key, out byte[] value) => _store.TryGetValue(key, out value!);
    }

    private sealed class SimpleUrlHelper : IUrlHelper
    {
        public ActionContext ActionContext { get; }
        public SimpleUrlHelper(ActionContext ctx) => ActionContext = ctx;
        public string? Action(UrlActionContext actionContext)
        {
            var qs = actionContext.Values is null
                ? ""
                : "?" + string.Join("&", actionContext.Values.GetType().GetProperties()
                    .Select(p => $"{p.Name}={Uri.EscapeDataString(p.GetValue(actionContext.Values)?.ToString() ?? "")}"));
            return $"/{actionContext.Controller ?? "Account"}/{actionContext.Action}{qs}";
        }
        public string Content(string? contentPath) => contentPath ?? "";
        public bool IsLocalUrl(string? url) => !string.IsNullOrEmpty(url) && url.StartsWith('/');
        public string? Link(string? routeName, object? values) => "/";
        public string? RouteUrl(UrlRouteContext routeContext) => "/";
    }

    private static ClaimsPrincipal MakePrincipal(AppUser user, params string[] roles)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, user.Id),
            new(ClaimTypes.Name, user.UserName ?? user.Email ?? "user"),
            new(ClaimTypes.Email, user.Email ?? "")
        };
        foreach (var r in roles) claims.Add(new Claim(ClaimTypes.Role, r));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "TestAuth"));
    }

    // =========================================================================
    // 1. Multi-variant cart support
    // =========================================================================

    [Fact]
    public async Task DbCartService_AllowsMultipleVariantsOfSameProductInCart()
    {
        using var env = CreateEnvDisposable();
        var userManager = env.Services.GetRequiredService<UserManager<AppUser>>();
        var user = new AppUser { UserName = "cart@test.vn", Email = "cart@test.vn", FullName = "Cart User", EmailConfirmed = true };
        Assert.True((await userManager.CreateAsync(user, "Test@123")).Succeeded);

        var http = new DefaultHttpContext
        {
            User = MakePrincipal(user, "Customer"),
            Session = new FakeSession()
        };
        var accessor = new HttpContextAccessor { HttpContext = http };
        var cart = new DbCartService(accessor, env.Db);

        // Product 1 has seeded variants Id=1 (Đen) and Id=2 (Bạc)
        cart.AddItem(1, "Sony WH-1000XM5", 8_490_000, null, 1, variantId: 1);
        cart.AddItem(1, "Sony WH-1000XM5", 8_490_000, null, 2, variantId: 2);
        cart.AddItem(1, "Sony WH-1000XM5", 8_490_000, null, 1, variantId: 1);

        var items = cart.GetCart();
        Assert.Equal(2, items.Count);
        Assert.Equal(2, items.Single(i => i.ProductId == 1 && i.VariantId == 1).Quantity);
        Assert.Equal(2, items.Single(i => i.ProductId == 1 && i.VariantId == 2).Quantity);
    }

    // =========================================================================
    // 2. Points lifecycle: NOT awarded on Pending, awarded on Delivered, never deducted on Pending cancel
    // =========================================================================

    [Fact]
    public async Task AdminUpdateStatus_AwardsPointsOnlyOnDelivered_AndCancelDoesNotDeductPriorPoints()
    {
        using var env = CreateEnvDisposable();
        var userManager = env.Services.GetRequiredService<UserManager<AppUser>>();

        var buyer = new AppUser { UserName = "buyer@test.vn", Email = "buyer@test.vn", FullName = "Buyer", MembershipPoints = 500, EmailConfirmed = true };
        var admin = new AppUser { UserName = "admin@test.vn", Email = "admin@test.vn", FullName = "Admin", EmailConfirmed = true };
        Assert.True((await userManager.CreateAsync(buyer, "Test@123")).Succeeded);
        Assert.True((await userManager.CreateAsync(admin, "Test@123")).Succeeded);

        var coupon = new Coupon { Code = "TEST10", DiscountPercent = 10, MaxUsage = 5, TimesUsed = 1, IsActive = true };
        env.Db.Coupons.Add(coupon);

        var pendingOrder = new Order
        {
            UserId = buyer.Id,
            Status = OrderStatus.Pending,
            Total = 2_000_000,
            DiscountedTotal = 1_800_000,
            PointsEarned = 180,
            CouponCode = "TEST10",
            ShippingName = "Buyer",
            ShippingAddress = "123 Test",
            ShippingPhone = "0901234567",
            OrderItems = new List<OrderItem> { new() { ProductId = 1, VariantId = 1, Quantity = 1, UnitPrice = 2_000_000 } }
        };
        var shippedOrder = new Order
        {
            UserId = buyer.Id,
            Status = OrderStatus.Shipped,
            Total = 3_000_000,
            DiscountedTotal = 3_000_000,
            PointsEarned = 300,
            ShippingName = "Buyer",
            ShippingAddress = "123 Test",
            ShippingPhone = "0901234567"
        };
        env.Db.Orders.AddRange(pendingOrder, shippedOrder);
        await env.Db.SaveChangesAsync();

        var http = new DefaultHttpContext { User = MakePrincipal(admin, "Admin") };
        var controller = new AdminOrdersController(
            env.Db,
            null!,
            new StockService(env.Db),
            new AuditLogger(env.Db, new HttpContextAccessor { HttpContext = http }));
        controller.ControllerContext = new ControllerContext { HttpContext = http };
        controller.TempData = new TempDataDictionary(http, new DummyTempDataProvider());

        // Cancel pending order: existing 500 points must NOT be deducted, coupon usage released to 0
        await controller.UpdateStatus(pendingOrder.Id, OrderStatus.Cancelled);
        var buyerAfterCancel = await env.Db.Users.AsNoTracking().FirstAsync(u => u.Id == buyer.Id);
        Assert.Equal(500, buyerAfterCancel.MembershipPoints);
        var couponAfterCancel = await env.Db.Coupons.AsNoTracking().FirstAsync(c => c.Code == "TEST10");
        Assert.Equal(0, couponAfterCancel.TimesUsed);

        // Deliver shipped order: +300 points awarded
        await controller.UpdateStatus(shippedOrder.Id, OrderStatus.Delivered);
        var buyerAfterDeliver = await env.Db.Users.AsNoTracking().FirstAsync(u => u.Id == buyer.Id);
        Assert.Equal(800, buyerAfterDeliver.MembershipPoints);

        // Repeating Delivered transition must NOT double-award points
        await controller.UpdateStatus(shippedOrder.Id, OrderStatus.Delivered);
        var buyerAfterRepeat = await env.Db.Users.AsNoTracking().FirstAsync(u => u.Id == buyer.Id);
        Assert.Equal(800, buyerAfterRepeat.MembershipPoints);
    }

    // =========================================================================
    // 3. Profile TotalSpent excludes Cancelled orders
    // =========================================================================

    [Fact]
    public async Task Profile_TotalSpent_ExcludesCancelledOrders()
    {
        using var env = CreateEnvDisposable();
        var userManager = env.Services.GetRequiredService<UserManager<AppUser>>();
        var signInManager = env.Services.GetRequiredService<SignInManager<AppUser>>();

        var user = new AppUser { UserName = "spent@test.vn", Email = "spent@test.vn", FullName = "Spent User", EmailConfirmed = true };
        Assert.True((await userManager.CreateAsync(user, "Test@123")).Succeeded);

        env.Db.Orders.AddRange(
            new Order { UserId = user.Id, Status = OrderStatus.Delivered, Total = 1_000_000, DiscountedTotal = 900_000, ShippingName = "A", ShippingAddress = "B", ShippingPhone = "0901234567" },
            new Order { UserId = user.Id, Status = OrderStatus.Cancelled, Total = 5_000_000, DiscountedTotal = 5_000_000, ShippingName = "A", ShippingAddress = "B", ShippingPhone = "0901234567" }
        );
        await env.Db.SaveChangesAsync();

        var controller = BuildAccountController(env, userManager, signInManager, user, new CapturingEmailSender());
        var result = await controller.Profile() as ViewResult;
        Assert.NotNull(result);
        var vm = Assert.IsType<ProfileViewModel>(result!.Model);
        Assert.Equal(900_000, vm.TotalSpent);
    }

    // =========================================================================
    // 4. DisableTwoFactor requires current password + Change/Forgot/ResetPassword + ConfirmEmail
    // =========================================================================

    [Fact]
    public async Task DisableTwoFactor_RequiresValidCurrentPassword()
    {
        using var env = CreateEnvDisposable();
        var userManager = env.Services.GetRequiredService<UserManager<AppUser>>();
        var signInManager = env.Services.GetRequiredService<SignInManager<AppUser>>();

        var user = new AppUser { UserName = "twofa@test.vn", Email = "twofa@test.vn", FullName = "2FA User", EmailConfirmed = true };
        Assert.True((await userManager.CreateAsync(user, "Test@123")).Succeeded);
        await userManager.SetTwoFactorEnabledAsync(user, true);

        var controller = BuildAccountController(env, userManager, signInManager, user, new CapturingEmailSender());

        // Wrong password -> 2FA stays enabled
        await controller.DisableTwoFactor("Wrong@123");
        Assert.True(await userManager.GetTwoFactorEnabledAsync(user));

        // Empty password -> 2FA stays enabled
        await controller.DisableTwoFactor("");
        Assert.True(await userManager.GetTwoFactorEnabledAsync(user));

        // Valid password -> 2FA disabled
        await controller.DisableTwoFactor("Test@123");
        Assert.False(await userManager.GetTwoFactorEnabledAsync(user));
    }

    [Fact]
    public async Task ForgotPassword_And_ResetPassword_WorkEndToEnd()
    {
        using var env = CreateEnvDisposable();
        var userManager = env.Services.GetRequiredService<UserManager<AppUser>>();
        var signInManager = env.Services.GetRequiredService<SignInManager<AppUser>>();
        var emailSender = new CapturingEmailSender();

        var user = new AppUser { UserName = "reset@test.vn", Email = "reset@test.vn", FullName = "Reset User", EmailConfirmed = true };
        Assert.True((await userManager.CreateAsync(user, "OldPass@123")).Succeeded);

        var controller = BuildAccountController(env, userManager, signInManager, user, emailSender);

        var forgotResult = await controller.ForgotPassword(new ForgotPasswordViewModel { Email = "reset@test.vn" });
        var redirect = Assert.IsType<RedirectToActionResult>(forgotResult);
        Assert.Equal("ForgotPasswordConfirmation", redirect.ActionName);
        Assert.Single(emailSender.Sent);

        var match = Regex.Match(emailSender.Sent[0].Body, @"code=([^""&<]+)");
        Assert.True(match.Success);
        var code = Uri.UnescapeDataString(match.Groups[1].Value);

        var resetResult = await controller.ResetPassword(new ResetPasswordViewModel
        {
            Email = "reset@test.vn",
            Code = code,
            NewPassword = "NewPass@456",
            ConfirmPassword = "NewPass@456"
        });
        var resetRedirect = Assert.IsType<RedirectToActionResult>(resetResult);
        Assert.Equal("Login", resetRedirect.ActionName);

        var updatedUser = await userManager.FindByEmailAsync("reset@test.vn");
        Assert.True(await userManager.CheckPasswordAsync(updatedUser!, "NewPass@456"));
        Assert.False(await userManager.CheckPasswordAsync(updatedUser!, "OldPass@123"));
    }

    [Fact]
    public async Task ConfirmEmail_ConfirmsUserAccountWithValidToken()
    {
        using var env = CreateEnvDisposable();
        var userManager = env.Services.GetRequiredService<UserManager<AppUser>>();
        var signInManager = env.Services.GetRequiredService<SignInManager<AppUser>>();

        var user = new AppUser { UserName = "confirm@test.vn", Email = "confirm@test.vn", FullName = "Confirm User", EmailConfirmed = false };
        Assert.True((await userManager.CreateAsync(user, "Test@123")).Succeeded);

        var token = await userManager.GenerateEmailConfirmationTokenAsync(user);
        var code = WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(token));

        var controller = BuildAccountController(env, userManager, signInManager, user, new CapturingEmailSender());
        var res = await controller.ConfirmEmail(user.Id, code) as ViewResult;
        Assert.NotNull(res);
        Assert.Equal(true, controller.ViewBag.Confirmed);

        var reloaded = await userManager.FindByIdAsync(user.Id);
        Assert.True(reloaded!.EmailConfirmed);
    }

    // =========================================================================
    // 5. Sitemap uses configured Site:BaseUrl instead of untrusted Request.Host
    // =========================================================================

    [Fact]
    public async Task Sitemap_UsesConfiguredBaseUrl_IgnoringSpoofedHostHeader()
    {
        using var env = CreateEnvDisposable();
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Site:BaseUrl"] = "https://tainghe.vn" })
            .Build();
        var home = new HomeController(
            new ProductRepository(env.Db),
            env.Db,
            new MemoryCache(new MemoryCacheOptions()),
            config);
        var http = new DefaultHttpContext();
        http.Request.Scheme = "http";
        http.Request.Host = new HostString("evil.attacker.com");
        home.ControllerContext = new ControllerContext { HttpContext = http };

        var res = await home.Sitemap() as ContentResult;
        Assert.NotNull(res);
        Assert.Contains("https://tainghe.vn/Products", res!.Content);
        Assert.DoesNotContain("evil.attacker.com", res.Content);
    }

    private static AccountController BuildAccountController(
        DisposableEnv env,
        UserManager<AppUser> userManager,
        SignInManager<AppUser> signInManager,
        AppUser user,
        IEmailSender emailSender)
    {
        var http = new DefaultHttpContext
        {
            User = MakePrincipal(user, "Customer"),
            Session = new FakeSession(),
            RequestServices = env.Services
        };
        http.Request.Scheme = "https";
        http.Request.Host = new HostString("tainghe.vn");

        var accessor = env.Services.GetRequiredService<IHttpContextAccessor>();
        accessor.HttpContext = http;

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Site:BaseUrl"] = "https://tainghe.vn",
                ["Identity:RequireConfirmedEmail"] = "false"
            })
            .Build();

        var controller = new AccountController(
            userManager,
            signInManager,
            env.Db,
            new DbCartService(accessor, env.Db),
            new StockService(env.Db),
            emailSender,
            config,
            NullLogger<AccountController>.Instance);
        var ctx = new ControllerContext { HttpContext = http };
        controller.ControllerContext = ctx;
        controller.TempData = new TempDataDictionary(http, new DummyTempDataProvider());
        controller.Url = new SimpleUrlHelper(ctx);
        return controller;
    }

    private sealed record DisposableEnv(SqliteConnection Connection, ServiceProvider Services, AppDbContext Db) : IDisposable
    {
        public void Dispose()
        {
            Db.Dispose();
            Services.Dispose();
            Connection.Dispose();
        }
    }

    private static DisposableEnv CreateEnvDisposable()
    {
        var (conn, sp, db) = CreateIdentitySqliteEnv();
        return new DisposableEnv(conn, sp, db);
    }
}

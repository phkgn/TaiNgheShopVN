using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Core.Interfaces;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Web.Controllers;
using TaiNgheVN.Web.Services;

namespace TaiNgheVN.Tests;

/// <summary>
/// Regression tests for ISSUE-RMA-003: the customer-facing "Yêu cầu đổi trả"
/// button must use the same delivered timestamp (latest Delivered OrderLog,
/// falling back to OrderDate) and 7-day UTC window as ReturnsController, not
/// the order placement date.
/// </summary>
public class AuditFix_RMA003_Tests
{
    private sealed class DummyTempDataProvider : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }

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

    private static TestEnv CreateEnv()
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

        var root = services.BuildServiceProvider();
        var scope = root.CreateScope();
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<AppDbContext>();
        db.Database.EnsureCreated();

        return new TestEnv
        {
            Connection = connection,
            RootServices = root,
            Scope = scope,
            Db = db,
            Services = sp
        };
    }

    private static async Task<AppUser> CreateUserAsync(TestEnv env, string email, string fullName = "RMA003 Buyer")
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

    private static DefaultHttpContext CreateHttp(AppUser user)
    {
        return new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.NameIdentifier, user.Id),
                new Claim(ClaimTypes.Name, user.Email ?? user.UserName ?? "buyer")
            }, "TestAuth"))
        };
    }

    private static async Task<Order> SeedDeliveredOrderAsync(
        TestEnv env,
        AppUser buyer,
        DateTime orderDateUtc,
        DateTime? deliveredAtUtc,
        int quantity = 2)
    {
        var product = new Product { Name = "RMA003 Headphone", Price = 1_000_000, Stock = 10 };
        env.Db.Products.Add(product);
        await env.Db.SaveChangesAsync();

        var order = new Order
        {
            UserId = buyer.Id,
            Status = OrderStatus.Delivered,
            Total = quantity * 1_000_000L,
            DiscountedTotal = quantity * 1_000_000L,
            ShippingFee = 0,
            PointsEarned = 0,
            ShippingName = "RMA003 Buyer",
            ShippingAddress = "123 Test Street",
            ShippingPhone = "0901234567",
            OrderDate = orderDateUtc
        };
        order.OrderItems.Add(new OrderItem
        {
            Product = product,
            ProductId = product.Id,
            Quantity = quantity,
            UnitPrice = 1_000_000
        });
        env.Db.Orders.Add(order);
        await env.Db.SaveChangesAsync();

        if (deliveredAtUtc.HasValue)
        {
            env.Db.OrderLogs.Add(new OrderLog
            {
                OrderId = order.Id,
                Timestamp = deliveredAtUtc.Value,
                PerformedBy = "Admin",
                OldStatus = OrderStatus.Shipped,
                NewStatus = OrderStatus.Delivered,
                Note = "Giao hàng thành công."
            });
            await env.Db.SaveChangesAsync();
        }

        return order;
    }

    private static AccountController BuildAccountController(TestEnv env, AppUser user)
    {
        var http = CreateHttp(user);
        var accessor = new HttpContextAccessor { HttpContext = http };
        var controller = new AccountController(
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
        return controller;
    }

    private static ReturnsController BuildReturnsController(TestEnv env, AppUser user)
    {
        var http = CreateHttp(user);
        var controller = new ReturnsController(
            env.Db,
            env.Services.GetRequiredService<UserManager<AppUser>>())
        {
            ControllerContext = new ControllerContext { HttpContext = http },
            TempData = new TempDataDictionary(http, new DummyTempDataProvider())
        };
        return controller;
    }

    private static object? GetReturnEligibility(Controller controller)
    {
        controller.ViewData.TryGetValue("ReturnEligibility", out var value);
        return value;
    }

    private static bool ReadBool(object? eligibility, string propertyName)
    {
        Assert.NotNull(eligibility);
        var property = eligibility!.GetType().GetProperty(propertyName);
        Assert.NotNull(property);
        return Assert.IsType<bool>(property!.GetValue(eligibility));
    }

    private static DateTime ReadDate(object? eligibility, string propertyName)
    {
        Assert.NotNull(eligibility);
        var property = eligibility!.GetType().GetProperty(propertyName);
        Assert.NotNull(property);
        return Assert.IsType<DateTime>(property!.GetValue(eligibility));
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

    // -------------------------------------------------------------------------
    // Core drift: order placed 9 days ago but delivered 2 days ago. The FE
    // previously hid the return button from OrderDate; the OrderDetails action
    // must expose eligibility based on the Delivered log so the view shows it.
    // -------------------------------------------------------------------------
    [Fact]
    public async Task AccountOrderDetails_OrderAgeExceedsWindowButDeliveredRecently_ExposesEligibleReturnState()
    {
        using var env = CreateEnv();
        var now = DateTime.UtcNow;
        var deliveredAt = now.AddDays(-2);
        var buyer = await CreateUserAsync(env, "rma003-recent@test.local");
        var order = await SeedDeliveredOrderAsync(env, buyer, orderDateUtc: now.AddDays(-9), deliveredAtUtc: deliveredAt);

        var controller = BuildAccountController(env, buyer);
        var result = await controller.OrderDetails(order.Id);

        var view = Assert.IsType<ViewResult>(result);
        Assert.IsType<Order>(view.Model);

        var eligibility = GetReturnEligibility(controller);
        Assert.NotNull(eligibility);
        Assert.True(ReadBool(eligibility, "IsEligible"),
            "Order placed >7 days ago but delivered 2 days ago must still be return-eligible in OrderDetails.");
        var deadline = ReadDate(eligibility, "DeadlineUtc");
        Assert.Equal(DateTimeKind.Utc, deadline.Kind);
        Assert.True(Math.Abs((deadline - deliveredAt.AddDays(7)).TotalSeconds) < 1,
            $"Deadline must be deliveredAt + 7 days ({deliveredAt.AddDays(7):o}), got {deadline:o}.");
    }

    // -------------------------------------------------------------------------
    // Expired delivered window: delivery log is 8 days old, so UI must hide
    // the return button even when the order date alone would not be the reason.
    // -------------------------------------------------------------------------
    [Fact]
    public async Task AccountOrderDetails_DeliveredLogOlderThan7Days_ExposesIneligibleReturnState()
    {
        using var env = CreateEnv();
        var now = DateTime.UtcNow;
        var deliveredAt = now.AddDays(-8);
        var buyer = await CreateUserAsync(env, "rma003-expired@test.local");
        var order = await SeedDeliveredOrderAsync(env, buyer, orderDateUtc: now.AddDays(-12), deliveredAtUtc: deliveredAt);

        var controller = BuildAccountController(env, buyer);
        await controller.OrderDetails(order.Id);

        var eligibility = GetReturnEligibility(controller);
        Assert.NotNull(eligibility);
        Assert.False(ReadBool(eligibility, "IsEligible"),
            "Delivery log 8 days ago is outside the 7-day return window.");
        var deadline = ReadDate(eligibility, "DeadlineUtc");
        Assert.True(Math.Abs((deadline - deliveredAt.AddDays(7)).TotalSeconds) < 1);
    }

    // -------------------------------------------------------------------------
    // Legacy orders without a Delivered log fall back to OrderDate in both layers.
    // -------------------------------------------------------------------------
    [Fact]
    public async Task AccountOrderDetails_NoDeliveredLog_FallsBackToOrderDate()
    {
        using var env = CreateEnv();
        var now = DateTime.UtcNow;
        var recentOrderDate = now.AddDays(-2);
        var buyer = await CreateUserAsync(env, "rma003-fallback@test.local");
        var recentOrder = await SeedDeliveredOrderAsync(env, buyer, orderDateUtc: recentOrderDate, deliveredAtUtc: null);

        var recentController = BuildAccountController(env, buyer);
        await recentController.OrderDetails(recentOrder.Id);
        var recentEligibility = GetReturnEligibility(recentController);
        Assert.NotNull(recentEligibility);
        Assert.True(ReadBool(recentEligibility, "IsEligible"));
        var recentDeadline = ReadDate(recentEligibility, "DeadlineUtc");
        Assert.True(Math.Abs((recentDeadline - recentOrderDate.AddDays(7)).TotalSeconds) < 1);

        var oldOrder = await SeedDeliveredOrderAsync(env, buyer, orderDateUtc: now.AddDays(-9), deliveredAtUtc: null);
        var oldController = BuildAccountController(env, buyer);
        await oldController.OrderDetails(oldOrder.Id);
        var oldEligibility = GetReturnEligibility(oldController);
        Assert.NotNull(oldEligibility);
        Assert.False(ReadBool(oldEligibility, "IsEligible"));
    }

    // -------------------------------------------------------------------------
    // View contract: the Razor view must consume the shared eligibility state
    // and show the deadline instead of recomputing from Model.OrderDate.
    // -------------------------------------------------------------------------
    [Fact]
    public void OrderDetailsView_UsesSharedEligibilityAndDeadline_NotOrderDateGate()
    {
        var content = File.ReadAllText(ResolveRepoFile("TaiNgheVN.Web", "Views", "Account", "OrderDetails.cshtml"));

        Assert.DoesNotContain("(DateTime.UtcNow - Model.OrderDate).TotalDays", content);
        Assert.Contains("ReturnEligibility", content);
        Assert.Contains("returnEligibility.IsEligible", content);
        Assert.Contains("DeadlineUtc", content);
    }

    // -------------------------------------------------------------------------
    // Cross-layer agreement: for the same orders, OrderDetails eligibility state
    // must match GET /Returns/Create (the BE source of truth).
    // -------------------------------------------------------------------------
    [Fact]
    public async Task ReturnButtonState_MatchesReturnsControllerEligibility_ForSameOrders()
    {
        using var env = CreateEnv();
        var now = DateTime.UtcNow;
        var buyer = await CreateUserAsync(env, "rma003-align@test.local");

        var eligibleOrder = await SeedDeliveredOrderAsync(env, buyer, orderDateUtc: now.AddDays(-9), deliveredAtUtc: now.AddDays(-2));
        var returnsController = BuildReturnsController(env, buyer);
        var createResult = await returnsController.Create(eligibleOrder.Id);
        Assert.IsType<ViewResult>(createResult);

        var accountController = BuildAccountController(env, buyer);
        await accountController.OrderDetails(eligibleOrder.Id);
        var eligibleView = GetReturnEligibility(accountController);
        Assert.NotNull(eligibleView);
        Assert.True(ReadBool(eligibleView, "IsEligible"));

        var expiredOrder = await SeedDeliveredOrderAsync(env, buyer, orderDateUtc: now.AddDays(-12), deliveredAtUtc: now.AddDays(-8));
        var expiredReturnsController = BuildReturnsController(env, buyer);
        var expiredCreateResult = await expiredReturnsController.Create(expiredOrder.Id);
        var redirect = Assert.IsType<RedirectToActionResult>(expiredCreateResult);
        Assert.Equal("OrderDetails", redirect.ActionName);
        Assert.Equal("Account", redirect.ControllerName);
        Assert.False(string.IsNullOrWhiteSpace(expiredReturnsController.TempData["Error"] as string));

        var expiredAccountController = BuildAccountController(env, buyer);
        await expiredAccountController.OrderDetails(expiredOrder.Id);
        var expiredView = GetReturnEligibility(expiredAccountController);
        Assert.NotNull(expiredView);
        Assert.False(ReadBool(expiredView, "IsEligible"));
    }

    // -------------------------------------------------------------------------
    // Shared helper boundary / timezone semantics (SSOT used by both layers).
    // -------------------------------------------------------------------------
    [Fact]
    public void ReturnEligibility_AtExactDeadline_IsEligible_AndPastDeadlineIsRejected()
    {
        var deliveredAt = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
        var order = new Order
        {
            Status = OrderStatus.Delivered,
            OrderDate = deliveredAt.AddDays(-3)
        };

        var atDeadline = ReturnEligibility.Evaluate(order, deliveredAt, deliveredAt.AddDays(ReturnEligibility.ReturnWindowDays));
        Assert.True(atDeadline.IsEligible);
        Assert.Equal(deliveredAt.AddDays(7), atDeadline.DeadlineUtc);
        Assert.Equal(DateTimeKind.Utc, atDeadline.DeadlineUtc.Kind);

        var pastDeadline = ReturnEligibility.Evaluate(order, deliveredAt, deliveredAt.AddDays(7).AddMilliseconds(1));
        Assert.False(pastDeadline.IsEligible);
        Assert.Contains("7 ngày", pastDeadline.Message);
    }

    [Fact]
    public void ReturnEligibility_NormalizesUnspecifiedSqliteTimestampsAsUtc()
    {
        var orderDate = DateTime.SpecifyKind(new DateTime(2026, 12, 1, 8, 0, 0), DateTimeKind.Unspecified);
        var deliveredAt = DateTime.SpecifyKind(new DateTime(2026, 12, 8, 12, 0, 0), DateTimeKind.Unspecified);
        var order = new Order
        {
            Status = OrderStatus.Delivered,
            OrderDate = orderDate
        };

        var result = ReturnEligibility.Evaluate(order, deliveredAt, deliveredAt.AddDays(6));

        Assert.True(result.IsEligible);
        Assert.Equal(DateTimeKind.Utc, result.DeliveredAtUtc.Kind);
        Assert.Equal(DateTimeKind.Utc, result.DeadlineUtc.Kind);
        Assert.Equal(DateTime.SpecifyKind(deliveredAt.AddDays(7), DateTimeKind.Utc), result.DeadlineUtc);
    }

    [Fact]
    public void ReturnEligibility_NonDeliveredOrder_IsIneligibleRegardlessOfWindow()
    {
        var deliveredAt = new DateTime(2026, 12, 10, 10, 0, 0, DateTimeKind.Utc);
        var order = new Order
        {
            Status = OrderStatus.Shipped,
            OrderDate = deliveredAt.AddDays(-1)
        };

        var result = ReturnEligibility.Evaluate(order, deliveredAt, deliveredAt.AddDays(1));

        Assert.False(result.IsEligible);
        Assert.Equal("Chỉ đổi trả đơn đã giao thành công.", result.Message);
    }

    [Fact]
    public void ReturnEligibility_WithoutDeliveredLog_UsesOrderDateFallback()
    {
        var orderDate = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
        var order = new Order
        {
            Status = OrderStatus.Delivered,
            OrderDate = orderDate
        };

        var result = ReturnEligibility.Evaluate(order, deliveredAtUtc: null, utcNow: orderDate.AddDays(7));

        Assert.True(result.IsEligible);
        Assert.Equal(orderDate, result.DeliveredAtUtc);
        Assert.Equal(orderDate.AddDays(7), result.DeadlineUtc);
    }
}

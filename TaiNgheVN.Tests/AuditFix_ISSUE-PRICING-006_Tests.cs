using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Infrastructure.Repositories;
using TaiNgheVN.Web.Controllers.Api;
using TaiNgheVN.Web.Services;
using AdminOrdersController = TaiNgheVN.Web.Areas.Admin.Controllers.OrdersController;

namespace TaiNgheVN.Tests;

/// <summary>
/// Regression tests for ISSUE-PRICING-006: Order.PointsEarned is a projected snapshot.
/// MembershipPoints are credited only when Admin moves an order to Delivered (buyer present,
/// PointsEarned > 0); undelivered/cancelled orders never credit. Customer/admin/invoice/
/// confirmation/success views and /api/orders/{id} must expose that distinction instead of
/// showing a raw "+PointsEarned điểm" earned badge regardless of status.
/// Every database harness builds SQLite through real EF migrations (MigrateAsync).
/// </summary>
public class AuditFix_ISSUE_PRICING_006_Tests
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    private sealed class DummyTempDataProvider : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }

    private sealed class TestEnv : IAsyncDisposable
    {
        private readonly SqliteConnection _connection;
        public AppDbContext Db { get; }

        private TestEnv(SqliteConnection connection, AppDbContext db)
        {
            _connection = connection;
            Db = db;
        }

        public static async Task<TestEnv> CreateAsync()
        {
            var connection = new SqliteConnection("DataSource=:memory:");
            await connection.OpenAsync();
            var options = new DbContextOptionsBuilder<AppDbContext>()
                .UseSqlite(connection)
                .Options;
            var db = new AppDbContext(options);
            await db.Database.MigrateAsync();
            return new TestEnv(connection, db);
        }

        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
            await _connection.DisposeAsync();
        }
    }

    // ---------------------------------------------------------------------
    // 1. Shared presentation helper truth table
    // ---------------------------------------------------------------------

    private static Order PointsOrder(OrderStatus status, int points, string? userId = "buyer-1") => new()
    {
        UserId = userId,
        Status = status,
        PointsEarned = points
    };

    [Fact]
    public void OrderPointsPresentation_TruthTable_LabelsCapabilityByOrderStatus()
    {
        var pending = PointsOrder(OrderStatus.Pending, 150);
        var confirmed = PointsOrder(OrderStatus.Confirmed, 150);
        var processing = PointsOrder(OrderStatus.Processing, 150);
        var shipped = PointsOrder(OrderStatus.Shipped, 150);
        var delivered = PointsOrder(OrderStatus.Delivered, 150);
        var deliveredNoPoints = PointsOrder(OrderStatus.Delivered, 0);
        var deliveredGuest = PointsOrder(OrderStatus.Delivered, 150, userId: null);
        var cancelled = PointsOrder(OrderStatus.Cancelled, 150);
        var pendingNoPoints = PointsOrder(OrderStatus.Pending, 0);

        foreach (var order in new[] { pending, confirmed, processing, shipped })
        {
            Assert.False(InvokePointsBool("IsCredited", order), $"{order.Status} must not be credited.");
            Assert.True(InvokePointsBool("IsProjected", order), $"{order.Status} must be projected.");
            Assert.Equal("Dự kiến +150 điểm sau khi giao thành công", InvokePointsLabel(order));
        }

        Assert.True(InvokePointsBool("IsCredited", delivered));
        Assert.False(InvokePointsBool("IsProjected", delivered));
        var deliveredLabel = InvokePointsLabel(delivered);
        Assert.Contains("+150 điểm đã cộng khi giao hàng", deliveredLabel);
        Assert.Contains("thu hồi", deliveredLabel);

        Assert.False(InvokePointsBool("IsCredited", deliveredNoPoints));
        Assert.Equal(string.Empty, InvokePointsLabel(deliveredNoPoints));

        Assert.False(InvokePointsBool("IsCredited", deliveredGuest));
        Assert.Contains("Không tích điểm", InvokePointsLabel(deliveredGuest));
        Assert.DoesNotContain("+150", InvokePointsLabel(deliveredGuest));

        Assert.False(InvokePointsBool("IsCredited", cancelled));
        Assert.True(InvokePointsBool("IsCancelled", cancelled));
        var cancelledLabel = InvokePointsLabel(cancelled);
        Assert.Equal("Không cộng điểm (đơn đã hủy)", cancelledLabel);
        Assert.DoesNotContain("150", cancelledLabel);
        Assert.DoesNotContain("+", cancelledLabel);

        Assert.Equal(string.Empty, InvokePointsLabel(pendingNoPoints));
    }

    // ---------------------------------------------------------------------
    // 2. View source contract: no raw "+PointsEarned điểm" for every status
    // ---------------------------------------------------------------------

    [Fact]
    public void Views_AreStatusAware_NoRawEarnedBadge_AndSuccessStaysProjected()
    {
        var account = ReadRepoFile("TaiNgheVN.Web", "Views", "Account", "OrderDetails.cshtml");
        Assert.Contains("OrderPointsPresentation.IsCredited(Model)", account);
        Assert.Contains("OrderPointsPresentation.IsProjected(Model)", account);
        Assert.Contains("OrderPointsPresentation.IsCancelled(Model)", account);
        Assert.Contains("Dự kiến +@Model.PointsEarned điểm sau khi giao thành công", account);
        Assert.Contains("+@Model.PointsEarned điểm đã cộng khi giao hàng (đổi trả có thể thu hồi)", account);
        Assert.Contains("Không cộng điểm (đơn đã hủy)", account);
        Assert.DoesNotContain(">+@Model.PointsEarned điểm</span>", account);
        Assert.DoesNotContain("+@Model.PointsEarned điểm</span>", account);

        var admin = ReadRepoFile("TaiNgheVN.Web", "Areas", "Admin", "Views", "Orders", "Details.cshtml");
        Assert.Contains("OrderPointsPresentation.IsCredited(Model)", admin);
        Assert.Contains("OrderPointsPresentation.IsProjected(Model)", admin);
        Assert.Contains("OrderPointsPresentation.IsCancelled(Model)", admin);
        Assert.Contains("Dự kiến +@Model.PointsEarned điểm sau khi giao thành công", admin);
        Assert.Contains("+@Model.PointsEarned điểm đã cộng khi giao hàng (đổi trả có thể thu hồi)", admin);
        Assert.Contains("Không cộng điểm (đơn đã hủy)", admin);
        Assert.DoesNotContain("+@Model.PointsEarned điểm tích luỹ", admin);

        var invoice = ReadRepoFile("TaiNgheVN.Web", "Areas", "Admin", "Views", "Orders", "PrintInvoice.cshtml");
        Assert.Contains("OrderPointsPresentation.IsCredited(Model)", invoice);
        Assert.Contains("OrderPointsPresentation.IsProjected(Model)", invoice);
        Assert.Contains("OrderPointsPresentation.IsCancelled(Model)", invoice);
        Assert.Contains("Dự kiến +@Model.PointsEarned điểm sau khi giao thành công", invoice);
        Assert.Contains("Không cộng điểm (đơn đã hủy)", invoice);
        Assert.DoesNotContain("<dd>+@Model.PointsEarned điểm</dd>", invoice);

        var confirmation = ReadRepoFile("TaiNgheVN.Web", "Views", "Checkout", "Confirmation.cshtml");
        Assert.DoesNotContain("Bạn được cộng", confirmation);
        Assert.Contains("sau khi đơn hàng được giao thành công", confirmation);

        var success = ReadRepoFile("TaiNgheVN.Web", "Views", "Checkout", "Success.cshtml");
        Assert.DoesNotContain("Bạn được cộng", success);
        Assert.Contains("sau khi đơn hàng được giao thành công", success);
        Assert.Contains("OrderPointsPresentation", success);
    }

    // ---------------------------------------------------------------------
    // 3. API /api/orders/{id}: pointsCredited truth table + compatible PointsEarned
    // ---------------------------------------------------------------------

    [Fact]
    public async Task OrdersApiDetails_PointsCredited_TruthTable_AndPointsEarnedPreserved()
    {
        await using var env = await TestEnv.CreateAsync();
        var user = await AddUserAsync(env.Db, "pricing006-api@test.vn", "API Buyer", membershipPoints: 0);
        var product = new Product { Name = "Pricing006 API Headphones", Price = 1_500_000, Stock = 50 };
        env.Db.Products.Add(product);
        await env.Db.SaveChangesAsync();

        var cases = new (OrderStatus Status, int Points, bool ExpectedCredited)[]
        {
            (OrderStatus.Pending, 150, false),
            (OrderStatus.Confirmed, 150, false),
            (OrderStatus.Processing, 150, false),
            (OrderStatus.Shipped, 150, false),
            (OrderStatus.Delivered, 150, true),
            (OrderStatus.Delivered, 0, false),
            (OrderStatus.Cancelled, 150, false),
            (OrderStatus.Pending, 0, false)
        };

        foreach (var c in cases)
        {
            var order = await AddOrderAsync(env.Db, user, c.Status, c.Points, product.Id);
            var api = BuildApi(env.Db, user);
            var result = await api.Details(order.Id);
            var ok = Assert.IsType<OkObjectResult>(result);
            using var doc = JsonDocument.Parse(JsonSerializer.Serialize(ok.Value, WebJson));
            var root = doc.RootElement;

            Assert.True(root.TryGetProperty("pointsCredited", out var credited),
                $"API details must expose pointsCredited for {c.Status}/points={c.Points}.");
            Assert.Equal(c.ExpectedCredited, credited.GetBoolean());

            var earned = root.EnumerateObject().Single(p =>
                string.Equals(p.Name, "pointsEarned", StringComparison.OrdinalIgnoreCase));
            Assert.Equal(c.Points, earned.Value.GetInt32());
        }
    }

    // ---------------------------------------------------------------------
    // 4. Admin credit alignment: real transition credits only on Delivered,
    //    cancel never credits, API flag matches actual MembershipPoints
    // ---------------------------------------------------------------------

    [Fact]
    public async Task AdminUpdateStatus_CreditsOnlyOnDelivered_AndApiPointsCreditedMatchesActualCredit()
    {
        await using var env = await TestEnv.CreateAsync();
        var buyer = await AddUserAsync(env.Db, "pricing006-buyer@test.vn", "Buyer", membershipPoints: 500);
        var admin = await AddUserAsync(env.Db, "pricing006-admin@test.vn", "Admin", membershipPoints: 0);
        var product = new Product { Name = "Pricing006 Deliver Headphones", Price = 1_500_000, Stock = 10 };
        env.Db.Products.Add(product);
        await env.Db.SaveChangesAsync();

        var order = await AddOrderAsync(env.Db, buyer, OrderStatus.Pending, 150, product.Id);

        // Pending: projected only, not credited in API or buyer balance.
        Assert.False(ReadPointsCredited(await BuildApi(env.Db, buyer).Details(order.Id)));
        Assert.Equal(500, await ReadPointsAsync(env.Db, buyer.Id));

        foreach (var next in new[] { OrderStatus.Confirmed, OrderStatus.Processing, OrderStatus.Shipped })
        {
            var controller = BuildAdminOrders(env.Db, admin);
            var result = await controller.UpdateStatus(order.Id, next);
            Assert.IsType<RedirectToActionResult>(result);
            Assert.Null(controller.TempData["Error"]);

            env.Db.ChangeTracker.Clear();
            Assert.False(ReadPointsCredited(await BuildApi(env.Db, buyer).Details(order.Id)),
                $"{next} must not report points as credited.");
            Assert.Equal(500, await ReadPointsAsync(env.Db, buyer.Id));
        }

        var deliverController = BuildAdminOrders(env.Db, admin);
        var delivered = await deliverController.UpdateStatus(order.Id, OrderStatus.Delivered);
        Assert.IsType<RedirectToActionResult>(delivered);
        Assert.Null(deliverController.TempData["Error"]);

        env.Db.ChangeTracker.Clear();
        Assert.Equal(650, await ReadPointsAsync(env.Db, buyer.Id));
        Assert.True(ReadPointsCredited(await BuildApi(env.Db, buyer).Details(order.Id)));

        // Cancel a second pending COD order: never credited, buyer balance unchanged.
        var cancelledOrder = await AddOrderAsync(env.Db, buyer, OrderStatus.Pending, 90, product.Id);
        var cancelController = BuildAdminOrders(env.Db, admin);
        var cancelResult = await cancelController.UpdateStatus(cancelledOrder.Id, OrderStatus.Cancelled);
        Assert.IsType<RedirectToActionResult>(cancelResult);
        Assert.Null(cancelController.TempData["Error"]);

        env.Db.ChangeTracker.Clear();
        Assert.Equal(650, await ReadPointsAsync(env.Db, buyer.Id));
        Assert.False(ReadPointsCredited(await BuildApi(env.Db, buyer).Details(cancelledOrder.Id)));
        Assert.Equal(OrderStatus.Cancelled, (await env.Db.Orders.AsNoTracking().SingleAsync(o => o.Id == cancelledOrder.Id)).Status);
    }

    // ---------------------------------------------------------------------
    // Test infrastructure
    // ---------------------------------------------------------------------

    private static AppUser NewUser(string email, string fullName, int membershipPoints) => new()
    {
        Id = Guid.NewGuid().ToString("N"),
        UserName = email,
        NormalizedUserName = email.ToUpperInvariant(),
        Email = email,
        NormalizedEmail = email.ToUpperInvariant(),
        EmailConfirmed = true,
        FullName = fullName,
        MembershipPoints = membershipPoints,
        SecurityStamp = Guid.NewGuid().ToString("N"),
        ConcurrencyStamp = Guid.NewGuid().ToString("N")
    };

    private static async Task<AppUser> AddUserAsync(
        AppDbContext db, string email, string fullName, int membershipPoints)
    {
        var user = NewUser(email, fullName, membershipPoints);
        db.Users.Add(user);
        await db.SaveChangesAsync();
        return user;
    }

    private static async Task<Order> AddOrderAsync(
        AppDbContext db, AppUser? user, OrderStatus status, int pointsEarned, int productId,
        long total = 1_500_000)
    {
        var order = new Order
        {
            UserId = user?.Id,
            Status = status,
            PaymentMethod = PaymentMethod.COD,
            PaymentStatus = status == OrderStatus.Delivered ? PaymentStatus.Paid : PaymentStatus.Unpaid,
            Total = total,
            DiscountedTotal = total,
            PointsEarned = pointsEarned,
            OrderDate = new DateTime(2026, 12, 10, 3, 0, 0, DateTimeKind.Utc),
            ShippingName = user?.FullName ?? "Guest Buyer",
            ShippingAddress = "123 Pricing006 Street",
            ShippingPhone = "0901234567"
        };
        order.OrderItems.Add(new OrderItem { ProductId = productId, Quantity = 1, UnitPrice = total });
        db.Orders.Add(order);
        await db.SaveChangesAsync();
        return order;
    }

    private static OrdersApiController BuildApi(AppDbContext db, AppUser user)
    {
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.NameIdentifier, user.Id),
                new Claim("sub", user.Id),
                new Claim(ClaimTypes.Name, user.Email ?? "buyer@test.vn")
            }, "TestAuth"))
        };
        return new OrdersApiController(new OrderRepository(db), db)
        {
            ControllerContext = new ControllerContext { HttpContext = http }
        };
    }

    private static AdminOrdersController BuildAdminOrders(AppDbContext db, AppUser admin)
    {
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.NameIdentifier, admin.Id),
                new Claim(ClaimTypes.Name, admin.Email ?? "admin@test.vn"),
                new Claim(ClaimTypes.Role, "Admin")
            }, "TestAuth"))
        };
        var controller = new AdminOrdersController(
            db,
            null!,
            new StockService(db),
            new AuditLogger(db, new HttpContextAccessor { HttpContext = http }));
        controller.ControllerContext = new ControllerContext { HttpContext = http };
        controller.TempData = new TempDataDictionary(http, new DummyTempDataProvider());
        return controller;
    }

    private static async Task<int> ReadPointsAsync(AppDbContext db, string userId) =>
        (await db.Users.AsNoTracking().SingleAsync(u => u.Id == userId)).MembershipPoints;

    private static bool ReadPointsCredited(IActionResult result)
    {
        var ok = Assert.IsType<OkObjectResult>(result);
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(ok.Value, WebJson));
        Assert.True(doc.RootElement.TryGetProperty("pointsCredited", out var prop),
            "API details must expose pointsCredited.");
        return prop.GetBoolean();
    }

    private static Type RequirePointsPresentationType()
    {
        var type = typeof(Order).Assembly.GetType(
            "TaiNgheVN.Core.Entities.OrderPointsPresentation", throwOnError: false);
        Assert.NotNull(type);
        return type!;
    }

    private static bool InvokePointsBool(string method, Order order)
    {
        var type = RequirePointsPresentationType();
        var mi = type.GetMethod(method, BindingFlags.Public | BindingFlags.Static, new[] { typeof(Order) });
        Assert.NotNull(mi);
        return Assert.IsType<bool>(mi!.Invoke(null, new object[] { order }));
    }

    private static string InvokePointsLabel(Order order)
    {
        var type = RequirePointsPresentationType();
        var mi = type.GetMethod("GetLabel", BindingFlags.Public | BindingFlags.Static, new[] { typeof(Order) });
        Assert.NotNull(mi);
        return Assert.IsType<string>(mi!.Invoke(null, new object[] { order }));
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
}

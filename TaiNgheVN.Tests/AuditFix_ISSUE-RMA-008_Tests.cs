using System.Collections;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Web.Controllers;

namespace TaiNgheVN.Tests;

/// <summary>
/// Regression tests for ISSUE-RMA-008: GET /Returns/Create must expose the
/// returnable quantity per order item (ordered minus prior non-rejected
/// ReturnRequests) and the Create view must bind max/checkbox/disabled to that
/// remaining quantity instead of the full ordered quantity. POST overflow must
/// reject with an explicit per-item error naming the product and remaining
/// quantity, never silently clamp and report success.
/// </summary>
public class AuditFix_RMA008_Tests
{
    private sealed class DummyTempDataProvider : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }

    private sealed record ReturnLineDto(int OrderItemId, int Quantity);

    private sealed record SeededOrder(int OrderId, int ItemId, string BuyerId, string ProductName);

    private static DbContextOptions<AppDbContext> SqliteOptions(string dbPath)
        => new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={dbPath};Default Timeout=30")
            .Options;

    private static string NewDbPath()
        => Path.Combine(Path.GetTempPath(), $"tainghevn-rma008-{Guid.NewGuid():N}.db");

    private static void DeleteDb(string dbPath)
    {
        SqliteConnection.ClearAllPools();
        if (File.Exists(dbPath)) File.Delete(dbPath);
    }

    private static AppUser NewUser(string fullName, string email) => new()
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

    private static async Task<SeededOrder> SeedDeliveredOrderAsync(string dbPath, int orderedQty, string productName)
    {
        await using var db = new AppDbContext(SqliteOptions(dbPath));
        await db.Database.MigrateAsync();

        var buyer = NewUser("RMA008 Buyer", $"buyer-{Guid.NewGuid():N}@rma008.test");
        db.Users.Add(buyer);

        var product = new Product { Name = productName, Price = 1_000_000, Stock = 10 };
        db.Products.Add(product);
        await db.SaveChangesAsync();

        var order = new Order
        {
            UserId = buyer.Id,
            Status = OrderStatus.Delivered,
            Total = orderedQty * 1_000_000L,
            DiscountedTotal = orderedQty * 1_000_000L,
            ShippingFee = 0,
            PointsEarned = 0,
            ShippingName = "RMA008 Buyer",
            ShippingAddress = "123 Test Street",
            ShippingPhone = "0901234567",
            OrderDate = DateTime.UtcNow.AddDays(-1)
        };
        var item = new OrderItem
        {
            Product = product,
            ProductId = product.Id,
            Quantity = orderedQty,
            UnitPrice = 1_000_000
        };
        order.OrderItems.Add(item);
        db.Orders.Add(order);
        await db.SaveChangesAsync();

        return new SeededOrder(order.Id, item.Id, buyer.Id, productName);
    }

    private static async Task<int> AddReturnRequestAsync(
        string dbPath,
        SeededOrder seeded,
        ReturnStatus status,
        params (int OrderItemId, int Quantity)[] lines)
    {
        await using var db = new AppDbContext(SqliteOptions(dbPath));
        var request = new ReturnRequest
        {
            OrderId = seeded.OrderId,
            UserId = seeded.BuyerId,
            ItemsJson = JsonSerializer.Serialize(lines.Select(l => new ReturnLineDto(l.OrderItemId, l.Quantity)).ToList()),
            Reason = "Sản phẩm bị lỗi khi nhận hàng.",
            Status = status,
            RequestedAt = DateTime.UtcNow.AddMinutes(-5)
        };
        db.ReturnRequests.Add(request);
        await db.SaveChangesAsync();
        return request.Id;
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

    private static ReturnsController BuildController(AppDbContext db, string buyerId)
    {
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.NameIdentifier, buyerId),
                new Claim(ClaimTypes.Name, "buyer@rma008.test")
            }, "TestAuth"))
        };
        var controller = new ReturnsController(db, CreateUserManager(db))
        {
            ControllerContext = new ControllerContext { HttpContext = http },
            TempData = new TempDataDictionary(http, new DummyTempDataProvider())
        };
        return controller;
    }

    private static async Task<List<ReturnRequest>> LoadRequestsAsync(string dbPath, int orderId)
    {
        await using var db = new AppDbContext(SqliteOptions(dbPath));
        return await db.ReturnRequests.AsNoTracking()
            .Where(r => r.OrderId == orderId)
            .OrderBy(r => r.Id)
            .ToListAsync();
    }

    private static int TotalRequestedQty(IEnumerable<ReturnRequest> requests, int orderItemId)
    {
        var total = 0;
        foreach (var request in requests)
        {
            var lines = JsonSerializer.Deserialize<List<ReturnLineDto>>(request.ItemsJson) ?? new();
            total += lines.Where(l => l.OrderItemId == orderItemId).Sum(l => l.Quantity);
        }
        return total;
    }

    private static object? ReadMember(object? target, string name)
    {
        Assert.NotNull(target);
        var property = target!.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
        Assert.NotNull(property);
        return property!.GetValue(target);
    }

    private static List<object> ReadList(object? target, string name)
    {
        var value = ReadMember(target, name);
        var enumerable = Assert.IsAssignableFrom<IEnumerable>(value);
        return enumerable.Cast<object>().ToList();
    }

    private static object SingleCreateLine(ViewResult view)
    {
        var lines = ReadList(view.Model, "Lines");
        var line = Assert.Single(lines);
        return line;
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
    // GET Create with a prior Pending request for 1 of 2 ordered units: the
    // view model must expose remaining = 1 (not full ordered = 2) and the prior
    // request so the form can display it.
    // -------------------------------------------------------------------------
    [Fact]
    public async Task CreateGet_WithPendingPriorRequest_ExposesRemainingQtyAndPriorRequest()
    {
        var dbPath = NewDbPath();
        try
        {
            var seeded = await SeedDeliveredOrderAsync(dbPath, orderedQty: 2, productName: "RMA008 Headphone A");
            var priorId = await AddReturnRequestAsync(dbPath, seeded, ReturnStatus.Pending, (seeded.ItemId, 1));

            await using var db = new AppDbContext(SqliteOptions(dbPath));
            var controller = BuildController(db, seeded.BuyerId);
            var result = await controller.Create(seeded.OrderId);

            var view = Assert.IsType<ViewResult>(result);
            var line = SingleCreateLine(view);
            Assert.Equal(seeded.ItemId, Convert.ToInt32(ReadMember(line, "OrderItemId")));
            Assert.Equal(2, Convert.ToInt32(ReadMember(line, "PurchasedQty")));
            Assert.Equal(1L, Convert.ToInt64(ReadMember(line, "PriorRequestedQty")));
            Assert.Equal(1, Convert.ToInt32(ReadMember(line, "RemainingQty")));
            Assert.True((bool)ReadMember(line, "CanReturn")!);

            var priors = ReadList(view.Model, "PriorRequests");
            Assert.Contains(priors, p => Convert.ToInt32(ReadMember(p, "Id")) == priorId);
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    // -------------------------------------------------------------------------
    // Only non-Rejected requests (Pending/Approved/Completed) consume the
    // returnable quantity; Rejected requests must be ignored.
    // -------------------------------------------------------------------------
    [Fact]
    public async Task CreateGet_SubtractsPendingApprovedCompleted_AndIgnoresRejected()
    {
        var dbPath = NewDbPath();
        try
        {
            var seeded = await SeedDeliveredOrderAsync(dbPath, orderedQty: 5, productName: "RMA008 Headphone B");
            await AddReturnRequestAsync(dbPath, seeded, ReturnStatus.Pending, (seeded.ItemId, 1));
            await AddReturnRequestAsync(dbPath, seeded, ReturnStatus.Approved, (seeded.ItemId, 1));
            await AddReturnRequestAsync(dbPath, seeded, ReturnStatus.Completed, (seeded.ItemId, 1));
            await AddReturnRequestAsync(dbPath, seeded, ReturnStatus.Rejected, (seeded.ItemId, 2));

            await using var db = new AppDbContext(SqliteOptions(dbPath));
            var controller = BuildController(db, seeded.BuyerId);
            var result = await controller.Create(seeded.OrderId);

            var view = Assert.IsType<ViewResult>(result);
            var line = SingleCreateLine(view);
            Assert.Equal(5, Convert.ToInt32(ReadMember(line, "PurchasedQty")));
            Assert.Equal(3L, Convert.ToInt64(ReadMember(line, "PriorRequestedQty")));
            Assert.Equal(2, Convert.ToInt32(ReadMember(line, "RemainingQty")));
            Assert.True((bool)ReadMember(line, "CanReturn")!);
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    // -------------------------------------------------------------------------
    // When prior non-rejected requests already cover the full ordered quantity,
    // the line must expose remaining = 0 / CanReturn = false so the view can
    // disable/hide it.
    // -------------------------------------------------------------------------
    [Fact]
    public async Task CreateGet_FullPriorRequest_MarksLineUnavailable()
    {
        var dbPath = NewDbPath();
        try
        {
            var seeded = await SeedDeliveredOrderAsync(dbPath, orderedQty: 2, productName: "RMA008 Headphone C");
            await AddReturnRequestAsync(dbPath, seeded, ReturnStatus.Approved, (seeded.ItemId, 2));

            await using var db = new AppDbContext(SqliteOptions(dbPath));
            var controller = BuildController(db, seeded.BuyerId);
            var result = await controller.Create(seeded.OrderId);

            var view = Assert.IsType<ViewResult>(result);
            var line = SingleCreateLine(view);
            Assert.Equal(2L, Convert.ToInt64(ReadMember(line, "PriorRequestedQty")));
            Assert.Equal(0, Convert.ToInt32(ReadMember(line, "RemainingQty")));
            Assert.False((bool)ReadMember(line, "CanReturn")!);
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    // -------------------------------------------------------------------------
    // View contract: the Create view must drive checkbox/data-max/qty max and
    // disabled state from RemainingQty (not the ordered item.Quantity) and
    // display prior requests.
    // -------------------------------------------------------------------------
    [Fact]
    public void CreateView_BindsRemainingQtyToMaxAndDisablesExhaustedRows()
    {
        var content = File.ReadAllText(ResolveRepoFile("TaiNgheVN.Web", "Views", "Returns", "Create.cshtml"));

        Assert.DoesNotContain("max=\"@item.Quantity\"", content);
        Assert.DoesNotContain("data-max=\"@item.Quantity\"", content);
        Assert.Contains("max=\"@line.RemainingQty\"", content);
        Assert.Contains("data-max=\"@line.RemainingQty\"", content);
        Assert.Contains("disabled=\"@(line.RemainingQty == 0)\"", content);
        Assert.Contains("line.PriorRequestedQty", content);
        Assert.Contains("Model.PriorRequests", content);
    }

    // -------------------------------------------------------------------------
    // POST overflow after a partial prior request: reject with an explicit
    // per-item error naming the product and remaining quantity; no new request
    // is created and no success message is shown.
    // -------------------------------------------------------------------------
    [Fact]
    public async Task CreatePost_OverflowAfterPartialPrior_ReturnsExplicitPerItemError()
    {
        var dbPath = NewDbPath();
        try
        {
            var seeded = await SeedDeliveredOrderAsync(dbPath, orderedQty: 2, productName: "RMA008 Headphone Overflow");
            await AddReturnRequestAsync(dbPath, seeded, ReturnStatus.Pending, (seeded.ItemId, 1));

            await using var db = new AppDbContext(SqliteOptions(dbPath));
            var controller = BuildController(db, seeded.BuyerId);
            var result = await controller.Create(
                seeded.OrderId,
                new Dictionary<int, int> { [seeded.ItemId] = 2 },
                "Sản phẩm bị lỗi loa trái sau khi sử dụng.");

            var error = controller.TempData["Error"] as string;
            Assert.False(string.IsNullOrWhiteSpace(error));
            Assert.Null(controller.TempData["Success"]);
            Assert.Contains(seeded.ProductName, error!);
            Assert.Contains("còn lại 1/2", error!);
            var redirect = Assert.IsType<RedirectToActionResult>(result);
            Assert.Equal(nameof(ReturnsController.Create), redirect.ActionName);

            var requests = await LoadRequestsAsync(dbPath, seeded.OrderId);
            Assert.Single(requests);
            Assert.Equal(1, TotalRequestedQty(requests, seeded.ItemId));
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    // -------------------------------------------------------------------------
    // POST on a line already fully returned by prior requests: reject with an
    // explicit per-item error stating 0 remaining; no new request is created.
    // -------------------------------------------------------------------------
    [Fact]
    public async Task CreatePost_ExhaustedLine_ReturnsExplicitZeroRemainingError()
    {
        var dbPath = NewDbPath();
        try
        {
            var seeded = await SeedDeliveredOrderAsync(dbPath, orderedQty: 2, productName: "RMA008 Headphone Exhausted");
            await AddReturnRequestAsync(dbPath, seeded, ReturnStatus.Pending, (seeded.ItemId, 2));

            await using var db = new AppDbContext(SqliteOptions(dbPath));
            var controller = BuildController(db, seeded.BuyerId);
            var result = await controller.Create(
                seeded.OrderId,
                new Dictionary<int, int> { [seeded.ItemId] = 1 },
                "Sản phẩm bị lỗi nút nguồn sau khi sử dụng.");

            var error = controller.TempData["Error"] as string;
            Assert.False(string.IsNullOrWhiteSpace(error));
            Assert.Null(controller.TempData["Success"]);
            Assert.Contains(seeded.ProductName, error!);
            Assert.Contains("còn lại 0/2", error!);
            var redirect = Assert.IsType<RedirectToActionResult>(result);
            Assert.Equal(nameof(ReturnsController.Create), redirect.ActionName);

            var requests = await LoadRequestsAsync(dbPath, seeded.OrderId);
            Assert.Single(requests);
            Assert.Equal(2, TotalRequestedQty(requests, seeded.ItemId));
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    // -------------------------------------------------------------------------
    // Regression: a request within the remaining quantity still succeeds after
    // prior requests, and a subsequent GET reflects the updated remaining qty.
    // -------------------------------------------------------------------------
    [Fact]
    public async Task CreatePost_WithinRemainingThenGet_ReflectsUpdatedRemaining()
    {
        var dbPath = NewDbPath();
        try
        {
            var seeded = await SeedDeliveredOrderAsync(dbPath, orderedQty: 2, productName: "RMA008 Headphone OK");
            await AddReturnRequestAsync(dbPath, seeded, ReturnStatus.Pending, (seeded.ItemId, 1));

            await using (var db1 = new AppDbContext(SqliteOptions(dbPath)))
            {
                var controller = BuildController(db1, seeded.BuyerId);
                var result = await controller.Create(
                    seeded.OrderId,
                    new Dictionary<int, int> { [seeded.ItemId] = 1 },
                    "Sản phẩm bị lỗi phím điều khiển trên tai nghe.",
                    "idem-rma008-within-remaining");
                Assert.False(string.IsNullOrWhiteSpace(controller.TempData["Success"] as string));
                Assert.Null(controller.TempData["Error"]);
                var redirect = Assert.IsType<RedirectToActionResult>(result);
                Assert.Equal(nameof(ReturnsController.Index), redirect.ActionName);
            }

            var requests = await LoadRequestsAsync(dbPath, seeded.OrderId);
            Assert.Equal(2, requests.Count);
            Assert.Equal(2, TotalRequestedQty(requests, seeded.ItemId));

            await using (var db2 = new AppDbContext(SqliteOptions(dbPath)))
            {
                var controller = BuildController(db2, seeded.BuyerId);
                var result = await controller.Create(seeded.OrderId);
                var view = Assert.IsType<ViewResult>(result);
                var line = SingleCreateLine(view);
                Assert.Equal(2L, Convert.ToInt64(ReadMember(line, "PriorRequestedQty")));
                Assert.Equal(0, Convert.ToInt32(ReadMember(line, "RemainingQty")));
                Assert.False((bool)ReadMember(line, "CanReturn")!);
                Assert.Equal(2, ReadList(view.Model, "PriorRequests").Count);
            }
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }
}

using System.Data.Common;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Web.Controllers;

namespace TaiNgheVN.Tests;

/// <summary>
/// Regression tests for ISSUE-RMA-002: POST /Returns/Create must serialize the
/// cumulative-quantity check with the insert (no check-then-insert race), reject
/// over-quantity requests instead of silently clamping them, and honor a form
/// idempotency key so double-submit cannot create duplicate ReturnRequests.
/// </summary>
public class AuditFix_RMA002_Tests
{
    private sealed class DummyTempDataProvider : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }

    private sealed record SeededOrder(int OrderId, int ItemId, string BuyerId);

    private sealed record ReturnLineDto(int OrderItemId, int Quantity);

    private static DbContextOptions<AppDbContext> SqliteOptions(string dbPath, params IInterceptor[] interceptors)
    {
        var builder = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={dbPath};Default Timeout=30");
        if (interceptors.Length > 0) builder.AddInterceptors(interceptors);
        return builder.Options;
    }

    /// <summary>
    /// Deterministic race amplifier for the pre-fix TOCTOU window: when a
    /// ReturnRequests query runs WITHOUT a transaction (the old check-then-insert
    /// code), both concurrent controllers are held right after their reader
    /// executes so both observe prior = 0 before either inserts. When the query
    /// runs inside the fixed serializable transaction (command.Transaction set),
    /// it is not held: SQLite's write lock already serializes the second request.
    /// </summary>
    private sealed class AsyncTwoPartyBarrier
    {
        private readonly TaskCompletionSource _bothReached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _remaining;

        public AsyncTwoPartyBarrier(int parties) => _remaining = parties;

        public async Task SignalAndWaitAsync(CancellationToken ct)
        {
            if (Interlocked.Decrement(ref _remaining) == 0)
            {
                _bothReached.TrySetResult();
                return;
            }
            await _bothReached.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
        }
    }

    private sealed class PriorReadGateInterceptor : DbCommandInterceptor
    {
        private readonly AsyncTwoPartyBarrier _barrier;

        public PriorReadGateInterceptor(AsyncTwoPartyBarrier barrier) => _barrier = barrier;

        private bool ShouldWait(DbCommand command)
            => command.Transaction is null &&
               command.CommandText.Contains("FROM \"ReturnRequests\"", StringComparison.Ordinal);

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command,
            CommandExecutedEventData eventData,
            DbDataReader result,
            CancellationToken cancellationToken = default)
        {
            if (ShouldWait(command))
                await _barrier.SignalAndWaitAsync(cancellationToken);
            return result;
        }

        public override DbDataReader ReaderExecuted(
            DbCommand command,
            CommandExecutedEventData eventData,
            DbDataReader result)
        {
            if (ShouldWait(command))
                _barrier.SignalAndWaitAsync(CancellationToken.None).GetAwaiter().GetResult();
            return result;
        }
    }

    private static string NewDbPath()
        => Path.Combine(Path.GetTempPath(), $"tainghevn-rma002-{Guid.NewGuid():N}.db");

    private static void DeleteDb(string dbPath)
    {
        SqliteConnection.ClearAllPools();
        if (File.Exists(dbPath)) File.Delete(dbPath);
    }

    private static AppUser NewUser(string fullName, string email, int points = 0) => new()
    {
        Id = Guid.NewGuid().ToString("N"),
        UserName = email,
        NormalizedUserName = email.ToUpperInvariant(),
        Email = email,
        NormalizedEmail = email.ToUpperInvariant(),
        EmailConfirmed = true,
        FullName = fullName,
        MembershipPoints = points,
        SecurityStamp = Guid.NewGuid().ToString("N"),
        ConcurrencyStamp = Guid.NewGuid().ToString("N")
    };

    private static async Task<SeededOrder> SeedDeliveredOrderAsync(string dbPath, int orderedQty, DateTime? deliveredAt = null)
    {
        await using var db = new AppDbContext(SqliteOptions(dbPath));
        await db.Database.MigrateAsync();

        var buyer = NewUser("RMA002 Buyer", $"buyer-{Guid.NewGuid():N}@rma002.test");
        db.Users.Add(buyer);

        var product = new Product { Name = "RMA002 Headphone", Price = 1_000_000, Stock = 10 };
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
            ShippingName = "RMA002 Buyer",
            ShippingAddress = "123 Test Street",
            ShippingPhone = "0901234567",
            OrderDate = (deliveredAt ?? DateTime.UtcNow.AddDays(-1))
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

        return new SeededOrder(order.Id, item.Id, buyer.Id);
    }

    private static async Task<SeededOrder> SeedSecondDeliveredOrderAsync(string dbPath, string buyerId, int orderedQty)
    {
        await using var db = new AppDbContext(SqliteOptions(dbPath));
        var product = new Product { Name = "RMA002 Headphone 2", Price = 1_000_000, Stock = 10 };
        db.Products.Add(product);
        await db.SaveChangesAsync();

        var order = new Order
        {
            UserId = buyerId,
            Status = OrderStatus.Delivered,
            Total = orderedQty * 1_000_000L,
            DiscountedTotal = orderedQty * 1_000_000L,
            ShippingFee = 0,
            PointsEarned = 0,
            ShippingName = "RMA002 Buyer",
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

        return new SeededOrder(order.Id, item.Id, buyerId);
    }

    private static async Task<int> AddReturnRequestAsync(
        string dbPath,
        SeededOrder seeded,
        params (int OrderItemId, int Quantity)[] lines)
        => await AddReturnRequestAsync(dbPath, seeded.OrderId, seeded.BuyerId, lines.Select(l => new ReturnLineDto(l.OrderItemId, l.Quantity)).ToList());

    private static async Task<int> AddReturnRequestAsync(
        string dbPath,
        int orderId,
        string userId,
        List<ReturnLineDto> lines,
        string? idempotencyKey = null)
    {
        await using var db = new AppDbContext(SqliteOptions(dbPath));
        var request = new ReturnRequest
        {
            OrderId = orderId,
            UserId = userId,
            ItemsJson = JsonSerializer.Serialize(lines),
            Reason = "Sản phẩm bị lỗi khi nhận hàng.",
            Status = ReturnStatus.Pending,
            IdempotencyKey = idempotencyKey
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
                new Claim(ClaimTypes.Name, "buyer@rma002.test")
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

    // -------------------------------------------------------------------------
    // Core race: two concurrent POST Create calls (two DbContexts) both read
    // prior = 0 in the old code and both insert full quantity. The guard must
    // serialize them so at most one succeeds and cumulative qty <= ordered qty.
    // -------------------------------------------------------------------------
    [Fact]
    public async Task Create_ConcurrentOverQuantityRequests_AtMostOneSucceedsAndTotalQtyWithinOrdered()
    {
        var dbPath = NewDbPath();
        try
        {
            var seeded = await SeedDeliveredOrderAsync(dbPath, orderedQty: 2);

            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var priorReadGate = new AsyncTwoPartyBarrier(2);
            var outcomes = new string?[2];
            var tasks = Enumerable.Range(0, 2).Select(async index =>
            {
                await using var db = new AppDbContext(
                    SqliteOptions(dbPath, new PriorReadGateInterceptor(priorReadGate)));
                var controller = BuildController(db, seeded.BuyerId);
                await start.Task;
                await controller.Create(
                    seeded.OrderId,
                    new Dictionary<int, int> { [seeded.ItemId] = 2 },
                    $"Sản phẩm bị rè khi mở âm lượng lớn (lần {index}).");
                outcomes[index] = (controller.TempData["Success"] as string) is not null
                    ? "success"
                    : (controller.TempData["Error"] as string) is not null ? "error" : "none";
            }).ToArray();

            start.SetResult();
            await Task.WhenAll(tasks);

            var requests = await LoadRequestsAsync(dbPath, seeded.OrderId);
            var totalQty = TotalRequestedQty(requests, seeded.ItemId);

            Assert.True(totalQty <= 2,
                $"Cumulative requested qty {totalQty} exceeded ordered qty 2 (requests: {requests.Count}).");
            Assert.Single(requests);
            Assert.Equal(1, outcomes.Count(o => o == "success"));
            Assert.Equal(1, outcomes.Count(o => o == "error"));
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    // -------------------------------------------------------------------------
    // Overflow: requesting more than the remaining returnable quantity must be
    // rejected with a clear error, not silently clamped to the remaining amount.
    // -------------------------------------------------------------------------
    [Fact]
    public async Task Create_RequestExceedingRemainingQuantity_IsRejectedNotSilentlyClamped()
    {
        var dbPath = NewDbPath();
        try
        {
            var seeded = await SeedDeliveredOrderAsync(dbPath, orderedQty: 2);
            await AddReturnRequestAsync(dbPath, seeded, (seeded.ItemId, 1));

            await using var db = new AppDbContext(SqliteOptions(dbPath));
            var controller = BuildController(db, seeded.BuyerId);
            var result = await controller.Create(
                seeded.OrderId,
                new Dictionary<int, int> { [seeded.ItemId] = 2 },
                "Sản phẩm bị lỗi loa trái sau khi sử dụng.");

            Assert.False(string.IsNullOrWhiteSpace(controller.TempData["Error"] as string));
            Assert.Null(controller.TempData["Success"]);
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

    [Fact]
    public async Task Create_RequestExceedingOrderedQuantityWithoutPrior_IsRejectedNotClamped()
    {
        var dbPath = NewDbPath();
        try
        {
            var seeded = await SeedDeliveredOrderAsync(dbPath, orderedQty: 2);

            await using var db = new AppDbContext(SqliteOptions(dbPath));
            var controller = BuildController(db, seeded.BuyerId);
            var result = await controller.Create(
                seeded.OrderId,
                new Dictionary<int, int> { [seeded.ItemId] = 5 },
                "Sản phẩm bị lỗi loa trái sau khi sử dụng.");

            Assert.False(string.IsNullOrWhiteSpace(controller.TempData["Error"] as string));
            Assert.Null(controller.TempData["Success"]);
            var redirect = Assert.IsType<RedirectToActionResult>(result);
            Assert.Equal(nameof(ReturnsController.Create), redirect.ActionName);
            Assert.Empty(await LoadRequestsAsync(dbPath, seeded.OrderId));
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    // -------------------------------------------------------------------------
    // Regression guard: a legitimate request fitting inside the remaining
    // quantity (after a prior partial request) must still succeed.
    // -------------------------------------------------------------------------
    [Fact]
    public async Task Create_PartialQuantityWithinRemaining_Succeeds()
    {
        var dbPath = NewDbPath();
        try
        {
            var seeded = await SeedDeliveredOrderAsync(dbPath, orderedQty: 2);
            await AddReturnRequestAsync(dbPath, seeded, (seeded.ItemId, 1));

            await using var db = new AppDbContext(SqliteOptions(dbPath));
            var controller = BuildController(db, seeded.BuyerId);
            var result = await controller.Create(
                seeded.OrderId,
                new Dictionary<int, int> { [seeded.ItemId] = 1 },
                "Sản phẩm bị lỗi phím điều khiển trên tai nghe.");

            Assert.False(string.IsNullOrWhiteSpace(controller.TempData["Success"] as string));
            Assert.Null(controller.TempData["Error"]);
            var redirect = Assert.IsType<RedirectToActionResult>(result);
            Assert.Equal(nameof(ReturnsController.Index), redirect.ActionName);

            var requests = await LoadRequestsAsync(dbPath, seeded.OrderId);
            Assert.Equal(2, requests.Count);
            Assert.Equal(2, TotalRequestedQty(requests, seeded.ItemId));
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    // -------------------------------------------------------------------------
    // Idempotency: concurrent double-submit with the same form key must create
    // exactly one request (partial qty so the qty cap alone would allow two).
    // -------------------------------------------------------------------------
    [Fact]
    public async Task Create_ConcurrentDoubleSubmitWithSameIdempotencyKey_CreatesSingleRequest()
    {
        var dbPath = NewDbPath();
        try
        {
            var seeded = await SeedDeliveredOrderAsync(dbPath, orderedQty: 2);
            const string key = "idem-rma002-concurrent";

            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var results = new IActionResult?[2];
            var outcomes = new string?[2];
            var tasks = Enumerable.Range(0, 2).Select(async index =>
            {
                await using var db = new AppDbContext(SqliteOptions(dbPath));
                var controller = BuildController(db, seeded.BuyerId);
                await start.Task;
                results[index] = await controller.Create(
                    seeded.OrderId,
                    new Dictionary<int, int> { [seeded.ItemId] = 1 },
                    "Sản phẩm bị lỗi nút nguồn sau khi sử dụng.",
                    key);
                outcomes[index] = (controller.TempData["Success"] as string) is not null
                    ? "success"
                    : (controller.TempData["Error"] as string) is not null ? "error" : "none";
            }).ToArray();

            start.SetResult();
            await Task.WhenAll(tasks);

            var requests = await LoadRequestsAsync(dbPath, seeded.OrderId);
            Assert.Single(requests);
            Assert.Equal(1, TotalRequestedQty(requests, seeded.ItemId));
            Assert.Equal(key, requests[0].IdempotencyKey);
            Assert.All(results, r =>
            {
                var redirect = Assert.IsType<RedirectToActionResult>(r);
                Assert.Equal(nameof(ReturnsController.Index), redirect.ActionName);
            });
            Assert.Equal(2, outcomes.Count(o => o == "success"));
            Assert.DoesNotContain("error", outcomes);
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    [Fact]
    public async Task Create_SequentialResubmitSameIdempotencyKey_DoesNotCreateDuplicate()
    {
        var dbPath = NewDbPath();
        try
        {
            var seeded = await SeedDeliveredOrderAsync(dbPath, orderedQty: 2);
            const string key = "idem-rma002-sequential";

            await using (var db1 = new AppDbContext(SqliteOptions(dbPath)))
            {
                var first = BuildController(db1, seeded.BuyerId);
                await first.Create(
                    seeded.OrderId,
                    new Dictionary<int, int> { [seeded.ItemId] = 2 },
                    "Sản phẩm bị lỗi loa phải sau khi sử dụng.",
                    key);
                Assert.False(string.IsNullOrWhiteSpace(first.TempData["Success"] as string));
            }

            await using (var db2 = new AppDbContext(SqliteOptions(dbPath)))
            {
                var replay = BuildController(db2, seeded.BuyerId);
                var result = await replay.Create(
                    seeded.OrderId,
                    new Dictionary<int, int> { [seeded.ItemId] = 2 },
                    "Sản phẩm bị lỗi loa phải sau khi sử dụng.",
                    key);
                Assert.False(string.IsNullOrWhiteSpace(replay.TempData["Success"] as string));
                Assert.Null(replay.TempData["Error"]);
                var redirect = Assert.IsType<RedirectToActionResult>(result);
                Assert.Equal(nameof(ReturnsController.Index), redirect.ActionName);
            }

            var requests = await LoadRequestsAsync(dbPath, seeded.OrderId);
            Assert.Single(requests);
            Assert.Equal(2, TotalRequestedQty(requests, seeded.ItemId));
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    [Fact]
    public async Task Create_SameIdempotencyKeyReusedForDifferentOrder_IsRejected()
    {
        var dbPath = NewDbPath();
        try
        {
            var firstOrder = await SeedDeliveredOrderAsync(dbPath, orderedQty: 2);
            var secondOrder = await SeedSecondDeliveredOrderAsync(dbPath, firstOrder.BuyerId, orderedQty: 2);
            const string key = "idem-rma002-reuse";

            await using (var db1 = new AppDbContext(SqliteOptions(dbPath)))
            {
                var first = BuildController(db1, firstOrder.BuyerId);
                await first.Create(
                    firstOrder.OrderId,
                    new Dictionary<int, int> { [firstOrder.ItemId] = 1 },
                    "Sản phẩm bị lỗi loa trái sau khi sử dụng.",
                    key);
                Assert.False(string.IsNullOrWhiteSpace(first.TempData["Success"] as string));
            }

            await using (var db2 = new AppDbContext(SqliteOptions(dbPath)))
            {
                var reuse = BuildController(db2, firstOrder.BuyerId);
                var result = await reuse.Create(
                    secondOrder.OrderId,
                    new Dictionary<int, int> { [secondOrder.ItemId] = 1 },
                    "Sản phẩm bị lỗi loa trái sau khi sử dụng.",
                    key);
                Assert.False(string.IsNullOrWhiteSpace(reuse.TempData["Error"] as string));
                Assert.Null(reuse.TempData["Success"]);
                var redirect = Assert.IsType<RedirectToActionResult>(result);
                Assert.Equal(nameof(ReturnsController.Create), redirect.ActionName);
            }

            Assert.Single(await LoadRequestsAsync(dbPath, firstOrder.OrderId));
            Assert.Empty(await LoadRequestsAsync(dbPath, secondOrder.OrderId));
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    [Fact]
    public async Task CreateGet_IssuesFreshIdempotencyKeyPerRender()
    {
        var dbPath = NewDbPath();
        try
        {
            var seeded = await SeedDeliveredOrderAsync(dbPath, orderedQty: 2);

            string key1, key2;
            await using (var db = new AppDbContext(SqliteOptions(dbPath)))
            {
                var controller = BuildController(db, seeded.BuyerId);
                var result1 = await controller.Create(seeded.OrderId);
                Assert.IsType<ViewResult>(result1);
                key1 = controller.ViewData["IdempotencyKey"] as string ?? "";
                var result2 = await controller.Create(seeded.OrderId);
                Assert.IsType<ViewResult>(result2);
                key2 = controller.ViewData["IdempotencyKey"] as string ?? "";
            }

            Assert.False(string.IsNullOrWhiteSpace(key1));
            Assert.False(string.IsNullOrWhiteSpace(key2));
            Assert.NotEqual(key1, key2);
            Assert.True(key1.Length <= 64 && key2.Length <= 64);
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    [Fact]
    public async Task IdempotencyKey_UniqueIndex_RejectsDuplicateForSameUser_AllowsMultipleNulls()
    {
        var dbPath = NewDbPath();
        try
        {
            var seeded = await SeedDeliveredOrderAsync(dbPath, orderedQty: 2);
            var lines = new List<ReturnLineDto> { new(seeded.ItemId, 1) };

            await AddReturnRequestAsync(dbPath, seeded.OrderId, seeded.BuyerId, lines, idempotencyKey: "idem-unique-1");

            await Assert.ThrowsAsync<DbUpdateException>(async () =>
                await AddReturnRequestAsync(dbPath, seeded.OrderId, seeded.BuyerId, lines, idempotencyKey: "idem-unique-1"));

            // Existing/null keys must not collide under the unique index (SQLite treats NULLs as distinct).
            await AddReturnRequestAsync(dbPath, seeded.OrderId, seeded.BuyerId, lines);
            await AddReturnRequestAsync(dbPath, seeded.OrderId, seeded.BuyerId, lines);
            Assert.Equal(3, (await LoadRequestsAsync(dbPath, seeded.OrderId)).Count);
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }
}

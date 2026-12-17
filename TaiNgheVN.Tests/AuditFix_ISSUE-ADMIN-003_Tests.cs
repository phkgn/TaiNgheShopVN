using System.Data.Common;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TaiNgheVN.Core;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Web.Areas.Admin.Controllers;
using TaiNgheVN.Web.Areas.Admin.Models;
using TaiNgheVN.Web.Hubs;
using TaiNgheVN.Web.Services;

namespace TaiNgheVN.Tests;

/// <summary>
/// Regression tests for ISSUE-ADMIN-003: DashboardController must aggregate and
/// bound its order reads in SQL instead of materializing the entire order history
/// (with OrderItems/Product) on every Dashboard render or RevenueData request.
/// </summary>
public class AuditFix_ISSUE_ADMIN_003_Tests
{
    private static (SqliteConnection Connection, AppDbContext Db, SqlCaptureInterceptor Interceptor) CreateSqliteDb()
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();
        var interceptor = new SqlCaptureInterceptor();
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(connection)
            .AddInterceptors(interceptor)
            .Options;
        var db = new AppDbContext(options);
        db.Database.EnsureCreated();
        return (connection, db, interceptor);
    }

    private static DateTime LocalNoonUtc(DateTime localDate)
        => DateTime.SpecifyKind(localDate.Date.AddHours(12), DateTimeKind.Local).ToUniversalTime();

    private static DateTime LocalUtc(DateTime localDate, int minutesOffset = 0)
        => LocalNoonUtc(localDate).AddMinutes(minutesOffset);

    private static DashboardController CreateController(AppDbContext db)
    {
        var userManager = CreateUserManager(db);
        return new DashboardController(db, userManager, new NoopAdminHubContext(), new StockService(db));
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

    private static Order NewOrder(DateTime orderDateUtc, OrderStatus status, long discountedTotal, string name = "Test Customer")
        => new()
        {
            OrderDate = orderDateUtc,
            Status = status,
            DiscountedTotal = discountedTotal,
            Total = discountedTotal,
            ShippingName = name,
            ShippingAddress = "Test Address",
            ShippingPhone = "0900000000"
        };

    private static OrderItem NewItem(int productId, int quantity, long unitPrice)
        => new()
        {
            ProductId = productId,
            Quantity = quantity,
            UnitPrice = unitPrice
        };

    // -------------------------------------------------------------------------
    // 1. Index must not materialize all orders/order items: cohort/status/today
    //    totals are SQL aggregates, best sellers aggregate columns, recent orders
    //    are capped to 10, and the dashboard values keep the documented semantics.
    // -------------------------------------------------------------------------
    [Fact]
    public async Task Index_PushesAggregatesToSql_AndBoundsOrderReads()
    {
        var (connection, db, interceptor) = CreateSqliteDb();
        await using var _ = db;
        using var __ = connection;

        db.Products.AddRange(
            new Product { Id = 101, Name = "Headphone One", Price = 10_000, Stock = 10 },
            new Product { Id = 102, Name = "Headphone Two", Price = 50_000, Stock = 10 });
        await db.SaveChangesAsync();

        var localToday = DateTime.UtcNow.ToLocalFromUtc().Date;

        var todayConfirmed = NewOrder(LocalUtc(localToday, 1), OrderStatus.Confirmed, 100_000);
        todayConfirmed.OrderItems.Add(NewItem(101, 2, 10_000));

        var todayDelivered = NewOrder(LocalUtc(localToday, 2), OrderStatus.Delivered, 200_000);
        todayDelivered.OrderItems.Add(NewItem(101, 1, 10_000));
        todayDelivered.OrderItems.Add(NewItem(102, 1, 50_000));

        var todayPending = NewOrder(LocalUtc(localToday, 3), OrderStatus.Pending, 900_000);
        todayPending.OrderItems.Add(NewItem(102, 99, 50_000));

        var todayCancelled = NewOrder(LocalUtc(localToday, 4), OrderStatus.Cancelled, 800_000);
        var yesterdayShipped = NewOrder(LocalUtc(localToday.AddDays(-1), 1), OrderStatus.Shipped, 300_000);
        var yesterdayProcessing = NewOrder(LocalUtc(localToday.AddDays(-1), 2), OrderStatus.Processing, 150_000);
        var tenDaysConfirmed = NewOrder(LocalUtc(localToday.AddDays(-10)), OrderStatus.Confirmed, 400_000);
        var fortyFiveDaysDelivered = NewOrder(LocalUtc(localToday.AddDays(-45)), OrderStatus.Delivered, 500_000);
        var twoYearsConfirmed = NewOrder(LocalUtc(localToday.AddDays(-730)), OrderStatus.Confirmed, 600_000);
        twoYearsConfirmed.OrderItems.Add(NewItem(102, 3, 50_000));

        db.Orders.AddRange(
            todayConfirmed, todayDelivered, todayPending, todayCancelled,
            yesterdayShipped, yesterdayProcessing, tenDaysConfirmed,
            fortyFiveDaysDelivered, twoYearsConfirmed);

        // Older filler orders ensure RecentOrders really is capped at 10 and prove
        // that the dashboard does not load them all just to sort in memory.
        for (var i = 0; i < 5; i++)
        {
            db.Orders.Add(NewOrder(LocalUtc(localToday.AddDays(-1000 - i)), OrderStatus.Pending, 0, $"Old {i}"));
        }

        await db.SaveChangesAsync();
        var expectedNewestId = todayCancelled.Id; // today 12:04 local is the newest order
        interceptor.Clear();

        var controller = CreateController(db);
        var result = await controller.Index();
        var vm = Assert.IsType<DashboardViewModel>(Assert.IsType<ViewResult>(result).Model);

        // Revenue cohort: Confirmed/Processing/Shipped/Delivered only.
        Assert.Equal(7, vm.TotalOrders);
        Assert.Equal(2_250_000, vm.TotalRevenue);
        Assert.Equal(2, vm.TodayOrders);
        Assert.Equal(300_000, vm.TodayRevenue);

        // Status breakdown still counts every status, including the 5 old pending fillers.
        Assert.Equal(6, vm.PendingOrders);
        Assert.Equal(3, vm.ConfirmedOrders);
        Assert.Equal(1, vm.ProcessingOrders);
        Assert.Equal(1, vm.ShippedOrders);
        Assert.Equal(2, vm.DeliveredOrders);
        Assert.Equal(1, vm.CancelledOrders);

        // 30-day chart: today, yesterday and 10 days ago; 45d/2y excluded.
        Assert.Equal(1_150_000, vm.RevenueChartData.Sum(p => p.Amount));
        Assert.Equal(5, vm.RevenueChartData.Sum(p => p.OrderCount));
        Assert.Equal(300_000, vm.RevenueChartData[^1].Amount);
        Assert.Equal(2, vm.RevenueChartData[^1].OrderCount);
        Assert.Equal(450_000, vm.RevenueChartData[^2].Amount);
        Assert.Equal(2, vm.RevenueChartData[^2].OrderCount);

        // Best sellers aggregate the revenue cohort across all time; Pending item is ignored.
        Assert.Equal(2, vm.BestSellers.Count);
        Assert.Equal(102, vm.BestSellers[0].ProductId);
        Assert.Equal(4, vm.BestSellers[0].TotalQuantity);
        Assert.Equal(200_000, vm.BestSellers[0].TotalRevenue);
        Assert.Equal("Headphone Two", vm.BestSellers[0].ProductName);
        Assert.Equal(101, vm.BestSellers[1].ProductId);
        Assert.Equal(3, vm.BestSellers[1].TotalQuantity);
        Assert.Equal(30_000, vm.BestSellers[1].TotalRevenue);

        // Recent orders are capped at 10 and ordered newest first.
        Assert.Equal(10, vm.RecentOrders.Count);
        Assert.Equal(expectedNewestId, vm.RecentOrders[0].Id);
        Assert.True(vm.RecentOrders.Zip(vm.RecentOrders.Skip(1), (a, b) => a.OrderDate >= b.OrderDate).All(x => x));

        var commands = interceptor.Commands;
        var orderCommands = commands.Where(c => Regex.IsMatch(c, @"""Orders""")).ToList();

        // Aggregation must happen in SQL, not in memory.
        Assert.Contains(orderCommands, c => Regex.IsMatch(c, @"GROUP\s+BY\s+.*""Status""", RegexOptions.IgnoreCase));
        Assert.Contains(orderCommands, c => Regex.IsMatch(c, @"SUM\s*\(", RegexOptions.IgnoreCase));
        Assert.Contains(orderCommands, c => Regex.IsMatch(c, @"COUNT\s*\(", RegexOptions.IgnoreCase));

        // No raw full-order read is allowed without a LIMIT (the old Dashboard loaded every order).
        Assert.DoesNotContain(orderCommands, c =>
            c.Contains("\"ShippingAddress\"", StringComparison.Ordinal) &&
            !Regex.IsMatch(c, @"\bLIMIT\b", RegexOptions.IgnoreCase));

        // OrderItems may only be read by aggregates or bounded LIMIT queries.
        var orderItemCommands = commands
            .Where(c => c.Contains("\"OrderItems\"", StringComparison.Ordinal))
            .ToList();
        Assert.NotEmpty(orderItemCommands);
        Assert.DoesNotContain(orderItemCommands, c =>
            !Regex.IsMatch(c, @"SUM\s*\(", RegexOptions.IgnoreCase) &&
            !Regex.IsMatch(c, @"\bLIMIT\b", RegexOptions.IgnoreCase));
    }

    // -------------------------------------------------------------------------
    // 2. RevenueData must filter the requested window in SQL and project only
    //    the columns needed for the series, for both day and month ranges.
    // -------------------------------------------------------------------------
    [Fact]
    public async Task RevenueData_FiltersWindowInSql_AndProjectsMinimalColumns()
    {
        var (connection, db, interceptor) = CreateSqliteDb();
        await using var _ = db;
        using var __ = connection;

        var localToday = DateTime.UtcNow.ToLocalFromUtc().Date;

        db.Orders.AddRange(
            NewOrder(LocalNoonUtc(localToday), OrderStatus.Confirmed, 100_000),
            NewOrder(LocalNoonUtc(localToday.AddDays(-29)), OrderStatus.Delivered, 300_000),
            NewOrder(LocalNoonUtc(localToday.AddDays(-30)), OrderStatus.Delivered, 999_000),
            NewOrder(LocalNoonUtc(localToday.AddDays(-100)), OrderStatus.Confirmed, 888_000),
            NewOrder(LocalNoonUtc(localToday.AddDays(-400)), OrderStatus.Delivered, 777_000),
            NewOrder(LocalNoonUtc(localToday), OrderStatus.Pending, 900_000));
        await db.SaveChangesAsync();

        var controller = CreateController(db);

        // ---- 30d ----
        interceptor.Clear();
        var result30 = await controller.RevenueData("30d");
        var json30 = Assert.IsType<JsonResult>(result30);
        var doc30 = JsonDocument.Parse(JsonSerializer.Serialize(json30.Value, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        }));
        Assert.Equal(400_000, doc30.RootElement.GetProperty("total").GetInt64());
        Assert.Equal(30, doc30.RootElement.GetProperty("points").GetArrayLength());

        var sql30 = Assert.Single(interceptor.Commands, c => c.Contains("\"Orders\"", StringComparison.Ordinal));
        Assert.Matches(@"""OrderDate""\s*>=", sql30);
        Assert.Matches(@"""OrderDate""\s*<", sql30);
        Assert.Contains("\"Status\"", sql30);
        Assert.DoesNotContain("\"ShippingAddress\"", sql30);
        Assert.DoesNotContain("\"ShippingName\"", sql30);
        Assert.DoesNotContain("\"OrderItems\"", sql30);

        // ---- 12m ----
        interceptor.Clear();
        var result12 = await controller.RevenueData("12m");
        var json12 = Assert.IsType<JsonResult>(result12);
        var doc12 = JsonDocument.Parse(JsonSerializer.Serialize(json12.Value, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        }));
        // Includes today-100d (888k) and excludes today-400d (777k) and Pending.
        Assert.Equal(2_287_000, doc12.RootElement.GetProperty("total").GetInt64());
        Assert.Equal(12, doc12.RootElement.GetProperty("points").GetArrayLength());

        var sql12 = Assert.Single(interceptor.Commands, c => c.Contains("\"Orders\"", StringComparison.Ordinal));
        Assert.Matches(@"""OrderDate""\s*>=", sql12);
        Assert.Matches(@"""OrderDate""\s*<", sql12);
        Assert.Contains("\"Status\"", sql12);
        Assert.DoesNotContain("\"ShippingAddress\"", sql12);
        Assert.DoesNotContain("\"ShippingName\"", sql12);
        Assert.DoesNotContain("\"OrderItems\"", sql12);
    }

    private sealed class SqlCaptureInterceptor : DbCommandInterceptor
    {
        private readonly List<string> _commands = new();

        public IReadOnlyList<string> Commands
        {
            get
            {
                lock (_commands) return _commands.ToList();
            }
        }

        public void Clear()
        {
            lock (_commands) _commands.Clear();
        }

        private void Capture(DbCommand command)
        {
            lock (_commands) _commands.Add(command.CommandText);
        }

        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
        {
            Capture(command);
            return result;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Capture(command);
            return new ValueTask<InterceptionResult<DbDataReader>>(result);
        }

        public override InterceptionResult<object> ScalarExecuting(
            DbCommand command, CommandEventData eventData, InterceptionResult<object> result)
        {
            Capture(command);
            return result;
        }

        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<object> result,
            CancellationToken cancellationToken = default)
        {
            Capture(command);
            return new ValueTask<InterceptionResult<object>>(result);
        }
    }

    private sealed class NoopClientProxy : IClientProxy
    {
        public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }

    private sealed class NoopHubClients : IHubClients
    {
        private static readonly NoopClientProxy Proxy = new();
        public IClientProxy All => Proxy;
        public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => Proxy;
        public IClientProxy Client(string connectionId) => Proxy;
        public IClientProxy Clients(IReadOnlyList<string> connectionIds) => Proxy;
        public IClientProxy Group(string groupName) => Proxy;
        public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => Proxy;
        public IClientProxy Groups(IReadOnlyList<string> groupNames) => Proxy;
        public IClientProxy User(string userId) => Proxy;
        public IClientProxy Users(IReadOnlyList<string> userIds) => Proxy;
    }

    private sealed class NoopGroupManager : IGroupManager
    {
        public Task AddToGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
        public Task RemoveFromGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }

    private sealed class NoopAdminHubContext : IHubContext<AdminHub>
    {
        public IHubClients Clients { get; } = new NoopHubClients();
        public IGroupManager Groups { get; } = new NoopGroupManager();
    }
}


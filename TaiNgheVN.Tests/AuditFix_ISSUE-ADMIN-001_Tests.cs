using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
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
/// Regression tests for ISSUE-ADMIN-001: Dashboard order-count KPIs must use the
/// documented revenue cohort (Confirmed/Processing/Shipped/Delivered) on the same
/// local-date boundaries as TodayRevenue and RevenueChartData.OrderCount.
/// </summary>
public class AuditFix_ISSUE_ADMIN_001_Tests
{
    private static (SqliteConnection Connection, AppDbContext Db) CreateSqliteDb()
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(connection)
            .Options;
        var db = new AppDbContext(options);
        db.Database.EnsureCreated();
        return (connection, db);
    }

    private static DateTime LocalNoonUtc(DateTime localDate)
        => DateTime.SpecifyKind(localDate.Date.AddHours(12), DateTimeKind.Local).ToUniversalTime();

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

    private static Order NewOrder(DateTime orderDateUtc, OrderStatus status, long discountedTotal)
        => new()
        {
            OrderDate = orderDateUtc,
            Status = status,
            DiscountedTotal = discountedTotal,
            Total = discountedTotal,
            ShippingName = "Test Customer",
            ShippingAddress = "Test Address",
            ShippingPhone = "0900000000"
        };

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

    // -------------------------------------------------------------------------
    // 1. Index must use revenue cohort for TotalOrders/TodayOrders, and today
    //    counts must match the last RevenueChartData point (same local day).
    // -------------------------------------------------------------------------
    [Fact]
    public async Task Index_OrderCountKpis_UseRevenueCohort_AndMatchTodayChartPoint()
    {
        var (connection, db) = CreateSqliteDb();
        await using var _ = db;
        using var __ = connection;

        var localToday = DateTime.UtcNow.ToLocalFromUtc().Date;
        var todayUtc = LocalNoonUtc(localToday);
        var yesterdayUtc = LocalNoonUtc(localToday.AddDays(-1));
        var olderUtc = LocalNoonUtc(localToday.AddDays(-40));

        db.Orders.AddRange(
            NewOrder(todayUtc, OrderStatus.Pending, 900_000),
            NewOrder(todayUtc, OrderStatus.Cancelled, 800_000),
            NewOrder(todayUtc, OrderStatus.Confirmed, 100_000),
            NewOrder(todayUtc, OrderStatus.Processing, 200_000),
            NewOrder(todayUtc, OrderStatus.Shipped, 300_000),
            NewOrder(todayUtc, OrderStatus.Delivered, 400_000),
            NewOrder(yesterdayUtc, OrderStatus.Pending, 999_000),
            NewOrder(yesterdayUtc, OrderStatus.Delivered, 500_000),
            NewOrder(olderUtc, OrderStatus.Delivered, 700_000));
        await db.SaveChangesAsync();

        var controller = CreateController(db);
        var result = await controller.Index();
        var vm = Assert.IsType<DashboardViewModel>(Assert.IsType<ViewResult>(result).Model);

        // Lifetime revenue cohort: 4 today + 1 yesterday + 1 older = 6 orders, 2,200,000.
        Assert.Equal(6, vm.TotalOrders);
        Assert.Equal(2_200_000, vm.TotalRevenue);

        // Today revenue cohort: 4 orders, 1,000,000 (excludes Pending 900k + Cancelled 800k).
        Assert.Equal(4, vm.TodayOrders);
        Assert.Equal(1_000_000, vm.TodayRevenue);

        // Status breakdown still reports every status.
        Assert.Equal(2, vm.PendingOrders);
        Assert.Equal(1, vm.CancelledOrders);

        // Chart last point is local today and must carry the same count/revenue as the KPI.
        var todayPoint = vm.RevenueChartData.Last();
        Assert.Equal(localToday.ToString("dd/MM"), todayPoint.Date);
        Assert.Equal(vm.TodayOrders, todayPoint.OrderCount);
        Assert.Equal(vm.TodayRevenue, todayPoint.Amount);
        Assert.Equal(4, todayPoint.OrderCount);
        Assert.Equal(1_000_000, todayPoint.Amount);

        var yesterdayPoint = vm.RevenueChartData[^2];
        Assert.Equal(1, yesterdayPoint.OrderCount);
        Assert.Equal(500_000, yesterdayPoint.Amount);
    }

    // -------------------------------------------------------------------------
    // 2. A day containing only Pending/Cancelled orders must show 0 valid orders
    //    on both the KPI card model and the chart point (not inflated counts).
    // -------------------------------------------------------------------------
    [Fact]
    public async Task Index_TodayOnlyPendingAndCancelled_ReportsZeroOrdersAndZeroRevenue()
    {
        var (connection, db) = CreateSqliteDb();
        await using var _ = db;
        using var __ = connection;

        var localToday = DateTime.UtcNow.ToLocalFromUtc().Date;
        var todayUtc = LocalNoonUtc(localToday);

        db.Orders.AddRange(
            NewOrder(todayUtc, OrderStatus.Pending, 500_000),
            NewOrder(todayUtc, OrderStatus.Cancelled, 600_000));
        await db.SaveChangesAsync();

        var controller = CreateController(db);
        var result = await controller.Index();
        var vm = Assert.IsType<DashboardViewModel>(Assert.IsType<ViewResult>(result).Model);

        Assert.Equal(0, vm.TotalOrders);
        Assert.Equal(0, vm.TotalRevenue);
        Assert.Equal(0, vm.TodayOrders);
        Assert.Equal(0, vm.TodayRevenue);
        Assert.Equal(1, vm.PendingOrders);
        Assert.Equal(1, vm.CancelledOrders);

        var todayPoint = vm.RevenueChartData.Last();
        Assert.Equal(0, todayPoint.OrderCount);
        Assert.Equal(0, todayPoint.Amount);
    }

    // -------------------------------------------------------------------------
    // 3. BuildRevenueSeries itself enforces the revenue cohort even when given
    //    mixed statuses, so chart order counts cannot drift from revenue totals.
    // -------------------------------------------------------------------------
    [Fact]
    public void BuildRevenueSeries_MixedStatuses_CountsOnlyRevenueCohort()
    {
        var today = new DateTime(2026, 12, 16);
        var todayUtc = LocalNoonUtc(today);
        var orders = new[]
        {
            NewOrder(todayUtc, OrderStatus.Pending, 900_000),
            NewOrder(todayUtc, OrderStatus.Cancelled, 800_000),
            NewOrder(todayUtc, OrderStatus.Confirmed, 100_000),
            NewOrder(todayUtc, OrderStatus.Processing, 200_000),
            NewOrder(todayUtc, OrderStatus.Shipped, 300_000),
            NewOrder(todayUtc, OrderStatus.Delivered, 400_000)
        };

        var series = DashboardController.BuildRevenueSeries(orders, today, "30d");

        var todayPoint = series.Last();
        Assert.Equal(1_000_000, todayPoint.Amount);
        Assert.Equal(4, todayPoint.OrderCount);
        Assert.Equal(1_000_000, series.Sum(p => p.Amount));
        Assert.Equal(4, series.Sum(p => p.OrderCount));
    }

    // -------------------------------------------------------------------------
    // 4. RevenueData: status inclusion and 30-day local-date range boundaries.
    // -------------------------------------------------------------------------
    [Fact]
    public async Task RevenueData_ExcludesNonRevenueStatuses_AndApplies30DayLocalRange()
    {
        var (connection, db) = CreateSqliteDb();
        await using var _ = db;
        using var __ = connection;

        var localToday = DateTime.UtcNow.ToLocalFromUtc().Date;
        db.Orders.AddRange(
            NewOrder(LocalNoonUtc(localToday), OrderStatus.Pending, 900_000),
            NewOrder(LocalNoonUtc(localToday), OrderStatus.Cancelled, 800_000),
            NewOrder(LocalNoonUtc(localToday), OrderStatus.Confirmed, 100_000),
            NewOrder(LocalNoonUtc(localToday), OrderStatus.Delivered, 200_000),
            NewOrder(LocalNoonUtc(localToday.AddDays(-29)), OrderStatus.Shipped, 300_000),
            NewOrder(LocalNoonUtc(localToday.AddDays(-30)), OrderStatus.Delivered, 999_000));
        await db.SaveChangesAsync();

        var controller = CreateController(db);
        var result = await controller.RevenueData("30d");
        var jsonResult = Assert.IsType<JsonResult>(result);
        var json = JsonSerializer.Serialize(jsonResult.Value,
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        using var doc = JsonDocument.Parse(json);

        Assert.Equal("30d", doc.RootElement.GetProperty("range").GetString());
        Assert.Equal(600_000, doc.RootElement.GetProperty("total").GetInt64());

        var points = doc.RootElement.GetProperty("points");
        Assert.Equal(30, points.GetArrayLength());

        var lastPoint = points[points.GetArrayLength() - 1];
        Assert.Equal(300_000, lastPoint.GetProperty("amount").GetInt64());
        Assert.Equal(2, lastPoint.GetProperty("orderCount").GetInt32());

        var oldestIncludedPoint = points[0];
        Assert.Equal(300_000, oldestIncludedPoint.GetProperty("amount").GetInt64());
        Assert.Equal(1, oldestIncludedPoint.GetProperty("orderCount").GetInt32());
    }
}

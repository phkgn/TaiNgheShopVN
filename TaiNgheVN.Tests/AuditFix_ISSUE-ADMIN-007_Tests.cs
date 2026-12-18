using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using TaiNgheVN.Core;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Web.Areas.Admin.Controllers;
using TaiNgheVN.Web.Services;

namespace TaiNgheVN.Tests;

/// <summary>
/// Regression tests for ISSUE-ADMIN-007: analytics day boundaries (Dashboard chart,
/// Dashboard "today", Reports range filtering/grouping) must use the fixed Vietnam
/// business timezone (UTC+7) instead of the server process local timezone, so results
/// are identical on UTC Windows/CI/Linux and on a VN machine.
/// </summary>
public class AuditFix_ISSUE_ADMIN_007_Tests
{
    // Explicit UTC instants around Vietnam midnight on 2026-12-17/18 (UTC+7).
    private static readonly DateTime Vn17LastMinuteUtc = new(2026, 12, 17, 16, 59, 0, DateTimeKind.Utc);
    private static readonly DateTime Vn18FirstMinuteUtc = new(2026, 12, 17, 17, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Vn18EveningUtc = new(2026, 12, 17, 18, 30, 0, DateTimeKind.Utc);

    private static async Task<TestEnv> CreateEnvAsync()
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

    private static ReportsController CreateController(AppDbContext db) =>
        new(db, new ReportExporter())
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

    private static Order NewOrder(DateTime orderDateUtc, long total, OrderStatus status = OrderStatus.Confirmed) =>
        new()
        {
            OrderDate = orderDateUtc,
            Status = status,
            DiscountedTotal = total,
            Total = total,
            ShippingName = "Timezone Customer",
            ShippingAddress = "Test Address",
            ShippingPhone = "0900000000"
        };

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

    [Fact]
    public void ToLocalFromUtc_UsesFixedVietnamUtcPlus7_ForExplicitUtcInstants()
    {
        Assert.Equal(new DateTime(2026, 12, 17, 23, 59, 0), Vn17LastMinuteUtc.ToLocalFromUtc());
        Assert.Equal(new DateTime(2026, 12, 18, 0, 0, 0), Vn18FirstMinuteUtc.ToLocalFromUtc());
        Assert.Equal(new DateTime(2026, 12, 18, 1, 30, 0), Vn18EveningUtc.ToLocalFromUtc());
        Assert.Equal(new DateTime(2026, 12, 17), Vn17LastMinuteUtc.ToLocalFromUtc().Date);
        Assert.Equal(new DateTime(2026, 12, 18), Vn18FirstMinuteUtc.ToLocalFromUtc().Date);
        Assert.Equal(Vn17LastMinuteUtc.UtcToStoreLocal(), Vn17LastMinuteUtc.ToLocalFromUtc());
    }

    [Fact]
    public void BuildRevenueSeries_BucketsOrdersByVietnamDate_AcrossVnMidnight()
    {
        var today = new DateTime(2026, 12, 18);
        var orders = new[]
        {
            new Order { Status = OrderStatus.Delivered, OrderDate = Vn17LastMinuteUtc, DiscountedTotal = 100_000 },
            new Order { Status = OrderStatus.Delivered, OrderDate = Vn18FirstMinuteUtc, DiscountedTotal = 250_000 },
            new Order { Status = OrderStatus.Shipped, OrderDate = Vn18EveningUtc, DiscountedTotal = 400_000 }
        };

        var series = DashboardController.BuildRevenueSeries(orders, today, "30d");

        var dec17 = Assert.Single(series, p => p.Date == "17/12");
        var dec18 = Assert.Single(series, p => p.Date == "18/12");
        Assert.Equal(100_000, dec17.Amount);
        Assert.Equal(1, dec17.OrderCount);
        Assert.Equal(650_000, dec18.Amount);
        Assert.Equal(2, dec18.OrderCount);
    }

    [Fact]
    public async Task ReportsIndex_ExplicitVnDateRange_IncludesOnlyVietnamDay_AndDebtRowsUseVnDates()
    {
        await using var env = await CreateEnvAsync();

        var beforeVnDay = NewOrder(Vn17LastMinuteUtc, 100_000);                                  // VN 17/12 23:59 -> excluded
        var startVnDay = NewOrder(Vn18FirstMinuteUtc, 200_000);                                  // VN 18/12 00:00 -> included
        var midVnDay = NewOrder(Vn18EveningUtc, 300_000, OrderStatus.Processing);                // VN 18/12 01:30 -> included
        var endVnDay = NewOrder(new DateTime(2026, 12, 18, 16, 59, 0, DateTimeKind.Utc), 400_000, OrderStatus.Shipped); // VN 18/12 23:59 -> included
        var afterVnDay = NewOrder(new DateTime(2026, 12, 18, 17, 1, 0, DateTimeKind.Utc), 500_000); // VN 19/12 00:01 -> excluded

        env.Db.Orders.AddRange(beforeVnDay, startVnDay, midVnDay, endVnDay, afterVnDay);
        await env.Db.SaveChangesAsync();

        var controller = CreateController(env.Db);
        await controller.Index(from: new DateTime(2026, 12, 18), to: new DateTime(2026, 12, 18));

        Assert.Equal("2026-12-18", controller.ViewData["From"]);
        Assert.Equal("2026-12-18", controller.ViewData["To"]);
        Assert.Equal(900_000L, controller.ViewData["TotalRevenue"]);
        Assert.Equal(3, controller.ViewData["TotalOrders"]);

        var revenueRows = Assert.IsType<List<RevenueRow>>(controller.ViewData["Revenue"]);
        var revenueRow = Assert.Single(revenueRows);
        Assert.Equal(new DateTime(2026, 12, 18), revenueRow.Date);
        Assert.Equal(3, revenueRow.Orders);
        Assert.Equal(900_000L, revenueRow.Revenue);

        var debtRows = Assert.IsType<List<DebtRow>>(controller.ViewData["Debts"]);
        Assert.Equal(3, debtRows.Count);
        Assert.DoesNotContain(debtRows, d => d.OrderId == beforeVnDay.Id);
        Assert.DoesNotContain(debtRows, d => d.OrderId == afterVnDay.Id);

        var startDebt = Assert.Single(debtRows, d => d.OrderId == startVnDay.Id);
        var midDebt = Assert.Single(debtRows, d => d.OrderId == midVnDay.Id);
        var endDebt = Assert.Single(debtRows, d => d.OrderId == endVnDay.Id);
        Assert.Equal(new DateTime(2026, 12, 18, 0, 0, 0), startDebt.Date);
        Assert.Equal(new DateTime(2026, 12, 18, 1, 30, 0), midDebt.Date);
        Assert.Equal(new DateTime(2026, 12, 18, 23, 59, 0), endDebt.Date);
    }

    [Fact]
    public void AnalyticsDateBoundaries_DoNotUseServerLocalTimeZone()
    {
        var dateTimeExtensions = ReadRepoFile("TaiNgheVN.Core", "Utils", "DateTimeExtensions.cs");
        Assert.DoesNotContain("ToLocalTime(", dateTimeExtensions);
        Assert.Contains("UtcToStoreLocal", dateTimeExtensions);

        var dashboard = ReadRepoFile("TaiNgheVN.Web", "Areas", "Admin", "Controllers", "DashboardController.cs");
        Assert.DoesNotContain("TimeZoneInfo.Local", dashboard);
        Assert.DoesNotContain("DateTimeKind.Local", dashboard);
        Assert.Contains("StoreDateStartUtc", dashboard);

        var reports = ReadRepoFile("TaiNgheVN.Web", "Areas", "Admin", "Controllers", "ReportsController.cs");
        Assert.DoesNotContain("TimeZoneInfo.Local", reports);
        Assert.DoesNotContain("DateTimeKind.Local", reports);
        Assert.DoesNotContain("ToLocalTime", reports);
        Assert.Contains("StoreDateStartUtc", reports);
    }

    [Fact]
    public void Dockerfile_PinsVietnamTimezoneExplicitly()
    {
        var dockerfile = ReadRepoFile("Dockerfile");
        Assert.Contains("ENV TZ=Asia/Ho_Chi_Minh", dockerfile);
    }

    private sealed class TestEnv : IAsyncDisposable
    {
        private readonly SqliteConnection _connection;

        public TestEnv(SqliteConnection connection, AppDbContext db)
        {
            _connection = connection;
            Db = db;
        }

        public AppDbContext Db { get; }

        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
            await _connection.DisposeAsync();
        }
    }
}

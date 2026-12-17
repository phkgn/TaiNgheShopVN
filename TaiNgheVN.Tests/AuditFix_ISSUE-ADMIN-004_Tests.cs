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
/// Regression tests for ISSUE-ADMIN-004: ReportsController date range normalization.
/// A report with only "to" must cover the 30 days ending at that date (not a swapped
/// range ending at today-29); only "from" must produce a valid range at/after from;
/// and explicit ranges must be inclusive of both endpoints.
/// </summary>
public class AuditFix_ISSUE_ADMIN_004_Tests
{
    private static (SqliteConnection Connection, AppDbContext Db) CreateDb()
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

    private static ReportsController CreateController(AppDbContext db)
    {
        var http = new DefaultHttpContext();
        return new ReportsController(db, new ReportExporter())
        {
            ControllerContext = new ControllerContext { HttpContext = http }
        };
    }

    private static DateTime LocalNoonToUtc(DateTime localDate)
        => DateTime.SpecifyKind(localDate.AddHours(12), DateTimeKind.Local).ToUniversalTime();

    private static Order NewOrder(DateTime localDate, long total)
    {
        var utc = LocalNoonToUtc(localDate);
        return new Order
        {
            OrderDate = utc,
            Status = OrderStatus.Confirmed,
            DiscountedTotal = total,
            ShippingName = "Test",
            ShippingAddress = "Test Address",
            ShippingPhone = "0900000000"
        };
    }

    [Fact]
    public async Task Index_OnlyToProvided_Uses30DayWindowEndingAtToDate()
    {
        var (connection, db) = CreateDb();
        using var _ = connection;
        await using var __ = db;
        var controller = CreateController(db);

        var result = await controller.Index(from: null, to: new DateTime(2026, 1, 1));

        Assert.IsType<ViewResult>(result);
        Assert.Equal("2025-12-03", controller.ViewData["From"]);
        Assert.Equal("2026-01-01", controller.ViewData["To"]);
    }

    [Fact]
    public async Task Index_OnlyToProvided_OnlyCountsOrdersInsideThe30DayWindow()
    {
        var (connection, db) = CreateDb();
        using var _ = connection;
        await using var __ = db;
        db.Orders.AddRange(
            NewOrder(new DateTime(2025, 12, 2), 100_000),   // day before window
            NewOrder(new DateTime(2025, 12, 3), 1_000_000), // first day (inclusive)
            NewOrder(new DateTime(2026, 1, 1), 2_000_000),  // last day (inclusive)
            NewOrder(new DateTime(2026, 1, 2), 4_000_000)); // day after "to"
        await db.SaveChangesAsync();
        var controller = CreateController(db);

        await controller.Index(from: null, to: new DateTime(2026, 1, 1));

        Assert.Equal(3_000_000L, controller.ViewData["TotalRevenue"]);
        Assert.Equal(2, controller.ViewData["TotalOrders"]);
    }

    [Fact]
    public async Task Index_OnlyFromInPast_SetsToToLocalToday()
    {
        var (connection, db) = CreateDb();
        using var _ = connection;
        await using var __ = db;
        var today = DateTime.UtcNow.ToLocalFromUtc().Date;
        var from = today.AddDays(-5);
        var controller = CreateController(db);

        await controller.Index(from: from, to: null);

        Assert.Equal(from.ToString("yyyy-MM-dd"), controller.ViewData["From"]);
        Assert.Equal(today.ToString("yyyy-MM-dd"), controller.ViewData["To"]);
    }

    [Fact]
    public async Task Index_OnlyFromInFuture_NormalizesToSingleDayAtFrom()
    {
        var (connection, db) = CreateDb();
        using var _ = connection;
        await using var __ = db;
        var today = DateTime.UtcNow.ToLocalFromUtc().Date;
        var from = today.AddDays(10);
        var controller = CreateController(db);

        await controller.Index(from: from, to: null);

        Assert.Equal(from.ToString("yyyy-MM-dd"), controller.ViewData["From"]);
        Assert.Equal(from.ToString("yyyy-MM-dd"), controller.ViewData["To"]);
    }

    [Fact]
    public async Task Index_BothDatesMissing_Uses30DayWindowEndingToday()
    {
        var (connection, db) = CreateDb();
        using var _ = connection;
        await using var __ = db;
        var today = DateTime.UtcNow.ToLocalFromUtc().Date;
        var controller = CreateController(db);

        await controller.Index(from: null, to: null);

        Assert.Equal(today.AddDays(-29).ToString("yyyy-MM-dd"), controller.ViewData["From"]);
        Assert.Equal(today.ToString("yyyy-MM-dd"), controller.ViewData["To"]);
    }

    [Fact]
    public async Task Index_FromAfterTo_SwapsToChronologicalRange()
    {
        var (connection, db) = CreateDb();
        using var _ = connection;
        await using var __ = db;
        var controller = CreateController(db);

        await controller.Index(from: new DateTime(2026, 2, 1), to: new DateTime(2026, 1, 1));

        Assert.Equal("2026-01-01", controller.ViewData["From"]);
        Assert.Equal("2026-02-01", controller.ViewData["To"]);
    }

    [Fact]
    public async Task Index_ExplicitRange_IncludesWholeToDayAndExcludesAdjacentDays()
    {
        var (connection, db) = CreateDb();
        using var _ = connection;
        await using var __ = db;
        db.Orders.AddRange(
            NewOrder(new DateTime(2026, 1, 9), 100_000),    // day before from (excluded)
            NewOrder(new DateTime(2026, 1, 10), 1_000_000), // from day (inclusive)
            NewOrder(new DateTime(2026, 1, 12), 2_000_000), // to day (inclusive)
            NewOrder(new DateTime(2026, 1, 13), 4_000_000)); // day after to (excluded)
        await db.SaveChangesAsync();
        var controller = CreateController(db);

        await controller.Index(from: new DateTime(2026, 1, 10), to: new DateTime(2026, 1, 12));

        Assert.Equal("2026-01-10", controller.ViewData["From"]);
        Assert.Equal("2026-01-12", controller.ViewData["To"]);
        Assert.Equal(3_000_000L, controller.ViewData["TotalRevenue"]);
        Assert.Equal(2, controller.ViewData["TotalOrders"]);
        var rows = Assert.IsType<List<RevenueRow>>(controller.ViewData["Revenue"]);
        Assert.Equal(new[] { new DateTime(2026, 1, 10), new DateTime(2026, 1, 12) }, rows.Select(r => r.Date).ToArray());
    }

    [Fact]
    public async Task ExportExcel_OnlyToProvided_Uses30DayWindowEndingAtToDate()
    {
        var (connection, db) = CreateDb();
        using var _ = connection;
        await using var __ = db;
        var controller = CreateController(db);

        var result = await controller.ExportExcel(from: null, to: new DateTime(2026, 1, 1));

        var file = Assert.IsType<FileContentResult>(result);
        Assert.Equal("baocao-20251203-20260101.xlsx", file.FileDownloadName);
    }
}


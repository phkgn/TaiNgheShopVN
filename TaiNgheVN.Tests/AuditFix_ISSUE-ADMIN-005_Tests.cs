using ClosedXML.Excel;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Web.Areas.Admin.Controllers;
using TaiNgheVN.Web.Services;

namespace TaiNgheVN.Tests;

/// <summary>
/// Regression tests for ISSUE-ADMIN-005: debt rows in the admin report must
/// expose store-local Vietnam (UTC+7) dates instead of the raw UTC instant
/// stored on Order.OrderDate, and the same localized date must reach the
/// Reports view and the Excel "Cong no" sheet.
/// </summary>
public class AuditFix_ISSUE_ADMIN_005_Tests
{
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
            ShippingName = "Debt Customer",
            ShippingAddress = "Test Address",
            ShippingPhone = "0900000000"
        };

    // 2026-12-17 18:30 UTC is 2026-12-18 01:30 in Vietnam (UTC+7).
    [Fact]
    public async Task Index_DebtRow_ConvertsStoredUtcToStoreLocalVietnamTime()
    {
        await using var env = await CreateEnvAsync();
        var order = NewOrder(new DateTime(2026, 12, 17, 18, 30, 0, DateTimeKind.Utc), 350_000);
        env.Db.Orders.Add(order);
        await env.Db.SaveChangesAsync();

        var controller = CreateController(env.Db);
        await controller.Index(from: new DateTime(2026, 12, 17), to: new DateTime(2026, 12, 18));

        var debts = Assert.IsType<List<DebtRow>>(controller.ViewData["Debts"]);
        var row = Assert.Single(debts);
        Assert.Equal(order.Id, row.OrderId);
        Assert.Equal(new DateTime(2026, 12, 18, 1, 30, 0), row.Date);
        Assert.Equal(new DateTime(2026, 12, 18), row.Date.Date);
    }

    [Fact]
    public async Task Index_DebtRows_SplitAcrossVietnamMidnightBoundary()
    {
        await using var env = await CreateEnvAsync();
        // 16:59 UTC = 23:59 VN on 17/12; 17:01 UTC = 00:01 VN on 18/12.
        var beforeMidnight = NewOrder(new DateTime(2026, 12, 17, 16, 59, 0, DateTimeKind.Utc), 100_000);
        var afterMidnight = NewOrder(new DateTime(2026, 12, 17, 17, 1, 0, DateTimeKind.Utc), 200_000);
        env.Db.Orders.AddRange(beforeMidnight, afterMidnight);
        await env.Db.SaveChangesAsync();

        var controller = CreateController(env.Db);
        await controller.Index(from: new DateTime(2026, 12, 16), to: new DateTime(2026, 12, 19));

        var debts = Assert.IsType<List<DebtRow>>(controller.ViewData["Debts"]);
        Assert.Equal(2, debts.Count);
        var rowBefore = Assert.Single(debts, d => d.OrderId == beforeMidnight.Id);
        var rowAfter = Assert.Single(debts, d => d.OrderId == afterMidnight.Id);
        Assert.Equal(new DateTime(2026, 12, 17, 23, 59, 0), rowBefore.Date);
        Assert.Equal(new DateTime(2026, 12, 18, 0, 1, 0), rowAfter.Date);
    }

    [Fact]
    public async Task ExportExcel_CongNoSheet_WritesStoreLocalDate()
    {
        await using var env = await CreateEnvAsync();
        var order = NewOrder(new DateTime(2026, 12, 17, 18, 30, 0, DateTimeKind.Utc), 350_000);
        env.Db.Orders.Add(order);
        await env.Db.SaveChangesAsync();

        var controller = CreateController(env.Db);
        var result = await controller.ExportExcel(from: new DateTime(2026, 12, 17), to: new DateTime(2026, 12, 18));
        var file = Assert.IsType<FileContentResult>(result);

        using var ms = new MemoryStream(file.FileContents);
        using var wb = new XLWorkbook(ms);
        var debtSheet = wb.Worksheet("Cong no");
        Assert.Equal(order.Id, debtSheet.Cell(4, 1).GetValue<int>());
        Assert.Equal("18/12/2026", debtSheet.Cell(4, 2).GetString());
    }

    [Fact]
    public void ReportsView_DebtTable_ShowsStoreLocalDebtDateColumn()
    {
        var view = File.ReadAllText(ResolveRepoFile(
            "TaiNgheVN.Web", "Areas", "Admin", "Views", "Reports", "Index.cshtml"));
        var debtSectionIndex = view.IndexOf("Công nợ mới nhất", StringComparison.Ordinal);
        Assert.True(debtSectionIndex >= 0, "Debt section heading missing from Reports view");
        var debtSection = view[debtSectionIndex..];
        Assert.Contains("<th>Ngày</th>", debtSection);
        Assert.Contains("x.Date.ToString(\"dd/MM/yyyy\")", debtSection);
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

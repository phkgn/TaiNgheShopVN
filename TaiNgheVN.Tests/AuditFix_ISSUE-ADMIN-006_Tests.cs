using ClosedXML.Excel;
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
/// Regression tests for ISSUE-ADMIN-006: the admin "Công nợ phải thu" report must
///  - include only genuinely collectible receivables (confirmed/processing/shipped
///    orders whose PaymentStatus is still outstanding, e.g. COD),
///  - exclude online orders already Paid/Refunded (MoMo/BankTransfer),
///  - exclude unconfirmed Pending orders (MoMo/BankTransfer/COD),
///  - compute DaysOverdue from the order's fulfillment milestone instead of
///    unconditionally OrderDate + 7,
///  - keep debt rows and totals consistent across view/Excel/PDF.
/// </summary>
public class AuditFix_ISSUE_ADMIN_006_Tests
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

    private static Order NewOrder(
        DateTime orderDateUtc,
        long total,
        OrderStatus status,
        PaymentMethod method,
        PaymentStatus paymentStatus)
    {
        var order = new Order
        {
            OrderDate = orderDateUtc,
            Status = status,
            PaymentMethod = method,
            PaymentStatus = paymentStatus,
            DiscountedTotal = total,
            Total = total,
            ShippingName = $"Debt {method}-{status}-{paymentStatus}",
            ShippingAddress = "Test Address",
            ShippingPhone = "0900000000"
        };
        return order;
    }

    private static OrderLog StatusLog(Order order, OrderStatus oldStatus, OrderStatus newStatus, DateTime timestampUtc) =>
        new()
        {
            Order = order,
            OldStatus = oldStatus,
            NewStatus = newStatus,
            Timestamp = timestampUtc,
            PerformedBy = "Admin"
        };

    [Fact]
    public async Task ReportsIndex_DebtReport_ExcludesPaidOnlineAndPending_IncludesOnlyCollectibleReceivables()
    {
        await using var env = await CreateEnvAsync();
        var now = DateTime.UtcNow;
        var recent = now.AddHours(-1);

        var momoPaidShipped = NewOrder(recent, 500_000, OrderStatus.Shipped, PaymentMethod.MoMo, PaymentStatus.Paid);
        var momoPaidConfirmed = NewOrder(recent, 400_000, OrderStatus.Confirmed, PaymentMethod.MoMo, PaymentStatus.Paid);
        var bankPaidConfirmed = NewOrder(recent, 300_000, OrderStatus.Confirmed, PaymentMethod.BankTransfer, PaymentStatus.Paid);
        var bankPendingConfirmation = NewOrder(recent, 200_000, OrderStatus.Pending, PaymentMethod.BankTransfer, PaymentStatus.PendingConfirmation);
        var bankPending = NewOrder(recent, 150_000, OrderStatus.Pending, PaymentMethod.BankTransfer, PaymentStatus.Pending);
        var momoPending = NewOrder(recent, 120_000, OrderStatus.Pending, PaymentMethod.MoMo, PaymentStatus.Pending);
        var codShipped = NewOrder(recent, 700_000, OrderStatus.Shipped, PaymentMethod.COD, PaymentStatus.Unpaid);
        var codProcessing = NewOrder(recent, 600_000, OrderStatus.Processing, PaymentMethod.COD, PaymentStatus.Unpaid);
        var codConfirmed = NewOrder(recent, 500_000, OrderStatus.Confirmed, PaymentMethod.COD, PaymentStatus.Unpaid);
        var codDeliveredPaid = NewOrder(recent, 450_000, OrderStatus.Delivered, PaymentMethod.COD, PaymentStatus.Paid);
        var cancelledCod = NewOrder(recent, 999_000, OrderStatus.Cancelled, PaymentMethod.COD, PaymentStatus.Unpaid);

        env.Db.Orders.AddRange(
            momoPaidShipped, momoPaidConfirmed, bankPaidConfirmed,
            bankPendingConfirmation, bankPending, momoPending,
            codShipped, codProcessing, codConfirmed,
            codDeliveredPaid, cancelledCod);
        await env.Db.SaveChangesAsync();

        var localToday = now.UtcToStoreLocal().Date;
        var controller = CreateController(env.Db);
        await controller.Index(from: localToday.AddDays(-1), to: localToday.AddDays(1));

        var debts = Assert.IsType<List<DebtRow>>(controller.ViewData["Debts"]);
        Assert.Equal(3, debts.Count);
        var expectedIds = new[] { codShipped.Id, codProcessing.Id, codConfirmed.Id };
        Assert.Equal(expectedIds.OrderBy(x => x), debts.Select(d => d.OrderId).OrderBy(x => x));
        Assert.DoesNotContain(debts, d => d.OrderId == momoPaidShipped.Id);
        Assert.DoesNotContain(debts, d => d.OrderId == momoPaidConfirmed.Id);
        Assert.DoesNotContain(debts, d => d.OrderId == bankPaidConfirmed.Id);
        Assert.DoesNotContain(debts, d => d.OrderId == bankPendingConfirmation.Id);
        Assert.DoesNotContain(debts, d => d.OrderId == bankPending.Id);
        Assert.DoesNotContain(debts, d => d.OrderId == momoPending.Id);
        Assert.DoesNotContain(debts, d => d.OrderId == codDeliveredPaid.Id);
        Assert.DoesNotContain(debts, d => d.OrderId == cancelledCod.Id);

        const long expectedTotalDebt = 700_000 + 600_000 + 500_000;
        Assert.Equal(expectedTotalDebt, controller.ViewData["TotalDebt"]);
        Assert.Equal(debts.Sum(d => d.Amount), controller.ViewData["TotalDebt"]);

        // Revenue semantics are preserved: Paid/Unpaid does not change revenue status inclusion.
        const long expectedRevenue =
            500_000 + 400_000 + 300_000 + 700_000 + 600_000 + 500_000 + 450_000;
        Assert.Equal(expectedRevenue, controller.ViewData["TotalRevenue"]);
    }

    [Fact]
    public async Task ReportsIndex_DaysOverdue_UsesFulfillmentMilestoneNotOrderDatePlus7()
    {
        await using var env = await CreateEnvAsync();
        var now = DateTime.UtcNow;
        var recent = now.AddHours(-1);

        // Placed 30 days ago, but shipped 10 days + 1 hour ago: overdue should be ~3 days,
        // not 23 days from OrderDate + 7.
        var codShipped = NewOrder(now.AddDays(-30), 700_000, OrderStatus.Shipped, PaymentMethod.COD, PaymentStatus.Unpaid);
        codShipped.OrderLogs.Add(StatusLog(codShipped, OrderStatus.Pending, OrderStatus.Confirmed, now.AddDays(-28)));
        codShipped.OrderLogs.Add(StatusLog(codShipped, OrderStatus.Confirmed, OrderStatus.Processing, now.AddDays(-15)));
        codShipped.OrderLogs.Add(StatusLog(codShipped, OrderStatus.Processing, OrderStatus.Shipped, now.AddDays(-10).AddHours(-1)));

        // Placed 20 days ago but only confirmed 2 days ago: not overdue yet.
        var codConfirmed = NewOrder(now.AddDays(-20), 500_000, OrderStatus.Confirmed, PaymentMethod.COD, PaymentStatus.Unpaid);
        codConfirmed.OrderLogs.Add(StatusLog(codConfirmed, OrderStatus.Pending, OrderStatus.Confirmed, now.AddDays(-2)));

        env.Db.Orders.AddRange(codShipped, codConfirmed);
        await env.Db.SaveChangesAsync();

        var localToday = now.UtcToStoreLocal().Date;
        var controller = CreateController(env.Db);
        await controller.Index(from: localToday.AddDays(-31), to: localToday.AddDays(1));

        var debts = Assert.IsType<List<DebtRow>>(controller.ViewData["Debts"]);
        var shippedRow = Assert.Single(debts, d => d.OrderId == codShipped.Id);
        var confirmedRow = Assert.Single(debts, d => d.OrderId == codConfirmed.Id);
        Assert.Equal(3, shippedRow.DaysOverdue);
        Assert.Equal(0, confirmedRow.DaysOverdue);
    }

    [Fact]
    public async Task ExportExcel_DebtSheet_ContainsOnlyCorrectedCollectibleRowsAndDefinition()
    {
        await using var env = await CreateEnvAsync();
        var now = DateTime.UtcNow;
        var recent = now.AddHours(-1);

        var momoPaidShipped = NewOrder(recent, 500_000, OrderStatus.Shipped, PaymentMethod.MoMo, PaymentStatus.Paid);
        var bankPending = NewOrder(recent, 200_000, OrderStatus.Pending, PaymentMethod.BankTransfer, PaymentStatus.Pending);
        var codShipped = NewOrder(recent, 700_000, OrderStatus.Shipped, PaymentMethod.COD, PaymentStatus.Unpaid);
        env.Db.Orders.AddRange(momoPaidShipped, bankPending, codShipped);
        await env.Db.SaveChangesAsync();

        var localToday = now.UtcToStoreLocal().Date;
        var controller = CreateController(env.Db);
        var result = await controller.ExportExcel(from: localToday.AddDays(-1), to: localToday.AddDays(1));
        var file = Assert.IsType<FileContentResult>(result);

        using var ms = new MemoryStream(file.FileContents);
        using var wb = new XLWorkbook(ms);
        var debtSheet = wb.Worksheet("Cong no");

        Assert.Contains("chưa thanh toán", debtSheet.Cell(1, 1).GetString());
        Assert.Equal(codShipped.Id, debtSheet.Cell(4, 1).GetValue<int>());
        Assert.Equal(700_000L, debtSheet.Cell(4, 7).GetValue<long>());
        Assert.True(debtSheet.Cell(5, 1).IsEmpty());
        Assert.Equal(1, debtSheet.RowsUsed().Count(r => r.RowNumber() >= 4));
    }

    [Fact]
    public void ReportsView_DocumentsCorrectedDebtDefinitionAndOverdueRule()
    {
        var view = File.ReadAllText(ResolveRepoFile(
            "TaiNgheVN.Web", "Areas", "Admin", "Views", "Reports", "Index.cshtml"));

        Assert.DoesNotContain("Đơn chưa giao xong", view);
        Assert.Contains("chưa thanh toán", view);
        Assert.Contains("COD", view);
        Assert.Contains("Chờ xử lý", view);
        Assert.Contains("mốc", view);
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

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TaiNgheVN.Core;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Core.Pricing;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Web.Services;

namespace TaiNgheVN.Web.Areas.Admin.Controllers;

[Area("Admin")]
[Authorize(Roles = "Admin,Manager")]
public class ReportsController : Controller
{
    private readonly AppDbContext _db;
    private readonly ReportExporter _exporter;

    public ReportsController(AppDbContext db, ReportExporter exporter)
    {
        _db = db; _exporter = exporter;
    }

    private static readonly OrderStatus[] ValidRevenue = [OrderStatus.Confirmed, OrderStatus.Processing, OrderStatus.Shipped, OrderStatus.Delivered];

    /// <summary>
    /// Doanh thu hợp lệ chỉ tính đơn fulfillment chưa hủy. Đơn Cancelled + RefundPending
    /// (đã hủy nhưng còn nghĩa vụ hoàn tiền) không bao giờ là doanh thu ròng hợp lệ.
    /// </summary>
    private static bool CountsAsNetValidRevenue(Order order) =>
        ValidRevenue.Contains(order.Status) && order.Status != OrderStatus.Cancelled;

    private async Task<(List<RevenueRow> rev, List<InventoryRow> inv, List<DebtRow> debts)> BuildAsync(DateTime from, DateTime to)
    {
        var fromUtc = from.Date.StoreDateStartUtc();
        var toUtcExclusive = to.Date.AddDays(1).StoreDateStartUtc();
        var orders = await _db.Orders
            .Where(o => o.OrderDate >= fromUtc && o.OrderDate < toUtcExclusive)
            .Include(o => o.OrderLogs)
            .ToListAsync();

        var rev = orders.Where(CountsAsNetValidRevenue)
            .GroupBy(o => o.OrderDate.ToLocalFromUtc().Date).OrderBy(g => g.Key)
            .Select(g => new RevenueRow(g.Key, g.Count(), g.Sum(OrderMath.NetRevenue))).ToList();

        var products = await _db.Products.Include(p => p.Variants).OrderBy(p => p.Name).ToListAsync();
        var inv = new List<InventoryRow>();
        foreach (var p in products)
        {
            if (p.Variants.Any())
                foreach (var v in p.Variants)
                    inv.Add(new InventoryRow($"{p.Name} ({v.Color}/{v.OptionName})", v.SKU, v.Stock, v.EffectivePrice, (long)v.Stock * v.EffectivePrice, StockService.IsLowStock(v.Stock)));
            else
                inv.Add(new InventoryRow(p.Name, null, p.EffectiveStock, p.CurrentPrice, (long)p.EffectiveStock * p.CurrentPrice, StockService.IsLowStock(p.EffectiveStock)));
        }

        var now = DateTime.UtcNow;
        var debts = orders.Where(OrderMath.IsReceivable)
            .OrderByDescending(o => o.OrderDate)
            .ThenByDescending(o => o.Id)
            .Select(o => new DebtRow(o.Id, o.OrderDate.UtcToStoreLocal(), o.ShippingName, o.ShippingPhone, o.PaymentMethod.ToString(), o.Status.ToString(), o.DiscountedTotal, OrderMath.DaysOverdue(o, now)))
            .ToList();
        return (rev, inv, debts);
    }

    public const int DefaultReportWindowDays = 30;

    /// <summary>
    /// Chuẩn hóa khoảng ngày báo cáo (chỉ lấy phần ngày, inclusive cả hai đầu):
    /// - Chỉ có to: 30 ngày kết thúc tại to.
    /// - Chỉ có from: từ from đến hôm nay; nếu from ở tương lai thì đúng ngày from.
    /// - Không có cả hai: 30 ngày gần nhất tính đến hôm nay (giờ cửa hàng VN, UTC+7).
    /// - Có cả hai nhưng from &gt; to: hoán đổi để khoảng luôn theo thứ tự thời gian.
    /// </summary>
    public static (DateTime f, DateTime t) NormalizeRange(DateTime? from, DateTime? to, DateTime? localTodayOverride = null)
    {
        var localToday = (localTodayOverride ?? DateTime.UtcNow.ToLocalFromUtc()).Date;
        var windowStartOffset = -(DefaultReportWindowDays - 1);

        if (from is null && to is null)
            return (localToday.AddDays(windowStartOffset), localToday);

        if (from is null)
        {
            var tOnly = to!.Value.Date;
            return (tOnly.AddDays(windowStartOffset), tOnly);
        }

        var f = from.Value.Date;
        if (to is null)
        {
            var tOpen = localToday > f ? localToday : f;
            return (f, tOpen);
        }

        var t = to.Value.Date;
        if (f > t) (f, t) = (t, f);
        return (f, t);
    }

    // GET: /Admin/Reports?from=&to=
    public async Task<IActionResult> Index(DateTime? from, DateTime? to)
    {
        var (f, t) = NormalizeRange(from, to);
        var (rev, inv, debts) = await BuildAsync(f, t);
        ViewBag.From = f.ToString("yyyy-MM-dd"); ViewBag.To = t.ToString("yyyy-MM-dd");
        ViewBag.TotalRevenue = rev.Sum(x => x.Revenue);
        ViewBag.TotalOrders = rev.Sum(x => x.Orders);
        ViewBag.TotalDebt = debts.Sum(x => x.Amount);
        ViewBag.StockValue = inv.Sum(x => x.Value);
        ViewBag.LowCount = inv.Count(x => x.IsLow);
        ViewBag.Revenue = rev; ViewBag.Debts = debts.Take(20).ToList();
        ViewBag.Inventory = inv.OrderBy(x => x.Stock).Take(20).ToList();
        return View();
    }

    [HttpGet]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> ExportExcel(DateTime? from, DateTime? to)
    {
        var (f, t) = NormalizeRange(from, to);
        var (rev, inv, debts) = await BuildAsync(f, t);
        var bytes = _exporter.ToExcel(rev, inv, debts, f, t);
        return File(bytes, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", $"baocao-{f:yyyyMMdd}-{t:yyyyMMdd}.xlsx");
    }

    [HttpGet]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> ExportPdf(DateTime? from, DateTime? to)
    {
        var (f, t) = NormalizeRange(from, to);
        var (rev, inv, debts) = await BuildAsync(f, t);
        var bytes = _exporter.ToPdf(rev, inv, debts, f, t);
        return File(bytes, "application/pdf", $"baocao-{f:yyyyMMdd}-{t:yyyyMMdd}.pdf");
    }
}

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using TaiNgheVN.Core;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Web.Areas.Admin.Models;
using TaiNgheVN.Web.Hubs;

namespace TaiNgheVN.Web.Areas.Admin.Controllers;

[Area("Admin")]
[Authorize(Roles = "Admin,Manager")]
public class DashboardController : Controller
{
    private readonly AppDbContext _db;
    private readonly UserManager<AppUser> _userManager;
    private readonly IHubContext<AdminHub> _adminHub;
    private readonly TaiNgheVN.Web.Services.StockService _stock;

    public DashboardController(AppDbContext db, UserManager<AppUser> userManager, IHubContext<AdminHub> adminHub, TaiNgheVN.Web.Services.StockService stock)
    {
        _db = db;
        _userManager = userManager;
        _adminHub = adminHub;
        _stock = stock;
    }

    private static readonly OrderStatus[] CompletedStatuses =
    [
        OrderStatus.Confirmed,
        OrderStatus.Processing,
        OrderStatus.Shipped,
        OrderStatus.Delivered
    ];

    public static bool IsRevenueStatus(OrderStatus status)
        => Array.IndexOf(CompletedStatuses, status) >= 0;

    public async Task<IActionResult> Index()
    {
        var now = DateTime.UtcNow;
        var localToday = now.ToLocalFromUtc().Date;

        // Load all orders for status breakdown / recent list; revenue KPIs/chart use the revenue cohort.
        var allOrders = await _db.Orders
            .Include(o => o.OrderItems)
            .ThenInclude(oi => oi.Product)
            .ToListAsync();

        var validOrders = allOrders
            .Where(o => IsRevenueStatus(o.Status))
            .ToList();

        // ---- Quick Stats (revenue cohort only: exclude Pending & Cancelled) ----
        var totalRevenue = validOrders.Sum(o => o.DiscountedTotal);
        var totalOrders = validOrders.Count;
        var todayValidOrders = validOrders
            .Where(o => o.OrderDate.ToLocalFromUtc().Date == localToday)
            .ToList();
        var todayOrders = todayValidOrders.Count;
        var todayRevenue = todayValidOrders.Sum(o => o.DiscountedTotal);
        var totalProducts = await _db.Products.CountAsync();
        var totalCustomers = _userManager.Users.Count();

        // ---- Order Status Breakdown ----
        var pendingOrders = allOrders.Count(o => o.Status == OrderStatus.Pending);
        var confirmedOrders = allOrders.Count(o => o.Status == OrderStatus.Confirmed);
        var processingOrders = allOrders.Count(o => o.Status == OrderStatus.Processing);
        var shippedOrders = allOrders.Count(o => o.Status == OrderStatus.Shipped);
        var deliveredOrders = allOrders.Count(o => o.Status == OrderStatus.Delivered);
        var cancelledOrders = allOrders.Count(o => o.Status == OrderStatus.Cancelled);

        // ---- Revenue Chart: last 30 days (local date) ----
        var revenueChartData = BuildRevenueSeries(validOrders, localToday, "30d");

        // ---- Top 5 Best Sellers (by quantity sold) ----
        var bestSellers = validOrders
            .SelectMany(o => o.OrderItems)
            .GroupBy(oi => oi.ProductId)
            .Select(g => new BestSellerItem
            {
                ProductId = g.Key,
                ProductName = g.First().Product?.Name ?? "N/A",
                ImageUrl = g.First().Product?.ImageUrl,
                TotalQuantity = g.Sum(oi => oi.Quantity),
                TotalRevenue = g.Sum(oi => oi.UnitPrice * oi.Quantity)
            })
            .OrderByDescending(b => b.TotalQuantity)
            .Take(5)
            .ToList();

        // ---- Low Stock Products (dùng ngưỡng tập trung từ StockService) ----
        var lowStockProducts = await _stock.GetLowStockAsync();

        // ---- Recent Orders (last 10) ----
        var recentOrders = allOrders
            .OrderByDescending(o => o.OrderDate)
            .Take(10)
            .ToList();

        // ---- Funnel + marketing ----
        var totalCoupons = await _db.Coupons.CountAsync();
        var activeCoupons = await _db.Coupons.CountAsync(c => c.IsActive && (!c.ExpiryDate.HasValue || c.ExpiryDate > now) && (c.MaxUsage == 0 || c.TimesUsed < c.MaxUsage));
        var totalSubs = await _db.Subscribers.CountAsync(s => s.IsActive);
        var buyingCustomers = await _db.Orders
            .Where(o => o.UserId != null)
            .Select(o => o.UserId)
            .Distinct()
            .CountAsync();
        var conversion = totalCustomers > 0
            ? Math.Round((double)buyingCustomers / totalCustomers * 100, 1)
            : 0;

        var vm = new DashboardViewModel
        {
            TotalRevenue = totalRevenue,
            TotalOrders = totalOrders,
            TodayOrders = todayOrders,
            TodayRevenue = todayRevenue,
            TotalProducts = totalProducts,
            TotalCustomers = totalCustomers,
            BuyingCustomers = buyingCustomers,
            PendingOrders = pendingOrders,
            ConfirmedOrders = confirmedOrders,
            ProcessingOrders = processingOrders,
            ShippedOrders = shippedOrders,
            DeliveredOrders = deliveredOrders,
            CancelledOrders = cancelledOrders,
            RevenueChartData = revenueChartData,
            BestSellers = bestSellers,
            LowStockProducts = lowStockProducts,
            RecentOrders = recentOrders,
            TotalCoupons = totalCoupons,
            ActiveCoupons = activeCoupons,
            TotalSubscribers = totalSubs,
            ConversionRate = conversion
        };

        return View(vm);
    }

    /// <summary>
    /// JSON revenue series for the Admin Dashboard timeframe switcher (30d / 90d / 12m).
    /// GET /Admin/Dashboard/RevenueData?range=30d
    /// </summary>
    [HttpGet]
    public async Task<IActionResult> RevenueData(string range = "30d")
    {
        var normalized = NormalizeRange(range);
        var localToday = DateTime.UtcNow.ToLocalFromUtc().Date;

        var validOrders = await _db.Orders
            .AsNoTracking()
            .Where(o => CompletedStatuses.Contains(o.Status))
            .ToListAsync();

        var points = BuildRevenueSeries(validOrders, localToday, normalized);
        var total = points.Sum(p => p.Amount);
        var title = normalized switch
        {
            "90d" => "Doanh thu 90 ngày qua",
            "12m" => "Doanh thu 12 tháng qua",
            _ => "Doanh thu 30 ngày qua"
        };

        return Json(new
        {
            range = normalized,
            title,
            total,
            totalFormatted = $"{total:N0} ₫",
            points
        });
    }

    public static string NormalizeRange(string? range)
        => range?.Trim().ToLowerInvariant() switch
        {
            "90d" => "90d",
            "12m" => "12m",
            _ => "30d"
        };

    public static List<RevenueDataPoint> BuildRevenueSeries(IEnumerable<Order> orders, DateTime localToday, string range)
    {
        var normalized = NormalizeRange(range);
        var today = localToday.Date;
        var list = new List<RevenueDataPoint>();
        var validOrders = orders.Where(o => IsRevenueStatus(o.Status));

        if (normalized == "12m")
        {
            var currentMonth = new DateTime(today.Year, today.Month, 1);
            var startMonth = currentMonth.AddMonths(-11);
            var byMonth = validOrders
                .Select(o => new { LocalDate = o.OrderDate.ToLocalFromUtc().Date, o.DiscountedTotal })
                .Where(x => x.LocalDate >= startMonth)
                .GroupBy(x => (x.LocalDate.Year, x.LocalDate.Month))
                .ToDictionary(g => g.Key, g => new
                {
                    Amount = g.Sum(x => x.DiscountedTotal),
                    Count = g.Count()
                });

            for (var m = startMonth; m <= currentMonth; m = m.AddMonths(1))
            {
                byMonth.TryGetValue((m.Year, m.Month), out var data);
                list.Add(new RevenueDataPoint
                {
                    Date = m.ToString("MM/yyyy"),
                    Amount = data?.Amount ?? 0,
                    OrderCount = data?.Count ?? 0
                });
            }
            return list;
        }

        var days = normalized == "90d" ? 90 : 30;
        var startDate = today.AddDays(-(days - 1));
        var byDate = validOrders
            .Select(o => new { LocalDate = o.OrderDate.ToLocalFromUtc().Date, o.DiscountedTotal })
            .Where(x => x.LocalDate >= startDate && x.LocalDate <= today)
            .GroupBy(x => x.LocalDate)
            .ToDictionary(g => g.Key, g => new
            {
                Amount = g.Sum(x => x.DiscountedTotal),
                Count = g.Count()
            });

        for (var d = startDate; d <= today; d = d.AddDays(1))
        {
            byDate.TryGetValue(d, out var data);
            list.Add(new RevenueDataPoint
            {
                Date = d.ToString("dd/MM"),
                Amount = data?.Amount ?? 0,
                OrderCount = data?.Count ?? 0
            });
        }

        return list;
    }

    /// <summary>
    /// Test endpoint to send a test notification to all admin users.
    /// POST /Admin/Dashboard/TestNotification
    /// </summary>
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> TestNotification()
    {
        await _adminHub.Clients.Group("Admins").SendAsync("NewOrder", new
        {
            orderId = 0,
            customerName = "[TEST] Kiểm tra thông báo",
            total = 999000m,
            totalFormatted = "999,000 ₫",
            itemCount = 1,
            paymentMethod = "Test",
            time = DateTime.Now.ToString("HH:mm dd/MM")
        });
        TempData["Success"] = "Đã gửi thông báo test qua SignalR!";
        return RedirectToAction(nameof(Index));
    }
}

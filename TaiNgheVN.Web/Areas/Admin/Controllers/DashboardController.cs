using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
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

    public async Task<IActionResult> Index()
    {
        var now = DateTime.UtcNow;
        var today = now.Date;
        var thirtyDaysAgo = today.AddDays(-29); // 30 days including today

        // ---- All confirmed/shipped/delivered orders (exclude cancelled & pending) ----
        var completedStatuses = new[]
        {
            OrderStatus.Confirmed,
            OrderStatus.Processing,
            OrderStatus.Shipped,
            OrderStatus.Delivered
        };

        var allOrders = await _db.Orders
            .Include(o => o.OrderItems)
            .ThenInclude(oi => oi.Product)
            .ToListAsync();

        var validOrders = allOrders
            .Where(o => completedStatuses.Contains(o.Status))
            .ToList();

        // ---- Quick Stats ----
        var totalRevenue = validOrders.Sum(o => o.DiscountedTotal);
        var totalOrders = allOrders.Count;
        var todayOrders = allOrders.Count(o => o.OrderDate.Date == today);
        var todayRevenue = validOrders
            .Where(o => o.OrderDate.Date == today)
            .Sum(o => o.DiscountedTotal);
        var totalProducts = await _db.Products.CountAsync();
        var totalCustomers = _userManager.Users.Count();

        // ---- Order Status Breakdown ----
        var pendingOrders = allOrders.Count(o => o.Status == OrderStatus.Pending);
        var confirmedOrders = allOrders.Count(o => o.Status == OrderStatus.Confirmed);
        var processingOrders = allOrders.Count(o => o.Status == OrderStatus.Processing);
        var shippedOrders = allOrders.Count(o => o.Status == OrderStatus.Shipped);
        var deliveredOrders = allOrders.Count(o => o.Status == OrderStatus.Delivered);
        var cancelledOrders = allOrders.Count(o => o.Status == OrderStatus.Cancelled);

        // ---- Revenue Chart: last 30 days ----
        var revenueByDate = validOrders
            .Where(o => o.OrderDate.Date >= thirtyDaysAgo)
            .GroupBy(o => o.OrderDate.Date)
            .ToDictionary(g => g.Key, g => new
            {
                Amount = g.Sum(o => o.DiscountedTotal),
                Count = g.Count()
            });

        var revenueChartData = new List<RevenueDataPoint>();
        for (var d = thirtyDaysAgo; d <= today; d = d.AddDays(1))
        {
            revenueByDate.TryGetValue(d, out var data);
            revenueChartData.Add(new RevenueDataPoint
            {
                Date = d.ToString("dd/MM"),
                Amount = data?.Amount ?? 0,
                OrderCount = data?.Count ?? 0
            });
        }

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
        var conversion = totalCustomers > 0 ? Math.Round((double)totalOrders / totalCustomers * 100, 1) : 0;

        var vm = new DashboardViewModel
        {
            TotalRevenue = totalRevenue,
            TotalOrders = totalOrders,
            TodayOrders = todayOrders,
            TodayRevenue = todayRevenue,
            TotalProducts = totalProducts,
            TotalCustomers = totalCustomers,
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
    /// Test endpoint to send a test notification to all admin users.
    /// POST /Admin/Dashboard/TestNotification
    /// </summary>
    [HttpPost]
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

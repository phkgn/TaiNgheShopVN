using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using TaiNgheVN.Core;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Core.Pricing;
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

    private const string CustomerRole = "Customer";
    private static readonly string[] StaffRoles = ["Admin", "Manager"];

    public static bool IsRevenueStatus(OrderStatus status)
        => Array.IndexOf(CompletedStatuses, status) >= 0;

    /// <summary>
    /// Customer conversion cohort:
    /// - denominator: active accounts in the Customer role (excludes Admin/Manager and locked-out accounts)
    /// - numerator: distinct customers in that cohort with at least one revenue-cohort order
    ///   (<see cref="CompletedStatuses"/>), matching TotalOrders/TotalRevenue. Guest orders count
    ///   toward revenue but cannot belong to the registered-customer cohort.
    /// </summary>
    private async Task<(int TotalCustomers, int BuyingCustomers)> LoadCustomerConversionAsync()
    {
        var nowOffset = DateTimeOffset.UtcNow;

        var staffUserIds = await (
                from ur in _db.UserRoles.AsNoTracking()
                join r in _db.Roles.AsNoTracking() on ur.RoleId equals r.Id
                where StaffRoles.Contains(r.Name!)
                select ur.UserId)
            .Distinct()
            .ToListAsync();
        var staffSet = staffUserIds.ToHashSet(StringComparer.Ordinal);

        var customerRoleRows = await (
                from ur in _db.UserRoles.AsNoTracking()
                join r in _db.Roles.AsNoTracking() on ur.RoleId equals r.Id
                join u in _userManager.Users.AsNoTracking() on ur.UserId equals u.Id
                where r.Name == CustomerRole
                select new { u.Id, u.LockoutEnd })
            .ToListAsync();

        var activeCustomerIds = customerRoleRows
            .Where(x => !staffSet.Contains(x.Id))
            .Where(x => !(x.LockoutEnd.HasValue && x.LockoutEnd.Value > nowOffset))
            .Select(x => x.Id)
            .ToHashSet(StringComparer.Ordinal);

        var revenueBuyerIds = await _db.Orders
            .AsNoTracking()
            .Where(o => o.UserId != null && CompletedStatuses.Contains(o.Status))
            .Select(o => o.UserId!)
            .Distinct()
            .ToListAsync();

        var buyingCustomers = revenueBuyerIds.Count(activeCustomerIds.Contains);
        return (activeCustomerIds.Count, buyingCustomers);
    }

    public async Task<IActionResult> Index()
    {
        var now = DateTime.UtcNow;
        var localToday = now.ToLocalFromUtc().Date;
        var todayStartUtc = localToday.StoreDateStartUtc();
        var tomorrowStartUtc = localToday.AddDays(1).StoreDateStartUtc();

        var revenueOrders = _db.Orders
            .AsNoTracking()
            .Where(o => CompletedStatuses.Contains(o.Status));

        // ---- Quick Stats (revenue cohort only: exclude Pending & Cancelled; net of refunds) ----
        var totalOrders = await revenueOrders.CountAsync();
        var totalRevenue = await revenueOrders.SumAsync(o =>
            (long?)(o.DiscountedTotal > o.RefundedAmount ? o.DiscountedTotal - o.RefundedAmount : 0)) ?? 0;

        var todayQuery = revenueOrders.Where(o => o.OrderDate >= todayStartUtc && o.OrderDate < tomorrowStartUtc);
        var todayOrders = await todayQuery.CountAsync();
        var todayRevenue = await todayQuery.SumAsync(o =>
            (long?)(o.DiscountedTotal > o.RefundedAmount ? o.DiscountedTotal - o.RefundedAmount : 0)) ?? 0;

        var totalProducts = await _db.Products.CountAsync();
        var (totalCustomers, buyingCustomers) = await LoadCustomerConversionAsync();
        var conversion = totalCustomers > 0
            ? Math.Round((double)buyingCustomers / totalCustomers * 100, 1)
            : 0;

        // ---- Order Status Breakdown (aggregated in SQL) ----
        var statusCounts = (await _db.Orders
                .AsNoTracking()
                .GroupBy(o => o.Status)
                .Select(g => new { Status = g.Key, Count = g.Count() })
                .ToListAsync())
            .ToDictionary(x => x.Status, x => x.Count);
        int CountStatus(OrderStatus status) => statusCounts.TryGetValue(status, out var count) ? count : 0;

        var pendingOrders = CountStatus(OrderStatus.Pending);
        var confirmedOrders = CountStatus(OrderStatus.Confirmed);
        var processingOrders = CountStatus(OrderStatus.Processing);
        var shippedOrders = CountStatus(OrderStatus.Shipped);
        var deliveredOrders = CountStatus(OrderStatus.Delivered);
        var cancelledOrders = CountStatus(OrderStatus.Cancelled);

        // ---- Revenue Chart: last 30 days (local date, filtered in SQL) ----
        var revenueChartData = await LoadRevenueSeriesAsync(localToday, "30d");

        // ---- Top 5 Best Sellers (aggregated by product in SQL over the revenue cohort, net of returned qty) ----
        // "Doanh thu hàng hóa" is net goods revenue: all discounts (membership + coupon) are
        // allocated proportionally to each remaining line's gross value using the same
        // OrderMath.AllocatedGoodsRevenue basis as OrderMath.RefundAmount/GoodsPaidTotal,
        // and shipping is excluded so product rows can be reconciled with goods revenue.
        var bestSellerRows = await (
                from oi in _db.OrderItems.AsNoTracking()
                join o in _db.Orders.AsNoTracking() on oi.OrderId equals o.Id
                where CompletedStatuses.Contains(o.Status) && oi.Quantity > oi.ReturnedQuantity
                group new { oi, o } by oi.ProductId into g
                select new
                {
                    ProductId = g.Key,
                    TotalQuantity = g.Sum(x => x.oi.Quantity - x.oi.ReturnedQuantity),
                    // Integer half-up rounding mirrors OrderMath.AllocatedGoodsRevenue for positive
                    // amounts: floor((gross * goodsPaid + orderTotal / 2) / orderTotal), with
                    // goodsPaid = max(0, DiscountedTotal - max(0, ShippingFee)) as in GoodsPaidTotal.
                    TotalRevenue = g.Sum(x =>
                        x.o.Total > 0
                        && x.o.DiscountedTotal - (x.o.ShippingFee > 0 ? x.o.ShippingFee : 0) > 0
                            ? (((long)x.oi.UnitPrice * (x.oi.Quantity - x.oi.ReturnedQuantity)
                                * (x.o.DiscountedTotal - (x.o.ShippingFee > 0 ? x.o.ShippingFee : 0)))
                               + x.o.Total / 2) / x.o.Total
                            : 0L)
                })
            .OrderByDescending(b => b.TotalQuantity)
            .Take(5)
            .ToListAsync();

        var bestSellerIds = bestSellerRows.Select(b => b.ProductId).ToList();
        var bestSellerProducts = await _db.Products
            .AsNoTracking()
            .Where(p => bestSellerIds.Contains(p.Id))
            .Select(p => new { p.Id, p.Name, p.ImageUrl })
            .ToDictionaryAsync(p => p.Id);

        var bestSellers = bestSellerRows
            .Select(b =>
            {
                bestSellerProducts.TryGetValue(b.ProductId, out var product);
                return new BestSellerItem
                {
                    ProductId = b.ProductId,
                    ProductName = product?.Name ?? "N/A",
                    ImageUrl = product?.ImageUrl,
                    TotalQuantity = b.TotalQuantity,
                    TotalRevenue = b.TotalRevenue
                };
            })
            .ToList();

        // ---- Low Stock Products (dùng ngưỡng tập trung từ StockService) ----
        var lowStockProducts = await _stock.GetLowStockAsync();

        // ---- Recent Orders (last 10) ----
        var recentOrders = await _db.Orders
            .AsNoTracking()
            .Include(o => o.OrderItems)
            .ThenInclude(oi => oi.Product)
            .OrderByDescending(o => o.OrderDate)
            .ThenByDescending(o => o.Id)
            .Take(10)
            .ToListAsync();

        // ---- Funnel + marketing ----
        var totalCoupons = await _db.Coupons.CountAsync();
        var activeCoupons = await _db.Coupons.CountAsync(c => c.IsActive && (!c.ExpiryDate.HasValue || c.ExpiryDate > now) && (c.MaxUsage == 0 || c.TimesUsed < c.MaxUsage));
        var totalSubs = await _db.Subscribers.CountAsync(s => s.IsActive);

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

        var points = await LoadRevenueSeriesAsync(localToday, normalized);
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

    /// <summary>
    /// Computes the UTC window for a store-local (Vietnam, UTC+7) calendar range,
    /// independent of the server process timezone.
    /// </summary>
    private static (DateTime StartUtc, DateTime EndUtcExclusive) GetRevenueWindowUtc(DateTime localToday, string normalized)
    {
        var today = localToday.Date;
        if (normalized == "12m")
        {
            var currentMonth = new DateTime(today.Year, today.Month, 1);
            var startMonth = currentMonth.AddMonths(-11);
            return (startMonth.StoreDateStartUtc(), currentMonth.AddMonths(1).StoreDateStartUtc());
        }

        var days = normalized == "90d" ? 90 : 30;
        var startDate = today.AddDays(-(days - 1));
        return (startDate.StoreDateStartUtc(), today.AddDays(1).StoreDateStartUtc());
    }

    /// <summary>
    /// Loads only the orders inside the requested local-date window, projected to the
    /// columns needed by <see cref="BuildRevenueSeries"/>, then buckets them in memory.
    /// </summary>
    private async Task<List<RevenueDataPoint>> LoadRevenueSeriesAsync(DateTime localToday, string normalized)
    {
        var (startUtc, endUtcExclusive) = GetRevenueWindowUtc(localToday, normalized);
        var orders = await _db.Orders
            .AsNoTracking()
            .Where(o => CompletedStatuses.Contains(o.Status)
                && o.OrderDate >= startUtc
                && o.OrderDate < endUtcExclusive)
            .Select(o => new Order
            {
                OrderDate = o.OrderDate,
                DiscountedTotal = o.DiscountedTotal,
                RefundedAmount = o.RefundedAmount,
                Status = o.Status
            })
            .ToListAsync();

        return BuildRevenueSeries(orders, localToday, normalized);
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
                .Select(o => new { LocalDate = o.OrderDate.ToLocalFromUtc().Date, Revenue = OrderMath.NetRevenue(o) })
                .Where(x => x.LocalDate >= startMonth)
                .GroupBy(x => (x.LocalDate.Year, x.LocalDate.Month))
                .ToDictionary(g => g.Key, g => new
                {
                    Amount = g.Sum(x => x.Revenue),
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
            .Select(o => new { LocalDate = o.OrderDate.ToLocalFromUtc().Date, Revenue = OrderMath.NetRevenue(o) })
            .Where(x => x.LocalDate >= startDate && x.LocalDate <= today)
            .GroupBy(x => x.LocalDate)
            .ToDictionary(g => g.Key, g => new
            {
                Amount = g.Sum(x => x.Revenue),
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
            time = DateTime.UtcNow.UtcToStoreLocal().ToString("HH:mm dd/MM")
        });
        TempData["Success"] = "Đã gửi thông báo test qua SignalR!";
        return RedirectToAction(nameof(Index));
    }
}

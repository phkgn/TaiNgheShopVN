using TaiNgheVN.Core.Entities;

namespace TaiNgheVN.Web.Areas.Admin.Models;

public class DashboardViewModel
{
    // ---- Quick Stats (revenue cohort: Confirmed/Processing/Shipped/Delivered only) ----
    public long TotalRevenue { get; set; }
    /// <summary>Number of orders in the revenue cohort (matches TotalRevenue and the sum of RevenueChartData.OrderCount).</summary>
    public int TotalOrders { get; set; }
    /// <summary>Revenue-cohort orders placed on the local today date (matches the last RevenueChartData point).</summary>
    public int TodayOrders { get; set; }
    public long TodayRevenue { get; set; }
    public int TotalProducts { get; set; }
    /// <summary>Active registered customers (role Customer; excludes Admin/Manager and locked-out accounts).</summary>
    public int TotalCustomers { get; set; }
    /// <summary>Distinct registered customers with at least one order in the revenue cohort (CompletedStatuses). Guest orders are excluded.</summary>
    public int BuyingCustomers { get; set; }

    // ---- Low Stock Alert ----
    public List<Product> LowStockProducts { get; set; } = new();

    // ---- Revenue Chart (last 30 days) ----
    public List<RevenueDataPoint> RevenueChartData { get; set; } = new();

    // ---- Top 5 Best Sellers ----
    public List<BestSellerItem> BestSellers { get; set; } = new();

    // ---- Recent Orders ----
    public List<Order> RecentOrders { get; set; } = new();

    // ---- Order Status Breakdown ----
    public int PendingOrders { get; set; }
    public int ConfirmedOrders { get; set; }
    public int ProcessingOrders { get; set; }
    public int ShippedOrders { get; set; }
    public int DeliveredOrders { get; set; }
    public int CancelledOrders { get; set; }

    // ---- Funnel (view->cart->checkout) ước tính ----
    public int TotalCoupons { get; set; }
    public int ActiveCoupons { get; set; }
    public int TotalSubscribers { get; set; }
    /// <summary>BuyingCustomers / TotalCustomers * 100, rounded to 1 decimal (0 when there are no customers).</summary>
    public double ConversionRate { get; set; }
}

public class RevenueDataPoint
{
    public string Date { get; set; } = string.Empty;
    public long Amount { get; set; }
    public int OrderCount { get; set; }
}

public class BestSellerItem
{
    public int ProductId { get; set; }
    public string ProductName { get; set; } = string.Empty;
    public string? ImageUrl { get; set; }
    public int TotalQuantity { get; set; }
    /// <summary>
    /// Net goods revenue allocated to this product: order GoodsPaidTotal (after membership/coupon
    /// discounts, excluding shipping) proportional to remaining sold line gross value, net of returned quantity.
    /// Mirrors OrderMath.AllocatedGoodsRevenue / OrderMath.RefundAmount allocation basis.
    /// </summary>
    public long TotalRevenue { get; set; }
}

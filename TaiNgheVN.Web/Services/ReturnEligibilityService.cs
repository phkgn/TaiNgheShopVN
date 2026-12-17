using Microsoft.EntityFrameworkCore;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Infrastructure.Data;

namespace TaiNgheVN.Web.Services;

/// <summary>
/// Truy vấn mốc giao hàng thực tế và đánh giá điều kiện đổi trả dùng chung cho
/// AccountController (OrderDetails) và ReturnsController (GET/POST Create).
/// </summary>
public static class ReturnEligibilityService
{
    /// <summary>
    /// Thời điểm giao hàng thực tế (UTC): log chuyển sang Delivered gần nhất; nếu đơn cũ
    /// không có log thì fallback OrderDate.
    /// </summary>
    public static async Task<DateTime> GetDeliveredAtUtcAsync(AppDbContext db, int orderId, DateTime orderDate)
    {
        var deliveredLog = await db.OrderLogs
            .Where(l => l.OrderId == orderId && l.NewStatus == OrderStatus.Delivered)
            .OrderByDescending(l => l.Timestamp)
            .Select(l => (DateTime?)l.Timestamp)
            .FirstOrDefaultAsync();
        return ReturnEligibility.ResolveDeliveredAtUtc(orderDate, deliveredLog);
    }

    public static async Task<ReturnEligibilityResult> EvaluateAsync(
        AppDbContext db,
        Order order,
        DateTime? utcNow = null)
    {
        var deliveredAtUtc = await GetDeliveredAtUtcAsync(db, order.Id, order.OrderDate);
        return ReturnEligibility.Evaluate(order, deliveredAtUtc, utcNow);
    }
}

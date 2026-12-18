using TaiNgheVN.Core;

namespace TaiNgheVN.Core.Entities;

/// <summary>
/// Kết quả đánh giá điều kiện đổi trả, dùng chung cho UI và backend để tránh lệch
/// giữa nút "Yêu cầu đổi trả" và <c>ReturnsController</c>.
/// </summary>
public sealed record ReturnEligibilityResult(
    bool IsEligible,
    string Message,
    DateTime DeliveredAtUtc,
    DateTime DeadlineUtc);

/// <summary>
/// Quy tắc điều kiện đổi trả (SSOT): đơn đã giao và còn trong cửa sổ 7 ngày tính
/// từ thời điểm giao hàng thực tế (log Delivered mới nhất, fallback OrderDate).
/// Mọi mốc thời gian được chuẩn hóa về UTC trước khi so sánh.
/// </summary>
public static class ReturnEligibility
{
    public const int ReturnWindowDays = 7;

    public static DateTime ResolveDeliveredAtUtc(DateTime orderDate, DateTime? deliveredAtUtc)
        => (deliveredAtUtc ?? orderDate).AsUtc();

    public static DateTime ResolveDeadlineUtc(DateTime orderDate, DateTime? deliveredAtUtc)
        => ResolveDeliveredAtUtc(orderDate, deliveredAtUtc).AddDays(ReturnWindowDays);

    public static ReturnEligibilityResult Evaluate(
        Order order,
        DateTime? deliveredAtUtc = null,
        DateTime? utcNow = null)
    {
        ArgumentNullException.ThrowIfNull(order);

        var deliveredAt = ResolveDeliveredAtUtc(order.OrderDate, deliveredAtUtc);
        var deadline = deliveredAt.AddDays(ReturnWindowDays);
        var now = (utcNow ?? DateTime.UtcNow).AsUtc();

        if (order.Status != OrderStatus.Delivered)
            return new ReturnEligibilityResult(false, "Chỉ đổi trả đơn đã giao thành công.", deliveredAt, deadline);

        var positiveItems = order.OrderItems.Where(oi => oi.Quantity > 0).ToList();
        if (TaiNgheVN.Core.Pricing.OrderMath.IsFullyRefunded(order)
            || (positiveItems.Count > 0 && positiveItems.All(oi => oi.ReturnedQuantity >= oi.Quantity)))
            return new ReturnEligibilityResult(false, "Đơn hàng đã được đổi trả/hoàn tiền toàn bộ.", deliveredAt, deadline);

        // Cửa sổ 7 ngày tính từ ngày giao hàng thực tế (log Delivered), không phải ngày đặt.
        if (now > deadline)
            return new ReturnEligibilityResult(false,
                $"Đã quá {ReturnWindowDays} ngày kể từ ngày nhận hàng — không còn đổi trả.",
                deliveredAt, deadline);

        return new ReturnEligibilityResult(true, string.Empty, deliveredAt, deadline);
    }
}

namespace TaiNgheVN.Core.Entities;

/// <summary>
/// SSOT cho cách hiển thị và trạng thái ghi nhận của <see cref="Order.PointsEarned"/>.
/// Khi đặt hàng, PointsEarned chỉ là số điểm dự kiến; MembershipPoints chỉ thực sự được
/// cộng khi Admin chuyển đơn sang Delivered với buyer hợp lệ và PointsEarned &gt; 0
/// (Admin/OrdersController.UpdateStatus → MembershipPointsService). Đơn Cancelled hoặc
/// chưa giao thì không bao giờ được cộng điểm.
/// </summary>
public static class OrderPointsPresentation
{
    /// <summary>Reference ledger duy nhất cho lần cộng điểm của một đơn khi Delivered.</summary>
    public static string EarnedReference(int orderId) => $"Order#{orderId}:Earned";

    /// <summary>
    /// Đơn đã thực sự phát sinh credit điểm theo guard của Admin UpdateStatus:
    /// trạng thái Delivered, có buyer (UserId không rỗng) và PointsEarned &gt; 0.
    /// Đơn Delivered không gắn tài khoản hoặc PointsEarned = 0 không được cộng.
    /// </summary>
    public static bool IsCredited(Order order)
    {
        ArgumentNullException.ThrowIfNull(order);
        return order.PointsEarned > 0
            && order.Status == OrderStatus.Delivered
            && !string.IsNullOrEmpty(order.UserId);
    }

    /// <summary>Các trạng thái trước khi giao: PointsEarned mới là dự kiến.</summary>
    public static bool IsProjected(Order order)
    {
        ArgumentNullException.ThrowIfNull(order);
        if (order.PointsEarned <= 0) return false;
        return order.Status is OrderStatus.Pending
            or OrderStatus.Confirmed
            or OrderStatus.Processing
            or OrderStatus.Shipped;
    }

    /// <summary>Đơn đã hủy: không bao giờ được cộng điểm dù snapshot PointsEarned &gt; 0.</summary>
    public static bool IsCancelled(Order order)
    {
        ArgumentNullException.ThrowIfNull(order);
        return order.PointsEarned > 0 && order.Status == OrderStatus.Cancelled;
    }

    /// <summary>Đơn Delivered không gắn tài khoản nên không thể cộng điểm vào ví thành viên.</summary>
    public static bool IsUncreditableDelivered(Order order)
    {
        ArgumentNullException.ThrowIfNull(order);
        return order.PointsEarned > 0
            && order.Status == OrderStatus.Delivered
            && string.IsNullOrEmpty(order.UserId);
    }

    /// <summary>
    /// Nhãn hiển thị thống nhất cho mọi view/API phía UI; rỗng khi không có gì để hiển thị.
    /// </summary>
    public static string GetLabel(Order order)
    {
        ArgumentNullException.ThrowIfNull(order);
        if (order.PointsEarned <= 0) return string.Empty;
        if (IsCredited(order))
            return $"+{order.PointsEarned} điểm đã cộng khi giao hàng (đổi trả có thể thu hồi)";
        if (IsProjected(order))
            return $"Dự kiến +{order.PointsEarned} điểm sau khi giao thành công";
        if (IsCancelled(order))
            return "Không cộng điểm (đơn đã hủy)";
        if (IsUncreditableDelivered(order))
            return "Không tích điểm (đơn không gắn tài khoản)";
        return string.Empty;
    }
}

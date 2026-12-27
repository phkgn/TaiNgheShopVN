namespace TaiNgheVN.Core.Entities;

/// <summary>
/// Trạng thái thanh toán của đơn hàng, tách biệt hoàn toàn khỏi <see cref="OrderStatus"/>
/// (vòng đời xử lý/giao hàng). Một đơn COD có thể Delivered nhưng chỉ Paid khi đã thu tiền;
/// một đơn online có thể Confirmed nhưng vẫn chưa Paid nếu chưa có chứng từ thanh toán.
/// </summary>
public enum PaymentStatus
{
    Unpaid = 0,
    Pending = 1,
    PendingConfirmation = 2,
    Paid = 3,
    Failed = 4,
    Refunded = 5,
    RefundPending = 6
}

public static class PaymentStatusHelper
{
    /// <summary>Trạng thái thanh toán ban đầu khi tạo đơn: COD thu khi giao (Unpaid), online chờ cổng (Pending).</summary>
    public static PaymentStatus InitialStatus(PaymentMethod method) =>
        method == PaymentMethod.COD ? PaymentStatus.Unpaid : PaymentStatus.Pending;

    /// <summary>Đơn online phải có bằng chứng thanh toán (Paid) trước khi xác nhận/giao hàng.</summary>
    public static bool RequiresPaymentProof(PaymentMethod method) => method != PaymentMethod.COD;

    /// <summary>
    /// True khi khoản tiền của đơn vẫn chưa được thanh toán/đối soát xong
    /// (Unpaid/Pending/PendingConfirmation/Failed). Paid và Refunded là trạng thái đã tất toán.
    /// </summary>
    public static bool IsOutstanding(PaymentStatus status) =>
        status is PaymentStatus.Unpaid
            or PaymentStatus.Pending
            or PaymentStatus.PendingConfirmation
            or PaymentStatus.Failed;

    public static string GetDisplayName(PaymentStatus status) => status switch
    {
        PaymentStatus.Unpaid => "Chưa thanh toán",
        PaymentStatus.Pending => "Chờ thanh toán",
        PaymentStatus.PendingConfirmation => "Chờ xác nhận chuyển khoản",
        PaymentStatus.Paid => "Đã thanh toán",
        PaymentStatus.Failed => "Thanh toán thất bại",
        PaymentStatus.Refunded => "Đã hoàn tiền",
        PaymentStatus.RefundPending => "Chờ hoàn tiền",
        _ => status.ToString()
    };

    public static string GetShortName(PaymentStatus status) => status switch
    {
        PaymentStatus.Unpaid => "Chưa TT",
        PaymentStatus.Pending => "Chờ TT",
        PaymentStatus.PendingConfirmation => "Chờ đối soát",
        PaymentStatus.Paid => "Đã TT",
        PaymentStatus.Failed => "Thất bại",
        PaymentStatus.Refunded => "Hoàn tiền",
        PaymentStatus.RefundPending => "Chờ hoàn tiền",
        _ => status.ToString()
    };

    public static string GetBadgeClass(PaymentStatus status) => status switch
    {
        PaymentStatus.Unpaid => "bg-secondary",
        PaymentStatus.Pending => "bg-warning text-dark",
        PaymentStatus.PendingConfirmation => "bg-info text-dark",
        PaymentStatus.Paid => "bg-success",
        PaymentStatus.Failed => "bg-danger",
        PaymentStatus.Refunded => "bg-dark",
        PaymentStatus.RefundPending => "bg-warning text-dark",
        _ => "bg-secondary"
    };
}

/// <summary>
/// Điều kiện để bắt đầu một phiên thanh toán trực tuyến mới (chuyển khoản ngân hàng).
/// Chỉ đơn Pending với payment state chưa chốt (Unpaid/Pending/Failed) mới được tạo phiên;
/// PendingConfirmation đang chờ đối soát, Paid/Refunded là trạng thái cuối.
/// </summary>
public static class PaymentSessionPolicy
{
    public static bool CanStart(OrderStatus orderStatus, PaymentStatus paymentStatus) =>
        orderStatus == OrderStatus.Pending
        && paymentStatus is PaymentStatus.Unpaid or PaymentStatus.Pending or PaymentStatus.Failed;

    public static bool CanStart(Order order) => CanStart(order.Status, order.PaymentStatus);

    public static string? BlockedReason(OrderStatus orderStatus, PaymentStatus paymentStatus)
    {
        if (orderStatus != OrderStatus.Pending)
            return "Đơn hàng không còn ở trạng thái chờ thanh toán.";
        if (paymentStatus is PaymentStatus.Paid or PaymentStatus.RefundPending or PaymentStatus.Refunded)
            return paymentStatus == PaymentStatus.RefundPending
                ? "Đơn hàng đang chờ hoàn tiền, không thể tạo phiên thanh toán mới."
                : "Đơn hàng đã thanh toán hoặc đã hoàn tiền.";
        if (paymentStatus == PaymentStatus.PendingConfirmation)
            return "Đơn hàng đang chờ xác nhận chuyển khoản, không thể tạo phiên thanh toán mới.";
        if (!CanStart(orderStatus, paymentStatus))
            return "Đơn hàng không ở trạng thái có thể thanh toán.";
        return null;
    }

    public static string? BlockedReason(Order order) => BlockedReason(order.Status, order.PaymentStatus);
}

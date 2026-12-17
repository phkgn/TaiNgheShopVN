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
    Refunded = 5
}

public static class PaymentStatusHelper
{
    /// <summary>Trạng thái thanh toán ban đầu khi tạo đơn: COD thu khi giao (Unpaid), online chờ cổng (Pending).</summary>
    public static PaymentStatus InitialStatus(PaymentMethod method) =>
        method == PaymentMethod.COD ? PaymentStatus.Unpaid : PaymentStatus.Pending;

    /// <summary>Đơn online phải có bằng chứng thanh toán (Paid) trước khi xác nhận/giao hàng.</summary>
    public static bool RequiresPaymentProof(PaymentMethod method) => method != PaymentMethod.COD;

    public static bool IsPaid(PaymentStatus status) => status == PaymentStatus.Paid;

    public static bool IsAwaitingOnlinePayment(PaymentStatus status) =>
        status is PaymentStatus.Pending or PaymentStatus.PendingConfirmation;

    public static string GetDisplayName(PaymentStatus status) => status switch
    {
        PaymentStatus.Unpaid => "Chưa thanh toán",
        PaymentStatus.Pending => "Chờ thanh toán",
        PaymentStatus.PendingConfirmation => "Chờ xác nhận chuyển khoản",
        PaymentStatus.Paid => "Đã thanh toán",
        PaymentStatus.Failed => "Thanh toán thất bại",
        PaymentStatus.Refunded => "Đã hoàn tiền",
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
        _ => "bg-secondary"
    };
}

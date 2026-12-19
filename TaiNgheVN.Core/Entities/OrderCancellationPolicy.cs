namespace TaiNgheVN.Core.Entities;

/// <summary>
/// Quy tắc hủy đơn đang Pending. Đơn thanh toán trực tuyến (chuyển khoản ngân hàng) có thể đang có
/// giao dịch chờ xử lý ở cổng thanh toán; nếu hủy ngay thì hệ thống hoàn kho/coupon trong khi
/// tiền có thể đã bị trừ. Vì vậy chỉ đơn COD Pending mới được hủy an toàn.
/// </summary>
public static class OrderCancellationPolicy
{
    public static bool IsPendingOnlinePayment(Order order) =>
        IsPendingOnlinePayment(order.Status, order.PaymentMethod);

    public static bool IsPendingOnlinePayment(OrderStatus status, PaymentMethod method) =>
        status == OrderStatus.Pending && method != PaymentMethod.COD;

    /// <summary>
    /// Chỉ đơn Pending thanh toán COD và chưa ghi nhận thanh toán (PaymentStatus.Unpaid) mới được
    /// hủy. Mọi trạng thái khác (kể cả Confirmed/Shipped/Delivered/Cancelled) hoặc đơn đã có bất kỳ
    /// trạng thái thanh toán nào khác đều không được phép hủy từ phía khách.
    /// </summary>
    public static bool CanCancelPending(Order order) =>
        CanCancelPending(order.Status, order.PaymentMethod)
        && order.PaymentStatus == PaymentStatus.Unpaid
        && order.TransferNotifiedAtUtc is null;

    public static bool CanCancelPending(OrderStatus status, PaymentMethod method) =>
        status == OrderStatus.Pending && method == PaymentMethod.COD;
}

namespace TaiNgheVN.Core.Entities;

/// <summary>
/// Quy tắc hủy đơn đang Pending. Đơn thanh toán trực tuyến (MoMo/BankTransfer) có thể đang có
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
        CanCancelPending(order.Status, order.PaymentMethod) && order.PaymentStatus == PaymentStatus.Unpaid;

    public static bool CanCancelPending(OrderStatus status, PaymentMethod method) =>
        status == OrderStatus.Pending && method == PaymentMethod.COD;

    /// <summary>Đơn có trạng thái thanh toán cần chặn thao tác hủy tự động của khách hay không.</summary>
    public static bool IsPaymentBlockingCustomerCancel(Order order) =>
        order.PaymentMethod != PaymentMethod.COD || order.PaymentStatus != PaymentStatus.Unpaid;
}

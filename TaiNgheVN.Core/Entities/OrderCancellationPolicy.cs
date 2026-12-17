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

    public static bool CanCancelPending(Order order) => !IsPendingOnlinePayment(order);

    public static bool CanCancelPending(OrderStatus status, PaymentMethod method) =>
        !IsPendingOnlinePayment(status, method);
}

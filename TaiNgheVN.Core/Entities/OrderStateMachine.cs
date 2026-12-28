namespace TaiNgheVN.Core.Entities;

/// <summary>
/// Nguồn sự thật duy nhất (SSOT) cho state machine của <see cref="OrderStatus"/> và metadata
/// hiển thị trạng thái đơn hàng: transition hợp lệ, danh sách trạng thái kế tiếp (kể cả guard
/// thanh toán/hủy đơn cho admin), tên/badge hiển thị và các bước timeline cho khách hàng.
/// Controller và Razor views không được tự dựng lại các map này.
/// </summary>
public static class OrderStateMachine
{
    private static readonly IReadOnlyDictionary<OrderStatus, IReadOnlyList<OrderStatus>> Transitions =
        new Dictionary<OrderStatus, IReadOnlyList<OrderStatus>>
        {
            [OrderStatus.Pending] = Array.AsReadOnly(new[] { OrderStatus.Confirmed, OrderStatus.Cancelled }),
            [OrderStatus.Confirmed] = Array.AsReadOnly(new[] { OrderStatus.Processing, OrderStatus.Cancelled }),
            [OrderStatus.Processing] = Array.AsReadOnly(new[] { OrderStatus.Shipped, OrderStatus.Cancelled }),
            [OrderStatus.Shipped] = Array.AsReadOnly(new[] { OrderStatus.Delivered }),
            [OrderStatus.Delivered] = Array.Empty<OrderStatus>(),
            [OrderStatus.Cancelled] = Array.Empty<OrderStatus>()
        };

    private static readonly IReadOnlyList<OrderStatus> TimelineStepList = Array.AsReadOnly(new[]
    {
        OrderStatus.Pending,
        OrderStatus.Confirmed,
        OrderStatus.Processing,
        OrderStatus.Shipped,
        OrderStatus.Delivered
    });

    private static readonly IReadOnlyList<OrderStatus> FulfillmentStatusList = Array.AsReadOnly(new[]
    {
        OrderStatus.Confirmed,
        OrderStatus.Processing,
        OrderStatus.Shipped,
        OrderStatus.Delivered
    });

    /// <summary>Các transition cấu trúc của state machine (không phụ thuộc payment method).</summary>
    public static IReadOnlyList<OrderStatus> NextStatuses(OrderStatus from) =>
        Transitions.TryGetValue(from, out var next) ? next : Array.Empty<OrderStatus>();

    /// <summary>
    /// Các trạng thái kế tiếp được phép hiển thị/cho phép trên Admin Details: kết hợp transition
    /// cấu trúc với guard thanh toán trực tuyến và guard hủy đơn Pending online.
    /// </summary>
    public static IReadOnlyList<OrderStatus> NextStatuses(Order order)
    {
        ArgumentNullException.ThrowIfNull(order);

        var structural = NextStatuses(order.Status);
        if (structural.Count == 0) return Array.Empty<OrderStatus>();

        var blocksOnlineUnpaid = PaymentStatusHelper.RequiresPaymentProof(order.PaymentMethod)
            && order.PaymentStatus != PaymentStatus.Paid;

        var available = new List<OrderStatus>(structural.Count);
        foreach (var target in structural)
        {
            if (target == OrderStatus.Cancelled)
            {
                // Đơn Pending thanh toán trực tuyến (chuyển khoản ngân hàng) không được hủy khi giao dịch
                // có thể đang xử lý (ISSUE-ORDER-001).
                if (!OrderCancellationPolicy.IsPendingOnlinePayment(order.Status, order.PaymentMethod))
                    available.Add(target);
                continue;
            }

            if (order.Status == OrderStatus.Pending && target == OrderStatus.Confirmed)
            {
                // BankTransfer Pending xác nhận kèm mã giao dịch; phương thức trực tuyến legacy
                // (nếu còn) cần bằng chứng thanh toán trước khi xác nhận.
                if (order.PaymentMethod == PaymentMethod.BankTransfer || !blocksOnlineUnpaid)
                    available.Add(target);
                continue;
            }

            // Các bước fulfillment chỉ khả dụng khi đơn online đã có chứng từ thanh toán.
            if (!blocksOnlineUnpaid)
                available.Add(target);
        }

        return available;
    }

    public static bool IsValidTransition(OrderStatus from, OrderStatus to) =>
        NextStatuses(from).Contains(to);

    /// <summary>
    /// True khi đơn đang Pending, thanh toán chuyển khoản và khách đã báo chuyển khoản
    /// (PendingConfirmation) — Admin có thể đối soát xác nhận hoặc từ chối (kèm hủy đơn).
    /// </summary>
    public static bool CanRejectBankTransferClaim(Order order)
    {
        ArgumentNullException.ThrowIfNull(order);
        return order.Status == OrderStatus.Pending
            && order.PaymentMethod == PaymentMethod.BankTransfer
            && order.PaymentStatus == PaymentStatus.PendingConfirmation;
    }

    /// <summary>
    /// True khi đơn đã hủy nhưng tiền khách đã thu trước đó cần được hoàn (RefundPending).
    /// </summary>
    public static bool CanConfirmCancelRefund(Order order)
    {
        ArgumentNullException.ThrowIfNull(order);
        return order.Status == OrderStatus.Cancelled
            && order.PaymentStatus == PaymentStatus.RefundPending;
    }

    public static string GetStatusName(OrderStatus status) => status switch
    {
        OrderStatus.Pending => "Chờ xử lý",
        OrderStatus.Confirmed => "Đã xác nhận",
        OrderStatus.Processing => "Đang xử lý",
        OrderStatus.Shipped => "Đang giao",
        OrderStatus.Delivered => "Đã giao",
        OrderStatus.Cancelled => "Đã huỷ",
        _ => status.ToString()
    };

    public static string GetStatusBadgeClass(OrderStatus status) => status switch
    {
        OrderStatus.Pending => "bg-warning text-dark",
        OrderStatus.Confirmed => "bg-info text-dark",
        OrderStatus.Processing => "bg-primary",
        OrderStatus.Shipped => "bg-ship",
        OrderStatus.Delivered => "bg-success",
        OrderStatus.Cancelled => "bg-danger",
        _ => "bg-secondary"
    };

    /// <summary>Các bước timeline giao hàng theo thứ tự cho khách hàng và admin.</summary>
    public static IReadOnlyList<OrderStatus> TimelineSteps => TimelineStepList;

    public static IReadOnlyList<OrderStatus> GetTimelineSteps() => TimelineStepList;

    /// <summary>Vị trí bước timeline (0-based), hoặc -1 cho trạng thái không nằm trên timeline (Cancelled).</summary>
    public static int GetTimelineStepIndex(OrderStatus status)
    {
        for (var i = 0; i < TimelineStepList.Count; i++)
        {
            if (TimelineStepList[i] == status) return i;
        }
        return -1;
    }

    public static string GetTimelineIcon(OrderStatus status) => status switch
    {
        OrderStatus.Pending => "bi-hourglass-split",
        OrderStatus.Confirmed => "bi-check-circle",
        OrderStatus.Processing => "bi-gear",
        OrderStatus.Shipped => "bi-truck",
        OrderStatus.Delivered => "bi-house-check",
        OrderStatus.Cancelled => "bi-x-lg",
        _ => "bi-circle"
    };

    /// <summary>Các trạng thái nhóm fulfillment (đã xác nhận → đã giao), dùng cho revenue/payment guards.</summary>
    public static IReadOnlyList<OrderStatus> FulfillmentStatuses => FulfillmentStatusList;

    public static bool IsFulfillmentStatus(OrderStatus status) => FulfillmentStatusList.Contains(status);

    public static bool IsTerminal(OrderStatus status) =>
        status is OrderStatus.Delivered or OrderStatus.Cancelled;

    public static bool IsInProgress(OrderStatus status) => !IsTerminal(status);
}

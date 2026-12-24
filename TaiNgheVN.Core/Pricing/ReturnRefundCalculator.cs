using System.Text.Json;
using TaiNgheVN.Core.Entities;

namespace TaiNgheVN.Core.Pricing;

/// <summary>Dòng hàng khách yêu cầu trả (JSON [{OrderItemId, Quantity}]).</summary>
public sealed record ReturnRefundLine(int OrderItemId, int Quantity);

/// <summary>Kết quả tính hoàn tiền cho một dòng hàng trong yêu cầu đổi trả.</summary>
public sealed record ReturnRefundLinePreview(
    int OrderItemId,
    long UnitPrice,
    long RequestedQuantity,
    long RemainingQuantity,
    long GrossAmount,
    long RawRefundAmount,
    long ExpectedRefund,
    bool ExceedsRemaining);

/// <summary>
/// Kết quả tính hoàn tiền dùng chung cho preview admin và Approve: phân bổ giảm giá
/// theo OrderMath.RefundAmount, loại phí ship (GoodsPaidTotal), gộp dòng trùng,
/// kiểm tra số lượng còn lại và cap tổng hoàn lũy kế theo đơn.
/// </summary>
public sealed record ReturnRefundPreview(
    long GoodsPaidTotal,
    long AlreadyRefunded,
    long MaxAdditionalRefund,
    IReadOnlyList<ReturnRefundLinePreview> Lines,
    long TotalRefund,
    bool QuantityExceeded);

/// <summary>
/// Tính toán hoàn tiền đổi trả dùng chung (SSOT) cho cả Admin Details preview và Approve,
/// tránh drift giữa số admin thấy trước và RefundAmount thực tế được ghi nhận.
/// </summary>
public static class ReturnRefundCalculator
{
    public static List<ReturnRefundLine> ToLines(IEnumerable<ReturnRequestItem>? items)
    {
        if (items is null) return new();
        return items.Select(i => new ReturnRefundLine(i.OrderItemId, i.Quantity)).ToList();
    }

    public static List<ReturnRefundLine> ParseLines(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new();
        try
        {
            return JsonSerializer.Deserialize<List<ReturnRefundLine>>(json) ?? new();
        }
        catch
        {
            return new();
        }
    }

    /// <summary>
    /// Tính refund dự kiến cho yêu cầu hiện tại.
    /// </summary>
    /// <param name="order">Đơn hàng đã include OrderItems.</param>
    /// <param name="requestedLines">Các dòng yêu cầu trả của request hiện tại.</param>
    /// <param name="priorResolvedRequests">
    /// Các ReturnRequest khác cùng đơn đã Approved/Completed (không gồm request hiện tại).
    /// </param>
    public static ReturnRefundPreview Calculate(
        Order order,
        IEnumerable<ReturnRefundLine> requestedLines,
        IEnumerable<ReturnRequest> priorResolvedRequests)
    {
        var goodsPaidTotal = OrderMath.GoodsPaidTotal(order);

        var alreadyQty = new Dictionary<int, long>();
        long alreadyRefunded = 0;
        foreach (var other in priorResolvedRequests)
        {
            if (other.Status is not (ReturnStatus.Approved or ReturnStatus.Completed)) continue;
            foreach (var ln in other.Items)
            {
                if (ln.Quantity <= 0) continue;
                AddSaturated(alreadyQty, ln.OrderItemId, ln.Quantity);
            }
            alreadyRefunded = AddSaturated(alreadyRefunded, Math.Max(0L, other.RefundAmount));
        }

        var requestedByItem = new Dictionary<int, long>();
        var itemOrder = new List<int>();
        foreach (var ln in requestedLines)
        {
            if (ln.Quantity <= 0) continue;
            if (order.OrderItems.All(x => x.Id != ln.OrderItemId)) continue;
            if (!requestedByItem.ContainsKey(ln.OrderItemId)) itemOrder.Add(ln.OrderItemId);
            AddSaturated(requestedByItem, ln.OrderItemId, ln.Quantity);
        }

        var maxAdditionalRefund = Math.Max(0L, goodsPaidTotal - alreadyRefunded);
        var lines = new List<ReturnRefundLinePreview>(itemOrder.Count);
        var quantityExceeded = false;

        foreach (var itemId in itemOrder)
        {
            var oi = order.OrderItems.First(x => x.Id == itemId);
            var requested = requestedByItem[itemId];
            var remaining = (long)oi.Quantity - alreadyQty.GetValueOrDefault(itemId);
            var exceeds = requested > remaining;
            if (exceeds) quantityExceeded = true;

            var qtyForMath = requested > int.MaxValue ? int.MaxValue : (int)requested;
            var gross = SafeMultiply(oi.UnitPrice, requested);
            var rawRefund = OrderMath.RefundAmount(oi.UnitPrice, qtyForMath, order.Total, goodsPaidTotal);

            lines.Add(new ReturnRefundLinePreview(
                OrderItemId: itemId,
                UnitPrice: oi.UnitPrice,
                RequestedQuantity: requested,
                RemainingQuantity: Math.Max(0L, remaining),
                GrossAmount: gross,
                RawRefundAmount: rawRefund,
                ExpectedRefund: 0,
                ExceedsRemaining: exceeds));
        }

        // Nếu vượt số lượng còn lại, Approve sẽ từ chối toàn bộ request => không hoàn tiền.
        if (quantityExceeded)
        {
            return new ReturnRefundPreview(
                GoodsPaidTotal: goodsPaidTotal,
                AlreadyRefunded: alreadyRefunded,
                MaxAdditionalRefund: maxAdditionalRefund,
                Lines: lines,
                TotalRefund: 0,
                QuantityExceeded: true);
        }

        long totalRaw = 0;
        foreach (var line in lines)
            totalRaw = AddSaturated(totalRaw, line.RawRefundAmount);

        var totalRefund = Math.Min(totalRaw, maxAdditionalRefund);

        // Phân bổ cap lũy kế vào từng dòng để tổng các dòng hiển thị khớp tổng thực hoàn.
        long remainingCap = totalRefund;
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            var expected = Math.Min(line.RawRefundAmount, remainingCap);
            remainingCap -= expected;
            lines[i] = line with { ExpectedRefund = expected };
        }

        return new ReturnRefundPreview(
            GoodsPaidTotal: goodsPaidTotal,
            AlreadyRefunded: alreadyRefunded,
            MaxAdditionalRefund: maxAdditionalRefund,
            Lines: lines,
            TotalRefund: totalRefund,
            QuantityExceeded: false);
    }

    private static void AddSaturated(Dictionary<int, long> map, int key, int value)
    {
        var current = map.GetValueOrDefault(key);
        map[key] = AddSaturated(current, value);
    }

    private static long AddSaturated(long a, long b)
    {
        if (b <= 0) return a;
        return a > long.MaxValue - b ? long.MaxValue : a + b;
    }

    private static long SafeMultiply(long unitPrice, long quantity)
    {
        if (unitPrice <= 0 || quantity <= 0) return 0;
        if (quantity > long.MaxValue / unitPrice) return long.MaxValue;
        return unitPrice * quantity;
    }
}

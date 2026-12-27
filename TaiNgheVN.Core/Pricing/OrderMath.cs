using TaiNgheVN.Core.Entities;

namespace TaiNgheVN.Core.Pricing;

/// <summary>
/// Các phép tính tiền/điểm dùng chung giữa checkout, hoàn trả và báo cáo.
/// Chính sách làm tròn (ISSUE-PRICING-008): mọi giá trị tiền/điểm/điểm phần trăm đều
/// tính bằng <see cref="decimal"/> và làm tròn <see cref="MidpointRounding.AwayFromZero"/>
/// (half away from zero) về đơn vị nguyên, không cắt xuống và không dùng double/banker's.
/// Riêng hoàn tiền nhiều dòng: <see cref="RefundAmount"/> làm tròn từng dòng theo chính sách này,
/// còn tổng tích lũy được cap theo GoodsPaidTotal bởi <see cref="ReturnRefundCalculator"/>
/// và ReturnsController.Approve để tổng đã hoàn không bao giờ vượt số tiền hàng thực đã trả.
/// </summary>
public static class OrderMath
{
    private const MidpointRounding RoundingPolicy = MidpointRounding.AwayFromZero;

    private static long RoundToVnd(decimal value)
        => (long)Math.Round(value, RoundingPolicy);

    public static long MembershipDiscountAmount(long total, int discountPercent, long? maxDiscountCap = null)
    {
        if (discountPercent <= 0 || total <= 0) return 0;
        var pct = Math.Clamp(discountPercent, 0, 100);
        var raw = RoundToVnd((decimal)total * pct / 100m);
        if (maxDiscountCap.HasValue && maxDiscountCap.Value > 0)
            return Math.Min(raw, maxDiscountCap.Value);
        return raw;
    }

    public static long MembershipDiscountAmount(long total, MembershipLevel level)
    {
        var pct = MembershipHelper.GetDiscountPercent(level);
        var cap = MembershipHelper.GetMaxDiscountCap(level);
        return MembershipDiscountAmount(total, pct, cap);
    }

    public static long CouponDiscountAmount(long total, int couponPercent, long maxDiscountAmount = 0)
    {
        if (couponPercent <= 0 || total <= 0) return 0;
        var pct = Math.Clamp(couponPercent, 0, 100);
        var raw = RoundToVnd((decimal)total * pct / 100m);
        if (maxDiscountAmount > 0)
            return Math.Min(raw, maxDiscountAmount);
        return raw;
    }

    /// <summary>
    /// Tổng tiền hàng sau khi trừ giảm thành viên và mã giảm giá (chưa gồm phí ship).
    /// </summary>
    public static long GrandTotal(long subtotal, long membershipDiscount, long couponDiscount)
    {
        if (subtotal <= 0) return 0;
        var total = subtotal - Math.Max(0L, membershipDiscount) - Math.Max(0L, couponDiscount);
        return Math.Max(0L, total);
    }

    /// <summary>
    /// Tổng thanh toán cuối cùng của đơn hàng = tiền hàng sau giảm + phí vận chuyển.
    /// </summary>
    public static long GrandTotalWithShipping(long subtotal, long membershipDiscount, long couponDiscount, long shippingFee)
    {
        return GrandTotal(subtotal, membershipDiscount, couponDiscount) + Math.Max(0L, shippingFee);
    }

    /// <summary>
    /// Số tiền hàng thực khách đã trả (trừ phí ship), dùng cho tính hoàn trả & tích điểm.
    /// </summary>
    public static long GoodsPaidTotal(Order order)
        => Math.Max(0L, order.DiscountedTotal - Math.Max(0L, order.ShippingFee));

    /// <summary>
    /// Doanh thu ròng của một đơn sau khi trừ phần hàng đã hoàn tiền (ship không hoàn).
    /// Không bao giờ âm.
    /// </summary>
    public static long NetRevenue(Order order)
        => Math.Max(0L, order.DiscountedTotal - Math.Max(0L, order.RefundedAmount));

    /// <summary>
    /// Số ngày ân hạn sau mốc fulfillment để thu tiền trước khi tính quá hạn.
    /// </summary>
    public const int ReceivableGraceDays = 7;

    /// <summary>
    /// True khi đơn là khoản phải thu thực sự: đã qua bước xác nhận fulfillment
    /// (Confirmed/Processing/Shipped/Delivered — theo <see cref="OrderStateMachine.IsFulfillmentStatus"/>)
    /// và trạng thái thanh toán vẫn chưa tất toán (<see cref="PaymentStatusHelper.IsOutstanding"/>).
    /// Loại đơn Pending chưa xác nhận, Cancelled, và mọi đơn đã Paid/Refunded (đơn online đã thu tiền).
    /// </summary>
    public static bool IsReceivable(Order order)
    {
        ArgumentNullException.ThrowIfNull(order);
        return OrderStateMachine.IsFulfillmentStatus(order.Status)
            && PaymentStatusHelper.IsOutstanding(order.PaymentStatus);
    }

    /// <summary>
    /// Mốc UTC đến hạn thu tiền của khoản phải thu: thời điểm transition fulfillment gần nhất
    /// trong <see cref="Order.OrderLogs"/> cộng <see cref="ReceivableGraceDays"/> ngày.
    /// Với đơn legacy không có OrderLog, dùng OrderDate làm mốc tối thiểu thay thế.
    /// </summary>
    public static DateTime GetReceivableDueAtUtc(Order order)
    {
        ArgumentNullException.ThrowIfNull(order);
        var milestoneUtc = order.OrderLogs
            .Where(l => OrderStateMachine.IsFulfillmentStatus(l.NewStatus))
            .Select(l => (DateTime?)l.Timestamp.AsUtc())
            .Max();
        var anchorUtc = milestoneUtc ?? order.OrderDate.AsUtc();
        return anchorUtc.AddDays(ReceivableGraceDays);
    }

    /// <summary>
    /// Số ngày quá hạn thu tiền (0 nếu chưa quá hạn hoặc không phải khoản phải thu).
    /// Không dùng cứng OrderDate + 7 khi đơn đã có log fulfillment.
    /// </summary>
    public static int DaysOverdue(Order order, DateTime nowUtc)
    {
        ArgumentNullException.ThrowIfNull(order);
        if (!IsReceivable(order)) return 0;
        var overdueDays = (nowUtc.AsUtc() - GetReceivableDueAtUtc(order)).TotalDays;
        return overdueDays <= 0 ? 0 : (int)Math.Floor(overdueDays);
    }

    /// <summary>
    /// True khi toàn bộ giá trị hàng thực trả của đơn đã được hoàn (không tính ship).
    /// </summary>
    public static bool IsFullyRefunded(Order order)
    {
        var goodsPaid = GoodsPaidTotal(order);
        return goodsPaid > 0 && Math.Max(0L, order.RefundedAmount) >= goodsPaid;
    }

    /// <summary>
    /// Số tiền giảm coupon thực tế của đơn (ưu tiên snapshot mới; fallback cho đơn cũ trước migration).
    /// </summary>
    public static long EffectiveCouponDiscount(Order order)
    {
        if (order.CouponDiscountAmount > 0) return order.CouponDiscountAmount;
        if (order.CouponDiscountPercent <= 0 || order.Total <= 0) return 0;
        return CouponDiscountAmount(order.Total, order.CouponDiscountPercent);
    }

    /// <summary>
    /// Số tiền giảm thành viên thực tế của đơn (ưu tiên snapshot mới; fallback cho đơn cũ trước migration).
    /// </summary>
    public static long EffectiveMembershipDiscount(Order order)
    {
        if (order.MembershipDiscountAmount > 0) return order.MembershipDiscountAmount;
        return RecordedMembershipDiscount(order.Total, GoodsPaidTotal(order), order.DiscountPercent, order.CouponDiscountPercent);
    }

    /// <summary>
    /// Tính số tiền giảm thành viên thực tế đã ghi nhận trên một Order (tương thích cả đơn cũ không trần và đơn mới có trần).
    /// </summary>
    public static long RecordedMembershipDiscount(long orderTotal, long orderGoodsPaidTotal, int discountPercent, int couponDiscountPercent)
    {
        if (discountPercent <= 0 || orderTotal <= 0) return 0;
        var couponDiscount = CouponDiscountAmount(orderTotal, couponDiscountPercent);
        var actualTotalDiscount = Math.Max(0L, orderTotal - orderGoodsPaidTotal);
        return Math.Max(0L, actualTotalDiscount - couponDiscount);
    }

    /// <summary>
    /// Tiền hoàn cho số lượng hàng trả lại, tính theo giá thực khách đã trả cho hàng hóa
    /// (phân bổ theo tỷ lệ giảm giá chung của đơn: GoodsPaidTotal / Total).
    /// </summary>
    public static long RefundAmount(long unitPrice, int quantity, long orderTotal, long orderGoodsPaidTotal)
    {
        if (unitPrice <= 0 || quantity <= 0 || orderTotal <= 0 || orderGoodsPaidTotal <= 0) return 0;
        var gross = (decimal)unitPrice * quantity;
        var paid = gross * orderGoodsPaidTotal / orderTotal;
        var rounded = RoundToVnd(paid);
        return Math.Max(0L, rounded);
    }

    /// <summary>
    /// Doanh thu thuần hàng hóa phân bổ cho một dòng/nhóm sản phẩm: lấy tiền hàng thực trả
    /// của đơn (<see cref="GoodsPaidTotal"/> — sau giảm giá thành viên/mã giảm giá, chưa gồm
    /// phí ship) nhân tỷ lệ giá trị gộp của dòng trên tổng giá trị hàng của đơn (Order.Total).
    /// Cùng tỷ lệ phân bổ và cách làm tròn với <see cref="RefundAmount"/> để báo cáo không lệch
    /// với số tiền đã hoàn khi đổi trả một phần.
    /// </summary>
    public static long AllocatedGoodsRevenue(long lineGrossAmount, long orderTotal, long orderGoodsPaidTotal)
    {
        if (lineGrossAmount <= 0 || orderTotal <= 0 || orderGoodsPaidTotal <= 0) return 0;
        var paid = (decimal)lineGrossAmount * orderGoodsPaidTotal / orderTotal;
        var rounded = RoundToVnd(paid);
        return Math.Max(0L, rounded);
    }

    /// <summary>
    /// Số điểm tích lũy cần thu hồi khi hoàn tiền. Không vượt quá số điểm đã cộng
    /// của đơn và không âm.
    /// </summary>
    public static int RevokePoints(int pointsEarned, long refund, long orderGoodsPaidTotal)
    {
        if (pointsEarned <= 0 || refund <= 0 || orderGoodsPaidTotal <= 0) return 0;
        var raw = (decimal)pointsEarned * refund / orderGoodsPaidTotal;
        var revoke = (int)Math.Round(raw, RoundingPolicy);
        if (revoke < 0) revoke = 0;
        return Math.Min(pointsEarned, revoke);
    }

    /// <summary>
    /// Số điểm tích lũy cần thu hồi lũy kế theo tổng tiền hàng đã hoàn (không gồm ship).
    /// Hoàn đủ GoodsPaidTotal luôn thu hồi đúng PointsEarned, tránh thiếu điểm do
    /// làm tròn độc lập từng đợt hoàn trả một phần.
    /// </summary>
    public static int CumulativeRevokePoints(int pointsEarned, long cumulativeRefunded, long orderGoodsPaidTotal)
    {
        if (pointsEarned <= 0 || cumulativeRefunded <= 0 || orderGoodsPaidTotal <= 0) return 0;
        if (cumulativeRefunded >= orderGoodsPaidTotal) return pointsEarned;
        var raw = (decimal)pointsEarned * cumulativeRefunded / orderGoodsPaidTotal;
        var revoke = (int)Math.Round(raw, RoundingPolicy);
        if (revoke < 0) revoke = 0;
        return Math.Min(pointsEarned, revoke);
    }

    /// <summary>
    /// Số điểm cần thu hồi ngay cho đợt hoàn hiện tại = mục tiêu lũy kế trừ số điểm
    /// đã thu hồi trước đó của cùng đơn hàng.
    /// </summary>
    public static int PointsToRevokeNow(
        int pointsEarned,
        long cumulativeRefunded,
        long orderGoodsPaidTotal,
        int alreadyRevokedPoints)
    {
        var target = CumulativeRevokePoints(pointsEarned, cumulativeRefunded, orderGoodsPaidTotal);
        return Math.Max(0, target - Math.Max(0, alreadyRevokedPoints));
    }

    /// <summary>
    /// Chia điểm thưởng khi đơn giao thành công: trừ công nợ điểm trước, phần còn lại mới cộng ví.
    /// </summary>
    public static (int DebtSettled, int BalanceCredited) SplitEarnedPoints(int pointsEarned, int outstandingDebt)
    {
        if (pointsEarned <= 0) return (0, 0);
        var settled = Math.Min(Math.Max(0, outstandingDebt), pointsEarned);
        return (settled, pointsEarned - settled);
    }

    /// <summary>
    /// Chia thu hồi điểm khi duyệt đổi trả: trừ tối đa số dư hiện có, phần thiếu ghi thành công nợ.
    /// </summary>
    public static (int Collected, int DebtAdded) SplitRevokedPoints(int revoke, int availableBalance)
    {
        if (revoke <= 0) return (0, 0);
        var collected = Math.Min(Math.Max(0, availableBalance), revoke);
        return (collected, revoke - collected);
    }

    /// <summary>
    /// Phần VAT đã bao gồm trong một khoản tiền hàng đã gồm VAT (giá bán lẻ VN mặc định đã gồm VAT).
    /// Làm tròn half-away-from-zero về đồng; trả 0 nếu số tiền hoặc thuế suất không dương.
    /// </summary>
    public static long IncludedVatAmount(long vatInclusiveGoodsAmount, decimal vatRatePercent)
    {
        if (vatInclusiveGoodsAmount <= 0 || vatRatePercent <= 0) return 0;
        var rate = NormalizeVatRatePercent(vatRatePercent);
        var net = (decimal)vatInclusiveGoodsAmount / (1m + rate / 100m);
        var vat = (decimal)vatInclusiveGoodsAmount - net;
        return RoundToVnd(vat);
    }

    /// <summary>
    /// Chuẩn hoá thuế suất VAT (%) cho hiển thị: âm/0 => 0 (tắt dòng VAT), trên 100% => chặn ở 100%.
    /// </summary>
    public static decimal NormalizeVatRatePercent(decimal vatRatePercent)
        => vatRatePercent <= 0m ? 0m : Math.Min(vatRatePercent, 100m);

    /// <summary>
    /// Phân rã VAT trên hoá đơn theo snapshot tiền của Order. Order.DiscountedTotal đã gồm phí ship,
    /// nên cơ sở chịu thuế là tiền hàng thực trả (GoodsPaidTotal = DiscountedTotal - ShippingFee).
    /// Giá bán là giá đã gồm VAT: khoản VAT này là thông tin 'đã bao gồm', không cộng thêm vào tổng.
    /// </summary>
    public static InvoiceVatBreakdown VatBreakdown(Order order, decimal vatRatePercent)
    {
        ArgumentNullException.ThrowIfNull(order);
        var rate = NormalizeVatRatePercent(vatRatePercent);
        var taxableGoods = GoodsPaidTotal(order);
        var vatAmount = IncludedVatAmount(taxableGoods, rate);
        var applicable = rate > 0m && taxableGoods > 0;
        var label = applicable
            ? $"Đã bao gồm VAT ({rate:0.##}%) trong tiền hàng"
            : string.Empty;
        return new InvoiceVatBreakdown(applicable, rate, taxableGoods, vatAmount, label);
    }
}

/// <summary>
/// Kết quả phân rã VAT (đã bao gồm trong giá hàng) dùng cho hoá đơn in.
/// </summary>
public readonly record struct InvoiceVatBreakdown(
    bool IsApplicable,
    decimal RatePercent,
    long TaxableGoodsAmount,
    long VatAmount,
    string Label);

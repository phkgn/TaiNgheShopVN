using TaiNgheVN.Core.Entities;

namespace TaiNgheVN.Core.Pricing;

/// <summary>
/// Các phép tính tiền/điểm dùng chung giữa checkout, hoàn trả và báo cáo.
/// </summary>
public static class OrderMath
{
    public static long MembershipDiscountAmount(long total, int discountPercent, long? maxDiscountCap = null)
    {
        if (discountPercent <= 0 || total <= 0) return 0;
        var pct = Math.Clamp(discountPercent, 0, 100);
        var raw = (long)((decimal)total * pct / 100m);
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
        var raw = (long)((decimal)total * pct / 100m);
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
        var rounded = (long)Math.Round(paid, MidpointRounding.AwayFromZero);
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
        var revoke = (int)Math.Round(raw, MidpointRounding.AwayFromZero);
        if (revoke < 0) revoke = 0;
        return Math.Min(pointsEarned, revoke);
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
}

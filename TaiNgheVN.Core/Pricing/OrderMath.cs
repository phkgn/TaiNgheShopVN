namespace TaiNgheVN.Core.Pricing;

/// <summary>
/// Các phép tính tiền/điểm dùng chung giữa checkout, hoàn trả và báo cáo.
/// </summary>
public static class OrderMath
{
    public static long MembershipDiscountAmount(long total, int discountPercent)
    {
        if (discountPercent <= 0 || total <= 0) return 0;
        var pct = Math.Clamp(discountPercent, 0, 100);
        return (long)((decimal)total * pct / 100m);
    }

    public static long CouponDiscountAmount(long total, int couponPercent)
    {
        if (couponPercent <= 0 || total <= 0) return 0;
        var pct = Math.Clamp(couponPercent, 0, 100);
        return (long)((decimal)total * pct / 100m);
    }

    public static long GrandTotal(long subtotal, long membershipDiscount, long couponDiscount)
    {
        if (subtotal <= 0) return 0;
        var total = subtotal - Math.Max(0L, membershipDiscount) - Math.Max(0L, couponDiscount);
        return Math.Max(0L, total);
    }

    /// <summary>
    /// Tiền hoàn cho số lượng hàng trả lại, tính theo giá thực khách đã trả
    /// (phân bổ theo tỷ lệ giảm giá chung của đơn: DiscountedTotal / Total).
    /// </summary>
    public static long RefundAmount(long unitPrice, int quantity, long orderTotal, long orderDiscountedTotal)
    {
        if (unitPrice <= 0 || quantity <= 0 || orderTotal <= 0 || orderDiscountedTotal <= 0) return 0;
        var gross = (decimal)unitPrice * quantity;
        var paid = gross * orderDiscountedTotal / orderTotal;
        var rounded = (long)Math.Round(paid, MidpointRounding.AwayFromZero);
        return Math.Max(0L, rounded);
    }

    /// <summary>
    /// Số điểm tích lũy cần thu hồi khi hoàn tiền. Không vượt quá số điểm đã cộng
    /// của đơn và không âm.
    /// </summary>
    public static int RevokePoints(int pointsEarned, long refund, long orderDiscountedTotal)
    {
        if (pointsEarned <= 0 || refund <= 0 || orderDiscountedTotal <= 0) return 0;
        var revoke = (int)(pointsEarned * (double)refund / orderDiscountedTotal);
        if (revoke < 0) revoke = 0;
        return Math.Min(pointsEarned, revoke);
    }
}

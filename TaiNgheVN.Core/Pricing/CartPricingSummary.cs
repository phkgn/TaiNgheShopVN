using TaiNgheVN.Core.Entities;

namespace TaiNgheVN.Core.Pricing;

/// <summary>
/// Kết quả tính tổng tiền dùng chung cho cart page, mini-cart JSON và checkout summary.
/// Mọi bề mặt (cart/mini-cart/checkout) đều tính subtotal, giảm thành viên (theo hạng + trần),
/// giảm coupon và tổng cuối từ cùng một công thức để không lệch giá giữa các bước.
/// </summary>
public sealed record CartPricingSummary(
    long Subtotal,
    MembershipLevel MembershipLevel,
    int MembershipDiscountPercent,
    long MembershipDiscountAmount,
    string? CouponCode,
    int CouponDiscountPercent,
    long CouponMaxDiscountAmount,
    long CouponDiscountAmount,
    long GoodsTotal,
    long ShippingFee,
    long GrandTotal)
{
    /// <summary>
    /// Tính summary từ subtotal, hạng thành viên và coupon đã được revalidate.
    /// Membership và coupon cùng tính trên subtotal trước giảm (xếp chồng cộng dồn, không lũy tiến);
    /// <see cref="GoodsTotal"/> là tiền hàng sau cả hai giảm giá, <see cref="GrandTotal"/> cộng thêm phí ship.
    /// </summary>
    public static CartPricingSummary Calculate(
        long subtotal,
        MembershipLevel membershipLevel,
        string? couponCode,
        int couponDiscountPercent,
        long couponMaxDiscountAmount,
        long shippingFee = 0)
    {
        var safeSubtotal = Math.Max(0L, subtotal);
        var membershipPercent = MembershipHelper.GetDiscountPercent(membershipLevel);
        var membershipDiscount = OrderMath.MembershipDiscountAmount(safeSubtotal, membershipLevel);
        var couponPercent = Math.Clamp(couponDiscountPercent, 0, 100);
        var couponMax = Math.Max(0L, couponMaxDiscountAmount);
        var couponDiscount = OrderMath.CouponDiscountAmount(safeSubtotal, couponPercent, couponMax);
        var goodsTotal = OrderMath.GrandTotal(safeSubtotal, membershipDiscount, couponDiscount);
        var shipping = Math.Max(0L, shippingFee);
        var grandTotal = goodsTotal + shipping;

        return new CartPricingSummary(
            safeSubtotal,
            membershipLevel,
            membershipPercent,
            membershipDiscount,
            string.IsNullOrWhiteSpace(couponCode) ? null : couponCode.Trim(),
            couponPercent,
            couponMax,
            couponDiscount,
            goodsTotal,
            shipping,
            grandTotal);
    }
}

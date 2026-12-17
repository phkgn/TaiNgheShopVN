namespace TaiNgheVN.Core.Entities;

/// <summary>
/// Membership tiers based on accumulated points (1 điểm / 10.000₫):
/// - Đồng (Bronze): 0–1.999 pts (0% discount, freeship từ 500.000₫)
/// - Bạc (Silver): 2.000–9.999 pts (-3% tối đa 250.000₫, freeship từ 300.000₫)
/// - Vàng (Gold): 10.000+ pts (-5% tối đa 500.000₫, freeship mọi đơn + ưu tiên bảo hành)
/// </summary>
public enum MembershipLevel
{
    Bronze = 0,
    Silver = 1,
    Gold = 2
}

public static class MembershipHelper
{
    public const int SilverPointsThreshold = 2_000;
    public const int GoldPointsThreshold = 10_000;

    public const int SilverDiscountPercent = 3;
    public const int GoldDiscountPercent = 5;

    public const long SilverMaxDiscountCap = 250_000;
    public const long GoldMaxDiscountCap = 500_000;

    public const long BronzeFreeShippingThreshold = 500_000;
    public const long SilverFreeShippingThreshold = 300_000;
    public const long GoldFreeShippingThreshold = 0;

    public static MembershipLevel GetLevel(int points) => points switch
    {
        >= GoldPointsThreshold => MembershipLevel.Gold,
        >= SilverPointsThreshold => MembershipLevel.Silver,
        _ => MembershipLevel.Bronze
    };

    /// <summary>Returns the discount percentage for the given level (0, 3, or 5).</summary>
    public static int GetDiscountPercent(MembershipLevel level) => level switch
    {
        MembershipLevel.Gold => GoldDiscountPercent,
        MembershipLevel.Silver => SilverDiscountPercent,
        _ => 0
    };

    /// <summary>Trần giảm giá tối đa (VND) mỗi đơn theo hạng (0 = không áp dụng giảm thành viên).</summary>
    public static long GetMaxDiscountCap(MembershipLevel level) => level switch
    {
        MembershipLevel.Gold => GoldMaxDiscountCap,
        MembershipLevel.Silver => SilverMaxDiscountCap,
        _ => 0
    };

    /// <summary>Ngưỡng tạm tính (VND) để được miễn phí vận chuyển theo hạng (0 = freeship mọi đơn).</summary>
    public static long GetFreeShippingThreshold(MembershipLevel level) => level switch
    {
        MembershipLevel.Gold => GoldFreeShippingThreshold,
        MembershipLevel.Silver => SilverFreeShippingThreshold,
        _ => BronzeFreeShippingThreshold
    };

    /// <summary>Points needed to reach the next level, or 0 if already Gold.</summary>
    public static int PointsToNextLevel(int points) => points switch
    {
        >= GoldPointsThreshold => 0,
        >= SilverPointsThreshold => GoldPointsThreshold - points,
        _ => SilverPointsThreshold - points
    };

    /// <summary>Vietnamese display name for the membership level.</summary>
    public static string GetDisplayName(MembershipLevel level) => level switch
    {
        MembershipLevel.Gold => "Vàng",
        MembershipLevel.Silver => "Bạc",
        _ => "Đồng"
    };

    /// <summary>CSS class name for badge styling.</summary>
    public static string GetBadgeClass(MembershipLevel level) => level switch
    {
        MembershipLevel.Gold => "membership-gold",
        MembershipLevel.Silver => "membership-silver",
        _ => "membership-bronze"
    };
}

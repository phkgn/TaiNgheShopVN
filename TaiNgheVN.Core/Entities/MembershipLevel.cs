namespace TaiNgheVN.Core.Entities;

/// <summary>
/// Membership tiers based on accumulated points.
/// Bronze: 0–999 pts (0% discount)
/// Silver: 1000–4999 pts (5% discount)
/// Gold: 5000+ pts (10% discount)
/// </summary>
public enum MembershipLevel
{
    Bronze = 0,
    Silver = 1,
    Gold = 2
}

public static class MembershipHelper
{
    public static MembershipLevel GetLevel(int points) => points switch
    {
        >= 5000 => MembershipLevel.Gold,
        >= 1000 => MembershipLevel.Silver,
        _ => MembershipLevel.Bronze
    };

    /// <summary>Returns the discount percentage for the given level (0, 5, or 10).</summary>
    public static int GetDiscountPercent(MembershipLevel level) => level switch
    {
        MembershipLevel.Gold => 10,
        MembershipLevel.Silver => 5,
        _ => 0
    };

    /// <summary>Points needed to reach the next level, or 0 if already Gold.</summary>
    public static int PointsToNextLevel(int points) => points switch
    {
        >= 5000 => 0,
        >= 1000 => 5000 - points,
        _ => 1000 - points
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

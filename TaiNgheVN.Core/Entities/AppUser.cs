using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Identity;

namespace TaiNgheVN.Core.Entities;

public class AppUser : IdentityUser
{
    [Required(ErrorMessage = "Họ tên là bắt buộc.")]
    [StringLength(100, ErrorMessage = "Họ tên tối đa 100 ký tự.")]
    public string FullName { get; set; } = string.Empty;

    [StringLength(300, ErrorMessage = "Địa chỉ tối đa 300 ký tự.")]
    public string? Address { get; set; }

    /// <summary>Membership points accumulated from orders (1 point per 10,000 VND spent).</summary>
    public int MembershipPoints { get; set; }

    /// <summary>
    /// Uncollected points owed by the member after a return clawback exceeded the
    /// available balance. Future earned points settle this debt before accruing.
    /// </summary>
    public int PointsDebt { get; set; }

    /// <summary>Computed from MembershipPoints via MembershipHelper.</summary>
    public MembershipLevel MembershipLevel => MembershipHelper.GetLevel(MembershipPoints);

    /// <summary>Discount percentage for the current membership level.</summary>
    public int DiscountPercent => MembershipHelper.GetDiscountPercent(MembershipLevel);

    // Navigation
    public ICollection<Order> Orders { get; set; } = new List<Order>();
    public ICollection<WishlistItem> WishlistItems { get; set; } = new List<WishlistItem>();
    public ICollection<UserAddress> Addresses { get; set; } = new List<UserAddress>();
}

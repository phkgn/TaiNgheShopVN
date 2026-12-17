using System.ComponentModel.DataAnnotations;
using TaiNgheVN.Core.Entities;

namespace TaiNgheVN.Web.Models;

public class ProfileViewModel
{
    [Required(ErrorMessage = "Họ tên là bắt buộc.")]
    [StringLength(100, ErrorMessage = "Họ tên tối đa 100 ký tự.")]
    [Display(Name = "Họ và tên")]
    public string FullName { get; set; } = string.Empty;

    [Display(Name = "Email")]
    public string Email { get; set; } = string.Empty;

    [StringLength(300, ErrorMessage = "Địa chỉ tối đa 300 ký tự.")]
    [Display(Name = "Địa chỉ")]
    public string? Address { get; set; }

    [Phone(ErrorMessage = "Số điện thoại không hợp lệ.")]
    [Display(Name = "Số điện thoại")]
    public string? PhoneNumber { get; set; }

    // Membership (read-only display)
    public int MembershipPoints { get; set; }
    public int PointsDebt { get; set; }
    public string MembershipLevelName { get; set; } = string.Empty;
    public string MembershipBadgeClass { get; set; } = string.Empty;
    public int DiscountPercent { get; set; }
    public int PointsToNextLevel { get; set; }

    // Order history
    public int TotalOrders { get; set; }
    public long TotalSpent { get; set; }
    public List<Order> RecentOrders { get; set; } = new();
}

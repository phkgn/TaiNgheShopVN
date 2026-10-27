using System.ComponentModel.DataAnnotations;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Core.Models;

namespace TaiNgheVN.Web.Models;

/// <summary>
/// ViewModel for the multi-step checkout page (review + shipping + payment).
/// </summary>
public class CheckoutViewModel
{
    // ---- Cart Review (read-only) ----
    public List<CartItem> Items { get; set; } = new();
    public long Subtotal { get; set; }
    public int DiscountPercent { get; set; }
    public long DiscountAmount { get; set; }

    // ---- Coupon (read-only) ----
    public string? CouponCode { get; set; }
    public int CouponDiscountPercent { get; set; }
    public long CouponDiscountAmount { get; set; }

    public long GrandTotal { get; set; }
    public string? MembershipLevel { get; set; }
    public string? MembershipBadgeClass { get; set; }

    // ---- Shipping Info ----
    public int? AddressId { get; set; }
    public bool SaveAddress { get; set; } = true;

    [Required(ErrorMessage = "Họ tên người nhận là bắt buộc.")]
    [StringLength(100, ErrorMessage = "Họ tên tối đa 100 ký tự.")]
    [Display(Name = "Họ tên người nhận")]
    public string ShippingName { get; set; } = string.Empty;

    [Required(ErrorMessage = "Địa chỉ giao hàng là bắt buộc.")]
    [StringLength(300, ErrorMessage = "Địa chỉ tối đa 300 ký tự.")]
    [Display(Name = "Địa chỉ giao hàng")]
    public string ShippingAddress { get; set; } = string.Empty;

    [Required(ErrorMessage = "Số điện thoại là bắt buộc.")]
    [StringLength(20, ErrorMessage = "Số điện thoại tối đa 20 ký tự.")]
    [Phone(ErrorMessage = "Số điện thoại không hợp lệ.")]
    [Display(Name = "Số điện thoại")]
    public string ShippingPhone { get; set; } = string.Empty;

    // ---- Payment ----
    [Display(Name = "Phương thức thanh toán")]
    public PaymentMethod PaymentMethod { get; set; } = PaymentMethod.COD;
}

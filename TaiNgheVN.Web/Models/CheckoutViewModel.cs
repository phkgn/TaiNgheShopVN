using System.ComponentModel.DataAnnotations;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Core.Models;

namespace TaiNgheVN.Web.Models;

/// <summary>
/// ViewModel for the multi-step checkout page (review + shipping + payment).
/// </summary>
public class CheckoutViewModel
{
    // ISSUE-CART-010: shared shipping/address bounds (entity contract constants from DB-016)
    // consumed by ViewModel attributes, PlaceOrderJson DTO attributes and the shared
    // CheckoutShippingValidation helper used by both PlaceOrder and PlaceOrderJson.
    public const int ShippingNameMaxLength = UserAddress.ReceiverNameMaxLength;
    public const int ShippingProvinceMaxLength = UserAddress.AddressPartMaxLength;
    public const int ShippingDistrictMaxLength = UserAddress.AddressPartMaxLength;
    public const int ShippingWardMaxLength = UserAddress.AddressPartMaxLength;
    public const int ShippingDetailMaxLength = 200;
    public const int ShippingAddressMaxLength = UserAddress.DetailMaxLength;
    public const int ShippingPhoneMaxLength = UserAddress.PhoneMaxLength;

    public const string ShippingNameRequiredMessage = "Họ tên người nhận là bắt buộc.";
    public const string ShippingNameMaxLengthMessage = "Họ tên tối đa 100 ký tự.";
    public const string ShippingProvinceRequiredMessage = "Vui lòng chọn Tỉnh / Thành phố.";
    public const string ShippingProvinceMaxLengthMessage = "Tỉnh/Thành phố tối đa 100 ký tự.";
    public const string ShippingDistrictRequiredMessage = "Vui lòng chọn Quận / Huyện.";
    public const string ShippingDistrictMaxLengthMessage = "Quận/Huyện tối đa 100 ký tự.";
    public const string ShippingWardMaxLengthMessage = "Phường/Xã tối đa 100 ký tự.";
    public const string ShippingDetailMaxLengthMessage = "Địa chỉ chi tiết tối đa 200 ký tự.";
    public const string ShippingAddressRequiredMessage = "Địa chỉ giao hàng là bắt buộc.";
    public const string ShippingAddressMaxLengthMessage = "Địa chỉ tối đa 300 ký tự.";
    public const string ShippingPhoneRequiredMessage = "Số điện thoại là bắt buộc.";
    public const string ShippingPhoneMaxLengthMessage = "Số điện thoại tối đa 20 ký tự.";

    // ---- Cart Review (read-only) ----
    public List<CartItem> Items { get; set; } = new();
    public long Subtotal { get; set; }
    public int DiscountPercent { get; set; }
    public long DiscountAmount { get; set; }

    // ---- Coupon (read-only) ----
    public string? CouponCode { get; set; }
    public int CouponDiscountPercent { get; set; }
    public long CouponMaxDiscountAmount { get; set; }
    public long CouponDiscountAmount { get; set; }

    // ---- Shipping Fee (calculated from province/district + membership) ----
    public long ShippingFee { get; set; }
    public string? ShippingZone { get; set; }
    public string? ShippingEstimatedDays { get; set; }

    public long GrandTotal { get; set; }
    public string? MembershipLevel { get; set; }
    public string? MembershipBadgeClass { get; set; }

    // ---- Shipping Info ----
    public int? AddressId { get; set; }
    public bool SaveAddress { get; set; } = true;

    [Required(ErrorMessage = ShippingNameRequiredMessage)]
    [StringLength(ShippingNameMaxLength, ErrorMessage = ShippingNameMaxLengthMessage)]
    [Display(Name = "Họ tên người nhận")]
    public string ShippingName { get; set; } = string.Empty;

    [Required(ErrorMessage = ShippingProvinceRequiredMessage)]
    [StringLength(ShippingProvinceMaxLength, ErrorMessage = ShippingProvinceMaxLengthMessage)]
    [Display(Name = "Tỉnh / Thành phố")]
    public string? ShippingProvince { get; set; }

    [Required(ErrorMessage = ShippingDistrictRequiredMessage)]
    [StringLength(ShippingDistrictMaxLength, ErrorMessage = ShippingDistrictMaxLengthMessage)]
    [Display(Name = "Quận / Huyện")]
    public string? ShippingDistrict { get; set; }

    [StringLength(ShippingWardMaxLength, ErrorMessage = ShippingWardMaxLengthMessage)]
    [Display(Name = "Phường / Xã")]
    public string? ShippingWard { get; set; }

    [StringLength(ShippingDetailMaxLength, ErrorMessage = ShippingDetailMaxLengthMessage)]
    [Display(Name = "Số nhà, tên đường")]
    public string? ShippingDetail { get; set; }

    [Required(ErrorMessage = ShippingAddressRequiredMessage)]
    [StringLength(ShippingAddressMaxLength, ErrorMessage = ShippingAddressMaxLengthMessage)]
    [Display(Name = "Địa chỉ giao hàng")]
    public string ShippingAddress { get; set; } = string.Empty;

    [Required(ErrorMessage = ShippingPhoneRequiredMessage)]
    [StringLength(ShippingPhoneMaxLength, ErrorMessage = ShippingPhoneMaxLengthMessage)]
    [VnPhone]
    [Display(Name = "Số điện thoại")]
    public string ShippingPhone { get; set; } = string.Empty;

    // ---- Payment ----
    [Display(Name = "Phương thức thanh toán")]
    public PaymentMethod PaymentMethod { get; set; } = PaymentMethod.COD;

    // ---- Payment availability (derived from MoMo/VietQR options + environment) ----
    public PaymentMethodAvailability PaymentAvailability { get; set; } = PaymentMethodAvailability.Create(false, false, false);
    public bool MoMoAvailable => PaymentAvailability.MoMoAvailable;
    public bool VietQrAvailable => PaymentAvailability.VietQrAvailable;
    public string? MoMoUnavailableMessage => PaymentAvailability.MoMoUnavailableMessageText;
    public string? VietQrUnavailableMessage => PaymentAvailability.VietQrUnavailableMessageText;
}

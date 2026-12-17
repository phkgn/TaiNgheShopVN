using System.ComponentModel.DataAnnotations;

namespace TaiNgheVN.Core.Entities;

public class Coupon
{
    public int Id { get; set; }

    [Required(ErrorMessage = "Mã giảm giá là bắt buộc.")]
    [StringLength(50, ErrorMessage = "Mã giảm giá tối đa 50 ký tự.")]
    public string Code { get; set; } = string.Empty;

    /// <summary>Discount percentage (1–100).</summary>
    [Range(1, 100, ErrorMessage = "Phần trăm giảm phải từ 1 đến 100.")]
    public int DiscountPercent { get; set; }

    /// <summary>Maximum discount amount in VND (0 = unlimited, e.g. 60000 = tối đa 60.000₫).</summary>
    [Range(0, long.MaxValue, ErrorMessage = "Giảm tối đa không được âm.")]
    public long MaxDiscountAmount { get; set; }

    /// <summary>Minimum order subtotal required to use this coupon (0 = no minimum).</summary>
    [Range(0, long.MaxValue, ErrorMessage = "Đơn tối thiểu không được âm.")]
    public long MinOrderAmount { get; set; }

    /// <summary>Maximum number of times this coupon can be used (0 = unlimited).</summary>
    [Range(0, int.MaxValue, ErrorMessage = "Giới hạn lượt dùng không được âm.")]
    public int MaxUsage { get; set; }

    /// <summary>Number of times this coupon has been used.</summary>
    [Range(0, int.MaxValue, ErrorMessage = "Số lượt đã dùng không được âm.")]
    public int TimesUsed { get; set; }

    public DateTime? ExpiryDate { get; set; }

    public bool IsActive { get; set; } = true;

    /// <summary>Check if coupon is currently valid (active, not expired, usage not exceeded).</summary>
    public bool IsValid =>
        IsActive
        && (ExpiryDate is null || ExpiryDate > DateTime.UtcNow)
        && (MaxUsage == 0 || TimesUsed < MaxUsage);
}

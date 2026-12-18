using System.ComponentModel.DataAnnotations;
using TaiNgheVN.Core;

namespace TaiNgheVN.Core.Entities;

public class Coupon
{
    public const int CodeMaxLength = 50;

    public int Id { get; set; }

    [Required(ErrorMessage = "Mã giảm giá là bắt buộc.")]
    [StringLength(CodeMaxLength, ErrorMessage = "Mã giảm giá tối đa 50 ký tự.")]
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

    /// <summary>
    /// Hạn dùng coupon lưu dạng UTC instant cuối ngày nghiệp vụ Việt Nam (UTC+7), bao gồm trọn ngày
    /// (input date-only được quy đổi khi lưu; xem <c>DateTimeExtensions.StoreDateInputToEndUtc</c>).
    /// Mọi so sánh dùng chung predicate này để không lặp lại biểu thức ở Cart/Checkout/Dashboard/seeder.
    /// </summary>
    public DateTime? ExpiryDate { get; set; }

    public bool IsActive { get; set; } = true;

    /// <summary>Chuẩn hoá mã coupon dùng chung cho lưu trữ, tra cứu và đối soát (trim + upper).</summary>
    public static string NormalizeCode(string? code) =>
        string.IsNullOrWhiteSpace(code) ? string.Empty : code.Trim().ToUpperInvariant();

    /// <summary>Coupon đã hết hạn tại mốc UTC <paramref name="utcNow"/> hay chưa.</summary>
    public bool IsExpiredAt(DateTime utcNow)
        => ExpiryDate is DateTime expiry && expiry.AsUtc() <= utcNow.AsUtc();

    /// <summary>Coupon còn hiệu lực tại mốc UTC <paramref name="utcNow"/> (active, chưa hết hạn, còn lượt).</summary>
    public bool IsValidAt(DateTime utcNow) =>
        IsActive
        && !IsExpiredAt(utcNow)
        && (MaxUsage == 0 || TimesUsed < MaxUsage);

    /// <summary>Check if coupon is currently valid (active, not expired, usage not exceeded).</summary>
    public bool IsValid => IsValidAt(DateTime.UtcNow);

    /// <summary>
    /// Bản EF-translatable của điều kiện coupon còn dùng được tại <paramref name="utcNow"/>.
    /// ExpiryDate đã được lưu UTC nên so sánh trực tiếp với UTC hiện tại.
    /// </summary>
    public static System.Linq.Expressions.Expression<Func<Coupon, bool>> IsUsableAt(DateTime utcNow)
    {
        var nowUtc = utcNow.AsUtc();
        return c => c.IsActive
            && (c.ExpiryDate == null || c.ExpiryDate > nowUtc)
            && (c.MaxUsage == 0 || c.TimesUsed < c.MaxUsage);
    }
}

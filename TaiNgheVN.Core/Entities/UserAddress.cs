using System.ComponentModel.DataAnnotations;
using TaiNgheVN.Core.Validation;

namespace TaiNgheVN.Core.Entities;

/// <summary>Sổ địa chỉ giao hàng: 1 user có nhiều địa chỉ, 1 địa chỉ mặc định.</summary>
public class UserAddress
{
    public const int ReceiverNameMaxLength = 100;
    public const int PhoneMaxLength = 20;
    public const int AddressPartMaxLength = 100;
    public const int DetailMaxLength = 300;

    public int Id { get; set; }

    [Required]
    public string UserId { get; set; } = string.Empty;
    public AppUser? User { get; set; }

    [Required(ErrorMessage = "Tên người nhận là bắt buộc.")]
    [StringLength(ReceiverNameMaxLength)]
    public string ReceiverName { get; set; } = string.Empty;

    [Required(ErrorMessage = "Số điện thoại là bắt buộc.")]
    [StringLength(PhoneMaxLength)]
    [VnPhone]
    public string Phone { get; set; } = string.Empty;

    [StringLength(AddressPartMaxLength)]
    public string? Province { get; set; }

    [StringLength(AddressPartMaxLength)]
    public string? District { get; set; }

    [StringLength(AddressPartMaxLength)]
    public string? Ward { get; set; }

    [Required(ErrorMessage = "Địa chỉ chi tiết là bắt buộc.")]
    [StringLength(DetailMaxLength)]
    public string Detail { get; set; } = string.Empty;

    public bool IsDefault { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>Địa chỉ đầy đủ để hiển thị + snapshot vào Order.</summary>
    public string FullAddress
    {
        get
        {
            var parts = new[] { Detail, Ward, District, Province }
                .Where(s => !string.IsNullOrWhiteSpace(s));
            return string.Join(", ", parts);
        }
    }
}

using System.ComponentModel.DataAnnotations;

namespace TaiNgheVN.Core.Entities;

public class Subscriber
{
    public const int EmailMaxLength = 200;

    public int Id { get; set; }

    [Required(ErrorMessage = "Email là bắt buộc.")]
    [EmailAddress(ErrorMessage = "Email không hợp lệ.")]
    [StringLength(EmailMaxLength, ErrorMessage = "Email không hợp lệ.")]
    public string Email { get; set; } = string.Empty;

    public DateTime SubscribedDate { get; set; } = DateTime.UtcNow;

    public bool IsActive { get; set; } = true;
}

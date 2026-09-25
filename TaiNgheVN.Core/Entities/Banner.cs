using System.ComponentModel.DataAnnotations;

namespace TaiNgheVN.Core.Entities;

public class Banner
{
    public int Id { get; set; }

    [Required(ErrorMessage = "Tiêu đề banner là bắt buộc.")]
    [StringLength(200)]
    public string Title { get; set; } = string.Empty;

    [StringLength(500)]
    public string? Subtitle { get; set; }

    public string? ImageUrl { get; set; }

    [StringLength(500)]
    public string? LinkUrl { get; set; }

    public bool IsActive { get; set; } = true;

    public int SortOrder { get; set; }

    public DateTime? StartDate { get; set; }
    public DateTime? EndDate { get; set; }
}

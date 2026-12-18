using System.ComponentModel.DataAnnotations;

namespace TaiNgheVN.Core.Entities;

public class Banner
{
    public const int TitleMaxLength = 200;
    public const int SubtitleMaxLength = 500;
    public const int LinkUrlMaxLength = 500;

    public int Id { get; set; }

    [Required(ErrorMessage = "Tiêu đề banner là bắt buộc.")]
    [StringLength(TitleMaxLength)]
    public string Title { get; set; } = string.Empty;

    [StringLength(SubtitleMaxLength)]
    public string? Subtitle { get; set; }

    public string? ImageUrl { get; set; }

    [StringLength(LinkUrlMaxLength)]
    public string? LinkUrl { get; set; }

    public bool IsActive { get; set; } = true;

    public int SortOrder { get; set; }

    public DateTime? StartDate { get; set; }
    public DateTime? EndDate { get; set; }
}

using System.ComponentModel.DataAnnotations;

namespace TaiNgheVN.Core.Entities;

public class Review
{
    public int Id { get; set; }

    public string UserId { get; set; } = string.Empty;
    public AppUser User { get; set; } = null!;

    public int ProductId { get; set; }
    public Product Product { get; set; } = null!;

    [Range(1, 5, ErrorMessage = "Đánh giá phải từ 1 đến 5 sao.")]
    public int Rating { get; set; }

    [StringLength(1000, ErrorMessage = "Nhận xét tối đa 1000 ký tự.")]
    public string? Comment { get; set; }

    public DateTime CreatedDate { get; set; } = DateTime.UtcNow;

    public bool IsApproved { get; set; } = true;
}

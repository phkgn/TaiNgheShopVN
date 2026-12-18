using System.ComponentModel.DataAnnotations;

namespace TaiNgheVN.Core.Entities;

public class Category
{
    public const int NameMaxLength = 100;
    public const int DescriptionMaxLength = 500;

    public int Id { get; set; }

    [Required(ErrorMessage = "Tên danh mục là bắt buộc.")]
    [StringLength(NameMaxLength, ErrorMessage = "Tên danh mục tối đa 100 ký tự.")]
    public string Name { get; set; } = string.Empty;

    [StringLength(DescriptionMaxLength)]
    public string? Description { get; set; }

    public string? ImageUrl { get; set; }

    public int SortOrder { get; set; }

    public ICollection<Product> Products { get; set; } = new List<Product>();
}

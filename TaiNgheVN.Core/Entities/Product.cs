using System.ComponentModel.DataAnnotations;

namespace TaiNgheVN.Core.Entities;

public class Product
{
    public int Id { get; set; }

    [Required(ErrorMessage = "Tên sản phẩm là bắt buộc.")]
    [StringLength(200, ErrorMessage = "Tên sản phẩm tối đa 200 ký tự.")]
    public string Name { get; set; } = string.Empty;

    /// <summary>Price in VND (stored as long for SQLite optimization).</summary>
    [Range(1, long.MaxValue, ErrorMessage = "Giá phải lớn hơn 0.")]
    public long Price { get; set; }

    /// <summary>Giá sale (null = không sale)</summary>
    public long? SalePrice { get; set; }

    /// <summary>Ngày kết thúc sale</summary>
    public DateTime? SaleEndDate { get; set; }

    /// <summary>Thương hiệu</summary>
    [StringLength(100)]
    public string? Brand { get; set; }

    /// <summary>Mô tả sản phẩm (HTML)</summary>
    public string? Description { get; set; }

    /// <summary>Raw JSON string that holds technical specifications.</summary>
    public string? TechSpecsJson { get; set; }

    [Range(0, int.MaxValue, ErrorMessage = "Tồn kho không được âm.")]
    public int Stock { get; set; }

    /// <summary>Relative URL to the product image.</summary>
    public string? ImageUrl { get; set; }

    public int? CategoryId { get; set; }
    public Category? Category { get; set; }

    /// <summary>Optimistic concurrency token.</summary>
    public string ConcurrencyStamp { get; set; } = Guid.NewGuid().ToString();

    public DateTime CreatedDate { get; set; } = DateTime.UtcNow;

    /// <summary>Giá hiện tại (sale hoặc gốc)</summary>
    public long CurrentPrice => IsOnSale ? SalePrice!.Value : Price;

    /// <summary>Đang giảm giá? Cho phép sale vĩnh viễn nếu không đặt SaleEndDate.</summary>
    public bool IsOnSale => SalePrice.HasValue && SalePrice < Price
        && (!SaleEndDate.HasValue || SaleEndDate > DateTime.UtcNow);

    /// <summary>Phần trăm giảm giá (0 nếu không sale)</summary>
    public int DiscountPercentage => IsOnSale && Price > 0
        ? (int)Math.Round((1.0 - (double)SalePrice!.Value / Price) * 100)
        : 0;

    /// <summary>
    /// Giá thấp nhất từ các variant (null nếu chưa có variant).
    /// Sử dụng EffectivePrice để tính theo PriceType.
    /// </summary>
    public long? MinVariantPrice => Variants?.Any() == true ? Variants.Min(v => v.EffectivePrice) : null;

    /// <summary>
    /// Giá cao nhất từ các variant (null nếu chưa có variant).
    /// Sử dụng EffectivePrice để tính theo PriceType.
    /// </summary>
    public long? MaxVariantPrice => Variants?.Any() == true ? Variants.Max(v => v.EffectivePrice) : null;

    /// <summary>
    /// Tổng tồn kho từ tất cả variant.
    /// </summary>
    public int TotalVariantStock => Variants?.Sum(v => v.Stock) ?? 0;

    /// <summary>
    /// Giá hiển thị trên catalog: min variant price nếu có variant, otherwise CurrentPrice.
    /// </summary>
    public long DisplayPrice => MinVariantPrice ?? CurrentPrice;

    // Navigation
    public ICollection<OrderItem> OrderItems { get; set; } = new List<OrderItem>();
    public ICollection<WishlistItem> WishlistItems { get; set; } = new List<WishlistItem>();
    public ICollection<Review> Reviews { get; set; } = new List<Review>();
    public ICollection<ProductImage> Images { get; set; } = new List<ProductImage>();
    public ICollection<ProductVariant> Variants { get; set; } = new List<ProductVariant>();
}

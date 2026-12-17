using System.ComponentModel.DataAnnotations;
using System.Linq.Expressions;
using TaiNgheVN.Core;

namespace TaiNgheVN.Core.Entities;

public class Product : IValidatableObject
{
    public int Id { get; set; }

    [Required(ErrorMessage = "Tên sản phẩm là bắt buộc.")]
    [StringLength(200, ErrorMessage = "Tên sản phẩm tối đa 200 ký tự.")]
    public string Name { get; set; } = string.Empty;

    /// <summary>Price in VND (stored as long for SQLite optimization).</summary>
    [Range(1, long.MaxValue, ErrorMessage = "Giá phải lớn hơn 0.")]
    public long Price { get; set; }

    /// <summary>Giá sale (null = không sale)</summary>
    [Range(1, long.MaxValue, ErrorMessage = "Giá khuyến mãi phải lớn hơn 0.")]
    public long? SalePrice { get; set; }

    /// <summary>Ngày kết thúc sale (lưu UTC)</summary>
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
    public bool IsOnSale => SalePrice.HasValue && SalePrice > 0 && SalePrice < Price
        && (!SaleEndDate.HasValue || SaleEndDate > DateTime.UtcNow);

    /// <summary>Phần trăm giảm giá (0 nếu không sale)</summary>
    public int DiscountPercentage => IsOnSale && Price > 0
        ? (int)Math.Round((1.0 - (double)SalePrice!.Value / Price) * 100)
        : 0;

    public bool HasVariants => Variants is { Count: > 0 };

    // Không phụ thuộc navigation Product trên từng variant để luôn đúng kể cả khi
    // variant được nạp rời hoặc entity bị detach khỏi DbContext.
    private long EffectiveVariantPrice(ProductVariant v) => v.PriceType switch
    {
        "base" => CurrentPrice,
        "extra" => CurrentPrice + v.ExtraPrice,
        _ => v.Price
    };

    /// <summary>
    /// Giá thấp nhất từ các variant (null nếu chưa có variant).
    /// Sử dụng PriceType để tính (fixed/base/extra).
    /// </summary>
    public long? MinVariantPrice => HasVariants ? Variants.Min(EffectiveVariantPrice) : null;

    /// <summary>
    /// Giá cao nhất từ các variant (null nếu chưa có variant).
    /// </summary>
    public long? MaxVariantPrice => HasVariants ? Variants.Max(EffectiveVariantPrice) : null;

    /// <summary>
    /// Tổng tồn kho từ tất cả variant.
    /// </summary>
    public int TotalVariantStock => Variants?.Sum(v => v.Stock) ?? 0;

    /// <summary>
    /// Giá hiển thị trên catalog: min variant price nếu có variant, otherwise CurrentPrice.
    /// </summary>
    public long DisplayPrice => MinVariantPrice ?? CurrentPrice;

    /// <summary>
    /// Sale có thực sự áp dụng cho giá người mua trả hay không (SSOT cho mọi lớp):
    /// sản phẩm không có variant, hoặc có ít nhất một variant base/extra.
    /// Variant "fixed" không theo sale sản phẩm, nên sản phẩm chỉ có variant fixed
    /// không được coi là đang sale (tránh giá ảo và lệch bộ lọc Admin/storefront).
    /// </summary>
    public bool IsSaleApplicable => IsOnSale
        && (!HasVariants || Variants.Any(v => v.PriceType == "base" || v.PriceType == "extra"));

    /// <summary>
    /// Bản mirror EF-translatable của <see cref="IsSaleApplicable"/> dùng cho query LINQ.
    /// Truyền now = DateTime.UtcNow để có cùng mốc thời gian với <see cref="IsOnSale"/>.
    /// </summary>
    public static Expression<Func<Product, bool>> IsSaleApplicableAt(DateTime now) => p =>
        p.SalePrice.HasValue && p.SalePrice > 0 && p.SalePrice < p.Price
        && (!p.SaleEndDate.HasValue || p.SaleEndDate > now)
        && (!p.Variants.Any() || p.Variants.Any(v => v.PriceType == "base" || v.PriceType == "extra"));

    /// <summary>Giá hiển thị có sale thực hay không (alias của <see cref="IsSaleApplicable"/>).</summary>
    public bool DisplayIsOnSale => IsSaleApplicable;

    /// <summary>Phần trăm giảm thực tế theo giá hiển thị (0 nếu sale không áp dụng).</summary>
    public int DisplayDiscountPercentage => DisplayIsOnSale ? DiscountPercentage : 0;

    /// <summary>Giá gốc gạch ngang tương ứng giá hiển thị (null khi không có sale thực).</summary>
    public long? DisplayOriginalPrice
    {
        get
        {
            if (!DisplayIsOnSale) return null;
            if (!HasVariants) return Price;
            var minVariant = Variants.OrderBy(EffectiveVariantPrice).FirstOrDefault();
            if (minVariant is null) return Price;
            return minVariant.PriceType switch
            {
                "base" => Price,
                "extra" => Price + minVariant.ExtraPrice,
                _ => null
            };
        }
    }

    /// <summary>
    /// Ràng buộc sale dùng chung cho mọi đường ghi sản phẩm (Admin Create/Edit + test):
    /// SalePrice (nếu có) phải nằm trong (0, Price); SaleEndDate chỉ đi kèm SalePrice
    /// và phải ở tương lai (so sánh UTC).
    /// </summary>
    public IEnumerable<ValidationResult> ValidateSale(DateTime nowUtc)
        => ValidateSaleCore(nowUtc, includePositiveCheck: true);

    IEnumerable<ValidationResult> IValidatableObject.Validate(ValidationContext validationContext)
        => ValidateSaleCore(DateTime.UtcNow, includePositiveCheck: false);

    private IEnumerable<ValidationResult> ValidateSaleCore(DateTime nowUtc, bool includePositiveCheck)
    {
        if (SalePrice.HasValue)
        {
            if (SalePrice.Value <= 0)
            {
                if (includePositiveCheck)
                    yield return new ValidationResult("Giá khuyến mãi phải lớn hơn 0.", new[] { nameof(SalePrice) });
            }
            else if (SalePrice.Value >= Price)
            {
                yield return new ValidationResult("Giá khuyến mãi phải nhỏ hơn giá gốc.", new[] { nameof(SalePrice) });
            }

            if (SaleEndDate.HasValue && SaleEndDate.Value.AsUtc() <= nowUtc)
            {
                yield return new ValidationResult("Ngày kết thúc khuyến mãi phải ở trong tương lai.", new[] { nameof(SaleEndDate) });
            }
        }
        else if (SaleEndDate.HasValue)
        {
            yield return new ValidationResult("Chỉ được đặt ngày kết thúc khuyến mãi khi có giá khuyến mãi.", new[] { nameof(SaleEndDate) });
        }
    }

    // Navigation
    public ICollection<OrderItem> OrderItems { get; set; } = new List<OrderItem>();
    public ICollection<WishlistItem> WishlistItems { get; set; } = new List<WishlistItem>();
    public ICollection<Review> Reviews { get; set; } = new List<Review>();
    public ICollection<ProductImage> Images { get; set; } = new List<ProductImage>();
    public ICollection<ProductVariant> Variants { get; set; } = new List<ProductVariant>();
}

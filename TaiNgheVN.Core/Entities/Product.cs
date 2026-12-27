using System.ComponentModel.DataAnnotations;
using System.Linq.Expressions;
using TaiNgheVN.Core;

namespace TaiNgheVN.Core.Entities;

public class Product : IValidatableObject
{
    public const int NameMaxLength = 200;
    public const int BrandMaxLength = 100;
    public const int ImageUrlMaxLength = 500;
    // App-level validation caps enforced in ProductsController.Create/Edit + Razor views.
    // TechSpecsJson/Description intentionally remain unbounded TEXT in the EF schema (no migration).
    public const int TechSpecsJsonMaxLength = 4000;
    public const int DescriptionMaxLength = 20000;

    public int Id { get; set; }

    [Required(ErrorMessage = "Tên sản phẩm là bắt buộc.")]
    [StringLength(NameMaxLength, ErrorMessage = "Tên sản phẩm tối đa 200 ký tự.")]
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
    [StringLength(BrandMaxLength)]
    public string? Brand { get; set; }

    /// <summary>Mô tả sản phẩm (HTML)</summary>
    public string? Description { get; set; }

    /// <summary>Raw JSON string that holds technical specifications.</summary>
    public string? TechSpecsJson { get; set; }

    [Range(0, int.MaxValue, ErrorMessage = "Tồn kho không được âm.")]
    public int Stock { get; set; }

    /// <summary>Relative URL to the product image.</summary>
    [StringLength(ImageUrlMaxLength)]
    public string? ImageUrl { get; set; }

    public int? CategoryId { get; set; }
    public Category? Category { get; set; }

    /// <summary>Optimistic concurrency token.</summary>
    public string ConcurrencyStamp { get; set; } = Guid.NewGuid().ToString();

    public DateTime CreatedDate { get; set; } = DateTime.UtcNow;

    /// <summary>Soft-archive flag: false hides discontinued products from storefront while preserving order history.</summary>
    public bool IsActive { get; set; } = true;

    /// <summary>Giá hiện tại (sale hoặc gốc)</summary>
    public long CurrentPrice => IsOnSale ? SalePrice!.Value : Price;

    /// <summary>Đang giảm giá? Cho phép sale vĩnh viễn nếu không đặt SaleEndDate.</summary>
    public bool IsOnSale => SalePrice.HasValue && SalePrice > 0 && SalePrice < Price
        && (!SaleEndDate.HasValue || SaleEndDate > DateTime.UtcNow);

    /// <summary>
    /// Phần trăm giảm giá (0 nếu không sale). Dùng chung chính sách decimal +
    /// MidpointRounding.AwayFromZero với OrderMath (ISSUE-PRICING-008), không dùng double/banker's.
    /// </summary>
    public int DiscountPercentage => IsOnSale && Price > 0
        ? (int)Math.Round((1m - (decimal)SalePrice!.Value / Price) * 100m, MidpointRounding.AwayFromZero)
        : 0;

    public bool HasVariants => Variants is { Count: > 0 };

    // Không phụ thuộc navigation Product trên từng variant để luôn đúng kể cả khi
    // variant được nạp rời hoặc entity bị detach khỏi DbContext.
    public long GetVariantEffectivePrice(ProductVariant v) => v.PriceType switch
    {
        "base" => CurrentPrice,
        "extra" => CurrentPrice + v.ExtraPrice,
        _ => v.Price
    };

    /// <summary>
    /// Variant có thực sự hưởng sale sản phẩm hay không (SSOT): chỉ base/extra khi
    /// sale sản phẩm đang áp dụng (<see cref="IsSaleApplicable"/>); fixed luôn false.
    /// </summary>
    public bool IsVariantOnSale(ProductVariant v)
        => IsSaleApplicable && (v.PriceType == "base" || v.PriceType == "extra");

    /// <summary>
    /// Giá gốc gạch ngang của variant (base → Product.Price, extra → Product.Price + ExtraPrice).
    /// Null khi variant không hưởng sale thực (fixed hoặc sale hết hạn/không hợp lệ).
    /// </summary>
    public long? GetVariantOriginalPrice(ProductVariant v)
        => !IsVariantOnSale(v)
            ? null
            : v.PriceType switch
            {
                "base" => Price,
                "extra" => Price + v.ExtraPrice,
                _ => null
            };

    /// <summary>
    /// Phần trăm giảm thực của variant theo đúng giá gốc/giá hiện tại của variant
    /// (không dùng % cấp product cho variant extra/fixed). 0 khi không sale.
    /// </summary>
    public int GetVariantDiscountPercentage(ProductVariant v)
    {
        var originalPrice = GetVariantOriginalPrice(v);
        if (originalPrice is null or <= 0) return 0;
        var effectivePrice = GetVariantEffectivePrice(v);
        if (effectivePrice <= 0 || effectivePrice >= originalPrice.Value) return 0;
        return (int)Math.Round((1m - (decimal)effectivePrice / originalPrice.Value) * 100m, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// Giá thấp nhất từ các variant (null nếu chưa có variant).
    /// Sử dụng PriceType để tính (fixed/base/extra).
    /// </summary>
    public long? MinVariantPrice => HasVariants ? Variants.Min(GetVariantEffectivePrice) : null;

    /// <summary>
    /// Giá cao nhất từ các variant (null nếu chưa có variant).
    /// </summary>
    public long? MaxVariantPrice => HasVariants ? Variants.Max(GetVariantEffectivePrice) : null;

    /// <summary>
    /// Tổng tồn kho từ tất cả variant.
    /// </summary>
    public int TotalVariantStock => Variants?.Sum(v => v.Stock) ?? 0;

    /// <summary>
    /// Tồn kho khả dụng theo SSOT: sản phẩm có variant lấy tổng tồn variant,
    /// sản phẩm không có variant lấy Product.Stock.
    /// </summary>
    public int EffectiveStock => HasVariants ? TotalVariantStock : Stock;

    /// <summary>
    /// Bản mirror EF-translatable của <see cref="EffectiveStock"/> cho query LINQ:
    /// SUM(variant.Stock) (NULL khi không có variant) → fallback Products.Stock.
    /// </summary>
    public static Expression<Func<Product, int>> EffectiveStockExpression => p =>
        p.Variants.Any() ? p.Variants.Sum(v => v.Stock) : p.Stock;

    public static Expression<Func<Product, bool>> InStockExpression => p =>
        (p.Variants.Any() ? p.Variants.Sum(v => v.Stock) : p.Stock) > 0;

    public static Expression<Func<Product, bool>> OutOfStockExpression => p =>
        (p.Variants.Any() ? p.Variants.Sum(v => v.Stock) : p.Stock) <= 0;

    public static Expression<Func<Product, bool>> StockLessThan(int threshold) => p =>
        (p.Variants.Any() ? p.Variants.Sum(v => v.Stock) : p.Stock) < threshold;

    public static Expression<Func<Product, bool>> StockAtMost(int max) => p =>
        (p.Variants.Any() ? p.Variants.Sum(v => v.Stock) : p.Stock) <= max;

    public static Expression<Func<Product, bool>> StockAtLeast(int min) => p =>
        (p.Variants.Any() ? p.Variants.Sum(v => v.Stock) : p.Stock) >= min;

    /// <summary>
    /// Đơn vị tồn dùng cho cảnh báo sắp hết: từng variant khi sản phẩm có biến thể,
    /// ngược lại là Product.Stock. Một đơn vị được coi là sắp hết khi stock &lt; threshold
    /// (gồm cả 0 theo ngữ nghĩa low-stock hiện hữu; UI phân biệt hết hàng riêng).
    /// </summary>
    public bool HasLowStockUnit(int threshold)
        => HasVariants ? Variants.Any(v => v.Stock < threshold) : Stock < threshold;

    /// <summary>Các variant đang dưới ngưỡng cảnh báo (rỗng nếu sản phẩm không có variant).</summary>
    public IEnumerable<ProductVariant> LowStockVariants(int threshold)
        => Variants.Where(v => v.Stock < threshold);

    /// <summary>
    /// Bản mirror EF-translatable của <see cref="HasLowStockUnit"/>: variant-level khi có
    /// biến thể, product-level khi không có. Dùng cho cảnh báo Dashboard/Inventory.
    /// </summary>
    public static Expression<Func<Product, bool>> LowStockAlertExpression(int threshold) => p =>
        p.Variants.Any()
            ? p.Variants.Any(v => v.Stock < threshold)
            : p.Stock < threshold;

    /// <summary>
    /// Filter "Sắp hết hàng": sản phẩm còn tồn khả dụng (EffectiveStock &gt; 0) nhưng có ít
    /// nhất một đơn vị tồn dưới ngưỡng. Sản phẩm đã hết hoàn toàn thuộc filter "Hết hàng".
    /// </summary>
    public static Expression<Func<Product, bool>> LowStockFilterExpression(int threshold) => p =>
        (p.Variants.Any() ? p.Variants.Sum(v => v.Stock) : p.Stock) > 0
        && (p.Variants.Any()
            ? p.Variants.Any(v => v.Stock < threshold)
            : p.Stock < threshold);

    /// <summary>
    /// Đồng bộ aggregate Product.Stock = SUM(variant.Stock) cho sản phẩm có biến thể.
    /// Mọi write path kho phải gọi helper này sau khi thay đổi variant.Stock.
    /// </summary>
    public int SyncStockFromVariants()
    {
        if (HasVariants)
            Stock = TotalVariantStock;
        return Stock;
    }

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
    public int DisplayDiscountPercentage
    {
        get
        {
            if (!DisplayIsOnSale) return 0;
            if (!HasVariants) return DiscountPercentage;
            var minVariant = Variants.OrderBy(GetVariantEffectivePrice).FirstOrDefault();
            return minVariant is not null ? GetVariantDiscountPercentage(minVariant) : DiscountPercentage;
        }
    }

    /// <summary>Giá gốc gạch ngang tương ứng giá hiển thị (null khi không có sale thực).</summary>
    public long? DisplayOriginalPrice
    {
        get
        {
            if (!DisplayIsOnSale) return null;
            if (!HasVariants) return Price;
            var minVariant = Variants.OrderBy(GetVariantEffectivePrice).FirstOrDefault();
            if (minVariant is null) return Price;
            return GetVariantOriginalPrice(minVariant);
        }
    }

    /// <summary>
    /// Ràng buộc SalePrice không phụ thuộc ngữ cảnh (0 &lt; SalePrice &lt; Price), dùng chung
    /// cho mọi đường ghi sản phẩm. Ràng buộc cửa sổ SaleEndDate cần biết giá trị đã lưu
    /// nên được kiểm tra ở controller (Create luôn kiểm tra; Edit chỉ kiểm tra khi đổi mới).
    /// </summary>
    public IEnumerable<ValidationResult> ValidateSalePrice()
        => ValidateSalePriceCore(includePositiveCheck: true);

    IEnumerable<ValidationResult> IValidatableObject.Validate(ValidationContext validationContext)
        => ValidateSalePriceCore(includePositiveCheck: false);

    private IEnumerable<ValidationResult> ValidateSalePriceCore(bool includePositiveCheck)
    {
        if (!SalePrice.HasValue) yield break;

        if (SalePrice.Value <= 0)
        {
            if (includePositiveCheck)
                yield return new ValidationResult("Giá khuyến mãi phải lớn hơn 0.", new[] { nameof(SalePrice) });
        }
        else if (SalePrice.Value >= Price)
        {
            yield return new ValidationResult("Giá khuyến mãi phải nhỏ hơn giá gốc.", new[] { nameof(SalePrice) });
        }
    }

    // Navigation
    public ICollection<OrderItem> OrderItems { get; set; } = new List<OrderItem>();
    public ICollection<WishlistItem> WishlistItems { get; set; } = new List<WishlistItem>();
    public ICollection<Review> Reviews { get; set; } = new List<Review>();
    public ICollection<ProductImage> Images { get; set; } = new List<ProductImage>();
    public ICollection<ProductVariant> Variants { get; set; } = new List<ProductVariant>();
}

using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace TaiNgheVN.Core.Entities;

public class ProductVariant
{
    public int Id { get; set; }

    public int ProductId { get; set; }
    public Product Product { get; set; } = null!;

    [Required(ErrorMessage = "Màu sắc là bắt buộc.")]
    [StringLength(50)]
    public string Color { get; set; } = "Mặc định";

    /// <summary>e.g., "Có Mic - 3.5mm", "Không Mic - 4.4mm", "Type-C"</summary>
    [Required(ErrorMessage = "Tên tùy chọn là bắt buộc.")]
    [StringLength(100)]
    public string OptionName { get; set; } = "Mặc định";

    /// <summary>
    /// Kiểu tính giá:
    /// "fixed"  = Giá cố định (Price), không bị ảnh hưởng khi Product giảm giá.
    /// "base"   = Theo giá gốc/sale (= Product.CurrentPrice).
    /// "extra"  = Giá gốc/sale + phụ thu (= Product.CurrentPrice + ExtraPrice).
    /// </summary>
    [StringLength(10)]
    public string PriceType { get; set; } = "base";

    /// <summary>Giá cố định (chỉ dùng khi PriceType = "fixed").</summary>
    public long Price { get; set; }

    /// <summary>Số tiền phụ thu (chỉ dùng khi PriceType = "extra", VD: 50000 = +50k).</summary>
    public long ExtraPrice { get; set; }

    [Range(0, int.MaxValue, ErrorMessage = "Tồn kho không được âm.")]
    public int Stock { get; set; }

    /// <summary>Unique SKU code for this variant.</summary>
    [Required(ErrorMessage = "SKU là bắt buộc.")]
    [StringLength(50)]
    public string SKU { get; set; } = string.Empty;

    /// <summary>Soft-archive flag: false hides discontinued variants from storefront while preserving order history.</summary>
    public bool IsActive { get; set; } = true;

    /// <summary>
    /// Giá thực tế dựa trên PriceType và giá hiện tại của Product.
    /// Yêu cầu Product đã được Include/load.
    /// </summary>
    [NotMapped]
    public long EffectivePrice => PriceType switch
    {
        "base" => Product?.CurrentPrice ?? Price,
        "extra" => (Product?.CurrentPrice ?? Price) + ExtraPrice,
        _ => Price  // "fixed"
    };
}

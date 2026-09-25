namespace TaiNgheVN.Core.Models;

/// <summary>
/// Represents a single item in the shopping cart (serialized to Session as JSON).
/// </summary>
public class CartItem
{
    public int ProductId { get; set; }
    public int VariantId { get; set; } // 0 = no variant
    public string ProductName { get; set; } = string.Empty;
    public string? VariantInfo { get; set; } // e.g. "Đen - Có Mic 3.5mm"
    public long UnitPrice { get; set; }
    public int Quantity { get; set; }
    public string? ImageUrl { get; set; }

    public long Subtotal => UnitPrice * Quantity;

    /// <summary>Unique key for cart dedup: productId + variantId</summary>
    public string CartKey => VariantId > 0 ? $"{ProductId}_{VariantId}" : $"{ProductId}_0";
}

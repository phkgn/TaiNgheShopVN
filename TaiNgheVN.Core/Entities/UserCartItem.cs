namespace TaiNgheVN.Core.Entities;

/// <summary>
/// A single line item inside a <see cref="UserCart"/>.
/// </summary>
public class UserCartItem
{
    public int Id { get; set; }

    public int UserCartId { get; set; }
    public UserCart? UserCart { get; set; }

    public int ProductId { get; set; }
    public Product? Product { get; set; }

    public int? VariantId { get; set; } // null = no variant
    public ProductVariant? Variant { get; set; }

    public int Quantity { get; set; }

    public DateTime AddedDate { get; set; } = DateTime.UtcNow;
}

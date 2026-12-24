namespace TaiNgheVN.Core.Entities;

public class OrderItem
{
    public const int ProductNameMaxLength = 200;
    public const int SkuMaxLength = 50;

    public int Id { get; set; }

    public int OrderId { get; set; }
    public Order Order { get; set; } = null!;

    public int ProductId { get; set; }
    public Product Product { get; set; } = null!;

    /// <summary>Snapshot of product name at time of order.</summary>
    public string ProductName { get; set; } = string.Empty;

    /// <summary>Snapshot of variant SKU at time of order (null if no variant).</summary>
    public string? Sku { get; set; }

    /// <summary>Variant ID ordered (null = no variant / base product). FK to ProductVariants (Restrict).</summary>
    public int? VariantId { get; set; }

    /// <summary>Snapshot of variant info at time of order, e.g. "Đen - Có Mic 3.5mm".</summary>
    public string? VariantInfo { get; set; }

    public int Quantity { get; set; }

    /// <summary>
    /// Cumulative quantity already returned through approved/completed return requests.
    /// Used to show returned state and to keep best-seller aggregates net of returns.
    /// </summary>
    public int ReturnedQuantity { get; set; }

    public long UnitPrice { get; set; }
}

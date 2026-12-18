namespace TaiNgheVN.Core.Entities;

public enum PurchaseOrderStatus
{
    Draft = 0,
    Completed = 1,
    Cancelled = 2
}

/// <summary>Phiếu nhập hàng (nhập kho từ nhà cung cấp).</summary>
public class PurchaseOrder
{
    public const int SupplierNameMaxLength = 200;
    public const int NoteMaxLength = 500;
    public const int CreatedByMaxLength = 100;

    public int Id { get; set; }

    public string SupplierName { get; set; } = string.Empty;

    public string? Note { get; set; }

    public PurchaseOrderStatus Status { get; set; } = PurchaseOrderStatus.Draft;

    public int TotalQty { get; set; }

    /// <summary>Tổng giá vốn (VND) — để tính giá trị kho.</summary>
    public long TotalCost { get; set; }

    public string CreatedBy { get; set; } = string.Empty;
    public string? CreatedById { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? CompletedAt { get; set; }

    public ICollection<PurchaseOrderItem> Items { get; set; } = new List<PurchaseOrderItem>();
}

public class PurchaseOrderItem
{
    public const int NoteMaxLength = 300;

    public int Id { get; set; }

    public int PurchaseOrderId { get; set; }
    public PurchaseOrder? PurchaseOrder { get; set; }

    public int ProductId { get; set; }
    public Product? Product { get; set; }

    /// <summary>null = nhập kho chung của Product, khác null = nhập cho variant cụ thể (FK Restrict).</summary>
    public int? VariantId { get; set; }

    public int Quantity { get; set; }

    /// <summary>Giá vốn / đơn vị (VND).</summary>
    public long CostPrice { get; set; }

    public string? Note { get; set; }
}

namespace TaiNgheVN.Core.Entities;

/// <summary>Loại biến động kho.</summary>
public enum StockChangeType
{
    Import = 0,       // Nhập hàng (PurchaseOrder)
    Sale = 1,         // Bán hàng (Checkout trừ kho)
    CancelReturn = 2, // Hoàn kho khi hủy đơn
    Adjust = 3        // Điều chỉnh thủ công (kiểm kê, hỏng, mất)
}

/// <summary>Lịch sử biến động tồn kho theo sản phẩm / variant.</summary>
public class StockLog
{
    public const int PerformedByMaxLength = 100;
    public const int ReferenceIdMaxLength = 50;
    public const int NoteMaxLength = 500;

    public int Id { get; set; }

    public int? ProductId { get; set; }
    public Product? Product { get; set; }

    public int? VariantId { get; set; }
    public ProductVariant? Variant { get; set; }

    /// <summary>Số lượng thay đổi (+ nhập, - xuất). Có thể âm.</summary>
    public int ChangeQty { get; set; }

    public int OldStock { get; set; }
    public int NewStock { get; set; }

    public StockChangeType Type { get; set; } = StockChangeType.Adjust;

    /// <summary>Tham chiếu: OrderId hoặc PurchaseOrderId (dạng string để linh hoạt).</summary>
    public string? ReferenceId { get; set; }

    public string PerformedBy { get; set; } = string.Empty;
    public string? UserId { get; set; }

    public string? Note { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

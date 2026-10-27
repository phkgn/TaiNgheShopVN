namespace TaiNgheVN.Core.Entities;

/// <summary>Nhật ký kiểm toán: ai đã làm gì với entity nào (giá, kho, trạng thái đơn...).</summary>
public class AuditLog
{
    public int Id { get; set; }

    public DateTime Timestamp { get; set; } = DateTime.UtcNow;

    public string? UserId { get; set; }
    public string UserName { get; set; } = string.Empty;

    /// <summary>Create / Update / Delete / StatusChange / Import / Login...</summary>
    public string Action { get; set; } = string.Empty;

    /// <summary>Tên entity: Product, Order, PurchaseOrder...</summary>
    public string EntityName { get; set; } = string.Empty;

    public string EntityId { get; set; } = string.Empty;

    /// <summary>JSON các field cũ (chỉ field thay đổi).</summary>
    public string? OldValuesJson { get; set; }

    /// <summary>JSON các field mới.</summary>
    public string? NewValuesJson { get; set; }

    public string? IpAddress { get; set; }
}

using System.ComponentModel.DataAnnotations;

namespace TaiNgheVN.Core.Entities;

public enum ReturnStatus
{
    Pending = 0,
    Approved = 1,
    Rejected = 2,
    Completed = 3
}

/// <summary>Yêu cầu đổi trả/hoàn tiền của khách (RMA).</summary>
public class ReturnRequest
{
    public const int ReasonMaxLength = 500;
    public const int AdminNoteMaxLength = 500;
    public const int RefundMethodMaxLength = 50;
    public const int RefundTransactionRefMaxLength = 100;
    public const int CompletedByMaxLength = 100;

    public int Id { get; set; }

    public int OrderId { get; set; }
    public Order? Order { get; set; }

    public string UserId { get; set; } = string.Empty;
    public AppUser? User { get; set; }

    /// <summary>Normalized return line items (replaces legacy ItemsJson).</summary>
    public ICollection<ReturnRequestItem> Items { get; set; } = new List<ReturnRequestItem>();

    /// <summary>Khóa idempotency của form POST Create (chống double-submit tạo request trùng).</summary>
    public string? IdempotencyKey { get; set; }

    [StringLength(ReasonMaxLength, ErrorMessage = "Lý do đổi trả tối đa 500 ký tự.")]
    public string Reason { get; set; } = string.Empty;

    /// <summary>Số tiền hoàn dự tính (VND, snapshot lúc duyệt).</summary>
    public long RefundAmount { get; set; }

    /// <summary>Phương thức hoàn tiền (VD: BankTransfer, Cash, StoreCredit).</summary>
    [StringLength(RefundMethodMaxLength)]
    public string? RefundMethod { get; set; }

    /// <summary>Mã giao dịch / chứng từ chi tiền hoàn thực tế.</summary>
    [StringLength(RefundTransactionRefMaxLength)]
    public string? RefundTransactionRef { get; set; }

    /// <summary>Số điểm tích lũy đã thu hồi khi duyệt (snapshot lũy kế theo đơn).</summary>
    public int PointsRevoked { get; set; }

    public ReturnStatus Status { get; set; } = ReturnStatus.Pending;

    /// <summary>Ghi chú của admin khi duyệt/từ chối.</summary>
    [StringLength(AdminNoteMaxLength, ErrorMessage = "Ghi chú xử lý tối đa 500 ký tự.")]
    public string? AdminNote { get; set; }
    public string? ResolvedBy { get; set; }

    public DateTime RequestedAt { get; set; } = DateTime.UtcNow;
    public DateTime? ResolvedAt { get; set; }

    public DateTime? CompletedAt { get; set; }

    [StringLength(CompletedByMaxLength)]
    public string? CompletedBy { get; set; }
}

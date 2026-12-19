namespace TaiNgheVN.Core.Entities;

/// <summary>
/// Persistent payment-gateway transaction record (one row per provider checkout attempt).
/// Replaces Session/static single-slot gateway references so old transactions remain traceable
/// and late duplicate payments can be detected and reconciled instead of being overwritten.
/// </summary>
public class PaymentTransaction
{
    public int Id { get; set; }

    public int OrderId { get; set; }
    public Order? Order { get; set; }

    /// <summary>Gateway provider key (e.g. "MoMo" on legacy rows, "BankTransfer" for VietQR).</summary>
    public string Provider { get; set; } = string.Empty;

    /// <summary>Provider-side order id (legacy gateway reference or transfer reference). Unique.</summary>
    public string ProviderOrderId { get; set; } = string.Empty;

    /// <summary>Provider request id used when creating the transaction.</summary>
    public string? RequestId { get; set; }

    /// <summary>Amount requested from the provider (VND).</summary>
    public long Amount { get; set; }

    public PaymentTransactionStatus Status { get; set; } = PaymentTransactionStatus.Pending;

    /// <summary>Provider transaction id when paid/duplicate.</summary>
    public string? TransId { get; set; }

    public string? PayUrl { get; set; }
    public string? QrCodeUrl { get; set; }
    public string? DeepLink { get; set; }

    public int? ResultCode { get; set; }
    public string? Note { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? CompletedAt { get; set; }
}

public enum PaymentTransactionStatus
{
    Pending = 0,
    Paid = 1,
    Superseded = 2,
    Failed = 3,
    Duplicate = 4
}

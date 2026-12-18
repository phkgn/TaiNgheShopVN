namespace TaiNgheVN.Core.Entities;

public enum PointTransactionType
{
    Opening = 0,
    Earned = 1,
    Revoked = 2
}

/// <summary>
/// Durable membership-points ledger: every balance/debt mutation is appended with
/// the requested obligation, actual balance/debt deltas, and resulting snapshots.
/// Reference is unique per business event (Order#id:Earned / Return#id:Revoked / Opening:userId).
/// </summary>
public class PointTransaction
{
    public const int ReferenceMaxLength = 100;
    public const int NoteMaxLength = 500;
    public const int PerformedByMaxLength = 100;

    public int Id { get; set; }

    public string UserId { get; set; } = string.Empty;
    public AppUser? User { get; set; }

    public int? OrderId { get; set; }
    public Order? Order { get; set; }

    public int? ReturnRequestId { get; set; }
    public ReturnRequest? ReturnRequest { get; set; }

    public PointTransactionType Type { get; set; }

    /// <summary>Unique business reference, e.g. Order#12:Earned or Return#5:Revoked.</summary>
    public string Reference { get; set; } = string.Empty;

    /// <summary>Requested point obligation (earned amount or clawback amount).</summary>
    public int RequestedPoints { get; set; }

    /// <summary>Actual change applied to AppUser.MembershipPoints (signed).</summary>
    public int PointsDelta { get; set; }

    /// <summary>Actual change applied to AppUser.PointsDebt (positive adds debt, negative settles it).</summary>
    public int DebtDelta { get; set; }

    public int BalanceAfter { get; set; }
    public int DebtAfter { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public string? Note { get; set; }
    public string? PerformedBy { get; set; }
}
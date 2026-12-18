using System.ComponentModel.DataAnnotations;

namespace TaiNgheVN.Core.Entities;

/// <summary>
/// Tracks all status changes and actions performed on an order.
/// </summary>
public class OrderLog
{
    public const int PerformedByMaxLength = 100;
    public const int NoteMaxLength = 500;

    public int Id { get; set; }

    /// <summary>Order this log belongs to.</summary>
    public int OrderId { get; set; }
    public Order? Order { get; set; }

    /// <summary>Timestamp of the action.</summary>
    public DateTime Timestamp { get; set; } = DateTime.UtcNow;

    /// <summary>The user who performed the action (Admin/Manager username or email).</summary>
    [StringLength(PerformedByMaxLength)]
    public string PerformedBy { get; set; } = string.Empty;

    /// <summary>User ID of the person who performed the action.</summary>
    public string? UserId { get; set; }

    /// <summary>Previous status of the order.</summary>
    public OrderStatus? OldStatus { get; set; }

    /// <summary>New status of the order.</summary>
    public OrderStatus NewStatus { get; set; }

    /// <summary>Optional note or comment about the action.</summary>
    [StringLength(NoteMaxLength)]
    public string? Note { get; set; }
}

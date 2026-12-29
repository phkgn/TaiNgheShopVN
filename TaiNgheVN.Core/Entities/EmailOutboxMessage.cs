namespace TaiNgheVN.Core.Entities;

public enum EmailOutboxStatus
{
    Pending = 0,
    Processing = 1,
    Sent = 2,
    DeadLetter = 3
}

/// <summary>
/// Hàng đợi gửi email bền vững (Transactional Outbox) lưu trong DB thay vì RAM,
/// hỗ trợ retry có giới hạn và DeadLetter khi gửi SMTP thất bại hoặc app restart.
/// </summary>
public class EmailOutboxMessage
{
    public const int ToEmailMaxLength = 320;
    public const int SubjectMaxLength = 300;
    public const int StatusMaxLength = 20;
    public const int LastErrorMaxLength = 1000;
    public const int MaxRetryCount = 5;

    public long Id { get; set; }
    public string ToEmail { get; set; } = string.Empty;
    public string Subject { get; set; } = string.Empty;
    public string HtmlBody { get; set; } = string.Empty;
    public EmailOutboxStatus Status { get; set; } = EmailOutboxStatus.Pending;
    public int RetryCount { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime? NextRetryAtUtc { get; set; }
    public DateTime? LockedUntilUtc { get; set; }
    public DateTime? SentAtUtc { get; set; }
    public string? LastError { get; set; }
}

namespace TaiNgheVN.Core.Entities;

/// <summary>Tin nhắn chat khách ↔ admin (lưu DB để giữ lịch sử).</summary>
public class ChatMessage
{
    public const int RoomIdMaxLength = 100;
    public const int SenderNameMaxLength = 100;
    public const int MessageMaxLength = 2000;

    public int Id { get; set; }

    /// <summary>Room = UserId của khách.</summary>
    public string RoomId { get; set; } = string.Empty;

    public string SenderId { get; set; } = string.Empty;
    public string SenderName { get; set; } = string.Empty;

    public bool IsFromAdmin { get; set; }

    public string Message { get; set; } = string.Empty;

    public bool IsRead { get; set; }

    public DateTime SentAt { get; set; } = DateTime.UtcNow;
}

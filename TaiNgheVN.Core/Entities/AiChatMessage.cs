namespace TaiNgheVN.Core.Entities;

/// <summary>
/// Lịch sử hội thoại với trợ lý AI, phân vùng theo (UserId, EffectiveRole) để mỗi quyền
/// hiệu lực có lịch sử riêng và không lộ dữ liệu giữa các vai trò.
/// </summary>
public class AiChatMessage
{
    public const int EffectiveRoleMaxLength = 20;
    public const int SenderRoleMaxLength = 20;
    public const int ContentMaxLength = 8000;
    public const int CitationsJsonMaxLength = 4000;
    public const int UserIdMaxLength = 450;

    public int Id { get; set; }

    public string UserId { get; set; } = string.Empty;

    /// <summary>Tên quyền hiệu lực dạng chuỗi: "Customer", "Manager" hoặc "Admin".</summary>
    public string EffectiveRole { get; set; } = string.Empty;

    /// <summary>"user" hoặc "assistant".</summary>
    public string SenderRole { get; set; } = string.Empty;

    public string Content { get; set; } = string.Empty;

    public string? CitationsJson { get; set; }

    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}

using Microsoft.EntityFrameworkCore;
using TaiNgheVN.Core;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Web.Hubs;

namespace TaiNgheVN.Web.Services;

/// <summary>
/// Shared chat persistence/broadcast contract used by ChatHub (SignalR) and the admin
/// HTTP fallback endpoints so validation, read-state direction and payloads cannot drift.
/// </summary>
public static class ChatMessaging
{
    public const int MaxMessageLength = ChatMessage.MessageMaxLength;
    /// <summary>Matches the ChatMessage.RoomId column contract (100 characters).</summary>
    public const int MaxRoomIdLength = ChatMessage.RoomIdMaxLength;
    /// <summary>Matches the ChatMessage.SenderName column contract (100 characters).</summary>
    public const int MaxSenderNameLength = ChatMessage.SenderNameMaxLength;
    /// <summary>Backward-compatible alias of <see cref="SignalRContract.StaffGroup"/>.</summary>
    public const string StaffGroup = SignalRContract.StaffGroup;

    /// <summary>Hard upper bound for a single chat message page (initial load, polling and load-more).</summary>
    public const int MaxMessagePageSize = 200;
    /// <summary>Default page size for chat history/thread pages; matches the historical 200-message cap.</summary>
    public const int DefaultMessagePageSize = 200;
    /// <summary>Bounded admin conversation-room page size (the list is explicitly paged/searchable).</summary>
    public const int DefaultRoomPageSize = 50;

    /// <summary>Backward-compatible alias of <see cref="SignalRContract.RoomGroup(string)"/>.</summary>
    public static string RoomGroup(string roomId) => SignalRContract.RoomGroup(roomId);

    /// <summary>
    /// Validates an optional client page-size request against explicit bounds. Missing uses the
    /// default; non-positive values are rejected; oversized values are clamped to the hard cap so
    /// responses can echo the effective <paramref name="limit"/> and callers can detect truncation.
    /// </summary>
    public static bool TryNormalizeMessagePageLimit(int? requested, out int limit, out string error)
    {
        if (requested is null)
        {
            limit = DefaultMessagePageSize;
            error = string.Empty;
            return true;
        }
        if (requested.Value < 1)
        {
            limit = 0;
            error = "limit phải lớn hơn hoặc bằng 1.";
            return false;
        }
        limit = Math.Min(requested.Value, MaxMessagePageSize);
        error = string.Empty;
        return true;
    }

    public static bool TryNormalizeMessage(string? raw, out string message, out string error)
    {
        message = (raw ?? string.Empty).Trim();
        if (message.Length == 0)
        {
            error = "Tin nhắn không được để trống.";
            return false;
        }
        if (message.Length > MaxMessageLength)
        {
            error = $"Tin nhắn quá dài (tối đa {MaxMessageLength} ký tự).";
            return false;
        }
        error = string.Empty;
        return true;
    }

    /// <summary>
    /// Normalizes a required chat room id (customer user id) and enforces the DB length
    /// contract so SQLite (which does not enforce HasMaxLength) cannot store junk rooms.
    /// </summary>
    public static bool TryNormalizeRoomId(string? raw, out string roomId, out string error)
    {
        roomId = (raw ?? string.Empty).Trim();
        if (roomId.Length == 0)
        {
            error = "Phòng chat là bắt buộc.";
            return false;
        }
        if (roomId.Length > MaxRoomIdLength)
        {
            error = $"Phòng chat không hợp lệ (tối đa {MaxRoomIdLength} ký tự).";
            roomId = string.Empty;
            return false;
        }
        error = string.Empty;
        return true;
    }

    public static Task<bool> UserExistsAsync(AppDbContext db, string userId)
        => db.Users.AsNoTracking().AnyAsync(u => u.Id == userId);

    /// <summary>
    /// Normalizes a server-derived sender display name (FullName or identity fallback)
    /// to the ChatMessage.SenderName column contract. Derived values are truncated rather
    /// than rejected because the client cannot control them (e.g. legacy overlong FullName).
    /// </summary>
    public static string NormalizeSenderName(string? raw, string fallback)
    {
        var source = string.IsNullOrWhiteSpace(raw) ? fallback : raw;
        source = (source ?? string.Empty).Trim();
        if (source.Length == 0) source = "Khách";
        return TextLimit.Truncate(source, MaxSenderNameLength);
    }

    /// <summary>
    /// Staff read path: marks only customer-originated messages in the room as read
    /// and returns the updated row count plus the remaining customer unread count.
    /// </summary>
    public static async Task<(int Updated, int Unread)> MarkCustomerMessagesReadAsync(
        AppDbContext db, string roomId)
    {
        var updated = await db.ChatMessages
            .Where(m => m.RoomId == roomId && !m.IsRead && !m.IsFromAdmin)
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.IsRead, true));
        var unread = await db.ChatMessages
            .CountAsync(m => m.RoomId == roomId && !m.IsRead && !m.IsFromAdmin);
        return (updated, unread);
    }

    public static object BuildPayload(ChatMessage message) => new
    {
        id = message.Id,
        roomId = message.RoomId,
        senderName = message.SenderName,
        isFromAdmin = message.IsFromAdmin,
        message = message.Message,
        time = message.SentAt.ToLocalFromUtc().ToString("HH:mm dd/MM")
    };
}

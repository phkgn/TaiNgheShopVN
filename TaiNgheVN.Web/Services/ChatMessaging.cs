using Microsoft.EntityFrameworkCore;
using TaiNgheVN.Core;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Infrastructure.Data;

namespace TaiNgheVN.Web.Services;

/// <summary>
/// Shared chat persistence/broadcast contract used by ChatHub (SignalR) and the admin
/// HTTP fallback endpoints so validation, read-state direction and payloads cannot drift.
/// </summary>
public static class ChatMessaging
{
    public const int MaxMessageLength = 2000;
    public const string StaffGroup = "Staff";

    public static string RoomGroup(string roomId) => "room:" + roomId;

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

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using TaiNgheVN.Core;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Infrastructure.Data;

namespace TaiNgheVN.Web.Hubs;

/// <summary>Chat 1:1 khách ↔ admin. Room = UserId của khách.</summary>
[Authorize]
public class ChatHub : Hub
{
    private readonly AppDbContext _db;

    public ChatHub(AppDbContext db) => _db = db;

    private bool IsStaff => Context.User?.IsInRole("Admin") == true || Context.User?.IsInRole("Manager") == true;

    private string GetRequiredUserId()
    {
        var uid = Context.UserIdentifier;
        if (string.IsNullOrWhiteSpace(uid))
            throw new HubException("Unauthorized: missing user identifier.");
        return uid;
    }

    public override async Task OnConnectedAsync()
    {
        var uid = Context.UserIdentifier;
        if (string.IsNullOrWhiteSpace(uid))
        {
            Context.Abort();
            return;
        }
        await Groups.AddToGroupAsync(Context.ConnectionId, "room:" + uid);
        if (IsStaff)
            await Groups.AddToGroupAsync(Context.ConnectionId, "Staff");
        await base.OnConnectedAsync();
    }

    // Khách gọi (room trống = chính mình). Staff gọi với room = UserId khách.
    public async Task<object> SendMessage(string roomId, string message)
    {
        var senderId = GetRequiredUserId();
        message = (message ?? "").Trim();
        if (message.Length == 0)
            throw new HubException("Tin nhắn không được để trống.");
        if (message.Length > 2000)
            throw new HubException("Tin nhắn quá dài (tối đa 2000 ký tự).");

        var isAdmin = IsStaff;
        roomId = string.IsNullOrWhiteSpace(roomId) ? senderId : roomId.Trim();
        // Khách chỉ được chat trong room của mình
        if (!isAdmin && !string.Equals(roomId, senderId, StringComparison.Ordinal))
            throw new HubException("Forbidden: cannot send messages to another user's room.");

        var sender = await _db.Users.FindAsync(senderId);
        var msg = new ChatMessage
        {
            RoomId = roomId,
            SenderId = senderId,
            SenderName = sender?.FullName ?? Context.User?.Identity?.Name ?? "Khách",
            IsFromAdmin = isAdmin,
            Message = message
        };
        _db.ChatMessages.Add(msg);
        await _db.SaveChangesAsync();

        var payload = new
        {
            id = msg.Id,
            roomId,
            senderName = msg.SenderName,
            isFromAdmin = msg.IsFromAdmin,
            message = msg.Message,
            time = msg.SentAt.ToLocalFromUtc().ToString("HH:mm dd/MM")
        };
        await Clients.Group("room:" + roomId).SendAsync("ReceiveMessage", payload);
        await Clients.Group("Staff").SendAsync("ChatNotify", payload);
        return payload;
    }

    /// <summary>Mở hội thoại → join group room:{customerId} để nhận tin realtime + echo tin mình gửi.</summary>
    public async Task JoinRoom(string roomId)
    {
        var uid = GetRequiredUserId();
        roomId = (roomId ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(roomId))
            throw new HubException("Room ID is required.");
        if (!IsStaff && !string.Equals(roomId, uid, StringComparison.Ordinal))
            throw new HubException("Forbidden: cannot join another user's room.");
        await Groups.AddToGroupAsync(Context.ConnectionId, "room:" + roomId);
    }

    public async Task LeaveRoom(string roomId)
    {
        var uid = GetRequiredUserId();
        roomId = (roomId ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(roomId)) return;
        if (!IsStaff && !string.Equals(roomId, uid, StringComparison.Ordinal)) return;
        await Groups.RemoveFromGroupAsync(Context.ConnectionId, "room:" + roomId);
    }

    public async Task MarkRead(string roomId)
    {
        var senderId = GetRequiredUserId();
        roomId = string.IsNullOrWhiteSpace(roomId) ? senderId : roomId.Trim();
        var isAdmin = IsStaff;
        // Khách chỉ được đánh dấu đã đọc trong room của chính mình (chống IDOR).
        if (!isAdmin && !string.Equals(roomId, senderId, StringComparison.Ordinal)) return;
        var q = _db.ChatMessages.Where(m => m.RoomId == roomId && !m.IsRead);
        // Admin đánh dấu tin khách đã đọc; khách đánh dấu tin admin đã đọc
        q = isAdmin ? q.Where(m => !m.IsFromAdmin) : q.Where(m => m.IsFromAdmin);
        var updated = await q.ExecuteUpdateAsync(s => s.SetProperty(m => m.IsRead, true));
        // Chỉ staff đọc tin khách mới làm giảm unread của phòng. Khách mở chat /
        // đọc tin admin không được phát ChatRead tới Staff (sẽ xóa nhầm badge chưa đọc).
        if (!isAdmin || updated == 0) return;

        var unread = await _db.ChatMessages
            .CountAsync(m => m.RoomId == roomId && !m.IsRead && !m.IsFromAdmin);
        await Clients.Group("Staff").SendAsync("ChatRead", new { roomId, unread, byStaff = true });
    }
}

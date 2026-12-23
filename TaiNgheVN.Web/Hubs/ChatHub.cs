using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using TaiNgheVN.Core;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Web.Services;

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
        await Groups.AddToGroupAsync(Context.ConnectionId, SignalRContract.RoomGroup(uid));
        if (IsStaff)
            await Groups.AddToGroupAsync(Context.ConnectionId, SignalRContract.StaffGroup);
        await base.OnConnectedAsync();
    }

    // Khách gọi (room trống = chính mình). Staff gọi với room = UserId khách.
    public async Task<object> SendMessage(string roomId, string message)
    {
        var senderId = GetRequiredUserId();
        if (!ChatMessaging.TryNormalizeMessage(message, out message, out var error))
            throw new HubException(error);

        var isAdmin = IsStaff;
        var requestedRoomId = roomId;
        if (string.IsNullOrWhiteSpace(requestedRoomId))
        {
            if (isAdmin)
                throw new HubException("Phòng chat là bắt buộc.");
            requestedRoomId = senderId; // khách gửi vào phòng của chính mình
        }
        if (!ChatMessaging.TryNormalizeRoomId(requestedRoomId, out roomId, out var roomError))
            throw new HubException(roomError);
        // Khách chỉ được chat trong room của mình
        if (!isAdmin && !string.Equals(roomId, senderId, StringComparison.Ordinal))
            throw new HubException("Forbidden: cannot send messages to another user's room.");

        var sender = await _db.Users.FindAsync(senderId);
        if (sender is null)
            throw new HubException("Unauthorized: sender account does not exist.");
        if (isAdmin && !await ChatMessaging.UserExistsAsync(_db, roomId))
            throw new HubException("Không tìm thấy phòng chat của khách hàng.");

        var msg = new ChatMessage
        {
            RoomId = roomId,
            SenderId = senderId,
            SenderName = ChatMessaging.NormalizeSenderName(
                sender.FullName,
                string.IsNullOrWhiteSpace(Context.User?.Identity?.Name) ? "Khách" : Context.User!.Identity!.Name!),
            IsFromAdmin = isAdmin,
            Message = message
        };
        _db.ChatMessages.Add(msg);
        await _db.SaveChangesAsync();

        var payload = ChatMessaging.BuildPayload(msg);
        await Clients.Group(SignalRContract.RoomGroup(roomId)).SendAsync(SignalRContract.ReceiveMessage, payload);
        await Clients.Group(SignalRContract.StaffGroup).SendAsync(SignalRContract.ChatNotify, payload);
        return payload;
    }

    /// <summary>Mở hội thoại → join group room:{customerId} để nhận tin realtime + echo tin mình gửi.</summary>
    public async Task JoinRoom(string roomId)
    {
        var uid = GetRequiredUserId();
        var isAdmin = IsStaff;
        if (!ChatMessaging.TryNormalizeRoomId(roomId, out roomId, out var roomError))
            throw new HubException(roomError);
        if (!isAdmin && !string.Equals(roomId, uid, StringComparison.Ordinal))
            throw new HubException("Forbidden: cannot join another user's room.");
        if (isAdmin && !await ChatMessaging.UserExistsAsync(_db, roomId))
            throw new HubException("Không tìm thấy phòng chat của khách hàng.");
        await Groups.AddToGroupAsync(Context.ConnectionId, SignalRContract.RoomGroup(roomId));
    }

    public async Task LeaveRoom(string roomId)
    {
        var uid = GetRequiredUserId();
        roomId = (roomId ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(roomId)) return;
        if (!IsStaff && !string.Equals(roomId, uid, StringComparison.Ordinal)) return;
        await Groups.RemoveFromGroupAsync(Context.ConnectionId, SignalRContract.RoomGroup(roomId));
    }

    public async Task<object> MarkRead(string roomId)
    {
        var senderId = GetRequiredUserId();
        roomId = string.IsNullOrWhiteSpace(roomId) ? senderId : roomId.Trim();
        var isAdmin = IsStaff;
        // Khách chỉ được đánh dấu đã đọc trong room của chính mình (chống IDOR).
        if (!isAdmin && !string.Equals(roomId, senderId, StringComparison.Ordinal))
            return new { roomId = string.Empty, unread = 0, byStaff = false };

        // Admin đánh dấu tin khách đã đọc; khách đánh dấu tin admin đã đọc.
        if (isAdmin)
        {
            var (updated, unread) = await ChatMessaging.MarkCustomerMessagesReadAsync(_db, roomId);
            var totalUnread = await _db.ChatMessages.CountAsync(m => !m.IsRead && !m.IsFromAdmin);
            // Chỉ staff đọc tin khách mới làm giảm unread của phòng. Khách mở chat /
            // đọc tin admin không được phát ChatRead tới Staff (sẽ xóa nhầm badge chưa đọc).
            if (updated > 0)
            {
                await Clients.Group(SignalRContract.StaffGroup)
                    .SendAsync(SignalRContract.ChatRead, new { roomId, unread, totalUnread, byStaff = true });
            }
            return new { roomId, unread, totalUnread, byStaff = true };
        }

        await _db.ChatMessages
            .Where(m => m.RoomId == roomId && !m.IsRead && m.IsFromAdmin)
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.IsRead, true));
        return new { roomId, unread = 0, byStaff = false };
    }
}

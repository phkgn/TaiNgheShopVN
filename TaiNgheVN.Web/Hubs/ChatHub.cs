using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Infrastructure.Data;

namespace TaiNgheVN.Web.Hubs;

/// <summary>Chat 1:1 khách ↔ admin. Room = UserId của khách.</summary>
[Authorize]
public class ChatHub : Hub
{
    private readonly AppDbContext _db;

    public ChatHub(AppDbContext db) => _db = db;

    public override async Task OnConnectedAsync()
    {
        var uid = Context.UserIdentifier!;
        await Groups.AddToGroupAsync(Context.ConnectionId, "room:" + uid);
        if (Context.User?.IsInRole("Admin") == true || Context.User?.IsInRole("Manager") == true)
            await Groups.AddToGroupAsync(Context.ConnectionId, "Staff");
        await base.OnConnectedAsync();
    }

    // Khách gọi (room trống = chính mình). Staff gọi với room = UserId khách.
    public async Task SendMessage(string roomId, string message)
    {
        message = (message ?? "").Trim();
        if (message.Length == 0 || message.Length > 2000) return;

        var senderId = Context.UserIdentifier!;
        var isAdmin = Context.User?.IsInRole("Admin") == true || Context.User?.IsInRole("Manager") == true;
        if (string.IsNullOrWhiteSpace(roomId)) roomId = senderId; // khách
        // Khách chỉ được chat trong room của mình
        if (!isAdmin && roomId != senderId) return;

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
            time = msg.SentAt.ToLocalTime().ToString("HH:mm dd/MM")
        };
        await Clients.Group("room:" + roomId).SendAsync("ReceiveMessage", payload);
        await Clients.Group("Staff").SendAsync("ChatNotify", payload);
    }

    public async Task MarkRead(string roomId)
    {
        if (string.IsNullOrWhiteSpace(roomId)) roomId = Context.UserIdentifier!;
        var isAdmin = Context.User?.IsInRole("Admin") == true || Context.User?.IsInRole("Manager") == true;
        var q = _db.ChatMessages.Where(m => m.RoomId == roomId && !m.IsRead);
        // Admin đánh dấu tin khách đã đọc; khách đánh dấu tin admin đã đọc
        q = isAdmin ? q.Where(m => !m.IsFromAdmin) : q.Where(m => m.IsFromAdmin);
        await q.ExecuteUpdateAsync(s => s.SetProperty(m => m.IsRead, true));
        await Clients.Group("Staff").SendAsync("ChatRead", new { roomId });
    }
}

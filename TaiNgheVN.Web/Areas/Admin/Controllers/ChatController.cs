using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using TaiNgheVN.Core;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Web.Hubs;
using TaiNgheVN.Web.Services;

namespace TaiNgheVN.Web.Areas.Admin.Controllers;

[Area("Admin")]
[Authorize(Roles = "Admin,Manager")]
public class ChatController : Controller
{
    private readonly AppDbContext _db;
    private readonly IHubContext<ChatHub> _hub;

    public ChatController(AppDbContext db, IHubContext<ChatHub> hub)
    {
        _db = db;
        _hub = hub;
    }

    private bool IsStaff => User?.IsInRole("Admin") == true || User?.IsInRole("Manager") == true;

    // GET: /Admin/Chat?room=
    public async Task<IActionResult> Index(string? room)
    {
        var rooms = await _db.ChatMessages
            .GroupBy(m => m.RoomId)
            .Select(g => new
            {
                RoomId = g.Key,
                LastAt = g.Max(m => m.SentAt),
                Unread = g.Count(m => !m.IsRead && !m.IsFromAdmin),
                // Tên hội thoại lấy theo tin của KHÁCH (không phải tin admin gửi cuối cùng)
                Name = g.Where(m => !m.IsFromAdmin).OrderByDescending(m => m.Id).Select(m => m.SenderName).FirstOrDefault() ?? "Khách"
            })
            .OrderByDescending(x => x.LastAt)
            .Take(50)
            .ToListAsync();
        ViewBag.Rooms = rooms;
        ViewBag.ActiveRoom = room;
        // Lấy 200 tin MỚI NHẤT (trước đây Take(200) lấy 200 tin cũ nhất → mất tin mới khi >200)
        var recent = string.IsNullOrEmpty(room)
            ? new List<TaiNgheVN.Core.Entities.ChatMessage>()
            : await _db.ChatMessages.Where(m => m.RoomId == room).OrderByDescending(m => m.Id).Take(200).ToListAsync();
        recent.Reverse();
        ViewBag.Messages = recent;
        return View();
    }

    [HttpGet]
    public async Task<IActionResult> Messages(string room, int afterId = 0)
    {
        var list = await _db.ChatMessages
            .Where(m => m.RoomId == room && m.Id > afterId)
            .OrderBy(m => m.Id).Take(200).ToListAsync();
        return Json(list.Select(m => new
        {
            m.Id,
            m.SenderName,
            m.IsFromAdmin,
            m.Message,
            time = m.SentAt.ToLocalFromUtc().ToString("HH:mm dd/MM")
        }));
    }

    [HttpGet]
    public async Task<IActionResult> UnreadCount()
    {
        var n = await _db.ChatMessages.CountAsync(m => !m.IsRead && !m.IsFromAdmin);
        return Json(new { unread = n });
    }

    /// <summary>
    /// HTTP fallback for MarkRead when SignalR is unavailable/disconnected. Applies the same
    /// staff read semantics as ChatHub.MarkRead and broadcasts ChatRead to other staff terminals.
    /// </summary>
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> MarkRead(string? room)
    {
        if (!IsStaff) return Forbid();
        var roomId = (room ?? string.Empty).Trim();
        if (roomId.Length == 0)
            return BadRequest(new { error = "Room is required." });

        var (updated, unread) = await ChatMessaging.MarkCustomerMessagesReadAsync(_db, roomId);
        if (updated > 0)
        {
            await _hub.Clients.Group(ChatMessaging.StaffGroup)
                .SendAsync("ChatRead", new { roomId, unread, byStaff = true });
        }
        return Json(new { roomId, unread, byStaff = true });
    }

    /// <summary>
    /// HTTP fallback for sending an admin reply when SignalR is unavailable/disconnected.
    /// Mirrors ChatHub.SendMessage validation, admin persistence and realtime broadcasts.
    /// </summary>
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Send(string? room, string? message)
    {
        if (!IsStaff) return Forbid();
        var roomId = (room ?? string.Empty).Trim();
        if (roomId.Length == 0)
            return BadRequest(new { error = "Room is required." });
        if (!ChatMessaging.TryNormalizeMessage(message, out var normalized, out var error))
            return BadRequest(new { error });

        var senderId = User?.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(senderId))
            return Unauthorized();

        var sender = await _db.Users.FindAsync(senderId);
        var entity = new ChatMessage
        {
            RoomId = roomId,
            SenderId = senderId,
            SenderName = sender?.FullName ?? User?.Identity?.Name ?? "Admin",
            IsFromAdmin = true,
            Message = normalized
        };
        _db.ChatMessages.Add(entity);
        await _db.SaveChangesAsync();

        var payload = ChatMessaging.BuildPayload(entity);
        await _hub.Clients.Group(ChatMessaging.RoomGroup(roomId)).SendAsync("ReceiveMessage", payload);
        await _hub.Clients.Group(ChatMessaging.StaffGroup).SendAsync("ChatNotify", payload);
        return Json(payload);
    }
}

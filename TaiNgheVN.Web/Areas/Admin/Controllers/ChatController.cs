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

    // GET: /Admin/Chat?room=&q=&page=
    public async Task<IActionResult> Index(string? room, string? q = null, int page = 1)
    {
        var search = (q ?? string.Empty).Trim();
        var term = search.ToLowerInvariant();
        var pageSize = ChatMessaging.DefaultRoomPageSize;

        var messagesQuery = _db.ChatMessages.AsNoTracking();
        if (search.Length > 0)
        {
            var matchedUserIds = _db.Users
                .Where(u => u.FullName.ToLower().Contains(term)
                    || (u.Email != null && u.Email.ToLower().Contains(term))
                    || (u.PhoneNumber != null && u.PhoneNumber.Contains(search)))
                .Select(u => u.Id);
            messagesQuery = messagesQuery.Where(m =>
                m.RoomId.ToLower().Contains(term)
                || m.SenderName.ToLower().Contains(term)
                || matchedUserIds.Contains(m.RoomId));
        }

        var totalRooms = await messagesQuery.Select(m => m.RoomId).Distinct().CountAsync();
        var totalUnread = await _db.ChatMessages.CountAsync(m => !m.IsRead && !m.IsFromAdmin);
        var pager = AdminPagination.Create(page, totalRooms, pageSize);

        var rooms = await messagesQuery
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
            .ThenByDescending(x => x.RoomId)
            .Skip(pager.Skip)
            .Take(pageSize)
            .ToListAsync();
        ViewBag.Rooms = rooms;
        ViewBag.ActiveRoom = room;
        ViewBag.Query = search;
        ViewBag.Page = pager.Page;
        ViewBag.CurrentPage = pager.Page;
        ViewBag.PageSize = pageSize;
        ViewBag.TotalPages = pager.TotalPages;
        ViewBag.TotalRooms = totalRooms;
        ViewBag.TotalUnread = totalUnread;
        ViewBag.HasMoreRooms = pager.Page * pageSize < totalRooms;

        // Trang mới nhất (mặc định/tối đa 200 tin) + metadata để UI tải tin cũ hơn qua beforeId.
        var recent = new List<TaiNgheVN.Core.Entities.ChatMessage>();
        var messagesHasMore = false;
        if (!string.IsNullOrEmpty(room))
        {
            var latest = await _db.ChatMessages.AsNoTracking()
                .Where(m => m.RoomId == room)
                .OrderByDescending(m => m.Id)
                .Take(ChatMessaging.DefaultMessagePageSize + 1)
                .ToListAsync();
            messagesHasMore = latest.Count > ChatMessaging.DefaultMessagePageSize;
            if (messagesHasMore) latest.RemoveAt(latest.Count - 1);
            latest.Reverse();
            recent = latest;
        }
        ViewBag.Messages = recent;
        ViewBag.MessagesHasMore = messagesHasMore;
        ViewBag.MessagesOldestId = recent.Count > 0 ? recent[0].Id : (int?)null;
        return View();
    }

    /// <summary>
    /// Trang tin nhắn của một phòng, luôn trả object có metadata phân trang:
    /// - <paramref name="afterId"/> &gt; 0: polling tiến (<c>Id &gt; afterId</c>), order tăng dần.
    /// - Ngược lại: trang mới nhất (hoặc cũ hơn <paramref name="beforeId"/> nếu có), order tăng dần.
    /// <paramref name="limit"/> bị chặn trong [1, 200] và giá trị hiệu lực được echo lại.
    /// </summary>
    [HttpGet]
    public async Task<IActionResult> Messages(string room, int afterId = 0, int? beforeId = null, int? limit = null)
    {
        var roomId = (room ?? string.Empty).Trim();
        if (roomId.Length == 0)
            return BadRequest(new { error = "Room is required." });
        if (!ChatMessaging.TryNormalizeMessagePageLimit(limit, out var take, out var error))
            return BadRequest(new { error });

        var query = _db.ChatMessages.AsNoTracking().Where(m => m.RoomId == roomId);
        List<ChatMessage> list;
        bool hasMore;
        if (afterId > 0)
        {
            var fetched = await query
                .Where(m => m.Id > afterId)
                .OrderBy(m => m.Id)
                .Take(take + 1)
                .ToListAsync();
            hasMore = fetched.Count > take;
            if (hasMore) fetched.RemoveAt(fetched.Count - 1);
            list = fetched;
        }
        else
        {
            if (beforeId is not null)
                query = query.Where(m => m.Id < beforeId.Value);
            var fetched = await query
                .OrderByDescending(m => m.Id)
                .Take(take + 1)
                .ToListAsync();
            hasMore = fetched.Count > take;
            if (hasMore) fetched.RemoveAt(fetched.Count - 1);
            fetched.Reverse();
            list = fetched;
        }

        return Json(new
        {
            roomId,
            limit = take,
            hasMore,
            oldestId = list.Count > 0 ? list[0].Id : (int?)null,
            newestId = list.Count > 0 ? list[^1].Id : (int?)null,
            messages = list.Select(m => new
            {
                m.Id,
                m.SenderName,
                m.IsFromAdmin,
                m.Message,
                time = m.SentAt.ToLocalFromUtc().ToString("HH:mm dd/MM")
            })
        });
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
        var totalUnread = await _db.ChatMessages.CountAsync(m => !m.IsRead && !m.IsFromAdmin);
        if (updated > 0)
        {
            await _hub.Clients.Group(SignalRContract.StaffGroup)
                .SendAsync(SignalRContract.ChatRead, new { roomId, unread, totalUnread, byStaff = true });
        }
        return Json(new { roomId, unread, totalUnread, byStaff = true });
    }

    /// <summary>
    /// HTTP fallback for sending an admin reply when SignalR is unavailable/disconnected.
    /// Mirrors ChatHub.SendMessage validation, admin persistence and realtime broadcasts.
    /// </summary>
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Send(string? room, string? message)
    {
        if (!IsStaff) return Forbid();
        if (!ChatMessaging.TryNormalizeRoomId(room, out var roomId, out var roomError))
            return BadRequest(new { error = roomError });
        if (!ChatMessaging.TryNormalizeMessage(message, out var normalized, out var error))
            return BadRequest(new { error });
        if (!await ChatMessaging.UserExistsAsync(_db, roomId))
            return BadRequest(new { error = "Không tìm thấy phòng chat của khách hàng." });

        var senderId = User?.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(senderId))
            return Unauthorized();

        var sender = await _db.Users.FindAsync(senderId);
        if (sender is null) return Unauthorized();
        var entity = new ChatMessage
        {
            RoomId = roomId,
            SenderId = senderId,
            SenderName = ChatMessaging.NormalizeSenderName(
                sender.FullName,
                string.IsNullOrWhiteSpace(User?.Identity?.Name) ? "Admin" : User!.Identity!.Name!),
            IsFromAdmin = true,
            Message = normalized
        };
        _db.ChatMessages.Add(entity);
        await _db.SaveChangesAsync();

        var payload = ChatMessaging.BuildPayload(entity);
        await _hub.Clients.Group(SignalRContract.RoomGroup(roomId)).SendAsync(SignalRContract.ReceiveMessage, payload);
        await _hub.Clients.Group(SignalRContract.StaffGroup).SendAsync(SignalRContract.ChatNotify, payload);
        return Json(payload);
    }
}

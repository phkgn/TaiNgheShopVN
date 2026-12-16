using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TaiNgheVN.Core;
using TaiNgheVN.Infrastructure.Data;

namespace TaiNgheVN.Web.Areas.Admin.Controllers;

[Area("Admin")]
[Authorize(Roles = "Admin,Manager")]
public class ChatController : Controller
{
    private readonly AppDbContext _db;
    public ChatController(AppDbContext db) => _db = db;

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
}

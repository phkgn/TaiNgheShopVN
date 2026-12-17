using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TaiNgheVN.Core;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Infrastructure.Data;

namespace TaiNgheVN.Web.Controllers;

[Authorize]
public class ChatController : Controller
{
    private readonly AppDbContext _db;
    private readonly UserManager<AppUser> _userManager;

    public ChatController(AppDbContext db, UserManager<AppUser> userManager)
    {
        _db = db; _userManager = userManager;
    }

    [HttpGet]
    public async Task<IActionResult> History()
    {
        var user = await _userManager.GetUserAsync(User);
        if (user is null) return Unauthorized();
        // 200 tin MỚI NHẤT, trả về theo thứ tự thời gian tăng dần
        var list = await _db.ChatMessages
            .Where(m => m.RoomId == user.Id)
            .OrderByDescending(m => m.Id).Take(200).ToListAsync();
        list.Reverse();
        // Đếm từ DB toàn bộ tin admin chưa đọc của phòng (kể cả tin nằm ngoài cửa sổ 200 tin),
        // để widget khởi tạo badge đúng khi tải lại trang.
        var unreadCount = await _db.ChatMessages
            .CountAsync(m => m.RoomId == user.Id && m.IsFromAdmin && !m.IsRead);
        return Json(new
        {
            unreadCount,
            messages = list.Select(m => new
            {
                m.Id,
                m.SenderName,
                m.IsFromAdmin,
                m.IsRead,
                isMine = m.SenderId == user!.Id && !m.IsFromAdmin,
                m.Message,
                time = m.SentAt.ToLocalFromUtc().ToString("HH:mm dd/MM")
            })
        });
    }
}

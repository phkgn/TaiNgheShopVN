using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TaiNgheVN.Core;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Web.Services;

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

    /// <summary>
    /// Trả về một trang lịch sử chat của phòng chính người dùng (order tăng dần theo Id).
    /// - Không có <paramref name="beforeId"/>: trang mới nhất (mặc định/tối đa
    ///   <see cref="ChatMessaging.DefaultMessagePageSize"/> tin).
    /// - Có <paramref name="beforeId"/>: trang tin cũ hơn (<c>Id &lt; beforeId</c>) cho nút "Tải tin cũ hơn".
    /// Metadata <c>limit/hasMore/oldestId/newestId</c> giúp client không bị cắt im lặng.
    /// Phòng luôn lấy theo user đang đăng nhập nên không thể IDOR sang phòng khác.
    /// </summary>
    [HttpGet]
    public async Task<IActionResult> History(int? beforeId = null, int? limit = null)
    {
        var user = await _userManager.GetUserAsync(User);
        if (user is null) return Unauthorized();
        if (!ChatMessaging.TryNormalizeMessagePageLimit(limit, out var take, out var error))
            return BadRequest(new { error });

        var query = _db.ChatMessages.AsNoTracking().Where(m => m.RoomId == user.Id);
        if (beforeId is not null)
            query = query.Where(m => m.Id < beforeId.Value);

        var fetched = await query
            .OrderByDescending(m => m.Id).Take(take + 1).ToListAsync();
        var hasMore = fetched.Count > take;
        if (hasMore) fetched.RemoveAt(fetched.Count - 1);
        fetched.Reverse();

        // Đếm từ DB toàn bộ tin admin chưa đọc của phòng (kể cả tin nằm ngoài trang hiện tại),
        // để widget khởi tạo badge đúng khi tải lại trang.
        var unreadCount = await _db.ChatMessages
            .CountAsync(m => m.RoomId == user.Id && m.IsFromAdmin && !m.IsRead);
        return Json(new
        {
            unreadCount,
            limit = take,
            hasMore,
            oldestId = fetched.Count > 0 ? fetched[0].Id : (int?)null,
            newestId = fetched.Count > 0 ? fetched[^1].Id : (int?)null,
            messages = fetched.Select(m => new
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

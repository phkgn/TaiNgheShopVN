using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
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
        var list = await _db.ChatMessages
            .Where(m => m.RoomId == user!.Id)
            .OrderBy(m => m.Id).Take(200).ToListAsync();
        return Json(list.Select(m => new
        {
            m.Id,
            m.SenderName,
            m.IsFromAdmin,
            isMine = m.SenderId == user!.Id && !m.IsFromAdmin,
            m.Message,
            time = m.SentAt.ToLocalTime().ToString("HH:mm dd/MM")
        }));
    }
}

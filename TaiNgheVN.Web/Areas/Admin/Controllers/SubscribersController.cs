using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TaiNgheVN.Core.Utilities;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Web.Services;

namespace TaiNgheVN.Web.Areas.Admin.Controllers;

[Area("Admin")]
[Authorize(Roles = "Admin,Manager")]
public class SubscribersController : Controller
{
    private readonly AppDbContext _db;
    private readonly AuditLogger _audit;
    public SubscribersController(AppDbContext db, AuditLogger audit)
    {
        _db = db;
        _audit = audit;
    }

    private string? CurrentUserId => User?.FindFirst(ClaimTypes.NameIdentifier)?.Value;
    private string? CurrentUserName => User?.Identity?.Name;

    public async Task<IActionResult> Index()
    {
        var list = await _db.Subscribers.OrderByDescending(s => s.Id).Take(500).ToListAsync();
        return View(list);
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Toggle(int id)
    {
        var s = await _db.Subscribers.FindAsync(id);
        if (s is null) return NotFound();
        var oldActive = s.IsActive;
        s.IsActive = !s.IsActive;
        _audit.AddLog("Update", "Subscriber", s.Id.ToString(),
            new { IsActive = oldActive },
            new { IsActive = s.IsActive },
            CurrentUserId, CurrentUserName);
        await _db.SaveChangesAsync();
        return RedirectToAction(nameof(Index));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Delete(int id)
    {
        var s = await _db.Subscribers.FindAsync(id);
        if (s is null) return NotFound();
        var oldSnap = new { s.Email, s.IsActive };
        _db.Subscribers.Remove(s);
        _audit.AddLog("Delete", "Subscriber", s.Id.ToString(), oldSnap, null,
            CurrentUserId, CurrentUserName);
        await _db.SaveChangesAsync();
        return RedirectToAction(nameof(Index));
    }

    [HttpGet]
    public async Task<IActionResult> ExportCsv()
    {
        var list = await _db.Subscribers.Where(s => s.IsActive).Select(s => s.Email).ToListAsync();
        var csv = "Email\n" + string.Join("\n", list.Select(e => CsvFormat.Escape(e)));
        var bytes = System.Text.Encoding.UTF8.GetPreamble().Concat(System.Text.Encoding.UTF8.GetBytes(csv)).ToArray();
        return File(bytes, "text/csv", "subscribers.csv");
    }
}

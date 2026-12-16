using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TaiNgheVN.Core.Utilities;
using TaiNgheVN.Infrastructure.Data;

namespace TaiNgheVN.Web.Areas.Admin.Controllers;

[Area("Admin")]
[Authorize(Roles = "Admin,Manager")]
public class SubscribersController : Controller
{
    private readonly AppDbContext _db;
    public SubscribersController(AppDbContext db) => _db = db;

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
        s.IsActive = !s.IsActive;
        await _db.SaveChangesAsync();
        return RedirectToAction(nameof(Index));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Delete(int id)
    {
        var s = await _db.Subscribers.FindAsync(id);
        if (s is null) return NotFound();
        _db.Subscribers.Remove(s);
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

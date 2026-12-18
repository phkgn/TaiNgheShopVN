using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Core.Utilities;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Web.Areas.Admin.Models;
using TaiNgheVN.Web.Services;

namespace TaiNgheVN.Web.Areas.Admin.Controllers;

[Area("Admin")]
[Authorize(Roles = "Admin,Manager")]
public class SubscribersController : Controller
{
    public const int PageSize = 25;

    private readonly AppDbContext _db;
    private readonly AuditLogger _audit;
    public SubscribersController(AppDbContext db, AuditLogger audit)
    {
        _db = db;
        _audit = audit;
    }

    private string? CurrentUserId => User?.FindFirst(ClaimTypes.NameIdentifier)?.Value;
    private string? CurrentUserName => User?.Identity?.Name;

    private static string? NormalizeQuery(string? q)
    {
        if (string.IsNullOrWhiteSpace(q)) return null;
        var trimmed = q.Trim();
        return trimmed.Length == 0 ? null : trimmed;
    }

    // Dùng chung một predicate tìm kiếm cho cả danh sách UI và ExportCsv để phạm vi luôn khớp.
    private static IQueryable<Subscriber> ApplySearch(IQueryable<Subscriber> query, string? keyword)
    {
        if (keyword is null) return query;
        var needle = keyword.ToLower();
        return query.Where(s => s.Email.ToLower().Contains(needle));
    }

    public async Task<IActionResult> Index(string? q = null, int page = 1)
    {
        var keyword = NormalizeQuery(q);

        var totalCount = await _db.Subscribers.CountAsync();
        var activeCount = await _db.Subscribers.CountAsync(s => s.IsActive);

        var filtered = ApplySearch(_db.Subscribers.AsNoTracking(), keyword);
        var matchingCount = keyword is null ? totalCount : await filtered.CountAsync();
        var matchingActiveCount = keyword is null ? activeCount : await filtered.CountAsync(s => s.IsActive);

        var totalPages = Math.Max(1, (int)Math.Ceiling(matchingCount / (double)PageSize));
        page = Math.Max(1, Math.Min(page, totalPages));

        var subscribers = await filtered
            .OrderByDescending(s => s.Id)
            .Skip((page - 1) * PageSize)
            .Take(PageSize)
            .ToListAsync();

        return View(new AdminSubscribersViewModel
        {
            Subscribers = subscribers,
            TotalCount = totalCount,
            ActiveCount = activeCount,
            MatchingCount = matchingCount,
            MatchingActiveCount = matchingActiveCount,
            Page = page,
            PageSize = PageSize,
            TotalPages = totalPages,
            Query = keyword
        });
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
    public async Task<IActionResult> ExportCsv(string? q = null)
    {
        var keyword = NormalizeQuery(q);
        var query = ApplySearch(_db.Subscribers.AsNoTracking().Where(s => s.IsActive), keyword);
        var list = await query
            .OrderByDescending(s => s.Id)
            .Select(s => s.Email)
            .ToListAsync();
        var csv = "Email\n" + string.Join("\n", list.Select(e => CsvFormat.Escape(e)));
        var bytes = System.Text.Encoding.UTF8.GetPreamble().Concat(System.Text.Encoding.UTF8.GetBytes(csv)).ToArray();
        return File(bytes, "text/csv", "subscribers.csv");
    }
}

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TaiNgheVN.Infrastructure.Data;

namespace TaiNgheVN.Web.Areas.Admin.Controllers;

[Area("Admin")]
[Authorize(Roles = "Admin")]
public class AuditLogsController : Controller
{
    private readonly AppDbContext _db;
    public AuditLogsController(AppDbContext db) => _db = db;

    public async Task<IActionResult> Index(string? entity, string? q, int page = 1)
    {
        const int size = 25;
        var query = _db.AuditLogs.AsQueryable();
        if (!string.IsNullOrWhiteSpace(entity)) query = query.Where(a => a.EntityName == entity);
        if (!string.IsNullOrWhiteSpace(q))
        {
            var s = q.Trim().ToLower();
            query = query.Where(a =>
                a.UserName.ToLower().Contains(s) ||
                a.EntityId.ToLower().Contains(s) ||
                a.Action.ToLower().Contains(s));
        }
        var total = await query.CountAsync();
        var totalPages = Math.Max(1, (int)Math.Ceiling(total / (double)size));
        page = Math.Max(1, Math.Min(page, totalPages));
        var list = await query.OrderByDescending(a => a.Id).Skip((page - 1) * size).Take(size).ToListAsync();
        ViewBag.Entities = await _db.AuditLogs.Select(a => a.EntityName).Distinct().ToListAsync();
        ViewBag.Total = total; ViewBag.Page = page;
        ViewBag.TotalPages = totalPages;
        ViewBag.Entity = entity; ViewBag.Query = q;
        return View(list);
    }
}

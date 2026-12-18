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
        var pager = AdminPagination.Create(page, total, size);
        var list = await query.OrderByDescending(a => a.Id).Skip(pager.Skip).Take(size).ToListAsync();
        ViewBag.Entities = await _db.AuditLogs.Select(a => a.EntityName).Distinct().ToListAsync();
        ViewBag.Total = pager.TotalCount; ViewBag.Page = pager.Page; ViewBag.CurrentPage = pager.Page;
        ViewBag.TotalPages = pager.TotalPages;
        ViewBag.Entity = entity; ViewBag.Query = q;
        return View(list);
    }
}

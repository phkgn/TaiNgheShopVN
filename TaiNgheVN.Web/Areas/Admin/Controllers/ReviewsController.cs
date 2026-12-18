using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Web.Services;

namespace TaiNgheVN.Web.Areas.Admin.Controllers;

[Area("Admin")]
[Authorize(Roles = "Admin,Manager")]
public class ReviewsController : Controller
{
    private readonly AppDbContext _db;
    private readonly AuditLogger _audit;

    public ReviewsController(AppDbContext db, AuditLogger audit)
    {
        _db = db;
        _audit = audit;
    }

    private string? CurrentUserId => User?.FindFirst(ClaimTypes.NameIdentifier)?.Value;
    private string? CurrentUserName => User?.Identity?.Name;

    private static string? TruncateComment(string? comment, int max = 200)
        => comment is null || comment.Length <= max ? comment : comment[..max];

    public async Task<IActionResult> Index(string? search, int page = 1)
    {
        const int pageSize = 20;
        var query = _db.Reviews
            .Include(r => r.User)
            .Include(r => r.Product)
            .AsQueryable();

        if (!string.IsNullOrWhiteSpace(search))
        {
            query = query.Where(r =>
                r.Product.Name.Contains(search) ||
                r.User.FullName.Contains(search) ||
                (r.Comment != null && r.Comment.Contains(search)));
        }

        var totalCount = await query.CountAsync();
        var pager = AdminPagination.Create(page, totalCount, pageSize);
        var reviews = await query
            .OrderByDescending(r => r.CreatedDate)
            .ThenByDescending(r => r.Id)
            .Skip(pager.Skip)
            .Take(pageSize)
            .ToListAsync();

        ViewBag.Search = search;
        ViewBag.CurrentPage = pager.Page;
        ViewBag.Page = pager.Page;
        ViewBag.TotalPages = pager.TotalPages;
        ViewBag.TotalCount = pager.TotalCount;

        return View(reviews);
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> ToggleApprove(int id)
    {
        var review = await _db.Reviews.FindAsync(id);
        if (review is null) return NotFound();

        var oldApproved = review.IsApproved;
        review.IsApproved = !review.IsApproved;
        _audit.AddLog("Update", "Review", review.Id.ToString(),
            new { IsApproved = oldApproved },
            new { IsApproved = review.IsApproved },
            CurrentUserId, CurrentUserName);
        await _db.SaveChangesAsync();
        TempData["Success"] = review.IsApproved ? "Đã duyệt đánh giá." : "Đã ẩn đánh giá.";
        return RedirectToAction(nameof(Index));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Delete(int id)
    {
        var review = await _db.Reviews.FindAsync(id);
        if (review is null) return NotFound();

        var oldSnap = new
        {
            review.ProductId,
            review.UserId,
            review.Rating,
            review.IsApproved,
            Comment = TruncateComment(review.Comment)
        };
        _db.Reviews.Remove(review);
        _audit.AddLog("Delete", "Review", review.Id.ToString(), oldSnap, null,
            CurrentUserId, CurrentUserName);
        await _db.SaveChangesAsync();
        TempData["Success"] = "Đã xóa đánh giá.";
        return RedirectToAction(nameof(Index));
    }
}

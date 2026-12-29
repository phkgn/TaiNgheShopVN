using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Web.Services;

namespace TaiNgheVN.Web.Areas.Admin.Controllers;

[Area("Admin")]
[Authorize(Roles = "Admin,Manager")]
public class CategoriesController : Controller
{
    private readonly AppDbContext _db;
    private readonly AuditLogger _audit;

    public CategoriesController(AppDbContext db, AuditLogger audit)
    {
        _db = db;
        _audit = audit;
    }

    private string? CurrentUserId => User?.FindFirst(ClaimTypes.NameIdentifier)?.Value;
    private string? CurrentUserName => User?.Identity?.Name;

    private static object Snapshot(Category c) => new
    {
        c.Name,
        c.Description,
        c.ImageUrl,
        c.SortOrder
    };

    public async Task<IActionResult> Index()
    {
        var categories = await _db.Categories
            .OrderBy(c => c.SortOrder)
            .Select(c => new { Category = c, ProductCount = c.Products.Count })
            .ToListAsync();
        ViewBag.ProductCounts = categories.ToDictionary(x => x.Category.Id, x => x.ProductCount);
        return View(categories.Select(c => c.Category).ToList());
    }

    public IActionResult Create() => View();

    private void ValidateCategory(Category category)
    {
        category.Name = (category.Name ?? string.Empty).Trim();
        category.Description = string.IsNullOrWhiteSpace(category.Description) ? null : category.Description.Trim();
        if (string.IsNullOrWhiteSpace(category.Name))
            AddModelErrorIfNone(nameof(Category.Name), "Tên danh mục là bắt buộc.");
        else if (category.Name.Length > Category.NameMaxLength)
            AddModelErrorIfNone(nameof(Category.Name), $"Tên danh mục tối đa {Category.NameMaxLength} ký tự.");
        if (category.Description is not null && category.Description.Length > Category.DescriptionMaxLength)
            AddModelErrorIfNone(nameof(Category.Description), $"Mô tả danh mục tối đa {Category.DescriptionMaxLength} ký tự.");
    }

    private void AddModelErrorIfNone(string key, string message)
    {
        if (ModelState.TryGetValue(key, out var entry) && entry.Errors.Count > 0) return;
        ModelState.AddModelError(key, message);
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Create(Category category)
    {
        ValidateCategory(category);
        if (!ModelState.IsValid) return View(category);
        var relational = _db.Database.IsRelational();
        await using var tx = relational ? await _db.Database.BeginTransactionAsync() : null;
        _db.Categories.Add(category);
        await _db.SaveChangesAsync();
        _audit.AddLog("Create", "Category", category.Id.ToString(), null,
            Snapshot(category), CurrentUserId, CurrentUserName);
        await _db.SaveChangesAsync();
        if (tx is not null) await tx.CommitAsync();
        TempData["Success"] = "Thêm danh mục thành công!";
        return RedirectToAction(nameof(Index));
    }

    public async Task<IActionResult> Edit(int id)
    {
        var category = await _db.Categories.FindAsync(id);
        if (category is null) return NotFound();
        return View(category);
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Edit(int id, Category category)
    {
        if (id != category.Id) return BadRequest();
        ValidateCategory(category);
        if (!ModelState.IsValid) return View(category);

        var existing = await _db.Categories.FindAsync(id);
        if (existing is null) return NotFound();

        await using var tx = _db.Database.IsRelational() ? await _db.Database.BeginTransactionAsync() : null;

        var oldSnap = Snapshot(existing);
        existing.Name = category.Name;
        existing.Description = category.Description;
        existing.SortOrder = category.SortOrder;

        _audit.AddLog("Update", "Category", existing.Id.ToString(), oldSnap,
            Snapshot(existing), CurrentUserId, CurrentUserName);

        var affectedProductIds = await _db.Products
            .Where(p => p.CategoryId == id)
            .Select(p => p.Id)
            .ToListAsync();
        foreach (var productId in affectedProductIds)
            _db.EnqueueProductSync(productId, VectorSyncAction.Upsert);

        await _db.SaveChangesAsync();
        if (tx is not null) await tx.CommitAsync();
        TempData["Success"] = "Cập nhật danh mục thành công!";
        return RedirectToAction(nameof(Index));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Delete(int id)
    {
        var category = await _db.Categories.Include(c => c.Products).FirstOrDefaultAsync(c => c.Id == id);
        if (category is null) return NotFound();

        if (category.Products.Any())
        {
            TempData["Error"] = "Không thể xóa danh mục có sản phẩm. Hãy chuyển sản phẩm sang danh mục khác trước.";
            return RedirectToAction(nameof(Index));
        }

        var oldSnap = Snapshot(category);
        _db.Categories.Remove(category);
        _audit.AddLog("Delete", "Category", category.Id.ToString(), oldSnap, null,
            CurrentUserId, CurrentUserName);
        await _db.SaveChangesAsync();
        TempData["Success"] = "Xóa danh mục thành công!";
        return RedirectToAction(nameof(Index));
    }
}

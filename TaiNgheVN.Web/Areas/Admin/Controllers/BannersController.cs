using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Core.Interfaces;
using TaiNgheVN.Core.Models;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Web.Services;

namespace TaiNgheVN.Web.Areas.Admin.Controllers;

[Area("Admin")]
[Authorize(Roles = "Admin")]
public class BannersController : Controller
{
    private readonly AppDbContext _db;
    private readonly IFileStorageService _fileStorage;
    private readonly IMemoryCache _cache;
    private readonly AuditLogger _audit;

    public BannersController(AppDbContext db, IFileStorageService fileStorage, IMemoryCache cache, AuditLogger audit)
    {
        _db = db;
        _fileStorage = fileStorage;
        _cache = cache;
        _audit = audit;
    }

    private string? CurrentUserId => User?.FindFirst(ClaimTypes.NameIdentifier)?.Value;
    private string? CurrentUserName => User?.Identity?.Name;

    private static object Snapshot(Banner b) => new
    {
        b.Title,
        b.Subtitle,
        b.LinkUrl,
        b.ImageUrl,
        b.IsActive,
        b.SortOrder,
        b.StartDate,
        b.EndDate
    };

    private void InvalidateHomeCache() => HomeCache.Invalidate(_cache);

    public async Task<IActionResult> Index()
    {
        var banners = await _db.Banners.OrderBy(b => b.SortOrder).ToListAsync();
        return View(banners);
    }

    public IActionResult Create() => View();

    private async Task<string?> TrySaveUploadAsync(IFormFile file)
    {
        var uploadErr = TaiNgheVN.Web.Services.UploadValidator.Validate(file);
        if (uploadErr is not null)
        {
            ModelState.AddModelError("", uploadErr);
            return null;
        }
        try
        {
            await using var stream = file.OpenReadStream();
            return await _fileStorage.SaveFileAsync(
                new FileUploadData { Content = stream, FileName = file.FileName, Length = file.Length },
                "banners");
        }
        catch (ArgumentException)
        {
            ModelState.AddModelError("", "Ảnh tải lên không hợp lệ. Vui lòng chọn file JPG, PNG, GIF hoặc WebP dưới 5MB.");
            return null;
        }
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Create(Banner banner, IFormFile? imageFile)
    {
        if (!ModelState.IsValid) return View(banner);

        if (imageFile is not null && imageFile.Length > 0)
        {
            var url = await TrySaveUploadAsync(imageFile);
            if (url is null) return View(banner);
            banner.ImageUrl = url;
        }

        var relational = _db.Database.IsRelational();
        await using var tx = relational ? await _db.Database.BeginTransactionAsync() : null;
        _db.Banners.Add(banner);
        await _db.SaveChangesAsync();
        _audit.AddLog("Create", "Banner", banner.Id.ToString(), null,
            Snapshot(banner), CurrentUserId, CurrentUserName);
        await _db.SaveChangesAsync();
        if (tx is not null) await tx.CommitAsync();
        InvalidateHomeCache();
        TempData["Success"] = "Thêm banner thành công!";
        return RedirectToAction(nameof(Index));
    }

    public async Task<IActionResult> Edit(int id)
    {
        var banner = await _db.Banners.FindAsync(id);
        if (banner is null) return NotFound();
        return View(banner);
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Edit(int id, Banner banner, IFormFile? imageFile)
    {
        if (id != banner.Id) return BadRequest();
        if (!ModelState.IsValid) return View(banner);

        var existing = await _db.Banners.FindAsync(id);
        if (existing is null) return NotFound();

        var oldSnap = Snapshot(existing);
        existing.Title = banner.Title;
        existing.Subtitle = banner.Subtitle;
        existing.LinkUrl = banner.LinkUrl;
        existing.IsActive = banner.IsActive;
        existing.SortOrder = banner.SortOrder;
        existing.StartDate = banner.StartDate;
        existing.EndDate = banner.EndDate;

        if (imageFile is not null && imageFile.Length > 0)
        {
            var newUrl = await TrySaveUploadAsync(imageFile);
            if (newUrl is null)
            {
                TempData["Error"] = string.Join(" ", ModelState.Values.SelectMany(v => v.Errors).Select(e => e.ErrorMessage));
                return RedirectToAction(nameof(Edit), new { id });
            }
            if (!string.IsNullOrEmpty(existing.ImageUrl))
                await _fileStorage.DeleteFileAsync(existing.ImageUrl);
            existing.ImageUrl = newUrl;
        }

        _audit.AddLog("Update", "Banner", existing.Id.ToString(), oldSnap,
            Snapshot(existing), CurrentUserId, CurrentUserName);
        await _db.SaveChangesAsync();
        InvalidateHomeCache();
        TempData["Success"] = "Cập nhật banner thành công!";
        return RedirectToAction(nameof(Index));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Delete(int id)
    {
        var banner = await _db.Banners.FindAsync(id);
        if (banner is null) return NotFound();

        var oldSnap = Snapshot(banner);
        if (!string.IsNullOrEmpty(banner.ImageUrl))
            await _fileStorage.DeleteFileAsync(banner.ImageUrl);

        _db.Banners.Remove(banner);
        _audit.AddLog("Delete", "Banner", banner.Id.ToString(), oldSnap, null,
            CurrentUserId, CurrentUserName);
        await _db.SaveChangesAsync();
        InvalidateHomeCache();
        TempData["Success"] = "Xóa banner thành công!";
        return RedirectToAction(nameof(Index));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> ToggleActive(int id)
    {
        var banner = await _db.Banners.FindAsync(id);
        if (banner is null) return NotFound();

        var oldActive = banner.IsActive;
        banner.IsActive = !banner.IsActive;
        _audit.AddLog("Update", "Banner", banner.Id.ToString(),
            new { banner.Title, IsActive = oldActive },
            new { banner.Title, IsActive = banner.IsActive },
            CurrentUserId, CurrentUserName);
        await _db.SaveChangesAsync();
        InvalidateHomeCache();
        return RedirectToAction(nameof(Index));
    }
}

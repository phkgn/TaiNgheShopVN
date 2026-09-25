using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Core.Interfaces;
using TaiNgheVN.Core.Models;
using TaiNgheVN.Infrastructure.Data;

namespace TaiNgheVN.Web.Areas.Admin.Controllers;

[Area("Admin")]
[Authorize(Roles = "Admin")]
public class BannersController : Controller
{
    private readonly AppDbContext _db;
    private readonly IFileStorageService _fileStorage;

    public BannersController(AppDbContext db, IFileStorageService fileStorage)
    {
        _db = db;
        _fileStorage = fileStorage;
    }

    public async Task<IActionResult> Index()
    {
        var banners = await _db.Banners.OrderBy(b => b.SortOrder).ToListAsync();
        return View(banners);
    }

    public IActionResult Create() => View();

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Create(Banner banner, IFormFile? imageFile)
    {
        if (!ModelState.IsValid) return View(banner);

        if (imageFile is not null && imageFile.Length > 0)
        {
            await using var stream = imageFile.OpenReadStream();
            banner.ImageUrl = await _fileStorage.SaveFileAsync(
                new FileUploadData { Content = stream, FileName = imageFile.FileName, Length = imageFile.Length },
                "banners");
        }

        _db.Banners.Add(banner);
        await _db.SaveChangesAsync();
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

        existing.Title = banner.Title;
        existing.Subtitle = banner.Subtitle;
        existing.LinkUrl = banner.LinkUrl;
        existing.IsActive = banner.IsActive;
        existing.SortOrder = banner.SortOrder;
        existing.StartDate = banner.StartDate;
        existing.EndDate = banner.EndDate;

        if (imageFile is not null && imageFile.Length > 0)
        {
            if (!string.IsNullOrEmpty(existing.ImageUrl))
                await _fileStorage.DeleteFileAsync(existing.ImageUrl);

            await using var stream = imageFile.OpenReadStream();
            existing.ImageUrl = await _fileStorage.SaveFileAsync(
                new FileUploadData { Content = stream, FileName = imageFile.FileName, Length = imageFile.Length },
                "banners");
        }

        await _db.SaveChangesAsync();
        TempData["Success"] = "Cập nhật banner thành công!";
        return RedirectToAction(nameof(Index));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Delete(int id)
    {
        var banner = await _db.Banners.FindAsync(id);
        if (banner is null) return NotFound();

        if (!string.IsNullOrEmpty(banner.ImageUrl))
            await _fileStorage.DeleteFileAsync(banner.ImageUrl);

        _db.Banners.Remove(banner);
        await _db.SaveChangesAsync();
        TempData["Success"] = "Xóa banner thành công!";
        return RedirectToAction(nameof(Index));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> ToggleActive(int id)
    {
        var banner = await _db.Banners.FindAsync(id);
        if (banner is null) return NotFound();

        banner.IsActive = !banner.IsActive;
        await _db.SaveChangesAsync();
        return RedirectToAction(nameof(Index));
    }
}

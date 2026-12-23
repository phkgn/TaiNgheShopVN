using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using TaiNgheVN.Core;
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
    private readonly ILogger<BannersController>? _logger;

    public BannersController(
        AppDbContext db,
        IFileStorageService fileStorage,
        IMemoryCache cache,
        AuditLogger audit,
        ILogger<BannersController>? logger = null)
    {
        _db = db;
        _fileStorage = fileStorage;
        _cache = cache;
        _audit = audit;
        _logger = logger;
    }

    private string? CurrentUserId => User?.FindFirst(ClaimTypes.NameIdentifier)?.Value;
    private string? CurrentUserName => User?.Identity?.Name;

    private static DateTime? NormalizeUtc(DateTime? value)
        => value.HasValue ? DateTime.SpecifyKind(value.Value, DateTimeKind.Utc) : null;

    private static object Snapshot(Banner b) => new
    {
        b.Title,
        b.Subtitle,
        b.LinkUrl,
        b.ImageUrl,
        b.IsActive,
        b.SortOrder,
        StartDate = NormalizeUtc(b.StartDate),
        EndDate = NormalizeUtc(b.EndDate)
    };

    private void InvalidateHomeCache() => HomeCache.Invalidate(_cache);

    /// <summary>
    /// Ngày bắt đầu/kết thúc banner là date-only theo ngày nghiệp vụ Việt Nam (UTC+7):
    /// StartDate = 00:00 VN ngày bắt đầu; EndDate = hết ngày 23:59:59.999 VN (inclusive).
    /// Giá trị đã có Kind Utc/Local được giữ nghĩa UTC instant (Local đổi sang UTC).
    /// </summary>
    private void NormalizeAndValidateSchedule(Banner banner)
    {
        try
        {
            banner.StartDate = banner.StartDate.StoreDateInputToStartUtc();
            banner.EndDate = banner.EndDate.StoreDateInputToEndUtc();
        }
        catch (ArgumentException)
        {
            AddModelErrorOnce(nameof(Banner.StartDate), "Lịch hiển thị banner không hợp lệ.");
            return;
        }

        if (banner.StartDate.HasValue && banner.EndDate.HasValue
            && banner.StartDate.Value > banner.EndDate.Value)
        {
            AddModelErrorOnce(nameof(Banner.EndDate),
                "Ngày kết thúc phải lớn hơn hoặc bằng ngày bắt đầu.");
        }
    }

    private void ValidateBanner(Banner banner)
    {
        banner.Title = (banner.Title ?? string.Empty).Trim();
        banner.Subtitle = string.IsNullOrWhiteSpace(banner.Subtitle) ? null : banner.Subtitle.Trim();
        banner.LinkUrl = string.IsNullOrWhiteSpace(banner.LinkUrl) ? null : banner.LinkUrl.Trim();
        if (string.IsNullOrWhiteSpace(banner.Title))
            AddModelErrorOnce(nameof(Banner.Title), "Tiêu đề banner là bắt buộc.");
        else if (banner.Title.Length > Banner.TitleMaxLength)
            AddModelErrorOnce(nameof(Banner.Title), $"Tiêu đề banner tối đa {Banner.TitleMaxLength} ký tự.");
        if (banner.Subtitle is not null && banner.Subtitle.Length > Banner.SubtitleMaxLength)
            AddModelErrorOnce(nameof(Banner.Subtitle), $"Phụ đề tối đa {Banner.SubtitleMaxLength} ký tự.");
        if (banner.LinkUrl is not null && banner.LinkUrl.Length > Banner.LinkUrlMaxLength)
            AddModelErrorOnce(nameof(Banner.LinkUrl), $"Liên kết banner tối đa {Banner.LinkUrlMaxLength} ký tự.");
    }

    private void AddModelErrorOnce(string key, string message)
    {
        if (ModelState.TryGetValue(key, out var entry)
            && entry.Errors.Any(e => e.ErrorMessage == message))
            return;
        ModelState.AddModelError(key, message);
    }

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

    /// <summary>
    /// Xóa file trên đĩa theo kiểu best-effort sau khi DB đã commit (hoặc để dọn file mới
    /// khi DB rollback). Lỗi xóa file chỉ được log, không được che lỗi DB gốc.
    /// </summary>
    private async Task DeleteFilesBestEffortAsync(IEnumerable<string?> fileUrls)
    {
        foreach (var url in fileUrls
            .Where(u => !string.IsNullOrWhiteSpace(u))
            .Select(u => u!)
            .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                await _fileStorage.DeleteFileAsync(url);
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Không thể xóa file upload banner {FileUrl}.", url);
            }
        }
    }

    private async Task RollbackQuietlyAsync(IDbContextTransaction? transaction)
    {
        if (transaction is null) return;
        try
        {
            await transaction.RollbackAsync();
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Không thể rollback transaction khi dọn file upload banner.");
        }
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Create(Banner banner, IFormFile? imageFile)
    {
        ValidateBanner(banner);
        NormalizeAndValidateSchedule(banner);
        if (!ModelState.IsValid) return View(banner);

        string? newlySavedUrl = null;
        var relational = _db.Database.IsRelational();
        await using var tx = relational ? await _db.Database.BeginTransactionAsync() : null;
        try
        {
            if (imageFile is not null && imageFile.Length > 0)
            {
                var url = await TrySaveUploadAsync(imageFile);
                if (url is null)
                {
                    await RollbackQuietlyAsync(tx);
                    return View(banner);
                }
                newlySavedUrl = url;
                banner.ImageUrl = url;
            }

            _db.Banners.Add(banner);
            await _db.SaveChangesAsync();
            _audit.AddLog("Create", "Banner", banner.Id.ToString(), null,
                Snapshot(banner), CurrentUserId, CurrentUserName);
            await _db.SaveChangesAsync();
            if (tx is not null) await tx.CommitAsync();
        }
        catch
        {
            await RollbackQuietlyAsync(tx);
            if (newlySavedUrl is not null)
                await DeleteFilesBestEffortAsync(new[] { newlySavedUrl });
            throw;
        }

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
        ValidateBanner(banner);
        NormalizeAndValidateSchedule(banner);
        if (!ModelState.IsValid) return View(banner);

        var existing = await _db.Banners.FindAsync(id);
        if (existing is null) return NotFound();

        var oldSnap = Snapshot(existing);
        var oldImageUrl = existing.ImageUrl;
        var newlySavedUrl = (string?)null;
        var filesToDeleteAfterCommit = new List<string>();
        var relational = _db.Database.IsRelational();
        await using var tx = relational ? await _db.Database.BeginTransactionAsync() : null;
        try
        {
            if (imageFile is not null && imageFile.Length > 0)
            {
                var newUrl = await TrySaveUploadAsync(imageFile);
                if (newUrl is null)
                {
                    await RollbackQuietlyAsync(tx);
                    TempData["Error"] = string.Join(" ", ModelState.Values.SelectMany(v => v.Errors).Select(e => e.ErrorMessage));
                    return RedirectToAction(nameof(Edit), new { id });
                }
                newlySavedUrl = newUrl;
                if (!string.IsNullOrEmpty(oldImageUrl)
                    && !string.Equals(oldImageUrl, newUrl, StringComparison.OrdinalIgnoreCase))
                    filesToDeleteAfterCommit.Add(oldImageUrl);
                existing.ImageUrl = newUrl;
            }

            existing.Title = banner.Title;
            existing.Subtitle = banner.Subtitle;
            existing.LinkUrl = banner.LinkUrl;
            existing.IsActive = banner.IsActive;
            existing.SortOrder = banner.SortOrder;
            existing.StartDate = banner.StartDate;
            existing.EndDate = banner.EndDate;

            _audit.AddLog("Update", "Banner", existing.Id.ToString(), oldSnap,
                Snapshot(existing), CurrentUserId, CurrentUserName);
            await _db.SaveChangesAsync();
            if (tx is not null) await tx.CommitAsync();
        }
        catch
        {
            await RollbackQuietlyAsync(tx);
            if (newlySavedUrl is not null)
                await DeleteFilesBestEffortAsync(new[] { newlySavedUrl });
            throw;
        }

        await DeleteFilesBestEffortAsync(filesToDeleteAfterCommit);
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
        var imageUrl = banner.ImageUrl;

        _db.Banners.Remove(banner);
        _audit.AddLog("Delete", "Banner", banner.Id.ToString(), oldSnap, null,
            CurrentUserId, CurrentUserName);
        await _db.SaveChangesAsync();

        // Chỉ xóa file sau khi row đã commit; lỗi dọn file là best-effort, không chặn thao tác.
        if (!string.IsNullOrEmpty(imageUrl))
            await DeleteFilesBestEffortAsync(new[] { imageUrl });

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

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Infrastructure.Data;

namespace TaiNgheVN.Web.Controllers;

[Authorize]
public class WishlistController : Controller
{
    private readonly AppDbContext _db;
    private readonly UserManager<AppUser> _userManager;

    public WishlistController(AppDbContext db, UserManager<AppUser> userManager)
    {
        _db = db;
        _userManager = userManager;
    }

    // GET: Wishlist
    public async Task<IActionResult> Index()
    {
        var userId = _userManager.GetUserId(User);
        var items = await _db.WishlistItems
            .Where(w => w.UserId == userId)
            .Include(w => w.Product)
                .ThenInclude(p => p.Variants)
            .Include(w => w.Product)
                .ThenInclude(p => p.Category)
            // _ProductCard hiển thị rating từ review đã duyệt, đồng bộ với catalog/related.
            .Include(w => w.Product)
                .ThenInclude(p => p.Reviews.Where(r => r.IsApproved))
            .OrderByDescending(w => w.AddedDate)
            .ToListAsync();

        return View(items);
    }

    // POST: Wishlist/Toggle
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Toggle(int productId, string? returnUrl)
    {
        var userId = _userManager.GetUserId(User);
        if (userId is null) return Unauthorized();

        var product = await _db.Products.FindAsync(productId);
        if (product is null) return NotFound();

        var added = await ToggleWishlistItemAsync(userId, productId);
        TempData["Success"] = added
            ? $"Đã thêm \"{product.Name}\" vào danh sách yêu thích."
            : $"Đã xóa \"{product.Name}\" khỏi danh sách yêu thích.";

        if (!string.IsNullOrEmpty(returnUrl) && Url.IsLocalUrl(returnUrl))
            return Redirect(returnUrl);

        return RedirectToAction(nameof(Index));
    }

    // POST: Wishlist/ToggleJson (AJAX, no reload)
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> ToggleJson(int productId)
    {
        var userId = _userManager.GetUserId(User);
        if (userId is null) return Json(new { success = false, message = "Vui lòng đăng nhập." });
        var product = await _db.Products.FindAsync(productId);
        if (product is null) return Json(new { success = false, message = "Sản phẩm không tồn tại." });
        var added = await ToggleWishlistItemAsync(userId, productId);
        return Json(new { success = true, added, message = added ? "Đã thêm vào yêu thích." : "Đã xóa khỏi yêu thích." });
    }

    // POST: Wishlist/RemoveMovedJson — xóa các sản phẩm vừa được chuyển vào giỏ khỏi wishlist
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> RemoveMovedJson([FromForm] List<int>? productIds)
    {
        var userId = _userManager.GetUserId(User);
        if (userId is null) return Json(new { success = false, message = "Vui lòng đăng nhập." });

        var ids = (productIds ?? new List<int>()).Where(id => id > 0).Distinct().ToList();
        if (ids.Count == 0) return Json(new { success = true, removed = 0 });

        var items = await _db.WishlistItems
            .Where(w => w.UserId == userId && ids.Contains(w.ProductId))
            .ToListAsync();
        if (items.Count == 0) return Json(new { success = true, removed = 0 });

        _db.WishlistItems.RemoveRange(items);
        try
        {
            await _db.SaveChangesAsync();
        }
        catch (DbUpdateConcurrencyException)
        {
            _db.ChangeTracker.Clear();
        }
        return Json(new { success = true, removed = items.Count });
    }

    // POST: Wishlist/Remove
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Remove(int productId)
    {
        var userId = _userManager.GetUserId(User);
        var item = await _db.WishlistItems
            .FirstOrDefaultAsync(w => w.UserId == userId && w.ProductId == productId);

        if (item is not null)
        {
            _db.WishlistItems.Remove(item);
            try
            {
                await _db.SaveChangesAsync();
            }
            catch (DbUpdateConcurrencyException)
            {
                // Request đồng thời đã xóa cùng dòng — xóa idempotent, không trả 500.
                _db.ChangeTracker.Clear();
            }
            TempData["Success"] = "Đã xóa khỏi danh sách yêu thích.";
        }

        return RedirectToAction(nameof(Index));
    }

    /// <summary>
    /// Toggle (UserId, ProductId) an toàn với race: unique index có thể ném
    /// DbUpdateException khi request khác chèn trước, hoặc delete đồng thời ném
    /// DbUpdateConcurrencyException. Khi đó đọc lại trạng thái đã bền vững để
    /// hội tụ idempotent (không trả 500); lỗi DB khác vẫn được ném nguyên.
    /// </summary>
    private async Task<bool> ToggleWishlistItemAsync(string userId, int productId)
    {
        var existing = await _db.WishlistItems
            .FirstOrDefaultAsync(w => w.UserId == userId && w.ProductId == productId);

        if (existing is not null)
        {
            _db.WishlistItems.Remove(existing);
            try
            {
                await _db.SaveChangesAsync();
                return false;
            }
            catch (DbUpdateConcurrencyException)
            {
                _db.ChangeTracker.Clear();
                return await _db.WishlistItems.AsNoTracking()
                    .AnyAsync(w => w.UserId == userId && w.ProductId == productId);
            }
        }

        _db.WishlistItems.Add(new WishlistItem
        {
            UserId = userId,
            ProductId = productId,
            AddedDate = DateTime.UtcNow
        });
        try
        {
            await _db.SaveChangesAsync();
            return true;
        }
        catch (DbUpdateException ex) when (IsWishlistUniqueViolation(ex))
        {
            _db.ChangeTracker.Clear();
            return await _db.WishlistItems.AsNoTracking()
                .AnyAsync(w => w.UserId == userId && w.ProductId == productId);
        }
    }

    private static bool IsWishlistUniqueViolation(DbUpdateException ex)
    {
        for (Exception? current = ex; current is not null; current = current.InnerException)
        {
            if (current is SqliteException sqlite
                && sqlite.SqliteErrorCode == 19 // SQLITE_CONSTRAINT
                && sqlite.Message.Contains("UNIQUE constraint failed", StringComparison.OrdinalIgnoreCase)
                && sqlite.Message.Contains("WishlistItems", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            // SQL Server: 2601 (unique index) / 2627 (unique key constraint). The table only
            // has one composite unique index besides its PK, so matching the table name is exact.
            if (current is SqlException sqlServer
                && (sqlServer.Number == 2601 || sqlServer.Number == 2627)
                && sqlServer.Message.Contains("WishlistItems", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }
}

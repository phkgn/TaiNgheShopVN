using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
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

        var existing = await _db.WishlistItems
            .FirstOrDefaultAsync(w => w.UserId == userId && w.ProductId == productId);

        if (existing is not null)
        {
            _db.WishlistItems.Remove(existing);
            TempData["Success"] = $"Đã xóa \"{product.Name}\" khỏi danh sách yêu thích.";
        }
        else
        {
            _db.WishlistItems.Add(new WishlistItem
            {
                UserId = userId,
                ProductId = productId,
                AddedDate = DateTime.UtcNow
            });
            TempData["Success"] = $"Đã thêm \"{product.Name}\" vào danh sách yêu thích.";
        }

        await _db.SaveChangesAsync();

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
        var existing = await _db.WishlistItems.FirstOrDefaultAsync(w => w.UserId == userId && w.ProductId == productId);
        bool added;
        if (existing is not null) { _db.WishlistItems.Remove(existing); added = false; }
        else { _db.WishlistItems.Add(new WishlistItem { UserId = userId, ProductId = productId, AddedDate = DateTime.UtcNow }); added = true; }
        await _db.SaveChangesAsync();
        return Json(new { success = true, added, message = added ? "Đã thêm vào yêu thích." : "Đã xóa khỏi yêu thích." });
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
            await _db.SaveChangesAsync();
            TempData["Success"] = "Đã xóa khỏi danh sách yêu thích.";
        }

        return RedirectToAction(nameof(Index));
    }
}

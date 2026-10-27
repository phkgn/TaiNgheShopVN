using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Infrastructure.Data;

namespace TaiNgheVN.Web.Areas.Admin.Controllers;

[Area("Admin")]
[Authorize(Roles = "Admin,Manager")]
public class CouponsController : Controller
{
    private readonly AppDbContext _db;
    public CouponsController(AppDbContext db) => _db = db;

    public async Task<IActionResult> Index(string? q)
    {
        var query = _db.Coupons.AsQueryable();
        if (!string.IsNullOrWhiteSpace(q))
            query = query.Where(c => c.Code.Contains(q));
        var list = await query.OrderByDescending(c => c.Id).ToListAsync();
        ViewBag.Query = q;
        return View(list);
    }

    public IActionResult Create() => View(new Coupon { IsActive = true });

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Create(Coupon coupon)
    {
        coupon.Code = coupon.Code?.Trim().ToUpper() ?? "";
        if (string.IsNullOrWhiteSpace(coupon.Code)) ModelState.AddModelError(nameof(coupon.Code), "Mã là bắt buộc.");
        if (coupon.DiscountPercent < 1 || coupon.DiscountPercent > 100) ModelState.AddModelError(nameof(coupon.DiscountPercent), "Giảm 1-100%.");
        if (await _db.Coupons.AnyAsync(c => c.Code == coupon.Code)) ModelState.AddModelError(nameof(coupon.Code), "Mã đã tồn tại.");
        if (!ModelState.IsValid) return View(coupon);
        _db.Coupons.Add(coupon);
        await _db.SaveChangesAsync();
        TempData["Success"] = $"Tạo mã {coupon.Code} thành công!";
        return RedirectToAction(nameof(Index));
    }

    public async Task<IActionResult> Edit(int id)
    {
        var c = await _db.Coupons.FindAsync(id);
        if (c is null) return NotFound();
        return View(c);
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Edit(int id, Coupon coupon)
    {
        if (id != coupon.Id) return BadRequest();
        var existing = await _db.Coupons.FindAsync(id);
        if (existing is null) return NotFound();
        existing.DiscountPercent = Math.Clamp(coupon.DiscountPercent, 1, 100);
        existing.MinOrderAmount = Math.Max(0, coupon.MinOrderAmount);
        existing.MaxUsage = Math.Max(0, coupon.MaxUsage);
        existing.ExpiryDate = coupon.ExpiryDate;
        existing.IsActive = coupon.IsActive;
        await _db.SaveChangesAsync();
        TempData["Success"] = "Cập nhật mã thành công!";
        return RedirectToAction(nameof(Index));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Toggle(int id)
    {
        var c = await _db.Coupons.FindAsync(id);
        if (c is null) return NotFound();
        c.IsActive = !c.IsActive;
        await _db.SaveChangesAsync();
        return RedirectToAction(nameof(Index));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Delete(int id)
    {
        var c = await _db.Coupons.FindAsync(id);
        if (c is null) return NotFound();
        if (c.TimesUsed > 0)
        {
            TempData["Error"] = "Mã đã được dùng, chỉ nên tắt thay vì xóa.";
            return RedirectToAction(nameof(Index));
        }
        _db.Coupons.Remove(c);
        await _db.SaveChangesAsync();
        TempData["Success"] = "Xóa mã thành công!";
        return RedirectToAction(nameof(Index));
    }

    // GET: Admin/Coupons/ExportCsv — xuất coupon + usage
    [HttpGet]
    public async Task<IActionResult> ExportCsv()
    {
        var list = await _db.Coupons.OrderBy(c => c.Id).ToListAsync();
        var csv = "Code,DiscountPercent,MinOrder,MaxUsage,TimesUsed,Expiry,IsActive\n"
            + string.Join("\n", list.Select(c => $"{c.Code},{c.DiscountPercent},{c.MinOrderAmount},{c.MaxUsage},{c.TimesUsed},{c.ExpiryDate:yyyy-MM-dd},{c.IsActive}"));
        return File(System.Text.Encoding.UTF8.GetBytes(csv), "text/csv", "coupons.csv");
    }
}

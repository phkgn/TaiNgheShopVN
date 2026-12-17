using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Web.Services;

namespace TaiNgheVN.Web.Controllers;

[Authorize]
public class AddressesController : Controller
{
    private readonly AppDbContext _db;
    private readonly UserManager<AppUser> _userManager;
    private readonly VnLocationsService _locations;

    public AddressesController(AppDbContext db, UserManager<AppUser> userManager, VnLocationsService locations)
    {
        _db = db; _userManager = userManager; _locations = locations;
    }

    public async Task<IActionResult> Index()
    {
        var user = await _userManager.GetUserAsync(User);
        if (user is null) return RedirectToAction("Login", "Account");
        var list = await _db.UserAddresses.Where(a => a.UserId == user.Id).OrderByDescending(a => a.IsDefault).ThenByDescending(a => a.Id).ToListAsync();
        return View(list);
    }

    public IActionResult Create() => View(new UserAddress());

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Create(UserAddress addr)
    {
        var user = await _userManager.GetUserAsync(User);
        if (user is null) return RedirectToAction("Login", "Account");
        ModelState.Remove(nameof(addr.UserId));
        ModelState.Remove(nameof(addr.User));
        ModelState.Remove(nameof(addr.Id));
        ModelState.Remove(nameof(addr.CreatedAt));
        if (!ModelState.IsValid) return View(addr);
        // Không cho client chọn PK/CreatedAt (tránh mass assignment gây trùng PK 500)
        addr.Id = 0;
        addr.CreatedAt = DateTime.UtcNow;
        addr.UserId = user.Id;
        addr.Province = _locations.CanonicalizeProvince(addr.Province);
        addr.District = string.IsNullOrWhiteSpace(addr.District) ? null : addr.District.Trim();
        addr.Ward = string.IsNullOrWhiteSpace(addr.Ward) ? null : addr.Ward.Trim();
        addr.Detail = addr.Detail.Trim();
        var hasAny = await _db.UserAddresses.AnyAsync(a => a.UserId == user.Id);
        if (!hasAny) addr.IsDefault = true;
        if (addr.IsDefault)
        {
            var others = await _db.UserAddresses.Where(a => a.UserId == user.Id && a.IsDefault).ToListAsync();
            foreach (var o in others) o.IsDefault = false;
        }
        _db.UserAddresses.Add(addr);
        await _db.SaveChangesAsync();
        TempData["Success"] = "Đã thêm địa chỉ!";
        return RedirectToAction(nameof(Index));
    }

    public async Task<IActionResult> Edit(int id)
    {
        var user = await _userManager.GetUserAsync(User);
        var addr = await _db.UserAddresses.FirstOrDefaultAsync(a => a.Id == id && a.UserId == user!.Id);
        if (addr is null) return NotFound();
        return View(addr);
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Edit(int id, UserAddress addr)
    {
        var user = await _userManager.GetUserAsync(User);
        var existing = await _db.UserAddresses.FirstOrDefaultAsync(a => a.Id == id && a.UserId == user!.Id);
        if (existing is null) return NotFound();
        ModelState.Remove(nameof(addr.UserId)); ModelState.Remove(nameof(addr.User));
        ModelState.Remove(nameof(addr.Id)); ModelState.Remove(nameof(addr.CreatedAt));
        if (!ModelState.IsValid) return View(addr);
        existing.ReceiverName = addr.ReceiverName; existing.Phone = addr.Phone;
        existing.Province = _locations.CanonicalizeProvince(addr.Province);
        existing.District = string.IsNullOrWhiteSpace(addr.District) ? null : addr.District.Trim();
        existing.Ward = string.IsNullOrWhiteSpace(addr.Ward) ? null : addr.Ward.Trim();
        existing.Detail = addr.Detail.Trim();
        if (addr.IsDefault && !existing.IsDefault)
        {
            var others = await _db.UserAddresses.Where(a => a.UserId == user!.Id && a.IsDefault).ToListAsync();
            foreach (var o in others) o.IsDefault = false;
            existing.IsDefault = true;
        }
        await _db.SaveChangesAsync();
        TempData["Success"] = "Đã cập nhật địa chỉ!";
        return RedirectToAction(nameof(Index));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> SetDefault(int id)
    {
        var user = await _userManager.GetUserAsync(User);
        var addr = await _db.UserAddresses.FirstOrDefaultAsync(a => a.Id == id && a.UserId == user!.Id);
        if (addr is null) return NotFound();
        var all = await _db.UserAddresses.Where(a => a.UserId == user!.Id).ToListAsync();
        foreach (var a in all) a.IsDefault = a.Id == id;
        await _db.SaveChangesAsync();
        TempData["Success"] = "Đã đặt địa chỉ mặc định!";
        return RedirectToAction(nameof(Index));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Delete(int id)
    {
        var user = await _userManager.GetUserAsync(User);
        var addr = await _db.UserAddresses.FirstOrDefaultAsync(a => a.Id == id && a.UserId == user!.Id);
        if (addr is null) return NotFound();
        bool wasDefault = addr.IsDefault;
        _db.UserAddresses.Remove(addr);
        await _db.SaveChangesAsync();
        if (wasDefault)
        {
            var first = await _db.UserAddresses.Where(a => a.UserId == user!.Id).FirstOrDefaultAsync();
            if (first is not null) { first.IsDefault = true; await _db.SaveChangesAsync(); }
        }
        TempData["Success"] = "Đã xóa địa chỉ!";
        return RedirectToAction(nameof(Index));
    }
}

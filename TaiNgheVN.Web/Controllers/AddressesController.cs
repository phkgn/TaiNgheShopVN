using System.Data;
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
        ValidateAddressLengths(addr);
        if (!ModelState.IsValid) return View(addr);
        // Không cho client chọn PK/CreatedAt (tránh mass assignment gây trùng PK 500)
        addr.Id = 0;
        addr.CreatedAt = DateTime.UtcNow;
        addr.UserId = user.Id;
        addr.ReceiverName = addr.ReceiverName.Trim();
        addr.Phone = addr.Phone.Trim();
        addr.Province = _locations.CanonicalizeProvince(addr.Province);
        addr.District = string.IsNullOrWhiteSpace(addr.District) ? null : addr.District.Trim();
        addr.Ward = string.IsNullOrWhiteSpace(addr.Ward) ? null : addr.Ward.Trim();
        addr.Detail = addr.Detail.Trim();

        // ISSUE-DB-015: serialize the read-check-write on UserAddresses and clear the old default
        // before inserting the new one, so the filtered unique index never sees a transient duplicate.
        await using var tx = await _db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
        var hasAny = await _db.UserAddresses.AnyAsync(a => a.UserId == user.Id);
        if (!hasAny) addr.IsDefault = true;
        if (addr.IsDefault)
        {
            await _db.UserAddresses
                .Where(a => a.UserId == user.Id && a.IsDefault)
                .ExecuteUpdateAsync(s => s.SetProperty(a => a.IsDefault, false));
        }
        _db.UserAddresses.Add(addr);
        await _db.SaveChangesAsync();
        await tx.CommitAsync();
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
        if (user is null) return RedirectToAction("Login", "Account");
        await using var tx = await _db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
        var existing = await _db.UserAddresses.FirstOrDefaultAsync(a => a.Id == id && a.UserId == user.Id);
        if (existing is null) return NotFound();
        ModelState.Remove(nameof(addr.UserId)); ModelState.Remove(nameof(addr.User));
        ModelState.Remove(nameof(addr.Id)); ModelState.Remove(nameof(addr.CreatedAt));
        ValidateAddressLengths(addr);
        if (!ModelState.IsValid)
        {
            addr.Id = id;
            return View(addr);
        }

        int? replacementDefaultId = null;
        if (!addr.IsDefault && existing.IsDefault)
        {
            // Unchecking "default" on the current default: move default to another address
            // deterministically, or block clearly when this is the only address.
            replacementDefaultId = await _db.UserAddresses
                .Where(a => a.UserId == user.Id && a.Id != existing.Id)
                .OrderBy(a => a.Id)
                .Select(a => (int?)a.Id)
                .FirstOrDefaultAsync();
            if (replacementDefaultId is null)
            {
                addr.Id = id;
                // Reflect the persisted default in the re-rendered checkbox alongside the visible error.
                addr.IsDefault = true;
                ModelState.AddModelError(nameof(addr.IsDefault),
                    "Không thể bỏ địa chỉ mặc định khi đây là địa chỉ duy nhất.");
                return View(addr);
            }
            existing.IsDefault = false;
        }
        else if (addr.IsDefault && !existing.IsDefault)
        {
            // Clear the current default before promoting this row (no transient 2-default state).
            await _db.UserAddresses
                .Where(a => a.UserId == user.Id && a.IsDefault)
                .ExecuteUpdateAsync(s => s.SetProperty(a => a.IsDefault, false));
            existing.IsDefault = true;
        }

        existing.ReceiverName = addr.ReceiverName.Trim(); existing.Phone = addr.Phone.Trim();
        existing.Province = _locations.CanonicalizeProvince(addr.Province);
        existing.District = string.IsNullOrWhiteSpace(addr.District) ? null : addr.District.Trim();
        existing.Ward = string.IsNullOrWhiteSpace(addr.Ward) ? null : addr.Ward.Trim();
        existing.Detail = addr.Detail.Trim();

        await _db.SaveChangesAsync();
        if (replacementDefaultId.HasValue)
        {
            await _db.UserAddresses
                .Where(a => a.Id == replacementDefaultId.Value && a.UserId == user.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(a => a.IsDefault, true));
        }
        await tx.CommitAsync();
        TempData["Success"] = "Đã cập nhật địa chỉ!";
        return RedirectToAction(nameof(Index));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> SetDefault(int id)
    {
        var user = await _userManager.GetUserAsync(User);
        if (user is null) return RedirectToAction("Login", "Account");
        await using var tx = await _db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
        var addr = await _db.UserAddresses.AsNoTracking()
            .FirstOrDefaultAsync(a => a.Id == id && a.UserId == user.Id);
        if (addr is null) return NotFound();
        await _db.UserAddresses
            .Where(a => a.UserId == user.Id && a.IsDefault)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.IsDefault, false));
        await _db.UserAddresses
            .Where(a => a.Id == id && a.UserId == user.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.IsDefault, true));
        await tx.CommitAsync();
        TempData["Success"] = "Đã đặt địa chỉ mặc định!";
        return RedirectToAction(nameof(Index));
    }

    [HttpPost, ValidateAntiForgeryToken]
    // ISSUE-DB-016: chặn độ dài vượt contract UserAddress ngay cả khi action được gọi
    // trực tiếp không qua MVC model validation (SQLite không ép HasMaxLength/StringLength).
    private void ValidateAddressLengths(UserAddress addr)
    {
        AddAddressErrorIfNone(addr, nameof(UserAddress.ReceiverName),
            (addr.ReceiverName ?? string.Empty).Trim().Length, UserAddress.ReceiverNameMaxLength);
        AddAddressErrorIfNone(addr, nameof(UserAddress.Phone),
            (addr.Phone ?? string.Empty).Trim().Length, UserAddress.PhoneMaxLength);
        AddAddressErrorIfNone(addr, nameof(UserAddress.Province),
            addr.Province?.Trim().Length ?? 0, UserAddress.AddressPartMaxLength);
        AddAddressErrorIfNone(addr, nameof(UserAddress.District),
            addr.District?.Trim().Length ?? 0, UserAddress.AddressPartMaxLength);
        AddAddressErrorIfNone(addr, nameof(UserAddress.Ward),
            addr.Ward?.Trim().Length ?? 0, UserAddress.AddressPartMaxLength);
        AddAddressErrorIfNone(addr, nameof(UserAddress.Detail),
            (addr.Detail ?? string.Empty).Trim().Length, UserAddress.DetailMaxLength);
    }

    private void AddAddressErrorIfNone(UserAddress addr, string key, int length, int maxLength)
    {
        if (length <= maxLength) return;
        if (ModelState.TryGetValue(key, out var entry) && entry.Errors.Count > 0) return;
        ModelState.AddModelError(key, $"Trường {key} tối đa {maxLength} ký tự.");
    }

    public async Task<IActionResult> Delete(int id)
    {
        var user = await _userManager.GetUserAsync(User);
        if (user is null) return RedirectToAction("Login", "Account");
        await using var tx = await _db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
        var addr = await _db.UserAddresses.AsNoTracking()
            .FirstOrDefaultAsync(a => a.Id == id && a.UserId == user.Id);
        if (addr is null) return NotFound();
        var deleted = await _db.UserAddresses
            .Where(a => a.Id == id && a.UserId == user.Id)
            .ExecuteDeleteAsync();
        if (deleted == 0) return NotFound();
        if (addr.IsDefault)
        {
            var replacementId = await _db.UserAddresses
                .Where(a => a.UserId == user.Id)
                .OrderBy(a => a.Id)
                .Select(a => (int?)a.Id)
                .FirstOrDefaultAsync();
            if (replacementId.HasValue)
            {
                await _db.UserAddresses
                    .Where(a => a.Id == replacementId.Value && a.UserId == user.Id)
                    .ExecuteUpdateAsync(s => s.SetProperty(a => a.IsDefault, true));
            }
        }
        await tx.CommitAsync();
        TempData["Success"] = "Đã xóa địa chỉ!";
        return RedirectToAction(nameof(Index));
    }
}

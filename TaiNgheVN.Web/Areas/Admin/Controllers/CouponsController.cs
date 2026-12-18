using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.EntityFrameworkCore;
using TaiNgheVN.Core;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Core.Utilities;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Web.Services;

namespace TaiNgheVN.Web.Areas.Admin.Controllers;

[Area("Admin")]
[Authorize(Roles = "Admin,Manager")]
public class CouponsController : Controller
{
    private readonly AppDbContext _db;
    private readonly AuditLogger _audit;
    public CouponsController(AppDbContext db, AuditLogger audit)
    {
        _db = db;
        _audit = audit;
    }

    private string? CurrentUserId => User?.FindFirst(ClaimTypes.NameIdentifier)?.Value;
    private string? CurrentUserName => User?.Identity?.Name;

    private static object Snapshot(Coupon c) => new
    {
        c.Code,
        c.DiscountPercent,
        c.MaxDiscountAmount,
        c.MinOrderAmount,
        c.MaxUsage,
        c.TimesUsed,
        c.ExpiryDate,
        c.IsActive
    };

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
        // Id/TimesUsed là giá trị do server sở hữu, không nhận từ form.
        coupon.Id = 0;
        coupon.TimesUsed = 0;
        coupon.Code = Coupon.NormalizeCode(coupon.Code);
        if (string.IsNullOrWhiteSpace(coupon.Code))
            AddModelErrorIfMissing(nameof(Coupon.Code), "Mã là bắt buộc.");
        NormalizeExpiryDate(coupon);
        ValidateCoupon(coupon, existingTimesUsed: 0, isEdit: false);
        if (!string.IsNullOrWhiteSpace(coupon.Code)
            && await _db.Coupons.AnyAsync(c => c.Code == coupon.Code))
            AddModelErrorIfMissing(nameof(Coupon.Code), "Mã đã tồn tại.");
        if (!ModelState.IsValid) return View(coupon);
        var relational = _db.Database.IsRelational();
        await using var tx = relational ? await _db.Database.BeginTransactionAsync() : null;
        _db.Coupons.Add(coupon);
        await _db.SaveChangesAsync();
        _audit.AddLog("Create", "Coupon", coupon.Id.ToString(), null,
            Snapshot(coupon), CurrentUserId, CurrentUserName);
        await _db.SaveChangesAsync();
        if (tx is not null) await tx.CommitAsync();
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

        // Mã không thể đổi sau khi tạo; không bắt lỗi Required cho Code (form chỉ hiển thị readonly)
        coupon.Code = existing.Code;
        coupon.TimesUsed = existing.TimesUsed;
        ModelState.Remove(nameof(Coupon.Code));

        NormalizeExpiryDate(coupon);
        ValidateCoupon(coupon, existingTimesUsed: existing.TimesUsed, isEdit: true);
        if (!ModelState.IsValid) return View(coupon);

        var oldSnap = Snapshot(existing);
        existing.DiscountPercent = coupon.DiscountPercent;
        existing.MaxDiscountAmount = coupon.MaxDiscountAmount;
        existing.MinOrderAmount = coupon.MinOrderAmount;
        existing.MaxUsage = coupon.MaxUsage;
        existing.ExpiryDate = coupon.ExpiryDate;
        existing.IsActive = coupon.IsActive;
        _audit.AddLog("Update", "Coupon", existing.Id.ToString(), oldSnap,
            Snapshot(existing), CurrentUserId, CurrentUserName);
        await _db.SaveChangesAsync();
        TempData["Success"] = "Cập nhật mã thành công!";
        return RedirectToAction(nameof(Index));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Toggle(int id)
    {
        var c = await _db.Coupons.FindAsync(id);
        if (c is null) return NotFound();
        if (!c.IsActive && IsExpiryInPast(c.ExpiryDate))
        {
            TempData["Error"] = "Không thể kích hoạt mã đã hết hạn. Vui lòng cập nhật hạn dùng.";
            return RedirectToAction(nameof(Index));
        }
        var oldActive = c.IsActive;
        c.IsActive = !c.IsActive;
        _audit.AddLog("Update", "Coupon", c.Id.ToString(),
            new { c.Code, IsActive = oldActive },
            new { c.Code, IsActive = c.IsActive },
            CurrentUserId, CurrentUserName);
        await _db.SaveChangesAsync();
        return RedirectToAction(nameof(Index));
    }

    // POST: Admin/Coupons/Reconcile — đối soát TimesUsed theo Orders chưa hủy (ISSUE-DB-018)
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Reconcile()
    {
        var relational = _db.Database.IsRelational();
        await using var tx = relational
            ? await _db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable)
            : null;
        var changes = await CouponUsageReconciler.ReconcileAsync(_db);
        if (changes.Count == 0)
        {
            if (tx is not null) await tx.CommitAsync();
            TempData["Success"] = "Lượt dùng mã giảm giá đã khớp với đơn hàng.";
            return RedirectToAction(nameof(Index));
        }

        foreach (var change in changes)
        {
            _audit.AddLog("Update", "Coupon", change.CouponId.ToString(),
                new { TimesUsed = change.OldTimesUsed }, new { TimesUsed = change.NewTimesUsed },
                CurrentUserId, CurrentUserName);
        }
        await _db.SaveChangesAsync();
        if (tx is not null) await tx.CommitAsync();
        TempData["Success"] = $"Đã đối soát lượt dùng cho {changes.Count} mã giảm giá.";
        return RedirectToAction(nameof(Index));
    }

    // POST: Admin/Coupons/Delete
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
        var oldSnap = Snapshot(c);
        _db.Coupons.Remove(c);
        _audit.AddLog("Delete", "Coupon", c.Id.ToString(), oldSnap, null,
            CurrentUserId, CurrentUserName);
        await _db.SaveChangesAsync();
        TempData["Success"] = "Xóa mã thành công!";
        return RedirectToAction(nameof(Index));
    }

    // GET: Admin/Coupons/ExportCsv — xuất coupon + usage
    [HttpGet]
    public async Task<IActionResult> ExportCsv()
    {
        var list = await _db.Coupons.OrderBy(c => c.Id).ToListAsync();
        var csv = "Code,DiscountPercent,MaxDiscountAmount,MinOrder,MaxUsage,TimesUsed,Expiry,IsActive\n"
            + string.Join("\n", list.Select(c =>
            {
                var expiry = c.ExpiryDate.FormatStoreDateInput() ?? string.Empty;
                return $"{CsvFormat.Escape(c.Code)},{c.DiscountPercent},{c.MaxDiscountAmount},{c.MinOrderAmount},{c.MaxUsage},{c.TimesUsed},{expiry},{c.IsActive}";
            }));
        var bytes = System.Text.Encoding.UTF8.GetPreamble().Concat(System.Text.Encoding.UTF8.GetBytes(csv)).ToArray();
        return File(bytes, "text/csv", "coupons.csv");
    }

    /// <summary>
    /// Hạn dùng coupon là date-only theo ngày nghiệp vụ Việt Nam (UTC+7):
    /// lưu UTC cuối ngày (bao gồm trọn ngày) để so sánh trực tiếp với UTC.
    /// </summary>
    private void NormalizeExpiryDate(Coupon coupon)
    {
        try
        {
            coupon.ExpiryDate = coupon.ExpiryDate.StoreDateInputToEndUtc();
        }
        catch (ArgumentException)
        {
            AddModelErrorIfMissing(nameof(Coupon.ExpiryDate), "Hạn dùng không hợp lệ.");
        }
    }

    /// <summary>
    /// Validation dùng chung cho Create/Edit, khớp quy tắc Coupon (BR-PRICING-03 / BR-ADMIN-04).
    /// </summary>
    private void ValidateCoupon(Coupon coupon, int existingTimesUsed, bool isEdit)
    {
        if (!isEdit && !string.IsNullOrEmpty(coupon.Code) && coupon.Code.Length > Coupon.CodeMaxLength)
            AddModelErrorIfMissing(nameof(Coupon.Code), $"Mã giảm giá tối đa {Coupon.CodeMaxLength} ký tự.");
        if (coupon.DiscountPercent < 1 || coupon.DiscountPercent > 100)
            AddModelErrorIfMissing(nameof(Coupon.DiscountPercent), "Phần trăm giảm phải từ 1 đến 100.");
        if (coupon.MaxDiscountAmount < 0)
            AddModelErrorIfMissing(nameof(Coupon.MaxDiscountAmount), "Giảm tối đa không được âm.");
        if (coupon.MinOrderAmount < 0)
            AddModelErrorIfMissing(nameof(Coupon.MinOrderAmount), "Đơn tối thiểu không được âm.");
        if (coupon.MaxUsage < 0)
            AddModelErrorIfMissing(nameof(Coupon.MaxUsage), "Giới hạn lượt dùng không được âm.");
        if (isEdit && coupon.MaxUsage > 0 && coupon.MaxUsage < existingTimesUsed)
            AddModelErrorIfMissing(nameof(Coupon.MaxUsage),
                $"Giới hạn lượt dùng không được nhỏ hơn số lượt đã dùng ({existingTimesUsed}).");
        if (coupon.IsActive && IsExpiryInPast(coupon.ExpiryDate))
            AddModelErrorIfMissing(nameof(Coupon.ExpiryDate),
                "Hạn dùng không được ở quá khứ khi mã đang kích hoạt.");
    }

    private static bool IsExpiryInPast(DateTime? expiryDate)
    {
        if (!expiryDate.HasValue) return false;
        var expiryUtc = expiryDate.Value.AsUtc();
        // Dữ liệu cũ trước khi chuẩn hóa lưu date-only dạng nửa đêm (00:00 ticks);
        // vẫn hiểu là hết ngày nghiệp vụ VN để không khóa oan coupon còn hạn hôm nay.
        if (expiryUtc.TimeOfDay == TimeSpan.Zero && expiryUtc.Ticks % TimeSpan.TicksPerSecond == 0)
            expiryUtc = expiryUtc.UtcToStoreLocal().Date.StoreDateEndUtc();
        return expiryUtc <= DateTime.UtcNow;
    }

    private void AddModelErrorIfMissing(string key, string message)
    {
        if (!ModelState.TryGetValue(key, out var state) || state.Errors.Count == 0)
            ModelState.AddModelError(key, message);
    }
}

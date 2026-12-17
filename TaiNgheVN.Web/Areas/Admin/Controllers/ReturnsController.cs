using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Core.Pricing;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Web.Services;

namespace TaiNgheVN.Web.Areas.Admin.Controllers;

[Area("Admin")]
[Authorize(Roles = "Admin,Manager")]
public class ReturnsController : Controller
{
    private readonly AppDbContext _db;
    private readonly StockService _stock;
    private readonly AuditLogger _audit;

    public ReturnsController(AppDbContext db, StockService stock, AuditLogger audit)
    {
        _db = db; _stock = stock; _audit = audit;
    }

    private string Uid() => User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value ?? "";
    private string Uname() => User.Identity?.Name ?? "Admin";

    public record ReturnLine(int OrderItemId, int Quantity);

    // GET: /Admin/Returns?status=
    public async Task<IActionResult> Index(ReturnStatus? status)
    {
        var q = _db.ReturnRequests.Include(r => r.Order).Include(r => r.User).AsQueryable();
        if (status.HasValue) q = q.Where(r => r.Status == status.Value);
        ViewBag.Status = status;
        ViewBag.PendingCount = await _db.ReturnRequests.CountAsync(r => r.Status == ReturnStatus.Pending);
        return View(await q.OrderByDescending(r => r.Id).ToListAsync());
    }

    // GET: /Admin/Returns/Details/5
    public async Task<IActionResult> Details(int id)
    {
        var r = await _db.ReturnRequests
            .Include(x => x.Order!).ThenInclude(o => o.OrderItems).ThenInclude(oi => oi.Product)
            .Include(x => x.User)
            .FirstOrDefaultAsync(x => x.Id == id);
        if (r is null) return NotFound();
        return View(r);
    }

    public static List<ReturnLine> ParseLines(string json)
    {
        try { return JsonSerializer.Deserialize<List<ReturnLine>>(json) ?? new(); }
        catch { return new(); }
    }

    // POST: duyệt → hoàn kho + trừ điểm tương ứng + ghi audit
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Approve(int id, string? adminNote)
    {
        var r = await _db.ReturnRequests
            .Include(x => x.Order!).ThenInclude(o => o.OrderItems)
            .FirstOrDefaultAsync(x => x.Id == id);
        if (r is null || r.Status != ReturnStatus.Pending) return RedirectToAction(nameof(Index));
        var order = r.Order!;
        var goodsPaidTotal = OrderMath.GoodsPaidTotal(order);

        long refund = 0;
        await using var tx = await _db.Database.BeginTransactionAsync();
        try
        {
            foreach (var l in ParseLines(r.ItemsJson))
            {
                var oi = order.OrderItems.FirstOrDefault(x => x.Id == l.OrderItemId);
                if (oi is null || l.Quantity <= 0) continue;
                var qty = Math.Min(l.Quantity, oi.Quantity); // không hoàn vượt quá số lượng đã mua
                if (qty <= 0) continue;
                // Hoàn theo giá thực khách đã trả cho hàng hóa (không hoàn phí vận chuyển)
                refund += OrderMath.RefundAmount(oi.UnitPrice, qty, order.Total, goodsPaidTotal);
                await _stock.ReturnItemsAsync(oi.ProductId, oi.VariantId, qty, $"Return#{r.Id}", $"Duyệt đổi trả #{r.Id} (đơn #{order.Id})", Uname(), Uid());
            }
            r.RefundAmount = refund;
            r.Status = ReturnStatus.Approved;
            r.AdminNote = adminNote;
            r.ResolvedBy = Uname();
            r.ResolvedAt = DateTime.UtcNow;

            // Thu hồi điểm tương ứng tỷ lệ hoàn (không vượt quá điểm đã cộng của đơn)
            if (!string.IsNullOrEmpty(order.UserId) && order.PointsEarned > 0 && goodsPaidTotal > 0 && refund > 0)
            {
                var buyer = await _db.Users.FindAsync(order.UserId);
                if (buyer is not null)
                {
                    var revoke = OrderMath.RevokePoints(order.PointsEarned, refund, goodsPaidTotal);
                    buyer.MembershipPoints = Math.Max(0, buyer.MembershipPoints - revoke);
                }
            }

            await _db.SaveChangesAsync();
            await tx.CommitAsync();
            await _audit.LogAsync("Approve", "ReturnRequest", r.Id.ToString(), new { Status = "Pending" },
                new { Status = "Approved", Refund = refund }, Uid(), Uname());
            TempData["Success"] = $"Đã duyệt đổi trả #{id} — hoàn {refund:N0}₫ + nhập kho.";
        }
        catch
        {
            await tx.RollbackAsync();
            TempData["Error"] = "Lỗi khi duyệt. Thử lại.";
        }
        return RedirectToAction(nameof(Details), new { id });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Reject(int id, string? adminNote)
    {
        var r = await _db.ReturnRequests.FindAsync(id);
        if (r is null || r.Status != ReturnStatus.Pending) return RedirectToAction(nameof(Index));
        if (string.IsNullOrWhiteSpace(adminNote)) { TempData["Error"] = "Từ chối cần ghi lý do."; return RedirectToAction(nameof(Details), new { id }); }
        r.Status = ReturnStatus.Rejected;
        r.AdminNote = adminNote.Trim();
        r.ResolvedBy = Uname();
        r.ResolvedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();
        await _audit.LogAsync("Reject", "ReturnRequest", r.Id.ToString(), new { Status = "Pending" }, new { Status = "Rejected" }, Uid(), Uname());
        TempData["Success"] = $"Đã từ chối yêu cầu #{id}.";
        return RedirectToAction(nameof(Details), new { id });
    }

    // POST: đánh dấu đã hoàn tiền xong (tiền mặt/chuyển khoản ngoài hệ thống)
    [HttpPost, ValidateAntiForgeryToken]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> Complete(int id)
    {
        var r = await _db.ReturnRequests.FindAsync(id);
        if (r is null || r.Status != ReturnStatus.Approved) return RedirectToAction(nameof(Index));
        r.Status = ReturnStatus.Completed;
        await _db.SaveChangesAsync();
        await _audit.LogStatusChangeAsync("ReturnRequest", id.ToString(), "Approved", "Completed", Uid(), Uname());
        TempData["Success"] = $"Đã hoàn tất đổi trả #{id}.";
        return RedirectToAction(nameof(Details), new { id });
    }
}

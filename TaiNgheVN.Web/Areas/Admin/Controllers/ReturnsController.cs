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
    // Transaction + conditional UPDATE (Pending -> Approved) bảo đảm transition chỉ thắng 1 lần;
    // cap lũy kế theo OrderItem/Order (không hoàn vượt số đã mua/đã trả) và các request Approved/Completed trước.
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Approve(int id, string? adminNote)
    {
        var relational = _db.Database.IsRelational();
        await using var tx = relational
            ? await _db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable)
            : null;
        try
        {
            var resolvedAt = DateTime.UtcNow;
            var resolvedBy = Uname();
            ReturnRequest? tracked = null;

            if (relational)
            {
                var claimed = await _db.ReturnRequests
                    .Where(x => x.Id == id && x.Status == ReturnStatus.Pending)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(x => x.Status, ReturnStatus.Approved)
                        .SetProperty(x => x.AdminNote, adminNote)
                        .SetProperty(x => x.ResolvedBy, resolvedBy)
                        .SetProperty(x => x.ResolvedAt, resolvedAt));
                if (claimed == 0)
                {
                    await tx!.RollbackAsync();
                    TempData["Error"] = "Yêu cầu đổi trả vừa được xử lý bởi thao tác khác hoặc không còn ở trạng thái chờ duyệt.";
                    return RedirectToAction(nameof(Details), new { id });
                }
            }
            else
            {
                tracked = await _db.ReturnRequests.FirstOrDefaultAsync(x => x.Id == id);
                if (tracked is null || tracked.Status != ReturnStatus.Pending)
                {
                    TempData["Error"] = "Yêu cầu đổi trả vừa được xử lý bởi thao tác khác hoặc không còn ở trạng thái chờ duyệt.";
                    return RedirectToAction(nameof(Details), new { id });
                }
                tracked.Status = ReturnStatus.Approved;
                tracked.AdminNote = adminNote;
                tracked.ResolvedBy = resolvedBy;
                tracked.ResolvedAt = resolvedAt;
            }

            var r = await _db.ReturnRequests.AsNoTracking()
                .Include(x => x.Order!).ThenInclude(o => o.OrderItems)
                .FirstOrDefaultAsync(x => x.Id == id);
            if (r?.Order is null)
            {
                if (tx is not null) await tx.RollbackAsync();
                TempData["Error"] = "Không tìm thấy yêu cầu đổi trả.";
                return RedirectToAction(nameof(Index));
            }
            var order = r.Order;
            var goodsPaidTotal = OrderMath.GoodsPaidTotal(order);

            // Gộp các dòng trùng OrderItemId trong cùng request để không vượt cap.
            var requestedByItem = new Dictionary<int, long>();
            foreach (var l in ParseLines(r.ItemsJson))
            {
                if (l.Quantity <= 0) continue;
                if (order.OrderItems.All(x => x.Id != l.OrderItemId)) continue;
                requestedByItem[l.OrderItemId] = requestedByItem.GetValueOrDefault(l.OrderItemId) + l.Quantity;
            }

            // Tổng lũy kế của các request đã duyệt/hoàn tất khác trên cùng đơn.
            var others = await _db.ReturnRequests.AsNoTracking()
                .Where(x => x.OrderId == order.Id && x.Id != r.Id &&
                            (x.Status == ReturnStatus.Approved || x.Status == ReturnStatus.Completed))
                .Select(x => new { x.ItemsJson, x.RefundAmount, x.PointsRevoked })
                .ToListAsync();

            var alreadyQty = new Dictionary<int, long>();
            long alreadyRefunded = 0;
            int alreadyRevoked = 0;
            foreach (var other in others)
            {
                foreach (var l in ParseLines(other.ItemsJson))
                {
                    if (l.Quantity <= 0) continue;
                    alreadyQty[l.OrderItemId] = alreadyQty.GetValueOrDefault(l.OrderItemId) + l.Quantity;
                }
                alreadyRefunded += Math.Max(0L, other.RefundAmount);
                var otherRevoked = other.PointsRevoked > 0
                    ? other.PointsRevoked
                    : OrderMath.RevokePoints(order.PointsEarned, other.RefundAmount, goodsPaidTotal);
                alreadyRevoked += Math.Max(0, otherRevoked);
            }
            alreadyRevoked = Math.Min(Math.Max(0, order.PointsEarned), alreadyRevoked);

            foreach (var (itemId, requested) in requestedByItem)
            {
                var oi = order.OrderItems.First(x => x.Id == itemId);
                var remainingQty = (long)oi.Quantity - alreadyQty.GetValueOrDefault(itemId);
                if (requested > remainingQty)
                {
                    if (tx is not null) await tx.RollbackAsync();
                    TempData["Error"] = "Số lượng hoàn trả vượt quá số lượng còn lại của đơn hàng. Vui lòng kiểm tra các yêu cầu đã duyệt.";
                    return RedirectToAction(nameof(Details), new { id });
                }
            }

            long refund = 0;
            var stockLines = new List<(OrderItem Item, int Qty)>();
            foreach (var (itemId, requested) in requestedByItem)
            {
                var oi = order.OrderItems.First(x => x.Id == itemId);
                var qty = (int)requested;
                refund += OrderMath.RefundAmount(oi.UnitPrice, qty, order.Total, goodsPaidTotal);
                stockLines.Add((oi, qty));
            }

            // Cap tổng refund lũy kế theo đơn ≤ GoodsPaidTotal (chống lệch do làm tròn/phân bổ).
            var maxAdditionalRefund = Math.Max(0L, goodsPaidTotal - alreadyRefunded);
            if (refund > maxAdditionalRefund) refund = maxAdditionalRefund;

            // Thu hồi điểm tương ứng tỷ lệ hoàn, nhưng không vượt quá số điểm còn lại của đơn.
            var remainingPoints = Math.Max(0, order.PointsEarned - alreadyRevoked);
            var pointsRevoked = 0;
            if (!string.IsNullOrEmpty(order.UserId) && order.PointsEarned > 0 && goodsPaidTotal > 0 && refund > 0)
            {
                var revoke = Math.Min(OrderMath.RevokePoints(order.PointsEarned, refund, goodsPaidTotal), remainingPoints);
                if (revoke > 0)
                {
                    var buyer = await _db.Users.FindAsync(order.UserId);
                    if (buyer is not null)
                    {
                        buyer.MembershipPoints = Math.Max(0, buyer.MembershipPoints - revoke);
                        pointsRevoked = revoke;
                    }
                }
            }

            // Idempotency theo request: nếu đã có log hoàn kho cho Return#id thì không cộng kho lần nữa.
            var reference = $"Return#{r.Id}";
            var alreadyRestocked = await _db.StockLogs.AnyAsync(l =>
                l.Type == StockChangeType.CancelReturn && l.ReferenceId == reference);
            if (!alreadyRestocked)
            {
                foreach (var group in stockLines.GroupBy(x => new { x.Item.ProductId, x.Item.VariantId }))
                {
                    var qty = group.Sum(x => x.Qty);
                    await _stock.ReturnItemsAsync(group.Key.ProductId, group.Key.VariantId, qty,
                        reference, $"Duyệt đổi trả #{r.Id} (đơn #{order.Id})", resolvedBy, Uid());
                }
            }

            if (relational)
            {
                await _db.ReturnRequests.Where(x => x.Id == id)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(x => x.RefundAmount, refund)
                        .SetProperty(x => x.PointsRevoked, pointsRevoked));
            }
            else if (tracked is not null)
            {
                tracked.RefundAmount = refund;
                tracked.PointsRevoked = pointsRevoked;
            }

            await _db.SaveChangesAsync();
            await _audit.LogAsync("Approve", "ReturnRequest", r.Id.ToString(), new { Status = "Pending" },
                new { Status = "Approved", Refund = refund, PointsRevoked = pointsRevoked }, Uid(), resolvedBy);
            if (tx is not null) await tx.CommitAsync();
            TempData["Success"] = $"Đã duyệt đổi trả #{id} — hoàn {refund:N0}₫ + nhập kho.";
        }
        catch
        {
            if (tx is not null) await tx.RollbackAsync();
            TempData["Error"] = "Lỗi khi duyệt. Thử lại.";
        }
        return RedirectToAction(nameof(Details), new { id });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Reject(int id, string? adminNote)
    {
        if (string.IsNullOrWhiteSpace(adminNote)) { TempData["Error"] = "Từ chối cần ghi lý do."; return RedirectToAction(nameof(Details), new { id }); }
        var note = adminNote.Trim();
        var resolvedAt = DateTime.UtcNow;
        var resolvedBy = Uname();
        if (_db.Database.IsRelational())
        {
            var updated = await _db.ReturnRequests
                .Where(x => x.Id == id && x.Status == ReturnStatus.Pending)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(x => x.Status, ReturnStatus.Rejected)
                    .SetProperty(x => x.AdminNote, note)
                    .SetProperty(x => x.ResolvedBy, resolvedBy)
                    .SetProperty(x => x.ResolvedAt, resolvedAt));
            if (updated == 0)
            {
                TempData["Error"] = "Yêu cầu đổi trả vừa được xử lý bởi thao tác khác hoặc không còn ở trạng thái chờ duyệt.";
                return RedirectToAction(nameof(Details), new { id });
            }
        }
        else
        {
            var r = await _db.ReturnRequests.FindAsync(id);
            if (r is null || r.Status != ReturnStatus.Pending)
            {
                TempData["Error"] = "Yêu cầu đổi trả vừa được xử lý bởi thao tác khác hoặc không còn ở trạng thái chờ duyệt.";
                return RedirectToAction(nameof(Details), new { id });
            }
            r.Status = ReturnStatus.Rejected;
            r.AdminNote = note;
            r.ResolvedBy = resolvedBy;
            r.ResolvedAt = resolvedAt;
            await _db.SaveChangesAsync();
        }
        await _audit.LogAsync("Reject", "ReturnRequest", id.ToString(), new { Status = "Pending" }, new { Status = "Rejected" }, Uid(), resolvedBy);
        TempData["Success"] = $"Đã từ chối yêu cầu #{id}.";
        return RedirectToAction(nameof(Details), new { id });
    }

    // POST: đánh dấu đã hoàn tiền xong (tiền mặt/chuyển khoản ngoài hệ thống)
    [HttpPost, ValidateAntiForgeryToken]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> Complete(int id)
    {
        if (_db.Database.IsRelational())
        {
            var updated = await _db.ReturnRequests
                .Where(x => x.Id == id && x.Status == ReturnStatus.Approved)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, ReturnStatus.Completed));
            if (updated == 0)
            {
                TempData["Error"] = "Yêu cầu đổi trả không còn ở trạng thái đã duyệt.";
                return RedirectToAction(nameof(Details), new { id });
            }
        }
        else
        {
            var r = await _db.ReturnRequests.FindAsync(id);
            if (r is null || r.Status != ReturnStatus.Approved)
            {
                TempData["Error"] = "Yêu cầu đổi trả không còn ở trạng thái đã duyệt.";
                return RedirectToAction(nameof(Details), new { id });
            }
            r.Status = ReturnStatus.Completed;
            await _db.SaveChangesAsync();
        }
        await _audit.LogStatusChangeAsync("ReturnRequest", id.ToString(), "Approved", "Completed", Uid(), Uname());
        TempData["Success"] = $"Đã hoàn tất đổi trả #{id}.";
        return RedirectToAction(nameof(Details), new { id });
    }
}

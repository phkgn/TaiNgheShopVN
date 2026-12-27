using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Core.Pricing;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Web.Areas.Admin.Models;
using TaiNgheVN.Web.Services;

namespace TaiNgheVN.Web.Areas.Admin.Controllers;

[Area("Admin")]
[Authorize(Roles = ReturnRolePolicy.StaffRoles)]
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
            .Include(x => x.Items).ThenInclude(i => i.OrderItem)
            .Include(x => x.Order!).ThenInclude(o => o.OrderItems).ThenInclude(oi => oi.Product)
            .Include(x => x.User)
            .FirstOrDefaultAsync(x => x.Id == id);
        if (r is null) return NotFound();
        var order = r.Order;
        if (order is null) return NotFound();

        var priorResolved = await _db.ReturnRequests.AsNoTracking()
            .Include(x => x.Items)
            .Where(x => x.OrderId == r.OrderId && x.Id != r.Id &&
                        (x.Status == ReturnStatus.Approved || x.Status == ReturnStatus.Completed))
            .ToListAsync();

        var preview = ReturnRefundCalculator.Calculate(
            order,
            ReturnRefundCalculator.ToLines(r.Items),
            priorResolved);

        var pointsLedger = await _db.PointTransactions.AsNoTracking()
            .Where(t => t.ReturnRequestId == r.Id && t.Type == PointTransactionType.Revoked)
            .OrderByDescending(t => t.Id)
            .FirstOrDefaultAsync();

        return View(new ReturnDetailsViewModel
        {
            Request = r,
            Preview = preview,
            CanComplete = ReturnRolePolicy.CanComplete(User),
            PointsCollected = pointsLedger is null ? 0 : Math.Max(0, -pointsLedger.PointsDelta),
            PointsDebtAdded = pointsLedger is null ? 0 : Math.Max(0, pointsLedger.DebtDelta)
        });
    }

    // POST: duyệt yêu cầu đổi trả (Pending -> Approved) — chốt số tiền dự kiến hoàn,
    // chưa nhập kho, chưa thu hồi điểm và chưa đánh dấu Order.PaymentStatus = Refunded.
    // Các thao tác hoàn kho/điểm/thanh toán được thực hiện tại bước Complete.
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Approve(int id, string? adminNote)
    {
        if (adminNote is not null && adminNote.Length > ReturnRequest.AdminNoteMaxLength)
        {
            var message = $"Ghi chú xử lý tối đa {ReturnRequest.AdminNoteMaxLength} ký tự.";
            ModelState.AddModelError(nameof(adminNote), message);
            TempData["Error"] = message;
            return RedirectToAction(nameof(Details), new { id });
        }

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
                .Include(x => x.Items)
                .Include(x => x.Order!).ThenInclude(o => o.OrderItems)
                .FirstOrDefaultAsync(x => x.Id == id);
            if (r?.Order is null)
            {
                if (tx is not null) await tx.RollbackAsync();
                TempData["Error"] = "Không tìm thấy yêu cầu đổi trả.";
                return RedirectToAction(nameof(Index));
            }
            var order = r.Order;

            // Dùng chung ReturnRefundCalculator với Admin Details preview: phân bổ giảm giá,
            // loại phí ship, gộp dòng trùng, cap lũy kế theo đơn và kiểm tra SL còn lại.
            var priorResolved = await _db.ReturnRequests.AsNoTracking()
                .Include(x => x.Items)
                .Where(x => x.OrderId == order.Id && x.Id != r.Id &&
                            (x.Status == ReturnStatus.Approved || x.Status == ReturnStatus.Completed))
                .ToListAsync();

            var calculation = ReturnRefundCalculator.Calculate(
                order,
                ReturnRefundCalculator.ToLines(r.Items),
                priorResolved);

            if (calculation.QuantityExceeded)
            {
                if (tx is not null) await tx.RollbackAsync();
                TempData["Error"] = "Số lượng hoàn trả vượt quá số lượng còn lại của đơn hàng. Vui lòng kiểm tra các yêu cầu đã duyệt.";
                return RedirectToAction(nameof(Details), new { id });
            }

            var refund = calculation.TotalRefund;

            if (relational)
            {
                await _db.ReturnRequests.Where(x => x.Id == id)
                    .ExecuteUpdateAsync(s => s.SetProperty(x => x.RefundAmount, refund));
            }
            else if (tracked is not null)
            {
                tracked.RefundAmount = refund;
            }

            var performedBy = resolvedBy.Length > 100 ? resolvedBy[..100] : resolvedBy;
            var syncNote = $"Đổi trả #{r.Id} đã duyệt: dự kiến hoàn {refund:N0}₫ (chờ nhận hàng và hoàn tiền).";
            if (syncNote.Length > 500) syncNote = syncNote[..500];
            _db.OrderLogs.Add(new OrderLog
            {
                OrderId = order.Id,
                OldStatus = order.Status,
                NewStatus = order.Status,
                PerformedBy = performedBy,
                UserId = Uid(),
                Timestamp = resolvedAt,
                Note = syncNote
            });

            _audit.AddLog("Approve", "ReturnRequest", r.Id.ToString(), new { Status = "Pending" },
                new { Status = "Approved", Refund = refund }, Uid(), resolvedBy);
            await _db.SaveChangesAsync();
            if (tx is not null) await tx.CommitAsync();
            TempData["Success"] = $"Đã duyệt đổi trả #{id} — dự kiến hoàn {refund:N0}₫. Chờ hoàn tất nhận hàng và hoàn tiền.";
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
        if (note.Length > ReturnRequest.AdminNoteMaxLength)
        {
            var message = $"Lý do từ chối tối đa {ReturnRequest.AdminNoteMaxLength} ký tự.";
            ModelState.AddModelError(nameof(adminNote), message);
            TempData["Error"] = message;
            return RedirectToAction(nameof(Details), new { id });
        }
        var resolvedAt = DateTime.UtcNow;
        var resolvedBy = Uname();
        var relational = _db.Database.IsRelational();
        await using var tx = relational
            ? await _db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable)
            : null;
        if (relational)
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
                if (tx is not null) await tx.RollbackAsync();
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
        }
        // Audit cùng SaveChanges/transaction với status update.
        _audit.AddLog("Reject", "ReturnRequest", id.ToString(), new { Status = "Pending" }, new { Status = "Rejected" }, Uid(), resolvedBy);
        await _db.SaveChangesAsync();
        if (tx is not null) await tx.CommitAsync();
        TempData["Success"] = $"Đã từ chối yêu cầu #{id}.";
        return RedirectToAction(nameof(Details), new { id });
    }

    // POST: hoàn tất đổi trả (Approved -> Completed) — nhập kho, cập nhật ReturnedQuantity,
    // thu hồi điểm, ghi nhận RefundedAmount / PaymentStatus = Refunded, lưu chứng từ hoàn tiền.
    // Hành động đặc quyền — chỉ Admin (BR-ADMIN-10); Details ẩn form với role khác.
    [HttpPost, ValidateAntiForgeryToken]
    [Authorize(Roles = ReturnRolePolicy.CompleteRoles)]
    public async Task<IActionResult> Complete(int id, string? refundMethod = null, string? refundTransactionRef = null)
    {
        var normalizedMethod = string.IsNullOrWhiteSpace(refundMethod) ? null : refundMethod.Trim();
        var normalizedTxRef = string.IsNullOrWhiteSpace(refundTransactionRef) ? null : refundTransactionRef.Trim();

        if (normalizedMethod is not null && normalizedMethod.Length > ReturnRequest.RefundMethodMaxLength)
        {
            var message = $"Phương thức hoàn tiền tối đa {ReturnRequest.RefundMethodMaxLength} ký tự.";
            ModelState.AddModelError(nameof(refundMethod), message);
            TempData["Error"] = message;
            return RedirectToAction(nameof(Details), new { id });
        }
        if (normalizedTxRef is not null && normalizedTxRef.Length > ReturnRequest.RefundTransactionRefMaxLength)
        {
            var message = $"Mã giao dịch hoàn tiền tối đa {ReturnRequest.RefundTransactionRefMaxLength} ký tự.";
            ModelState.AddModelError(nameof(refundTransactionRef), message);
            TempData["Error"] = message;
            return RedirectToAction(nameof(Details), new { id });
        }

        var relational = _db.Database.IsRelational();
        await using var tx = relational
            ? await _db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable)
            : null;
        try
        {
            var completedAt = DateTime.UtcNow;
            var completedBy = Uname();
            if (completedBy.Length > ReturnRequest.CompletedByMaxLength)
                completedBy = completedBy[..ReturnRequest.CompletedByMaxLength];
            ReturnRequest? tracked = null;

            if (relational)
            {
                var updated = await _db.ReturnRequests
                    .Where(x => x.Id == id && x.Status == ReturnStatus.Approved)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(x => x.Status, ReturnStatus.Completed)
                        .SetProperty(x => x.RefundMethod, normalizedMethod)
                        .SetProperty(x => x.RefundTransactionRef, normalizedTxRef)
                        .SetProperty(x => x.CompletedAt, completedAt)
                        .SetProperty(x => x.CompletedBy, completedBy));
                if (updated == 0)
                {
                    await tx!.RollbackAsync();
                    TempData["Error"] = "Yêu cầu đổi trả không còn ở trạng thái đã duyệt.";
                    return RedirectToAction(nameof(Details), new { id });
                }
            }
            else
            {
                tracked = await _db.ReturnRequests.FirstOrDefaultAsync(x => x.Id == id);
                if (tracked is null || tracked.Status != ReturnStatus.Approved)
                {
                    if (tx is not null) await tx.RollbackAsync();
                    TempData["Error"] = "Yêu cầu đổi trả không còn ở trạng thái đã duyệt.";
                    return RedirectToAction(nameof(Details), new { id });
                }
                tracked.Status = ReturnStatus.Completed;
                tracked.RefundMethod = normalizedMethod;
                tracked.RefundTransactionRef = normalizedTxRef;
                tracked.CompletedAt = completedAt;
                tracked.CompletedBy = completedBy;
            }

            var r = await _db.ReturnRequests.AsNoTracking()
                .Include(x => x.Items)
                .Include(x => x.Order!).ThenInclude(o => o.OrderItems)
                .FirstOrDefaultAsync(x => x.Id == id);
            if (r?.Order is null)
            {
                if (tx is not null) await tx.RollbackAsync();
                TempData["Error"] = "Không tìm thấy yêu cầu đổi trả.";
                return RedirectToAction(nameof(Index));
            }
            var order = r.Order;

            // Tính lũy kế trên các yêu cầu ĐÃ HOÀN TẤT (Completed) trước đó của cùng đơn.
            var priorCompleted = await _db.ReturnRequests.AsNoTracking()
                .Include(x => x.Items)
                .Where(x => x.OrderId == order.Id && x.Id != r.Id && x.Status == ReturnStatus.Completed)
                .ToListAsync();

            var calculation = ReturnRefundCalculator.Calculate(
                order,
                ReturnRefundCalculator.ToLines(r.Items),
                priorCompleted);
            var goodsPaidTotal = calculation.GoodsPaidTotal;

            if (calculation.QuantityExceeded)
            {
                if (tx is not null) await tx.RollbackAsync();
                TempData["Error"] = "Số lượng hoàn trả vượt quá số lượng còn lại của đơn hàng.";
                return RedirectToAction(nameof(Details), new { id });
            }

            var refund = r.RefundAmount > 0
                ? Math.Min(r.RefundAmount, calculation.MaxAdditionalRefund)
                : calculation.TotalRefund;

            var stockLines = new List<(OrderItem Item, int Qty)>();
            foreach (var line in calculation.Lines)
            {
                var oi = order.OrderItems.First(x => x.Id == line.OrderItemId);
                stockLines.Add((oi, (int)line.RequestedQuantity));
            }

            // Snapshot lũy kế đã hoàn lên Order/OrderItem trong cùng transaction.
            var alreadyRefunded = Math.Max(0L, calculation.AlreadyRefunded);
            var newRefundedAmount = alreadyRefunded > long.MaxValue - refund
                ? goodsPaidTotal
                : Math.Min(goodsPaidTotal, alreadyRefunded + refund);
            var fullyRefunded = goodsPaidTotal > 0 && newRefundedAmount >= goodsPaidTotal;
            var returnedQuantityUpdates = calculation.Lines
                .GroupBy(l => l.OrderItemId)
                .Select(g =>
                {
                    var oi = order.OrderItems.First(x => x.Id == g.Key);
                    var line = g.First();
                    var priorQty = Math.Max(0L, (long)oi.Quantity - line.RemainingQuantity);
                    var newQty = (int)Math.Min(oi.Quantity, priorQty + g.Sum(x => x.RequestedQuantity));
                    return (ItemId: g.Key, NewQuantity: newQty);
                })
                .ToList();

            // Thu hồi điểm theo lũy kế đã hoàn: mục tiêu tính trên (đã hoàn + đợt này)
            // so với GoodsPaidTotal, trừ số điểm đã thu hồi trước đó của cùng đơn để
            // nhiều đợt hoàn không bị thiếu điểm do làm tròn hay thu trùng.
            var revokedLedgerPoints = await _db.PointTransactions.AsNoTracking()
                .Where(t => t.OrderId == order.Id && t.Type == PointTransactionType.Revoked)
                .Select(t => t.RequestedPoints)
                .ToListAsync();
            var ledgerRevokedPoints = revokedLedgerPoints.Sum(p => (long)Math.Max(0, p));
            var priorRequestRevokedPoints = priorCompleted.Sum(other => (long)Math.Max(0, other.PointsRevoked));
            var alreadyRevokedPoints = (int)Math.Min(
                Math.Max(0, order.PointsEarned),
                Math.Max(ledgerRevokedPoints, priorRequestRevokedPoints));
            var pointsToRevokeNow = OrderMath.PointsToRevokeNow(
                order.PointsEarned,
                newRefundedAmount,
                goodsPaidTotal,
                alreadyRevokedPoints);
            var pointsRevoked = 0;
            var pointsCollected = 0;
            var pointsDebtAdded = 0;
            var pointsBalanceAfter = 0;
            var pointsDebtAfter = 0;
            if (!string.IsNullOrEmpty(order.UserId) && order.PointsEarned > 0 && goodsPaidTotal > 0 &&
                newRefundedAmount > 0 && pointsToRevokeNow > 0)
            {
                var buyer = await _db.Users.FindAsync(order.UserId);
                if (buyer is not null)
                {
                    var mutation = await new MembershipPointsService(_db)
                        .RevokeForReturnAsync(buyer, pointsToRevokeNow, order, r.Id, completedBy);
                    if (mutation is not null)
                    {
                        pointsRevoked = pointsToRevokeNow;
                        pointsCollected = Math.Max(0, -mutation.PointsDelta);
                        pointsDebtAdded = Math.Max(0, mutation.DebtDelta);
                        pointsBalanceAfter = mutation.BalanceAfter;
                        pointsDebtAfter = mutation.DebtAfter;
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
                    await _stock.ReturnItemsAsync(group.Key.ProductId, group.Key.VariantId ?? 0, qty,
                        reference, $"Hoàn tất đổi trả #{r.Id} (đơn #{order.Id})", completedBy, Uid());
                }
            }

            if (relational)
            {
                await _db.ReturnRequests.Where(x => x.Id == id)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(x => x.RefundAmount, refund)
                        .SetProperty(x => x.PointsRevoked, pointsRevoked));

                await _db.Orders.Where(o => o.Id == order.Id)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(o => o.RefundedAmount, newRefundedAmount));
                if (fullyRefunded)
                {
                    // Chỉ chuyển Paid -> Refunded khi hoàn đủ giá trị hàng; đơn chưa ghi nhận
                    // thanh toán (Unpaid/Pending) giữ nguyên trạng thái để không bịa "đã hoàn tiền".
                    await _db.Orders
                        .Where(o => o.Id == order.Id && o.PaymentStatus == PaymentStatus.Paid)
                        .ExecuteUpdateAsync(s => s
                            .SetProperty(o => o.PaymentStatus, PaymentStatus.Refunded));
                }
                foreach (var update in returnedQuantityUpdates)
                {
                    var newQty = update.NewQuantity;
                    await _db.OrderItems.Where(oi => oi.Id == update.ItemId)
                        .ExecuteUpdateAsync(s => s
                            .SetProperty(oi => oi.ReturnedQuantity, newQty));
                }
            }
            else
            {
                var trackedOrder = await _db.Orders.FirstAsync(o => o.Id == order.Id);
                trackedOrder.RefundedAmount = newRefundedAmount;
                if (fullyRefunded && trackedOrder.PaymentStatus == PaymentStatus.Paid)
                    trackedOrder.PaymentStatus = PaymentStatus.Refunded;
                foreach (var update in returnedQuantityUpdates)
                {
                    var trackedItem = await _db.OrderItems.FirstAsync(oi => oi.Id == update.ItemId);
                    trackedItem.ReturnedQuantity = update.NewQuantity;
                }
                if (tracked is not null)
                {
                    tracked.RefundAmount = refund;
                    tracked.PointsRevoked = pointsRevoked;
                }
            }

            var performedBy = completedBy.Length > 100 ? completedBy[..100] : completedBy;
            var methodNote = normalizedMethod is not null ? $" ({normalizedMethod})" : "";
            var txNote = normalizedTxRef is not null ? $" — Mã GD: {normalizedTxRef}" : "";
            var note = fullyRefunded
                ? $"Đổi trả #{id} đã hoàn tất: hoàn {refund:N0}₫{methodNote}{txNote} (lũy kế {newRefundedAmount:N0}₫, toàn bộ giá trị hàng)."
                : $"Đổi trả #{id} đã hoàn tất: hoàn {refund:N0}₫{methodNote}{txNote} (lũy kế {newRefundedAmount:N0}₫).";
            if (note.Length > 500) note = note[..500];
            _db.OrderLogs.Add(new OrderLog
            {
                OrderId = order.Id,
                OldStatus = order.Status,
                NewStatus = order.Status,
                PerformedBy = performedBy,
                UserId = Uid(),
                Timestamp = completedAt,
                Note = note
            });

            // Audit cùng SaveChanges/transaction với status + Order + OrderLog + StockLog + điểm.
            _audit.AddLog("Complete", "ReturnRequest", id.ToString(), new { Status = "Approved" },
                new
                {
                    Status = "Completed",
                    Refund = refund,
                    RefundMethod = normalizedMethod,
                    RefundTransactionRef = normalizedTxRef,
                    PointsRevoked = pointsRevoked,
                    PointsCollected = pointsCollected,
                    PointsDebtAdded = pointsDebtAdded,
                    PointsBalanceAfter = pointsBalanceAfter,
                    PointsDebtAfter = pointsDebtAfter
                }, Uid(), completedBy);
            await _db.SaveChangesAsync();
            if (tx is not null) await tx.CommitAsync();
            // ISSUE-CATALOG-016: hoàn tất đổi trả hoàn kho (StockService.ReturnItemsAsync) → invalidate suggest sau commit.
            CatalogSuggestCache.Invalidate(HttpContext);
            TempData["Success"] = $"Đã hoàn tất đổi trả #{id} — hoàn {refund:N0}₫ + nhập kho.";
        }
        catch
        {
            if (tx is not null) await tx.RollbackAsync();
            TempData["Error"] = "Lỗi khi hoàn tất đổi trả. Thử lại.";
        }
        return RedirectToAction(nameof(Details), new { id });
    }
}

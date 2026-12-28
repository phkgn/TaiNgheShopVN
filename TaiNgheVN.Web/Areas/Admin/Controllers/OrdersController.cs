using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using TaiNgheVN.Core;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Core.Utilities;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Web.Areas.Admin.Models;
using TaiNgheVN.Web.Hubs;

namespace TaiNgheVN.Web.Areas.Admin.Controllers;

[Area("Admin")]
[Authorize(Roles = "Admin,Manager")]
public class OrdersController : Controller
{
    private readonly AppDbContext _db;
    private readonly Microsoft.AspNetCore.SignalR.IHubContext<TaiNgheVN.Web.Hubs.AdminHub> _adminHub;
    private readonly TaiNgheVN.Web.Services.StockService _stock;
    private readonly TaiNgheVN.Web.Services.AuditLogger _audit;
    private const int PageSize = 15;

    public OrdersController(AppDbContext db, Microsoft.AspNetCore.SignalR.IHubContext<TaiNgheVN.Web.Hubs.AdminHub> adminHub, TaiNgheVN.Web.Services.StockService stock, TaiNgheVN.Web.Services.AuditLogger audit)
    {
        _db = db;
        _adminHub = adminHub;
        _stock = stock;
        _audit = audit;
    }

    // GET: /Admin/Orders?page=1&status=&q=
    public async Task<IActionResult> Index(int page = 1, OrderStatus? status = null, string? q = null)
    {
        IQueryable<Order> query = _db.Orders
            .Include(o => o.OrderItems).ThenInclude(oi => oi.Product)
            .Include(o => o.User);

        if (status.HasValue)
            query = query.Where(o => o.Status == status.Value);

        if (!string.IsNullOrWhiteSpace(q))
        {
            var search = q.Trim().ToLower();
            query = query.Where(o =>
                o.ShippingName.ToLower().Contains(search) ||
                o.ShippingPhone.Contains(search) ||
                o.Id.ToString() == search);
        }

        var total = await query.CountAsync();
        var pager = AdminPagination.Create(page, total, PageSize);

        var orders = await query
            .OrderByDescending(o => o.OrderDate)
            .ThenByDescending(o => o.Id)
            .Skip(pager.Skip)
            .Take(PageSize)
            .ToListAsync();

        var vm = new AdminOrderListViewModel
        {
            Orders = orders,
            CurrentPage = pager.Page,
            TotalPages = pager.TotalPages,
            TotalOrders = pager.TotalCount,
            FilterStatus = status,
            SearchQuery = q
        };

        return View(vm);
    }

    // GET: /Admin/Orders/Details/5
    public async Task<IActionResult> Details(int id)
    {
        var order = await _db.Orders
            .Include(o => o.OrderItems).ThenInclude(oi => oi.Product)
            .Include(o => o.User)
            .Include(o => o.OrderLogs)
            .FirstOrDefaultAsync(o => o.Id == id);

        if (order is null) return NotFound();
        return View(order);
    }

    // POST: /Admin/Orders/UpdateStatus
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> UpdateStatus(int orderId, OrderStatus newStatus, string? providerTransactionId = null)
    {
        var order = await _db.Orders
            .Include(o => o.OrderItems).ThenInclude(oi => oi.Product)
            .FirstOrDefaultAsync(o => o.Id == orderId);

        if (order is null) return NotFound();

        var oldStatus = order.Status;

        // Validate transition
        if (!OrderStateMachine.IsValidTransition(oldStatus, newStatus))
        {
            TempData["Error"] = $"Không thể chuyển từ \"{GetStatusName(oldStatus)}\" sang \"{GetStatusName(newStatus)}\".";
            return RedirectToAction(nameof(Details), new { id = orderId });
        }

        // Không hủy đơn Pending thanh toán trực tuyến (BankTransfer): giao dịch có thể đang
        // chờ xử lý ở cổng thanh toán, hoàn kho/coupon ngay sẽ gây mất tiền khách (ISSUE-ORDER-001).
        if (newStatus == OrderStatus.Cancelled
            && OrderCancellationPolicy.IsPendingOnlinePayment(oldStatus, order.PaymentMethod))
        {
            TempData["Error"] = "Đơn thanh toán trực tuyến đang chờ thanh toán (chuyển khoản ngân hàng) nên không thể hủy khi giao dịch có thể đang xử lý. " +
                "Vui lòng đối soát thanh toán hoặc xác nhận đơn trước khi hủy.";
            return RedirectToAction(nameof(Details), new { id = orderId });
        }

        // ---- Payment state gate: online orders must have payment proof before confirmation/fulfillment ----
        var normalizedRef = string.IsNullOrWhiteSpace(providerTransactionId) ? null : providerTransactionId.Trim();
        if (normalizedRef is not null && normalizedRef.Length > 100)
        {
            TempData["Error"] = "Mã giao dịch ngân hàng tối đa 100 ký tự.";
            return RedirectToAction(nameof(Details), new { id = orderId });
        }

        var isFulfillmentTransition = OrderStateMachine.IsFulfillmentStatus(newStatus);
        PaymentStatus? newPaymentStatus = null;
        DateTime? newPaidAtUtc = null;
        long? newPaidAmount = null;
        string? newProviderTransactionId = null;
        string? paymentLogNote = null;
        long? cancelRefundObligation = null;
        string? cancelledPaidOldPaymentStatus = null;

        if (isFulfillmentTransition)
        {
            if (order.PaymentMethod == PaymentMethod.COD)
            {
                // COD thu tiền khi giao hàng: chỉ đánh dấu Paid khi Delivered.
                if (newStatus == OrderStatus.Delivered && order.PaymentStatus != PaymentStatus.Paid)
                {
                    newPaymentStatus = PaymentStatus.Paid;
                    newPaidAtUtc = DateTime.UtcNow;
                    newPaidAmount = order.DiscountedTotal;
                    paymentLogNote = "Đã thu tiền COD khi giao hàng.";
                }
            }
            else if (order.PaymentStatus != PaymentStatus.Paid)
            {
                if (order.PaymentMethod == PaymentMethod.BankTransfer && newStatus == OrderStatus.Confirmed)
                {
                    if (normalizedRef is null)
                    {
                        TempData["Error"] = "Vui lòng nhập mã giao dịch ngân hàng để xác nhận đã nhận tiền chuyển khoản.";
                        return RedirectToAction(nameof(Details), new { id = orderId });
                    }

                    var duplicateRef = await _db.Orders.AnyAsync(o => o.Id != orderId && o.ProviderTransactionId == normalizedRef);
                    if (duplicateRef)
                    {
                        TempData["Error"] = "Mã giao dịch ngân hàng này đã được ghi nhận cho đơn hàng khác.";
                        return RedirectToAction(nameof(Details), new { id = orderId });
                    }

                    newPaymentStatus = PaymentStatus.Paid;
                    newPaidAtUtc = DateTime.UtcNow;
                    newPaidAmount = order.DiscountedTotal;
                    newProviderTransactionId = normalizedRef;
                    paymentLogNote = $"Xác nhận thanh toán chuyển khoản (Mã GD: {normalizedRef}).";
                }
                else
                {
                    TempData["Error"] = "Đơn thanh toán trực tuyến chưa được xác nhận thanh toán. Vui lòng đối soát thanh toán trước khi xác nhận/giao hàng.";
                    return RedirectToAction(nameof(Details), new { id = orderId });
                }
            }
        }

        // Get current user info for logging
        var currentUser = await _db.Users.FindAsync(User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value);
        var performedBy = TextLimit.Truncate(
            currentUser?.FullName ?? currentUser?.Email ?? User.Identity?.Name ?? "Admin",
            OrderLog.PerformedByMaxLength);

        // Bọc transaction + chuyển trạng thái nguyên tử để tránh race condition khi 2 admin bấm đồng thời
        // (tránh hoàn kho 2 lần khi hủy hoặc cộng điểm 2 lần khi giao thành công).
        await using var tx = _db.Database.IsRelational()
            ? await _db.Database.BeginTransactionAsync()
            : null;

        if (_db.Database.IsRelational())
        {
            var updated = await _db.Orders
                .Where(o => o.Id == orderId && o.Status == oldStatus)
                .ExecuteUpdateAsync(s => s.SetProperty(o => o.Status, newStatus));
            if (updated == 0)
            {
                if (tx is not null) await tx.RollbackAsync();
                TempData["Error"] = "Trạng thái đơn hàng vừa được thay đổi bởi thao tác khác. Vui lòng kiểm tra lại.";
                return RedirectToAction(nameof(Details), new { id = orderId });
            }
            await _db.Entry(order).ReloadAsync();
        }
        else
        {
            order.Status = newStatus;
        }

        if (newPaymentStatus.HasValue)
        {
            order.PaymentStatus = newPaymentStatus.Value;
            order.PaidAtUtc = newPaidAtUtc;
            order.PaidAmount = newPaidAmount;
        }
        if (newProviderTransactionId is not null)
            order.ProviderTransactionId = newProviderTransactionId;

        // Hủy đơn (chỉ từ Pending/Confirmed/Processing — chưa từng cộng điểm) → hoàn kho & trả lượt coupon
        if (newStatus == OrderStatus.Cancelled && oldStatus != OrderStatus.Cancelled)
        {
            await _stock.ReturnOnCancelAsync(order, performedBy, currentUser?.Id);

            // ISSUE-DB-018: TimesUsed lấy lại theo số đơn chưa hủy thực tế (chuẩn hoá mã)
            // trong cùng transaction, idempotent và tự sửa counter legacy bị lệch.
            if (!string.IsNullOrEmpty(order.CouponCode))
                await TaiNgheVN.Web.Services.CouponUsageReconciler.ReconcileCouponAsync(_db, order.CouponCode);

            // ISSUE-PAYMENT-009: mọi giao dịch cổng thanh toán còn Pending của đơn bị hủy không được
            // tiếp tục coi là phiên thanh toán hiệu lực; đánh dấu Failed idempotent trong cùng tx.
            var cancelledAtUtc = DateTime.UtcNow;
            await _db.PaymentTransactions
                .Where(t => t.OrderId == orderId
                    && t.Status == PaymentTransactionStatus.Pending)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(t => t.Status, PaymentTransactionStatus.Failed)
                    .SetProperty(t => t.CompletedAt, (DateTime?)cancelledAtUtc)
                    .SetProperty(t => t.Note, "Đơn hàng đã hủy; giao dịch chờ thanh toán bị hủy."));

            // Đơn đã thu tiền (Paid) bị hủy: giữ nguyên PaidAmount/PaidAtUtc làm lịch sử,
            // chuyển PaymentStatus sang RefundPending để ghi nhận nghĩa vụ hoàn tiền thay vì
            // để đơn Cancelled/Paid với RefundedAmount = 0 (A3).
            if (order.PaymentStatus == PaymentStatus.Paid)
            {
                cancelledPaidOldPaymentStatus = order.PaymentStatus.ToString();
                cancelRefundObligation = order.PaidAmount ?? order.DiscountedTotal;
                order.PaymentStatus = PaymentStatus.RefundPending;
                paymentLogNote = $"Đơn đã thanh toán bị hủy — phát sinh nghĩa vụ hoàn tiền {cancelRefundObligation.Value:N0}₫ cho khách.";
            }
        }

        // Chỉ cộng điểm thành viên khi đơn được giao thành công (Delivered) — chống trục lợi đặt đơn COD ảo nâng hạng VIP rồi hủy
        if (newStatus == OrderStatus.Delivered && oldStatus != OrderStatus.Delivered
            && !string.IsNullOrEmpty(order.UserId) && order.PointsEarned > 0)
        {
            var buyer = await _db.Users.FindAsync(order.UserId);
            if (buyer is not null)
            {
                // Trấn công nợ điểm trước rồi mới cộng ví; ghi ledger trong cùng transaction.
                await new TaiNgheVN.Web.Services.MembershipPointsService(_db)
                    .EarnForDeliveredOrderAsync(buyer, order, performedBy);
            }
        }

        // Create log entry
        var log = new OrderLog
        {
            OrderId = orderId,
            OldStatus = oldStatus,
            NewStatus = newStatus,
            PerformedBy = performedBy,
            UserId = currentUser?.Id,
            Timestamp = DateTime.UtcNow,
            Note = paymentLogNote is null ? null : TextLimit.Truncate(paymentLogNote, OrderLog.NoteMaxLength)
        };
        _db.OrderLogs.Add(log);

        try
        {
            // Audit cùng SaveChanges/transaction với Order + OrderLog + kho/điểm/coupon.
            _audit.AddStatusChange("Order", orderId.ToString(), oldStatus.ToString(), newStatus.ToString(), currentUser?.Id, performedBy);
            if (cancelRefundObligation.HasValue)
            {
                _audit.AddLog(
                    "CancelPaidOrderRefundObligation",
                    "Order",
                    orderId.ToString(),
                    new { PaymentStatus = cancelledPaidOldPaymentStatus },
                    new
                    {
                        PaymentStatus = nameof(PaymentStatus.RefundPending),
                        RefundObligationVnd = cancelRefundObligation.Value,
                        OrderStatus = nameof(OrderStatus.Cancelled)
                    },
                    currentUser?.Id,
                    performedBy);
            }
            await _db.SaveChangesAsync();
            if (tx is not null) await tx.CommitAsync();
        }
        catch (DbUpdateException)
        {
            if (tx is not null) await tx.RollbackAsync();
            TempData["Error"] = "Không thể lưu thay đổi (mã giao dịch có thể đã được sử dụng). Vui lòng kiểm tra lại.";
            return RedirectToAction(nameof(Details), new { id = orderId });
        }

        // ISSUE-CATALOG-016: hủy đơn hoàn kho (StockService) → invalidate suggest sau commit.
        if (newStatus == OrderStatus.Cancelled && oldStatus != OrderStatus.Cancelled)
            TaiNgheVN.Web.Services.CatalogSuggestCache.Invalidate(HttpContext);
        TempData["Success"] = $"Đã cập nhật đơn hàng #{order.Id} → {GetStatusName(newStatus)}.";
        return RedirectToAction(nameof(Details), new { id = orderId });
    }

    // POST: /Admin/Orders/RejectBankTransfer — Admin từ chối xác nhận khách đã chuyển khoản
    // (A2: khách bấm nhầm "Tôi đã chuyển khoản" làm đơn kẹt ở PendingConfirmation).
    // reason bắt buộc; cancelOrder = true sẽ hủy đơn kèm hoàn kho/coupon/retire giao dịch Pending.
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> RejectBankTransfer(int orderId, string? reason, bool cancelOrder = false)
    {
        var order = await _db.Orders
            .Include(o => o.OrderItems).ThenInclude(oi => oi.Product)
            .FirstOrDefaultAsync(o => o.Id == orderId);
        if (order is null) return NotFound();

        if (!OrderStateMachine.CanRejectBankTransferClaim(order))
        {
            TempData["Error"] = "Chỉ có thể từ chối xác nhận chuyển khoản khi đơn đang chờ xử lý, thanh toán chuyển khoản và đang chờ xác nhận chuyển khoản.";
            return RedirectToAction(nameof(Details), new { id = orderId });
        }

        var trimmedReason = reason?.Trim();
        if (string.IsNullOrWhiteSpace(trimmedReason))
        {
            TempData["Error"] = "Vui lòng nhập lý do từ chối xác nhận chuyển khoản.";
            return RedirectToAction(nameof(Details), new { id = orderId });
        }
        if (trimmedReason.Length > 300)
        {
            TempData["Error"] = "Lý do từ chối tối đa 300 ký tự.";
            return RedirectToAction(nameof(Details), new { id = orderId });
        }

        var currentUser = await _db.Users.FindAsync(User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value);
        var performedBy = TextLimit.Truncate(
            currentUser?.FullName ?? currentUser?.Email ?? User.Identity?.Name ?? "Admin",
            OrderLog.PerformedByMaxLength);
        var nowUtc = DateTime.UtcNow;
        var newStatus = cancelOrder ? OrderStatus.Cancelled : OrderStatus.Pending;

        await using var tx = _db.Database.IsRelational()
            ? await _db.Database.BeginTransactionAsync()
            : null;

        try
        {
            if (_db.Database.IsRelational())
            {
                var updated = await _db.Orders
                    .Where(o => o.Id == orderId
                        && o.Status == OrderStatus.Pending
                        && o.PaymentMethod == PaymentMethod.BankTransfer
                        && o.PaymentStatus == PaymentStatus.PendingConfirmation)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(o => o.TransferNotifiedAtUtc, (DateTime?)null)
                        .SetProperty(o => o.PaymentStatus, PaymentStatus.Failed)
                        .SetProperty(o => o.Status, newStatus));
                if (updated == 0)
                {
                    if (tx is not null) await tx.RollbackAsync();
                    TempData["Error"] = "Trạng thái đơn hàng vừa được thay đổi bởi thao tác khác. Vui lòng kiểm tra lại.";
                    return RedirectToAction(nameof(Details), new { id = orderId });
                }
                await _db.Entry(order).ReloadAsync();
            }
            else
            {
                if (!OrderStateMachine.CanRejectBankTransferClaim(order))
                {
                    TempData["Error"] = "Trạng thái đơn hàng vừa được thay đổi bởi thao tác khác. Vui lòng kiểm tra lại.";
                    return RedirectToAction(nameof(Details), new { id = orderId });
                }
                order.TransferNotifiedAtUtc = null;
                order.PaymentStatus = PaymentStatus.Failed;
                order.Status = newStatus;
            }

            if (cancelOrder)
            {
                await _stock.ReturnOnCancelAsync(order, performedBy, currentUser?.Id);

                if (!string.IsNullOrEmpty(order.CouponCode))
                    await TaiNgheVN.Web.Services.CouponUsageReconciler.ReconcileCouponAsync(_db, order.CouponCode);

                if (_db.Database.IsRelational())
                {
                    await _db.PaymentTransactions
                        .Where(t => t.OrderId == orderId
                            && t.Status == PaymentTransactionStatus.Pending)
                        .ExecuteUpdateAsync(s => s
                            .SetProperty(t => t.Status, PaymentTransactionStatus.Failed)
                            .SetProperty(t => t.CompletedAt, (DateTime?)nowUtc)
                            .SetProperty(t => t.Note, "Đơn hàng đã hủy do từ chối xác nhận chuyển khoản; giao dịch chờ thanh toán bị hủy."));
                }
                else
                {
                    var pendingTxs = await _db.PaymentTransactions
                        .Where(t => t.OrderId == orderId && t.Status == PaymentTransactionStatus.Pending)
                        .ToListAsync();
                    foreach (var pending in pendingTxs)
                    {
                        pending.Status = PaymentTransactionStatus.Failed;
                        pending.CompletedAt = nowUtc;
                        pending.Note = "Đơn hàng đã hủy do từ chối xác nhận chuyển khoản; giao dịch chờ thanh toán bị hủy.";
                    }
                }
            }

            _db.OrderLogs.Add(new OrderLog
            {
                OrderId = orderId,
                OldStatus = OrderStatus.Pending,
                NewStatus = newStatus,
                PerformedBy = performedBy,
                UserId = currentUser?.Id,
                Timestamp = nowUtc,
                Note = TextLimit.Truncate(
                    cancelOrder
                        ? $"Admin từ chối xác nhận chuyển khoản và hủy đơn. Lý do: {trimmedReason}"
                        : $"Admin từ chối xác nhận chuyển khoản. Lý do: {trimmedReason}",
                    OrderLog.NoteMaxLength)
            });

            _audit.AddLog(
                "RejectBankTransfer",
                "Order",
                orderId.ToString(),
                new { Status = nameof(OrderStatus.Pending), PaymentStatus = nameof(PaymentStatus.PendingConfirmation) },
                new
                {
                    Status = newStatus.ToString(),
                    PaymentStatus = nameof(PaymentStatus.Failed),
                    Reason = trimmedReason,
                    CancelOrder = cancelOrder
                },
                currentUser?.Id,
                performedBy);

            await _db.SaveChangesAsync();
            if (tx is not null) await tx.CommitAsync();
        }
        catch (DbUpdateException)
        {
            if (tx is not null) await tx.RollbackAsync();
            TempData["Error"] = "Không thể lưu thay đổi từ chối xác nhận chuyển khoản. Vui lòng kiểm tra lại.";
            return RedirectToAction(nameof(Details), new { id = orderId });
        }

        if (cancelOrder)
            TaiNgheVN.Web.Services.CatalogSuggestCache.Invalidate(HttpContext);

        TempData["Success"] = cancelOrder
            ? $"Đã từ chối xác nhận chuyển khoản và hủy đơn #{orderId}."
            : $"Đã từ chối xác nhận chuyển khoản cho đơn #{orderId}.";
        return RedirectToAction(nameof(Details), new { id = orderId });
    }

    // POST: /Admin/Orders/ConfirmCancelRefund — xác nhận đã hoàn tiền cho đơn đã hủy
    // nhưng trước đó đã thu tiền (PaymentStatus = RefundPending) (A3).
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> ConfirmCancelRefund(int orderId, string? refundMethod, string? refundTransactionRef)
    {
        var order = await _db.Orders.FirstOrDefaultAsync(o => o.Id == orderId);
        if (order is null) return NotFound();

        if (!OrderStateMachine.CanConfirmCancelRefund(order))
        {
            TempData["Error"] = "Chỉ có thể xác nhận hoàn tiền cho đơn đã hủy đang ở trạng thái chờ hoàn tiền.";
            return RedirectToAction(nameof(Details), new { id = orderId });
        }

        var method = refundMethod?.Trim();
        if (string.IsNullOrWhiteSpace(method))
        {
            TempData["Error"] = "Vui lòng nhập phương thức hoàn tiền.";
            return RedirectToAction(nameof(Details), new { id = orderId });
        }
        if (method.Length > ReturnRequest.RefundMethodMaxLength)
        {
            TempData["Error"] = $"Phương thức hoàn tiền tối đa {ReturnRequest.RefundMethodMaxLength} ký tự.";
            return RedirectToAction(nameof(Details), new { id = orderId });
        }

        var txRef = string.IsNullOrWhiteSpace(refundTransactionRef) ? null : refundTransactionRef.Trim();
        if (txRef is not null && txRef.Length > ReturnRequest.RefundTransactionRefMaxLength)
        {
            TempData["Error"] = $"Mã giao dịch hoàn tiền tối đa {ReturnRequest.RefundTransactionRefMaxLength} ký tự.";
            return RedirectToAction(nameof(Details), new { id = orderId });
        }

        var currentUser = await _db.Users.FindAsync(User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value);
        var performedBy = TextLimit.Truncate(
            currentUser?.FullName ?? currentUser?.Email ?? User.Identity?.Name ?? "Admin",
            OrderLog.PerformedByMaxLength);
        var oldPaymentStatus = order.PaymentStatus.ToString();
        var previousRefundedAmount = order.RefundedAmount;
        var refundAmount = order.PaidAmount ?? order.DiscountedTotal;
        var nowUtc = DateTime.UtcNow;

        await using var tx = _db.Database.IsRelational()
            ? await _db.Database.BeginTransactionAsync()
            : null;

        try
        {
            if (_db.Database.IsRelational())
            {
                var updated = await _db.Orders
                    .Where(o => o.Id == orderId
                        && o.Status == OrderStatus.Cancelled
                        && o.PaymentStatus == PaymentStatus.RefundPending)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(o => o.RefundedAmount, refundAmount)
                        .SetProperty(o => o.PaymentStatus, PaymentStatus.Refunded));
                if (updated == 0)
                {
                    if (tx is not null) await tx.RollbackAsync();
                    TempData["Error"] = "Trạng thái hoàn tiền vừa được cập nhật bởi thao tác khác. Vui lòng kiểm tra lại.";
                    return RedirectToAction(nameof(Details), new { id = orderId });
                }
                await _db.Entry(order).ReloadAsync();
            }
            else
            {
                if (!OrderStateMachine.CanConfirmCancelRefund(order))
                {
                    TempData["Error"] = "Trạng thái hoàn tiền vừa được cập nhật bởi thao tác khác. Vui lòng kiểm tra lại.";
                    return RedirectToAction(nameof(Details), new { id = orderId });
                }
                order.RefundedAmount = refundAmount;
                order.PaymentStatus = PaymentStatus.Refunded;
            }

            var refPart = txRef is null ? string.Empty : $", Mã GD hoàn: {txRef}";
            _db.OrderLogs.Add(new OrderLog
            {
                OrderId = orderId,
                OldStatus = OrderStatus.Cancelled,
                NewStatus = OrderStatus.Cancelled,
                PerformedBy = performedBy,
                UserId = currentUser?.Id,
                Timestamp = nowUtc,
                Note = TextLimit.Truncate(
                    $"Admin xác nhận đã hoàn tiền {refundAmount:N0}₫ cho đơn đã hủy (Phương thức: {method}{refPart}).",
                    OrderLog.NoteMaxLength)
            });

            _audit.AddLog(
                "ConfirmCancelRefund",
                "Order",
                orderId.ToString(),
                new { PaymentStatus = oldPaymentStatus, RefundedAmount = previousRefundedAmount },
                new
                {
                    PaymentStatus = nameof(PaymentStatus.Refunded),
                    RefundedAmount = refundAmount,
                    RefundMethod = method,
                    RefundTransactionRef = txRef
                },
                currentUser?.Id,
                performedBy);

            await _db.SaveChangesAsync();
            if (tx is not null) await tx.CommitAsync();
        }
        catch (DbUpdateException)
        {
            if (tx is not null) await tx.RollbackAsync();
            TempData["Error"] = "Không thể lưu xác nhận hoàn tiền. Vui lòng kiểm tra lại.";
            return RedirectToAction(nameof(Details), new { id = orderId });
        }

        TempData["Success"] = $"Đã xác nhận hoàn tiền {refundAmount:N0}₫ cho đơn #{orderId}.";
        return RedirectToAction(nameof(Details), new { id = orderId });
    }

    private static bool IsLegacySettlementStatus(OrderStatus status) =>
        OrderStateMachine.IsFulfillmentStatus(status);

    // POST: /Admin/Orders/ConfirmLegacyOnlinePayment — ghi nhận chứng từ thanh toán cho đơn online
    // legacy (BankTransfer hoặc phương thức online cũ) đã Confirmed/Processing/Shipped/Delivered nhưng chưa Paid.
    // Không áp dụng cho đơn Pending (phải đi qua UpdateStatus kèm mã GD) hoặc đơn đã hủy.
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> ConfirmLegacyOnlinePayment(int orderId, string? providerTransactionId)
    {
        var order = await _db.Orders.FirstOrDefaultAsync(o => o.Id == orderId);
        if (order is null) return NotFound();

        if (order.PaymentMethod == PaymentMethod.COD)
        {
            TempData["Error"] = "Chỉ áp dụng xác nhận thanh toán cho đơn thanh toán trực tuyến.";
            return RedirectToAction(nameof(Details), new { id = orderId });
        }
        if (order.Status == OrderStatus.Cancelled)
        {
            TempData["Error"] = "Đơn đã hủy, không thể xác nhận thanh toán.";
            return RedirectToAction(nameof(Details), new { id = orderId });
        }
        if (!IsLegacySettlementStatus(order.Status))
        {
            TempData["Error"] = order.PaymentMethod == PaymentMethod.BankTransfer
                ? "Đơn chuyển khoản đang chờ xác nhận — vui lòng dùng thao tác xác nhận đơn kèm mã giao dịch ngân hàng."
                : "Đơn trực tuyến đang chờ xác nhận thanh toán — vui lòng dùng thao tác xác nhận đơn phù hợp.";
            return RedirectToAction(nameof(Details), new { id = orderId });
        }
        if (order.PaymentStatus == PaymentStatus.Paid)
        {
            TempData["Info"] = "Đơn hàng đã được xác nhận thanh toán.";
            return RedirectToAction(nameof(Details), new { id = orderId });
        }
        if (order.PaymentStatus == PaymentStatus.Refunded)
        {
            TempData["Error"] = "Đơn hàng đã được hoàn tiền, không thể ghi nhận thanh toán mới.";
            return RedirectToAction(nameof(Details), new { id = orderId });
        }

        var code = string.IsNullOrWhiteSpace(providerTransactionId) ? null : providerTransactionId.Trim();
        if (string.IsNullOrEmpty(code))
        {
            TempData["Error"] = "Vui lòng nhập mã giao dịch để xác nhận thanh toán.";
            return RedirectToAction(nameof(Details), new { id = orderId });
        }
        if (code.Length > 100)
        {
            TempData["Error"] = "Mã giao dịch tối đa 100 ký tự.";
            return RedirectToAction(nameof(Details), new { id = orderId });
        }

        var duplicate = await _db.Orders.AnyAsync(o => o.Id != orderId && o.ProviderTransactionId == code);
        if (duplicate)
        {
            TempData["Error"] = "Mã giao dịch này đã được ghi nhận cho đơn hàng khác.";
            return RedirectToAction(nameof(Details), new { id = orderId });
        }

        var currentUser = await _db.Users.FindAsync(User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value);
        var performedBy = TextLimit.Truncate(
            currentUser?.FullName ?? currentUser?.Email ?? User.Identity?.Name ?? "Admin",
            OrderLog.PerformedByMaxLength);
        var oldPaymentStatus = order.PaymentStatus.ToString();
        var paidAt = DateTime.UtcNow;

        await using var tx = _db.Database.IsRelational()
            ? await _db.Database.BeginTransactionAsync()
            : null;

        try
        {
            if (_db.Database.IsRelational())
            {
                var updated = await _db.Orders
                    .Where(o => o.Id == orderId
                        && o.PaymentMethod != PaymentMethod.COD
                        && (o.Status == OrderStatus.Confirmed || o.Status == OrderStatus.Processing
                            || o.Status == OrderStatus.Shipped || o.Status == OrderStatus.Delivered)
                        && o.PaymentStatus != PaymentStatus.Paid
                        && o.PaymentStatus != PaymentStatus.Refunded)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(o => o.PaymentStatus, PaymentStatus.Paid)
                        .SetProperty(o => o.PaidAtUtc, paidAt)
                        .SetProperty(o => o.PaidAmount, order.DiscountedTotal)
                        .SetProperty(o => o.ProviderTransactionId, code));
                if (updated == 0)
                {
                    if (tx is not null) await tx.RollbackAsync();
                    TempData["Error"] = "Trạng thái thanh toán vừa được cập nhật bởi thao tác khác. Vui lòng kiểm tra lại.";
                    return RedirectToAction(nameof(Details), new { id = orderId });
                }
                await _db.Entry(order).ReloadAsync();
            }
            else
            {
                order.PaymentStatus = PaymentStatus.Paid;
                order.PaidAtUtc = paidAt;
                order.PaidAmount = order.DiscountedTotal;
                order.ProviderTransactionId = code;
            }

            _db.OrderLogs.Add(new OrderLog
            {
                OrderId = orderId,
                PerformedBy = performedBy,
                UserId = currentUser?.Id,
                OldStatus = order.Status,
                NewStatus = order.Status,
                Note = TextLimit.Truncate(
                    $"Admin xác nhận thanh toán đơn legacy ({PaymentMethodHelper.GetShortName(order.PaymentMethod)} · Mã GD: {code}).",
                    OrderLog.NoteMaxLength),
                Timestamp = paidAt
            });

            // Audit cùng SaveChanges/transaction với payment state + OrderLog.
            _audit.AddStatusChange("Order", orderId.ToString(), oldPaymentStatus, PaymentStatus.Paid.ToString(), currentUser?.Id, performedBy);
            await _db.SaveChangesAsync();
            if (tx is not null) await tx.CommitAsync();
        }
        catch (DbUpdateException)
        {
            if (tx is not null) await tx.RollbackAsync();
            TempData["Error"] = "Mã giao dịch đã tồn tại hoặc không thể lưu. Vui lòng kiểm tra lại.";
            return RedirectToAction(nameof(Details), new { id = orderId });
        }

        TempData["Success"] = $"Đã xác nhận thanh toán cho đơn #{orderId}.";
        return RedirectToAction(nameof(Details), new { id = orderId });
    }

    // --- NOTIFICATION APIS ---

    [HttpGet]
    public async Task<IActionResult> GetUnreadNotifications()
    {
        // Không để trình duyệt/proxy cache: badge phải cập nhật ngay khi đánh dấu đã đọc.
        Response.Headers["Cache-Control"] = "no-store, no-cache, must-revalidate";
        Response.Headers["Pragma"] = "no-cache";
        var unread = await _db.Orders
            .Where(o => !o.IsReadByAdmin && o.Status == OrderStatus.Pending)
            .OrderByDescending(o => o.OrderDate)
            .ThenByDescending(o => o.Id)
            .Take(15)
            .Select(o => new {
                o.Id,
                o.ShippingName,
                o.DiscountedTotal,
                o.OrderDate,
                PaymentMethod = o.PaymentMethod.ToString()
            })
            .ToListAsync();

        var result = unread.Select(o => new {
            orderId = o.Id,
            customerName = o.ShippingName,
            totalFormatted = o.DiscountedTotal.ToString("N0") + " ₫",
            itemCount = "N/A", // optional summary
            paymentMethod = o.PaymentMethod,
            time = o.OrderDate.ToLocalFromUtc().ToString("HH:mm dd/MM")
        });

        return Json(result);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> MarkAsRead(int id)
    {
        var order = await _db.Orders.FindAsync(id);
        if (order != null && !order.IsReadByAdmin)
        {
            order.IsReadByAdmin = true;
            await _db.SaveChangesAsync();
            // Sync read state across all admin terminals
            await _adminHub.Clients.Group(SignalRContract.AdminGroup).SendAsync(SignalRContract.NotificationsRead);
        }
        return Ok();
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> MarkAllAsRead()
    {
        var unreadOrders = await _db.Orders
            .Where(o => !o.IsReadByAdmin && o.Status == OrderStatus.Pending) // Optional: Mark processing/shipped if logic demands
            .ToListAsync();

        if (unreadOrders.Any())
        {
            foreach(var o in unreadOrders) o.IsReadByAdmin = true;
            await _db.SaveChangesAsync();
            await _adminHub.Clients.Group(SignalRContract.AdminGroup).SendAsync(SignalRContract.NotificationsRead);
        }
        return Ok();
    }

    // GET: /Admin/Orders/PrintInvoice/5
    public async Task<IActionResult> PrintInvoice(int id)
    {
        var order = await _db.Orders
            .Include(o => o.OrderItems).ThenInclude(oi => oi.Product)
            .Include(o => o.User)
            .FirstOrDefaultAsync(o => o.Id == id);

        if (order is null) return NotFound();
        return View(order);
    }

    // GET: /Admin/Orders/ExportCsv?status=&q= — xuất đơn/doanh thu
    [HttpGet]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> ExportCsv(OrderStatus? status = null, string? q = null)
    {
        IQueryable<Order> query = _db.Orders.Include(o => o.OrderItems);
        if (status.HasValue) query = query.Where(o => o.Status == status.Value);
        if (!string.IsNullOrWhiteSpace(q))
        {
            var s = q.Trim().ToLower();
            query = query.Where(o => o.ShippingName.ToLower().Contains(s) || o.ShippingPhone.Contains(s) || o.Id.ToString() == s);
        }
        var list = await query.OrderByDescending(o => o.OrderDate).ThenByDescending(o => o.Id).Take(2000).ToListAsync();
        // Escape CSV đầy đủ (chống formula injection =,+,-,@ và dấu nháy trong tên/địa chỉ khách)
        var csv = "Id,Date,Customer,Phone,Status,Total,Discounted,Coupon,Items\n"
            + string.Join("\n", list.Select(o => string.Join(",",
                o.Id,
                o.OrderDate.UtcToStoreLocal().ToString("yyyy-MM-dd HH:mm"),
                CsvFormat.Escape(o.ShippingName),
                CsvFormat.Escape(o.ShippingPhone),
                o.Status,
                o.Total,
                o.DiscountedTotal,
                CsvFormat.Escape(o.CouponCode ?? string.Empty),
                o.OrderItems.Sum(i => i.Quantity))));
        var bytes = System.Text.Encoding.UTF8.GetPreamble().Concat(System.Text.Encoding.UTF8.GetBytes(csv)).ToArray();
        return File(bytes, "text/csv", $"orders-{DateTime.UtcNow.UtcToStoreLocal():yyyyMMdd}.csv");
    }

    // --- Helpers ---
    public static string GetStatusName(OrderStatus status) => OrderStateMachine.GetStatusName(status);

    public static string GetStatusBadgeClass(OrderStatus status) => OrderStateMachine.GetStatusBadgeClass(status);
}

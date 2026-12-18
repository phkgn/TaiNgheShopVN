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
        var totalPages = (int)Math.Ceiling(total / (double)PageSize);
        page = Math.Max(1, Math.Min(page, Math.Max(1, totalPages)));

        var orders = await query
            .OrderByDescending(o => o.OrderDate)
            .Skip((page - 1) * PageSize)
            .Take(PageSize)
            .ToListAsync();

        var vm = new AdminOrderListViewModel
        {
            Orders = orders,
            CurrentPage = page,
            TotalPages = totalPages,
            TotalOrders = total,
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
        if (!IsValidTransition(oldStatus, newStatus))
        {
            TempData["Error"] = $"Không thể chuyển từ \"{GetStatusName(oldStatus)}\" sang \"{GetStatusName(newStatus)}\".";
            return RedirectToAction(nameof(Details), new { id = orderId });
        }

        // Không hủy đơn Pending thanh toán trực tuyến (MoMo/BankTransfer): giao dịch có thể đang
        // chờ xử lý ở cổng thanh toán, hoàn kho/coupon ngay sẽ gây mất tiền khách (ISSUE-ORDER-001).
        if (newStatus == OrderStatus.Cancelled
            && OrderCancellationPolicy.IsPendingOnlinePayment(oldStatus, order.PaymentMethod))
        {
            TempData["Error"] = "Đơn thanh toán trực tuyến đang chờ thanh toán (MoMo/Chuyển khoản) nên không thể hủy khi giao dịch có thể đang xử lý. " +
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

        var isFulfillmentTransition = newStatus is OrderStatus.Confirmed or OrderStatus.Processing or OrderStatus.Shipped or OrderStatus.Delivered;
        PaymentStatus? newPaymentStatus = null;
        DateTime? newPaidAtUtc = null;
        long? newPaidAmount = null;
        string? newProviderTransactionId = null;
        string? paymentLogNote = null;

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
                    TempData["Error"] = order.PaymentMethod == PaymentMethod.MoMo
                        ? "Đơn MoMo chưa được xác nhận thanh toán thành công. Không thể xác nhận/giao hàng khi chưa có bằng chứng thanh toán."
                        : "Đơn thanh toán trực tuyến chưa được xác nhận thanh toán. Vui lòng đối soát thanh toán trước khi xác nhận/giao hàng.";
                    return RedirectToAction(nameof(Details), new { id = orderId });
                }
            }
        }

        // Get current user info for logging
        var currentUser = await _db.Users.FindAsync(User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value);
        var performedBy = currentUser?.FullName ?? currentUser?.Email ?? User.Identity?.Name ?? "Admin";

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

            if (!string.IsNullOrEmpty(order.CouponCode))
            {
                if (_db.Database.IsRelational())
                {
                    await _db.Coupons
                        .Where(c => c.Code == order.CouponCode && c.TimesUsed > 0)
                        .ExecuteUpdateAsync(s => s.SetProperty(c => c.TimesUsed, c => c.TimesUsed - 1));
                }
                else
                {
                    var coupon = await _db.Coupons.FirstOrDefaultAsync(c => c.Code == order.CouponCode);
                    if (coupon is not null && coupon.TimesUsed > 0)
                        coupon.TimesUsed--;
                }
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
            Note = paymentLogNote
        };
        _db.OrderLogs.Add(log);

        try
        {
            // Audit cùng SaveChanges/transaction với Order + OrderLog + kho/điểm/coupon.
            _audit.AddStatusChange("Order", orderId.ToString(), oldStatus.ToString(), newStatus.ToString(), currentUser?.Id, performedBy);
            await _db.SaveChangesAsync();
            if (tx is not null) await tx.CommitAsync();
        }
        catch (DbUpdateException)
        {
            if (tx is not null) await tx.RollbackAsync();
            TempData["Error"] = "Không thể lưu thay đổi (mã giao dịch có thể đã được sử dụng). Vui lòng kiểm tra lại.";
            return RedirectToAction(nameof(Details), new { id = orderId });
        }

        TempData["Success"] = $"Đã cập nhật đơn hàng #{order.Id} → {GetStatusName(newStatus)}.";
        return RedirectToAction(nameof(Details), new { id = orderId });
    }

    private static bool IsLegacySettlementStatus(OrderStatus status) =>
        status is OrderStatus.Confirmed or OrderStatus.Processing or OrderStatus.Shipped or OrderStatus.Delivered;

    // POST: /Admin/Orders/ConfirmLegacyOnlinePayment — ghi nhận chứng từ thanh toán cho đơn online
    // legacy (MoMo/BankTransfer) đã Confirmed/Processing/Shipped/Delivered nhưng chưa Paid.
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
                : "Đơn MoMo đang chờ thanh toán — vui lòng xác nhận qua cổng MoMo trước.";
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
        var performedBy = currentUser?.FullName ?? currentUser?.Email ?? User.Identity?.Name ?? "Admin";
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
                Note = $"Admin xác nhận thanh toán đơn legacy ({PaymentMethodHelper.GetShortName(order.PaymentMethod)} · Mã GD: {code}).",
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
            await _adminHub.Clients.Group("Admins").SendAsync("NotificationsRead");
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
            await _adminHub.Clients.Group("Admins").SendAsync("NotificationsRead");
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
    public async Task<IActionResult> ExportCsv(OrderStatus? status = null, string? q = null)
    {
        IQueryable<Order> query = _db.Orders.Include(o => o.OrderItems);
        if (status.HasValue) query = query.Where(o => o.Status == status.Value);
        if (!string.IsNullOrWhiteSpace(q))
        {
            var s = q.Trim().ToLower();
            query = query.Where(o => o.ShippingName.ToLower().Contains(s) || o.ShippingPhone.Contains(s) || o.Id.ToString() == s);
        }
        var list = await query.OrderByDescending(o => o.OrderDate).Take(2000).ToListAsync();
        // Escape CSV đầy đủ (chống formula injection =,+,-,@ và dấu nháy trong tên/địa chỉ khách)
        var csv = "Id,Date,Customer,Phone,Status,Total,Discounted,Coupon,Items\n"
            + string.Join("\n", list.Select(o => string.Join(",",
                o.Id,
                o.OrderDate.ToString("yyyy-MM-dd HH:mm"),
                CsvFormat.Escape(o.ShippingName),
                CsvFormat.Escape(o.ShippingPhone),
                o.Status,
                o.Total,
                o.DiscountedTotal,
                CsvFormat.Escape(o.CouponCode ?? string.Empty),
                o.OrderItems.Sum(i => i.Quantity))));
        var bytes = System.Text.Encoding.UTF8.GetPreamble().Concat(System.Text.Encoding.UTF8.GetBytes(csv)).ToArray();
        return File(bytes, "text/csv", $"orders-{DateTime.Now:yyyyMMdd}.csv");
    }

    // --- Helpers ---
    private static bool IsValidTransition(OrderStatus from, OrderStatus to)
    {
        return (from, to) switch
        {
            (OrderStatus.Pending, OrderStatus.Confirmed) => true,
            (OrderStatus.Pending, OrderStatus.Cancelled) => true,
            (OrderStatus.Confirmed, OrderStatus.Processing) => true,
            (OrderStatus.Confirmed, OrderStatus.Cancelled) => true,
            (OrderStatus.Processing, OrderStatus.Shipped) => true,
            (OrderStatus.Processing, OrderStatus.Cancelled) => true,
            (OrderStatus.Shipped, OrderStatus.Delivered) => true,
            _ => false
        };
    }

    public static string GetStatusName(OrderStatus status) => status switch
    {
        OrderStatus.Pending => "Chờ xử lý",
        OrderStatus.Confirmed => "Đã xác nhận",
        OrderStatus.Processing => "Đang xử lý",
        OrderStatus.Shipped => "Đang giao",
        OrderStatus.Delivered => "Đã giao",
        OrderStatus.Cancelled => "Đã huỷ",
        _ => status.ToString()
    };

    public static string GetStatusBadgeClass(OrderStatus status) => status switch
    {
        OrderStatus.Pending => "bg-warning text-dark",
        OrderStatus.Confirmed => "bg-info text-dark",
        OrderStatus.Processing => "bg-primary",
        OrderStatus.Shipped => "bg-ship",
        OrderStatus.Delivered => "bg-success",
        OrderStatus.Cancelled => "bg-danger",
        _ => "bg-secondary"
    };
}

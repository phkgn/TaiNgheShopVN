using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TaiNgheVN.Core;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Infrastructure.Data;

namespace TaiNgheVN.Web.Controllers;

[Authorize]
public class ReturnsController : Controller
{
    private readonly AppDbContext _db;
    private readonly UserManager<AppUser> _userManager;

    public ReturnsController(AppDbContext db, UserManager<AppUser> userManager)
    {
        _db = db; _userManager = userManager;
    }

    public record ReturnLine(int OrderItemId, int Quantity);

    private static List<ReturnLine> ParseLines(string json)
    {
        try { return JsonSerializer.Deserialize<List<ReturnLine>>(json) ?? new(); }
        catch { return new(); }
    }

    // GET: /Returns — yêu cầu của tôi
    public async Task<IActionResult> Index()
    {
        var user = await _userManager.GetUserAsync(User);
        if (user is null) return Challenge();
        var list = await _db.ReturnRequests
            .Include(r => r.Order)
            .Where(r => r.UserId == user.Id)
            .OrderByDescending(r => r.Id)
            .ToListAsync();
        return View(list);
    }

    // GET: /Returns/Create?orderId=5
    public async Task<IActionResult> Create(int orderId)
    {
        var user = await _userManager.GetUserAsync(User);
        if (user is null) return Challenge();
        var order = await _db.Orders
            .Include(o => o.OrderItems).ThenInclude(oi => oi.Product)
            .FirstOrDefaultAsync(o => o.Id == orderId && o.UserId == user.Id);
        if (order is null) return NotFound();
        var deliveredAt = await GetDeliveredAtAsync(order.Id, order.OrderDate);
        var (ok, msg) = CheckEligible(order, deliveredAt);
        if (!ok) { TempData["Error"] = msg; return RedirectToAction("OrderDetails", "Account", new { id = orderId }); }
        ViewBag.IdempotencyKey = Guid.NewGuid().ToString("N");
        return View(order);
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Create(int orderId, Dictionary<int, int>? qty, string reason, string? idempotencyKey = null)
    {
        var user = await _userManager.GetUserAsync(User);
        if (user is null) return Challenge();
        if (string.IsNullOrWhiteSpace(reason) || reason.Trim().Length < 10)
        {
            TempData["Error"] = "Vui lòng ghi lý do đổi trả (tối thiểu 10 ký tự).";
            return RedirectToAction(nameof(Create), new { orderId });
        }

        idempotencyKey = idempotencyKey?.Trim();
        if (idempotencyKey is { Length: 0 }) idempotencyKey = null;
        if (idempotencyKey is { Length: > 64 })
        {
            TempData["Error"] = "Mã biểu mẫu không hợp lệ. Vui lòng tải lại trang và thử lại.";
            return RedirectToAction(nameof(Create), new { orderId });
        }

        // BEGIN IMMEDIATE trên SQLite: khóa ghi được lấy trước khi đọc prior,
        // nên request thứ hai phải chờ request đầu commit rồi mới đọc lại tổng SL.
        var relational = _db.Database.IsRelational();
        await using var tx = relational
            ? await _db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable)
            : null;
        try
        {
            var order = await _db.Orders
                .Include(o => o.OrderItems)
                .FirstOrDefaultAsync(o => o.Id == orderId && o.UserId == user.Id);
            if (order is null)
            {
                if (tx is not null) await tx.RollbackAsync();
                return NotFound();
            }
            var deliveredAt = await GetDeliveredAtAsync(order.Id, order.OrderDate);
            var (ok, msg) = CheckEligible(order, deliveredAt);
            if (!ok)
            {
                if (tx is not null) await tx.RollbackAsync();
                TempData["Error"] = msg;
                return RedirectToAction("OrderDetails", "Account", new { id = orderId });
            }

            // Idempotency: cùng form key đã tạo request cho đơn này → không tạo lần nữa.
            if (idempotencyKey is not null)
            {
                var existing = await _db.ReturnRequests.AsNoTracking()
                    .Where(r => r.UserId == user.Id && r.IdempotencyKey == idempotencyKey)
                    .Select(r => new { r.OrderId })
                    .FirstOrDefaultAsync();
                if (existing is not null)
                {
                    if (tx is not null) await tx.RollbackAsync();
                    if (existing.OrderId == orderId)
                    {
                        TempData["Success"] = "Yêu cầu đổi trả đã được gửi trước đó.";
                        return RedirectToAction(nameof(Index));
                    }
                    TempData["Error"] = "Mã biểu mẫu đã được dùng cho đơn hàng khác. Vui lòng tải lại trang.";
                    return RedirectToAction(nameof(Create), new { orderId });
                }
            }

            // Trừ các món đã yêu cầu trước đó (chưa bị từ chối), đọc trong write transaction.
            var priorJson = await _db.ReturnRequests.AsNoTracking()
                .Where(r => r.OrderId == orderId && r.Status != ReturnStatus.Rejected)
                .Select(r => r.ItemsJson)
                .ToListAsync();
            var priorQty = new Dictionary<int, long>();
            foreach (var json in priorJson)
                foreach (var l in ParseLines(json))
                {
                    if (l.Quantity <= 0) continue;
                    priorQty[l.OrderItemId] = priorQty.GetValueOrDefault(l.OrderItemId) + l.Quantity;
                }

            var lines = new List<ReturnLine>();
            foreach (var oi in order.OrderItems)
            {
                if (qty is null || !qty.TryGetValue(oi.Id, out var q) || q <= 0) continue;
                var remaining = (long)oi.Quantity - priorQty.GetValueOrDefault(oi.Id);
                if (q > remaining)
                {
                    if (tx is not null) await tx.RollbackAsync();
                    TempData["Error"] = $"Số lượng đổi trả vượt quá số lượng còn lại có thể đổi trả (còn lại {Math.Max(0L, remaining)}/{oi.Quantity}).";
                    return RedirectToAction(nameof(Create), new { orderId });
                }
                lines.Add(new ReturnLine(oi.Id, q));
            }
            if (lines.Count == 0)
            {
                if (tx is not null) await tx.RollbackAsync();
                TempData["Error"] = "Chưa chọn món nào để đổi trả.";
                return RedirectToAction(nameof(Create), new { orderId });
            }

            _db.ReturnRequests.Add(new ReturnRequest
            {
                OrderId = orderId,
                UserId = user.Id,
                ItemsJson = JsonSerializer.Serialize(lines),
                Reason = reason.Trim(),
                Status = ReturnStatus.Pending,
                IdempotencyKey = idempotencyKey
            });
            await _db.SaveChangesAsync();
            if (tx is not null) await tx.CommitAsync();
            TempData["Success"] = "Đã gửi yêu cầu đổi trả. Shop sẽ phản hồi trong 24h.";
            return RedirectToAction(nameof(Index));
        }
        catch (DbUpdateException) when (idempotencyKey is not null)
        {
            // Unique index (UserId, IdempotencyKey) fallback: request trùng đã commit trước.
            if (tx is not null) await tx.RollbackAsync();
            _db.ChangeTracker.Clear();
            var existingOrderId = await _db.ReturnRequests.AsNoTracking()
                .Where(r => r.UserId == user.Id && r.IdempotencyKey == idempotencyKey)
                .Select(r => (int?)r.OrderId)
                .FirstOrDefaultAsync();
            if (existingOrderId == orderId)
            {
                TempData["Success"] = "Yêu cầu đổi trả đã được gửi trước đó.";
                return RedirectToAction(nameof(Index));
            }
            TempData["Error"] = "Không thể gửi yêu cầu đổi trả. Vui lòng tải lại trang và thử lại.";
            return RedirectToAction(nameof(Create), new { orderId });
        }
    }

    /// <summary>
    /// Thời điểm giao hàng thực tế: lấy log chuyển sang Delivered gần nhất; nếu đơn cũ
    /// không có log thì fallback OrderDate.
    /// </summary>
    private async Task<DateTime> GetDeliveredAtAsync(int orderId, DateTime orderDate)
    {
        var deliveredLog = await _db.OrderLogs
            .Where(l => l.OrderId == orderId && l.NewStatus == OrderStatus.Delivered)
            .OrderByDescending(l => l.Timestamp)
            .Select(l => (DateTime?)l.Timestamp)
            .FirstOrDefaultAsync();
        return (deliveredLog ?? orderDate).AsUtc();
    }

    internal static (bool ok, string msg) CheckEligible(Order order, DateTime? deliveredAtUtc = null)
    {
        if (order.Status != OrderStatus.Delivered)
            return (false, "Chỉ đổi trả đơn đã giao thành công.");
        // Tính 7 ngày từ ngày giao hàng thực tế (log Delivered), không phải ngày đặt
        var start = (deliveredAtUtc ?? order.OrderDate).AsUtc();
        if ((DateTime.UtcNow - start).TotalDays > 7)
            return (false, "Đã quá 7 ngày kể từ ngày nhận hàng — không còn đổi trả.");
        return (true, "");
    }
}

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Web.Services;

namespace TaiNgheVN.Web.Controllers;

/// <summary>
/// Một dòng sản phẩm trong form tạo return, kèm số lượng đã yêu cầu trước đó và
/// số lượng còn có thể đổi trả (đã mua − prior chưa bị từ chối).
/// </summary>
public sealed record ReturnCreateLine(
    int OrderItemId,
    string ProductName,
    string? VariantInfo,
    long UnitPrice,
    int PurchasedQty,
    long PriorRequestedQty,
    int RemainingQty)
{
    public bool CanReturn => RemainingQty > 0;
}

public sealed record ReturnCreatePriorItem(int OrderItemId, string ProductName, int Quantity);

public sealed record ReturnCreatePriorRequest(
    int Id,
    ReturnStatus Status,
    DateTime RequestedAt,
    IReadOnlyList<ReturnCreatePriorItem> Lines);

public sealed record ReturnCreateViewModel(
    int OrderId,
    IReadOnlyList<ReturnCreateLine> Lines,
    IReadOnlyList<ReturnCreatePriorRequest> PriorRequests);

[Authorize]
public class ReturnsController : Controller
{
    private readonly AppDbContext _db;
    private readonly UserManager<AppUser> _userManager;

    public ReturnsController(AppDbContext db, UserManager<AppUser> userManager)
    {
        _db = db; _userManager = userManager;
    }

    // SSOT cho việc cộng dồn SL đã yêu cầu trước đó: dùng chung cho GET (hiển thị
    // remaining trên form) và POST (validate overflow trong transaction).
    private static Dictionary<int, long> SumPriorQuantities(IEnumerable<ReturnRequest> priorRequests)
    {
        var priorQty = new Dictionary<int, long>();
        foreach (var req in priorRequests)
        {
            foreach (var item in req.Items)
            {
                if (item.Quantity <= 0) continue;
                priorQty[item.OrderItemId] = priorQty.GetValueOrDefault(item.OrderItemId) + item.Quantity;
            }
        }
        return priorQty;
    }

    private static List<ReturnCreatePriorRequest> BuildPriorRequests(
        IEnumerable<ReturnRequest> priorRequests,
        IReadOnlyDictionary<int, string> productNames)
    {
        return priorRequests
            .OrderByDescending(r => r.Id)
            .Select(r => new ReturnCreatePriorRequest(
                r.Id,
                r.Status,
                r.RequestedAt,
                r.Items
                    .Where(l => l.Quantity > 0)
                    .Select(l => new ReturnCreatePriorItem(
                        l.OrderItemId,
                        productNames.GetValueOrDefault(l.OrderItemId, "Sản phẩm"),
                        l.Quantity))
                    .ToList()))
            .ToList();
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
        var eligibility = await ReturnEligibilityService.EvaluateAsync(_db, order);
        if (!eligibility.IsEligible)
        {
            TempData["Error"] = eligibility.Message;
            return RedirectToAction("OrderDetails", "Account", new { id = orderId });
        }

        // Cùng quy tắc với POST: các request chưa bị Rejected (Pending/Approved/Completed)
        // đã chiếm số lượng đã mua; form chỉ được phép chọn tối đa phần còn lại.
        var priorRequests = await _db.ReturnRequests.AsNoTracking()
            .Include(r => r.Items)
            .Where(r => r.OrderId == orderId)
            .OrderByDescending(r => r.Id)
            .ToListAsync();
        var priorQty = SumPriorQuantities(
            priorRequests.Where(r => r.Status != ReturnStatus.Rejected));

        var lines = order.OrderItems
            .OrderBy(oi => oi.Id)
            .Select(oi =>
            {
                var prior = priorQty.GetValueOrDefault(oi.Id);
                var remaining = (int)Math.Max(0L, (long)oi.Quantity - prior);
                var productName = !string.IsNullOrWhiteSpace(oi.ProductName)
                    ? oi.ProductName
                    : oi.Product?.Name ?? "Sản phẩm";
                return new ReturnCreateLine(
                    oi.Id,
                    productName,
                    oi.VariantInfo,
                    oi.UnitPrice,
                    oi.Quantity,
                    prior,
                    remaining);
            })
            .ToList();
        var productNames = lines.ToDictionary(l => l.OrderItemId, l => l.ProductName);
        var priorRequestsView = BuildPriorRequests(priorRequests, productNames);

        ViewBag.IdempotencyKey = Guid.NewGuid().ToString("N");
        return View(new ReturnCreateViewModel(orderId, lines, priorRequestsView));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Create(int orderId, Dictionary<int, int>? qty, string reason, string? idempotencyKey = null)
    {
        var user = await _userManager.GetUserAsync(User);
        if (user is null) return Challenge();
        var trimmedReason = reason?.Trim() ?? string.Empty;
        if (trimmedReason.Length < 10)
        {
            const string message = "Vui lòng ghi lý do đổi trả (tối thiểu 10 ký tự).";
            ModelState.AddModelError(nameof(reason), message);
            TempData["Error"] = message;
            return RedirectToAction(nameof(Create), new { orderId });
        }
        if (trimmedReason.Length > ReturnRequest.ReasonMaxLength)
        {
            var message = $"Lý do đổi trả tối đa {ReturnRequest.ReasonMaxLength} ký tự.";
            ModelState.AddModelError(nameof(reason), message);
            TempData["Error"] = message;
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
                .Include(o => o.OrderItems).ThenInclude(oi => oi.Product)
                .FirstOrDefaultAsync(o => o.Id == orderId && o.UserId == user.Id);
            if (order is null)
            {
                if (tx is not null) await tx.RollbackAsync();
                return NotFound();
            }
            var eligibility = await ReturnEligibilityService.EvaluateAsync(_db, order);
            if (!eligibility.IsEligible)
            {
                if (tx is not null) await tx.RollbackAsync();
                TempData["Error"] = eligibility.Message;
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
            var priorRequests = await _db.ReturnRequests.AsNoTracking()
                .Include(r => r.Items)
                .Where(r => r.OrderId == orderId && r.Status != ReturnStatus.Rejected)
                .ToListAsync();
            var priorQty = SumPriorQuantities(priorRequests);

            var items = new List<ReturnRequestItem>();
            foreach (var oi in order.OrderItems)
            {
                if (qty is null || !qty.TryGetValue(oi.Id, out var q) || q <= 0) continue;
                var remaining = Math.Max(0L, (long)oi.Quantity - priorQty.GetValueOrDefault(oi.Id));
                if (q > remaining)
                {
                    if (tx is not null) await tx.RollbackAsync();
                    var productName = !string.IsNullOrWhiteSpace(oi.ProductName)
                        ? oi.ProductName
                        : oi.Product?.Name ?? "Sản phẩm";
                    TempData["Error"] = $"Số lượng đổi trả của \"{productName}\" vượt quá số lượng còn lại có thể đổi trả (còn lại {remaining}/{oi.Quantity}).";
                    return RedirectToAction(nameof(Create), new { orderId });
                }
                items.Add(new ReturnRequestItem { OrderItemId = oi.Id, Quantity = q });
            }
            if (items.Count == 0)
            {
                if (tx is not null) await tx.RollbackAsync();
                TempData["Error"] = "Chưa chọn món nào để đổi trả.";
                return RedirectToAction(nameof(Create), new { orderId });
            }

            _db.ReturnRequests.Add(new ReturnRequest
            {
                OrderId = orderId,
                UserId = user.Id,
                Items = items,
                Reason = trimmedReason,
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
}

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Web.Services;

namespace TaiNgheVN.Web.Areas.Admin.Controllers;

[Area("Admin")]
[Authorize(Roles = "Admin,Manager")]
public class InventoryController : Controller
{
    private readonly AppDbContext _db;
    private readonly StockService _stock;
    private readonly AuditLogger _audit;

    public InventoryController(AppDbContext db, StockService stock, AuditLogger audit)
    {
        _db = db; _stock = stock; _audit = audit;
    }

    private string CurrentUserId() => User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value ?? "";
    private string CurrentUserName() => User.Identity?.Name ?? "Admin";

    // GET: /Admin/Inventory — lịch sử biến động kho + cảnh báo
    public async Task<IActionResult> Index(int? productId, StockChangeType? type, int page = 1)
    {
        const int size = 20;
        var q = _db.StockLogs.Include(s => s.Product).Include(s => s.Variant).AsQueryable();
        if (productId.HasValue) q = q.Where(s => s.ProductId == productId.Value);
        if (type.HasValue) q = q.Where(s => s.Type == type.Value);
        var total = await q.CountAsync();
        var logs = await q.OrderByDescending(s => s.Id).Skip((page - 1) * size).Take(size).ToListAsync();
        ViewBag.Products = await _db.Products.Include(p => p.Variants).OrderBy(p => p.Name).ToListAsync();
        ViewBag.LowStock = await _stock.GetLowStockAsync();
        ViewBag.Threshold = StockService.LowStockThreshold;
        ViewBag.Total = total; ViewBag.Page = page;
        ViewBag.TotalPages = Math.Max(1, (int)Math.Ceiling(total / (double)size));
        ViewBag.FilterProduct = productId; ViewBag.FilterType = type;
        return View(logs);
    }

    // GET: /Admin/Inventory/PurchaseOrders
    public async Task<IActionResult> PurchaseOrders()
    {
        var list = await _db.PurchaseOrders.Include(p => p.Items).ThenInclude(i => i.Product)
            .OrderByDescending(p => p.Id).ToListAsync();
        return View(list);
    }

    // GET: /Admin/Inventory/CreatePO
    public async Task<IActionResult> CreatePO()
    {
        ViewBag.Products = await _db.Products.Include(p => p.Variants).OrderBy(p => p.Name).ToListAsync();
        return View(new PurchaseOrder { SupplierName = "" });
    }

    // POST: /Admin/Inventory/CreatePO — tạo phiếu Draft (Manager được tạo, chỉ Admin được duyệt)
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> CreatePO(string supplierName, string? note, List<int>? productIds, List<int>? variantIds, List<int>? quantities, List<long>? costPrices)
    {
        if (string.IsNullOrWhiteSpace(supplierName)) { TempData["Error"] = "Tên NCC là bắt buộc."; return RedirectToAction(nameof(CreatePO)); }
        productIds ??= new List<int>();
        variantIds ??= new List<int>();
        quantities ??= new List<int>();
        costPrices ??= new List<long>();

        var requestedProductIds = productIds
            .Select((id, i) => (Id: id, Qty: i < quantities.Count ? quantities[i] : 0))
            .Where(x => x.Id > 0 && x.Qty > 0)
            .Select(x => x.Id)
            .Distinct()
            .ToList();
        var productsById = await _db.Products.Include(p => p.Variants)
            .Where(p => requestedProductIds.Contains(p.Id))
            .ToDictionaryAsync(p => p.Id);

        var po = new PurchaseOrder
        {
            SupplierName = supplierName.Trim(), Note = note,
            CreatedBy = CurrentUserName(), CreatedById = CurrentUserId()
        };
        for (int i = 0; i < productIds.Count; i++)
        {
            var qty = i < quantities.Count ? quantities[i] : 0;
            if (productIds[i] <= 0 || qty <= 0) continue;
            var productId = productIds[i];
            if (!productsById.TryGetValue(productId, out var product))
            {
                TempData["Error"] = $"Sản phẩm #{productId} không tồn tại.";
                return RedirectToAction(nameof(CreatePO));
            }
            var variantId = i < variantIds.Count ? variantIds[i] : 0;
            if (product.Variants.Count > 0)
            {
                if (variantId <= 0)
                {
                    TempData["Error"] = $"Sản phẩm \"{product.Name}\" có biến thể — vui lòng chọn biến thể cụ thể.";
                    return RedirectToAction(nameof(CreatePO));
                }
                if (!product.Variants.Any(v => v.Id == variantId))
                {
                    TempData["Error"] = $"Biến thể #{variantId} không thuộc sản phẩm \"{product.Name}\".";
                    return RedirectToAction(nameof(CreatePO));
                }
            }
            else if (variantId != 0)
            {
                TempData["Error"] = $"Sản phẩm \"{product.Name}\" không có biến thể #{variantId}.";
                return RedirectToAction(nameof(CreatePO));
            }
            po.Items.Add(new PurchaseOrderItem
            {
                ProductId = productId,
                VariantId = variantId,
                Quantity = qty,
                CostPrice = i < costPrices.Count ? Math.Max(0, costPrices[i]) : 0
            });
        }
        if (po.Items.Count == 0) { TempData["Error"] = "Phiếu phải có ít nhất 1 dòng hàng SL > 0."; return RedirectToAction(nameof(CreatePO)); }
        po.TotalQty = po.Items.Sum(x => x.Quantity);
        po.TotalCost = po.Items.Sum(x => x.Quantity * x.CostPrice);
        _db.PurchaseOrders.Add(po);
        await _db.SaveChangesAsync();
        await _audit.LogAsync("Create", "PurchaseOrder", po.Id.ToString(), null,
            new { po.SupplierName, po.TotalQty, po.TotalCost }, CurrentUserId(), CurrentUserName());
        TempData["Success"] = $"Tạo phiếu nhập #{po.Id} (nháp) thành công!";
        return RedirectToAction(nameof(PurchaseOrders));
    }

    // POST: /Admin/Inventory/CompletePO/5 — chỉ Admin (nhập kho thật + StockLog Import)
    [HttpPost, ValidateAntiForgeryToken]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> CompletePO(int id)
    {
        var po = await _db.PurchaseOrders.Include(p => p.Items).FirstOrDefaultAsync(p => p.Id == id);
        if (po is null) return NotFound();
        if (po.Status != PurchaseOrderStatus.Draft) { TempData["Error"] = "Phiếu đã xử lý rồi."; return RedirectToAction(nameof(PurchaseOrders)); }
        await using var tx = await _db.Database.BeginTransactionAsync();
        try
        {
            await _stock.ImportFromPOAsync(po, CurrentUserName(), CurrentUserId());
        }
        catch (InvalidOperationException ex)
        {
            await tx.RollbackAsync();
            TempData["Error"] = ex.Message;
            return RedirectToAction(nameof(PurchaseOrders));
        }
        catch
        {
            await tx.RollbackAsync();
            TempData["Error"] = "Lỗi nhập kho.";
            return RedirectToAction(nameof(PurchaseOrders));
        }
        try
        {
            po.Status = PurchaseOrderStatus.Completed;
            po.CompletedAt = DateTime.UtcNow;
            await _db.SaveChangesAsync();
            await tx.CommitAsync();
        }
        catch
        {
            await tx.RollbackAsync();
            TempData["Error"] = "Lỗi nhập kho.";
            return RedirectToAction(nameof(PurchaseOrders));
        }
        await _audit.LogAsync("Import", "PurchaseOrder", po.Id.ToString(), new { Status = "Draft" },
            new { Status = "Completed", po.TotalQty }, CurrentUserId(), CurrentUserName());
        TempData["Success"] = $"Đã nhập kho phiếu #{id} (+{po.TotalQty} sp).";
        return RedirectToAction(nameof(PurchaseOrders));
    }

    [HttpPost, ValidateAntiForgeryToken]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> CancelPO(int id)
    {
        var po = await _db.PurchaseOrders.FindAsync(id);
        if (po is null) return NotFound();
        if (po.Status != PurchaseOrderStatus.Draft) { TempData["Error"] = "Chỉ hủy phiếu nháp."; return RedirectToAction(nameof(PurchaseOrders)); }
        po.Status = PurchaseOrderStatus.Cancelled;
        await _db.SaveChangesAsync();
        await _audit.LogStatusChangeAsync("PurchaseOrder", id.ToString(), "Draft", "Cancelled", CurrentUserId(), CurrentUserName());
        TempData["Success"] = $"Đã hủy phiếu #{id}.";
        return RedirectToAction(nameof(PurchaseOrders));
    }

    // POST: /Admin/Inventory/Adjust — điều chỉnh thủ công (Admin only)
    [HttpPost, ValidateAntiForgeryToken]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> Adjust(int productId, int variantId, int newStock, string? note)
    {
        if (newStock < 0) { TempData["Error"] = "Tồn kho không được âm."; return RedirectToAction(nameof(Index)); }
        await _stock.AdjustAsync(productId, variantId, newStock, CurrentUserName(), CurrentUserId(), note);
        await _db.SaveChangesAsync();
        await _audit.LogAsync("Update", "Product", productId.ToString(),
            new { ProductId = productId, VariantId = variantId }, new { NewStock = newStock, Note = note }, CurrentUserId(), CurrentUserName());
        TempData["Success"] = "Đã điều chỉnh tồn kho + ghi log.";
        return RedirectToAction(nameof(Index), new { productId });
    }
}

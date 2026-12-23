using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TaiNgheVN.Core;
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
        var pager = AdminPagination.Create(page, total, size);
        var logs = await q.OrderByDescending(s => s.Id).Skip(pager.Skip).Take(size).ToListAsync();
        ViewBag.Products = await _db.Products.Include(p => p.Variants).OrderBy(p => p.Name).ToListAsync();
        ViewBag.LowStock = await _stock.GetLowStockAsync();
        ViewBag.Threshold = StockService.LowStockThreshold;
        ViewBag.Total = pager.TotalCount; ViewBag.Page = pager.Page; ViewBag.CurrentPage = pager.Page;
        ViewBag.TotalPages = pager.TotalPages;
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
        supplierName = supplierName.Trim();
        note = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
        if (supplierName.Length > PurchaseOrder.SupplierNameMaxLength)
        {
            TempData["Error"] = $"Tên nhà cung cấp tối đa {PurchaseOrder.SupplierNameMaxLength} ký tự.";
            return RedirectToAction(nameof(CreatePO));
        }
        if (note is not null && note.Length > PurchaseOrder.NoteMaxLength)
        {
            TempData["Error"] = $"Ghi chú phiếu nhập tối đa {PurchaseOrder.NoteMaxLength} ký tự.";
            return RedirectToAction(nameof(CreatePO));
        }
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
            SupplierName = supplierName, Note = note,
            CreatedBy = TextLimit.Truncate(CurrentUserName(), PurchaseOrder.CreatedByMaxLength),
            CreatedById = CurrentUserId()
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
                VariantId = variantId > 0 ? variantId : null,
                Quantity = qty,
                CostPrice = i < costPrices.Count ? Math.Max(0, costPrices[i]) : 0
            });
        }
        if (po.Items.Count == 0) { TempData["Error"] = "Phiếu phải có ít nhất 1 dòng hàng SL > 0."; return RedirectToAction(nameof(CreatePO)); }
        po.TotalQty = po.Items.Sum(x => x.Quantity);
        po.TotalCost = po.Items.Sum(x => x.Quantity * x.CostPrice);

        // Transaction bao trọn PO + AuditLog: SaveChanges lần 1 lấy Id sinh tự động (trong tx),
        // rồi ghi AuditLog với EntityId = po.Id thật và SaveChanges lần 2 trước khi commit.
        // Lỗi audit sẽ rollback cả PurchaseOrder (không có orphan business row).
        var relational = _db.Database.IsRelational();
        await using var tx = relational
            ? await _db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable)
            : null;
        _db.PurchaseOrders.Add(po);
        await _db.SaveChangesAsync();
        _audit.AddLog("Create", "PurchaseOrder", po.Id.ToString(), null,
            new { po.SupplierName, po.TotalQty, po.TotalCost }, CurrentUserId(), CurrentUserName());
        await _db.SaveChangesAsync();
        if (tx is not null) await tx.CommitAsync();

        TempData["Success"] = $"Tạo phiếu nhập #{po.Id} (nháp) thành công!";
        return RedirectToAction(nameof(PurchaseOrders));
    }

    // GET: /Admin/Inventory/CompletePO — POST-only; GET probe trả 404 thay vì 405 lộ Allow: POST
    [HttpGet]
    public IActionResult CompletePO() => NotFound();

    // POST: /Admin/Inventory/CompletePO/5 — chỉ Admin (nhập kho thật + StockLog Import)
    // Transaction + conditional UPDATE (Draft -> Completed) bảo đảm chỉ một request thắng;
    // mọi dòng PO được validate trước khi mutate, lỗi sẽ rollback toàn bộ (không nhập một phần).
    [HttpPost, ValidateAntiForgeryToken]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> CompletePO(int id)
    {
        var po = await _db.PurchaseOrders.AsNoTracking()
            .Include(p => p.Items)
            .FirstOrDefaultAsync(p => p.Id == id);
        if (po is null) return NotFound();
        if (po.Status != PurchaseOrderStatus.Draft)
        {
            TempData["Error"] = "Phiếu đã xử lý rồi.";
            return RedirectToAction(nameof(PurchaseOrders));
        }

        var importedQty = po.Items.Sum(i => i.Quantity);
        var relational = _db.Database.IsRelational();
        await using var tx = relational
            ? await _db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable)
            : null;
        try
        {
            var completedAt = DateTime.UtcNow;

            if (relational)
            {
                var claimed = await _db.PurchaseOrders
                    .Where(p => p.Id == id && p.Status == PurchaseOrderStatus.Draft)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(p => p.Status, PurchaseOrderStatus.Completed)
                        .SetProperty(p => p.CompletedAt, completedAt)
                        .SetProperty(p => p.TotalQty, importedQty));
                if (claimed == 0)
                {
                    await tx!.RollbackAsync();
                    _db.ChangeTracker.Clear();
                    TempData["Error"] = "Phiếu đã xử lý rồi.";
                    return RedirectToAction(nameof(PurchaseOrders));
                }
            }
            else
            {
                var tracked = await _db.PurchaseOrders
                    .Include(p => p.Items)
                    .FirstOrDefaultAsync(p => p.Id == id);
                if (tracked is null || tracked.Status != PurchaseOrderStatus.Draft)
                {
                    TempData["Error"] = "Phiếu đã xử lý rồi.";
                    return RedirectToAction(nameof(PurchaseOrders));
                }
                tracked.Status = PurchaseOrderStatus.Completed;
                tracked.CompletedAt = completedAt;
                tracked.TotalQty = importedQty;
            }

            await _stock.ImportFromPOAsync(po, CurrentUserName(), CurrentUserId());
            // Audit nằm trong cùng transaction/SaveChanges với StockLog + Product + PO.
            _audit.AddLog("Import", "PurchaseOrder", po.Id.ToString(), new { Status = "Draft" },
                new { Status = "Completed", TotalQty = importedQty }, CurrentUserId(), CurrentUserName());
            await _db.SaveChangesAsync();
            if (tx is not null) await tx.CommitAsync();
        }
        catch (InvalidOperationException ex)
        {
            if (tx is not null) await tx.RollbackAsync();
            _db.ChangeTracker.Clear();
            TempData["Error"] = ex.Message;
            return RedirectToAction(nameof(PurchaseOrders));
        }
        catch
        {
            if (tx is not null) await tx.RollbackAsync();
            _db.ChangeTracker.Clear();
            TempData["Error"] = "Lỗi nhập kho.";
            return RedirectToAction(nameof(PurchaseOrders));
        }

        // ISSUE-CATALOG-016: invalidate sau commit để request suggest đang đọc dở không thể
        // ghi đè kết quả cũ vào cache sau khi phiếu nhập đã commit.
        CatalogSuggestCache.Invalidate(HttpContext);
        TempData["Success"] = $"Đã nhập kho phiếu #{id} (+{importedQty} sp).";
        return RedirectToAction(nameof(PurchaseOrders));
    }

    // GET: /Admin/Inventory/CancelPO — POST-only; GET probe trả 404 thay vì 405 lộ Allow: POST
    [HttpGet]
    public IActionResult CancelPO() => NotFound();

    [HttpPost, ValidateAntiForgeryToken]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> CancelPO(int id)
    {
        var po = await _db.PurchaseOrders.AsNoTracking().FirstOrDefaultAsync(p => p.Id == id);
        if (po is null) return NotFound();
        if (po.Status != PurchaseOrderStatus.Draft)
        {
            TempData["Error"] = "Chỉ hủy phiếu nháp.";
            return RedirectToAction(nameof(PurchaseOrders));
        }

        var relational = _db.Database.IsRelational();
        await using var tx = relational
            ? await _db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable)
            : null;

        if (relational)
        {
            var updated = await _db.PurchaseOrders
                .Where(p => p.Id == id && p.Status == PurchaseOrderStatus.Draft)
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.Status, PurchaseOrderStatus.Cancelled));
            if (updated == 0)
            {
                if (tx is not null) await tx.RollbackAsync();
                _db.ChangeTracker.Clear();
                TempData["Error"] = "Phiếu đã xử lý rồi.";
                return RedirectToAction(nameof(PurchaseOrders));
            }
        }
        else
        {
            var tracked = await _db.PurchaseOrders.FirstOrDefaultAsync(p => p.Id == id);
            if (tracked is null) return NotFound();
            if (tracked.Status != PurchaseOrderStatus.Draft)
            {
                TempData["Error"] = "Chỉ hủy phiếu nháp.";
                return RedirectToAction(nameof(PurchaseOrders));
            }
            tracked.Status = PurchaseOrderStatus.Cancelled;
        }

        // Audit nằm trong cùng transaction với ExecuteUpdate/status update.
        _audit.AddStatusChange("PurchaseOrder", id.ToString(), "Draft", "Cancelled", CurrentUserId(), CurrentUserName());
        await _db.SaveChangesAsync();
        if (tx is not null) await tx.CommitAsync();

        TempData["Success"] = $"Đã hủy phiếu #{id}.";
        return RedirectToAction(nameof(PurchaseOrders));
    }

    // GET: /Admin/Inventory/Adjust — POST-only; GET probe trả 404 thay vì 405 lộ Allow: POST
    [HttpGet]
    public IActionResult Adjust() => NotFound();

    // POST: /Admin/Inventory/Adjust — điều chỉnh thủ công (Admin only)
    [HttpPost, ValidateAntiForgeryToken]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> Adjust(int productId, int variantId, int newStock, string? note)
    {
        if (newStock < 0) { TempData["Error"] = "Tồn kho không được âm."; return RedirectToAction(nameof(Index)); }
        note = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
        if (note is not null && note.Length > StockLog.NoteMaxLength)
        {
            TempData["Error"] = $"Ghi chú điều chỉnh tối đa {StockLog.NoteMaxLength} ký tự.";
            return RedirectToAction(nameof(Index));
        }

        var relational = _db.Database.IsRelational();
        await using var tx = relational
            ? await _db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable)
            : null;
        StockAdjustResult adjusted;
        try
        {
            adjusted = await _stock.AdjustAsync(productId, variantId, newStock, CurrentUserName(), CurrentUserId(), note);
            // Audit cùng SaveChanges/transaction với StockLog + tồn kho, dùng old/new thực tế
            // đã áp dụng từ StockService (không echo giá trị request).
            _audit.AddLog("Update", "Product", adjusted.ProductId.ToString(),
                new
                {
                    ProductId = adjusted.ProductId,
                    VariantId = adjusted.VariantId,
                    OldStock = adjusted.OldStock,
                    OldProductStock = adjusted.OldProductStock
                },
                new
                {
                    ProductId = adjusted.ProductId,
                    VariantId = adjusted.VariantId,
                    NewStock = adjusted.NewStock,
                    NewProductStock = adjusted.NewProductStock,
                    Note = note
                },
                CurrentUserId(), CurrentUserName());
            await _db.SaveChangesAsync();
            if (tx is not null) await tx.CommitAsync();
        }
        catch (InvalidOperationException ex)
        {
            if (tx is not null) await tx.RollbackAsync();
            _db.ChangeTracker.Clear();
            TempData["Error"] = ex.Message;
            return RedirectToAction(nameof(Index), new { productId });
        }
        catch
        {
            if (tx is not null) await tx.RollbackAsync();
            _db.ChangeTracker.Clear();
            throw;
        }
        // ISSUE-CATALOG-016: invalidate sau commit tồn kho mới.
        CatalogSuggestCache.Invalidate(HttpContext);
        TempData["Success"] = "Đã điều chỉnh tồn kho + ghi log.";
        return RedirectToAction(nameof(Index), new { productId });
    }
}

using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using TaiNgheVN.Core;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Infrastructure.Data;

namespace TaiNgheVN.Web.Services;

/// <summary>
/// Kết quả điều chỉnh tồn kho thủ công: old/new thực tế của đơn vị tồn được điều chỉnh
/// (variant nếu VariantId &gt; 0, ngược lại Product) và của Product.Stock sau khi sync.
/// </summary>
public sealed record StockAdjustResult(
    int ProductId,
    int VariantId,
    int OldStock,
    int NewStock,
    int OldProductStock,
    int NewProductStock);

/// <summary>
/// Ngưỡng + nghiệp vụ kho tập trung (SSOT cho Dashboard/Products/Inventory/Reports/UI).
/// Một đơn vị tồn là variant khi sản phẩm có biến thể, ngược lại là Product.Stock;
/// sắp hết hàng nghĩa là stock &lt; <see cref="LowStockThreshold"/> (khớp DB-002 EffectiveStock).
/// </summary>
public class StockService
{
    public const int LowStockThreshold = 5;

    private readonly AppDbContext _db;
    private readonly IMemoryCache? _cache;

    public StockService(AppDbContext db, IMemoryCache? cache = null)
    {
        _db = db;
        _cache = cache;
    }

    /// <summary>
    /// ISSUE-CATALOG-016: mọi thay đổi tồn kho làm EffectiveStock trong suggest đổi giá trị;
    /// invalidate cache suggest (nếu có IMemoryCache được DI inject). Caller ghi DB sau đó
    /// cũng invalidate lại sau commit để đóng cửa sổ stale-repopulation.
    /// </summary>
    private void InvalidateSuggestCache() => CatalogSuggestCache.Invalidate(_cache);

    public static bool IsLowStock(int stock) => stock < LowStockThreshold;

    public static bool IsOutOfStock(int stock) => stock <= 0;

    /// <summary>Có ít nhất một đơn vị tồn dưới ngưỡng cảnh báo (variant nếu có variant).</summary>
    public static bool HasLowStockAlert(Product product, int? threshold = null)
        => product.HasLowStockUnit(threshold ?? LowStockThreshold);

    /// <summary>Expression cảnh báo dùng chung cho Dashboard/Inventory/query (EF-translatable).</summary>
    public static Expression<Func<Product, bool>> LowStockAlertExpression(int? threshold = null)
        => Product.LowStockAlertExpression(threshold ?? LowStockThreshold);

    /// <summary>
    /// Expression filter "Sắp hết hàng" dùng chung cho Admin Products: còn tồn khả dụng
    /// nhưng có ít nhất một đơn vị tồn dưới ngưỡng.
    /// </summary>
    public static Expression<Func<Product, bool>> LowStockFilterExpression(int? threshold = null)
        => Product.LowStockFilterExpression(threshold ?? LowStockThreshold);

    /// <summary>
    /// Sinh ConcurrencyStamp mới cho Product mỗi khi tồn kho thay đổi (kể cả qua variant),
    /// để form Edit cũ không thể ghi đè tồn kho vừa bán/nhập/điều chỉnh/hoàn.
    /// </summary>
    private static string NewConcurrencyStamp() => Guid.NewGuid().ToString();

    public async Task<List<Product>> GetLowStockAsync(int? threshold = null)
    {
        var t = threshold ?? LowStockThreshold;
        return await _db.Products
            .Include(p => p.Variants)
            .Where(Product.LowStockAlertExpression(t))
            .OrderBy(Product.EffectiveStockExpression)
            .ToListAsync();
    }

    public async Task<bool> CanSellAsync(int productId, int variantId, int qty)
    {
        if (qty <= 0) return false;
        if (variantId > 0)
        {
            var v = await _db.ProductVariants.FirstOrDefaultAsync(x => x.Id == variantId && x.ProductId == productId);
            return v is not null && v.Stock >= qty;
        }
        return await _db.Products
            .Where(x => x.Id == productId)
            .Where(Product.StockAtLeast(qty))
            .AnyAsync();
    }

    private void AddLog(int? productId, int? variantId, int change, int oldStock, int newStock,
        StockChangeType type, string? refId, string performedBy, string? userId, string? note)
    {
        _db.StockLogs.Add(new StockLog
        {
            ProductId = productId, VariantId = variantId, ChangeQty = change,
            OldStock = oldStock, NewStock = newStock, Type = type,
            ReferenceId = refId is null ? null : TextLimit.Truncate(refId, StockLog.ReferenceIdMaxLength),
            PerformedBy = TextLimit.Truncate(performedBy, StockLog.PerformedByMaxLength),
            UserId = userId,
            Note = note is null ? null : TextLimit.Truncate(note, StockLog.NoteMaxLength)
        });
    }

    /// <summary>
    /// Chọn biến thể đích khi dòng đơn không còn VariantId hợp lệ nhưng sản phẩm đã có biến thể:
    /// ưu tiên khớp VariantInfo snapshot ("Màu - Tùy chọn"), nếu không có thì chọn biến thể đầu tiên
    /// theo Id để không làm mất số lượng hoàn kho và giữ invariant Product.Stock == SUM(variants).
    /// </summary>
    private static ProductVariant ResolveRestockVariant(Product product, string? variantInfo)
    {
        if (!string.IsNullOrWhiteSpace(variantInfo))
        {
            var info = variantInfo.Trim();
            var byFullInfo = product.Variants.FirstOrDefault(v =>
                string.Equals($"{v.Color} - {v.OptionName}", info, StringComparison.OrdinalIgnoreCase));
            if (byFullInfo is not null) return byFullInfo;
            var byColor = product.Variants.FirstOrDefault(v =>
                string.Equals(v.Color, info, StringComparison.OrdinalIgnoreCase));
            if (byColor is not null) return byColor;
        }
        return product.Variants.OrderBy(v => v.Id).First();
    }

    private async Task ReloadProductWithVariantsAsync(Product product)
    {
        await _db.Entry(product).ReloadAsync();
        await _db.Entry(product).Collection(p => p.Variants).LoadAsync();
        foreach (var trackedVariant in product.Variants.ToList())
            await _db.Entry(trackedVariant).ReloadAsync();
    }

    /// <summary>Trừ kho khi bán (gọi trong transaction của Checkout). Tự ghi StockLog Type=Sale.</summary>
    public async Task<(bool ok, string? error)> DeductForSaleAsync(
        Product product, int variantId, int qty, string orderRef, string performedBy, string? userId)
    {
        if (qty <= 0)
            return (false, "Số lượng sản phẩm không hợp lệ.");

        if (variantId <= 0)
        {
            // Nhánh product-level chỉ hợp lệ khi sản phẩm không có biến thể nào.
            var hasVariants = product.Variants.Count > 0
                || await _db.ProductVariants.AnyAsync(x => x.ProductId == product.Id);
            if (hasVariants)
                return (false, $"\"{product.Name}\" có biến thể — vui lòng chọn biến thể.");
        }

        if (_db.Database.IsRelational())
        {
            if (variantId > 0)
            {
                var affected = await _db.ProductVariants
                    .Where(x => x.Id == variantId && x.ProductId == product.Id && x.Stock >= qty)
                    .ExecuteUpdateAsync(s => s.SetProperty(x => x.Stock, x => x.Stock - qty));
                if (affected == 0)
                {
                    var currentStock = await _db.ProductVariants.AsNoTracking()
                        .Where(x => x.Id == variantId && x.ProductId == product.Id)
                        .Select(x => (int?)x.Stock)
                        .FirstOrDefaultAsync() ?? 0;
                    return (false, $"\"{product.Name}\" không đủ hàng (kho: {currentStock}).");
                }

                await ReloadProductWithVariantsAsync(product);
                var v = product.Variants.FirstOrDefault(x => x.Id == variantId);
                var newV = v?.Stock ?? 0;
                var oldV = newV + qty;
                AddLog(product.Id, variantId, -qty, oldV, newV, StockChangeType.Sale, orderRef, performedBy, userId, $"Bán đơn {orderRef}");
                product.SyncStockFromVariants();
                product.ConcurrencyStamp = NewConcurrencyStamp();
            }
            else
            {
                var newStamp = NewConcurrencyStamp();
                var affected = await _db.Products
                    .Where(x => x.Id == product.Id && x.Stock >= qty)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(x => x.Stock, x => x.Stock - qty)
                        .SetProperty(x => x.ConcurrencyStamp, newStamp));
                if (affected == 0)
                {
                    var currentStock = await _db.Products.AsNoTracking()
                        .Where(x => x.Id == product.Id)
                        .Select(x => (int?)x.Stock)
                        .FirstOrDefaultAsync() ?? 0;
                    return (false, $"\"{product.Name}\" không đủ hàng (kho: {currentStock}).");
                }

                await _db.Entry(product).ReloadAsync();
                var newP = product.Stock;
                var oldP = newP + qty;
                AddLog(product.Id, null, -qty, oldP, newP, StockChangeType.Sale, orderRef, performedBy, userId, $"Bán đơn {orderRef}");
            }
            InvalidateSuggestCache();
            return (true, null);
        }

        await ReloadProductWithVariantsAsync(product);
        if (variantId > 0)
        {
            var v = product.Variants.FirstOrDefault(x => x.Id == variantId);
            if (v is null || v.Stock < qty)
                return (false, $"\"{product.Name}\" không đủ hàng (kho: {v?.Stock ?? 0}).");
            var oldV = v.Stock; v.Stock -= qty;
            AddLog(product.Id, v.Id, -qty, oldV, v.Stock, StockChangeType.Sale, orderRef, performedBy, userId, $"Bán đơn {orderRef}");
            product.SyncStockFromVariants();
            product.ConcurrencyStamp = NewConcurrencyStamp();
        }
        else
        {
            if (product.Stock < qty)
                return (false, $"\"{product.Name}\" không đủ hàng (kho: {product.Stock}).");
            var old = product.Stock; product.Stock -= qty;
            product.ConcurrencyStamp = NewConcurrencyStamp();
            AddLog(product.Id, null, -qty, old, product.Stock, StockChangeType.Sale, orderRef, performedBy, userId, $"Bán đơn {orderRef}");
        }
        InvalidateSuggestCache();
        return (true, null);
    }

    /// <summary>Hoàn kho khi hủy đơn. Tự ghi StockLog Type=CancelReturn.</summary>
    public async Task ReturnOnCancelAsync(Order order, string performedBy, string? userId)
    {
        foreach (var oi in order.OrderItems)
        {
            if (oi.Quantity <= 0) continue;
            var p = await _db.Products.Include(x => x.Variants).FirstOrDefaultAsync(x => x.Id == oi.ProductId);
            if (p is null) continue;
            if (oi.VariantId > 0)
            {
                var v = p.Variants.FirstOrDefault(x => x.Id == oi.VariantId);
                if (v is not null)
                {
                    var oldV = v.Stock; v.Stock += oi.Quantity;
                    AddLog(p.Id, v.Id, oi.Quantity, oldV, v.Stock, StockChangeType.CancelReturn, $"Order#{order.Id}", performedBy, userId, $"Hủy đơn #{order.Id}");
                    p.SyncStockFromVariants();
                }
                else if (p.Variants.Count == 0)
                {
                    // Variant đã bị xóa và sản phẩm không còn variant nào: Product.Stock là SSOT,
                    // hoàn số lượng vào đây để không mất tồn kho.
                    var oldP = p.Stock;
                    p.Stock += oi.Quantity;
                    AddLog(p.Id, null, oi.Quantity, oldP, p.Stock, StockChangeType.CancelReturn, $"Order#{order.Id}", performedBy, userId, $"Hủy đơn #{order.Id} (variant #{oi.VariantId} đã xóa)");
                }
                else
                {
                    // Variant đã bị xóa nhưng SP còn variant khác: hoàn vào variant đích để không mất
                    // số lượng và giữ invariant Product.Stock == SUM(ProductVariant.Stock).
                    var fallback = ResolveRestockVariant(p, oi.VariantInfo);
                    var oldV = fallback.Stock; fallback.Stock += oi.Quantity;
                    AddLog(p.Id, fallback.Id, oi.Quantity, oldV, fallback.Stock, StockChangeType.CancelReturn, $"Order#{order.Id}", performedBy, userId,
                        $"Hủy đơn #{order.Id} (variant #{oi.VariantId} đã xóa — hoàn vào biến thể #{fallback.Id} {fallback.Color} - {fallback.OptionName})");
                    p.SyncStockFromVariants();
                }
            }
            else
            {
                if (p.Variants.Count == 0)
                {
                    var old = p.Stock; p.Stock += oi.Quantity;
                    AddLog(p.Id, null, oi.Quantity, old, p.Stock, StockChangeType.CancelReturn, $"Order#{order.Id}", performedBy, userId, $"Hủy đơn #{order.Id}");
                }
                else
                {
                    // Không có VariantId (đơn cũ của plain product) nhưng SP nay có biến thể: hoàn vào
                    // variant đích thay vì ghi log 0-delta và làm mất số lượng hoàn kho.
                    var fallback = ResolveRestockVariant(p, oi.VariantInfo);
                    var oldV = fallback.Stock; fallback.Stock += oi.Quantity;
                    AddLog(p.Id, fallback.Id, oi.Quantity, oldV, fallback.Stock, StockChangeType.CancelReturn, $"Order#{order.Id}", performedBy, userId,
                        $"Hủy đơn #{order.Id} (không có VariantId — hoàn vào biến thể #{fallback.Id} {fallback.Color} - {fallback.OptionName})");
                    p.SyncStockFromVariants();
                }
            }
            p.ConcurrencyStamp = NewConcurrencyStamp();
        }
        InvalidateSuggestCache();
    }

    /// <summary>
    /// Nhập kho từ PurchaseOrder đã duyệt. Tự ghi StockLog Type=Import.
    /// Sản phẩm có biến thể bắt buộc nhập theo variant cụ thể; dòng "kho chung" (VariantId = null)
    /// chỉ hợp lệ cho sản phẩm không có biến thể. Toàn bộ dòng được validate trước khi mutate
    /// để lỗi giữa chừng không để lại thay đổi dở dang.
    /// </summary>
    /// <exception cref="InvalidOperationException">Dòng phiếu nhập trỏ tới sản phẩm/biến thể không hợp lệ, số lượng không hợp lệ, hoặc phiếu đã được nhập trước đó.</exception>
    public async Task ImportFromPOAsync(PurchaseOrder po, string performedBy, string? userId)
    {
        if (po.Items.Count == 0)
            throw new InvalidOperationException($"Phiếu nhập #{po.Id} không có dòng hàng nào để nhập kho.");

        foreach (var item in po.Items)
        {
            if (item.Quantity <= 0)
                throw new InvalidOperationException(
                    $"Dòng hàng sản phẩm #{item.ProductId} của phiếu nhập #{po.Id} có số lượng không hợp lệ ({item.Quantity}).");
        }

        var reference = $"PO#{po.Id}";
        var alreadyImportedLocally = _db.StockLogs.Local.Any(l =>
            l.Type == StockChangeType.Import && l.ReferenceId == reference);
        if (alreadyImportedLocally || await _db.StockLogs.AsNoTracking().AnyAsync(l =>
                l.Type == StockChangeType.Import && l.ReferenceId == reference))
            throw new InvalidOperationException($"Phiếu nhập #{po.Id} đã được nhập kho trước đó.");

        var activeItems = po.Items.ToList();
        var productIds = activeItems.Select(i => i.ProductId).Distinct().ToList();
        var products = await _db.Products
            .Include(x => x.Variants)
            .Where(x => productIds.Contains(x.Id))
            .ToListAsync();
        var productById = products.ToDictionary(p => p.Id);

        foreach (var item in activeItems)
        {
            if (!productById.TryGetValue(item.ProductId, out var p))
                throw new InvalidOperationException($"Không tìm thấy sản phẩm #{item.ProductId} của phiếu nhập #{po.Id}.");

            if (item.VariantId is < 0)
                throw new InvalidOperationException($"Biến thể #{item.VariantId} không hợp lệ cho sản phẩm \"{p.Name}\".");

            if (item.VariantId is > 0)
            {
                if (!p.Variants.Any(x => x.Id == item.VariantId))
                    throw new InvalidOperationException($"Biến thể #{item.VariantId} không thuộc sản phẩm \"{p.Name}\".");
            }
            else if (p.Variants.Count > 0)
            {
                throw new InvalidOperationException($"Sản phẩm \"{p.Name}\" có biến thể — vui lòng chọn biến thể cụ thể, không nhập kho chung.");
            }
        }

        foreach (var item in activeItems)
        {
            var p = productById[item.ProductId];
            if (item.VariantId is > 0)
            {
                var v = p.Variants.First(x => x.Id == item.VariantId);
                var oldV = v.Stock; v.Stock += item.Quantity;
                AddLog(p.Id, v.Id, item.Quantity, oldV, v.Stock, StockChangeType.Import, $"PO#{po.Id}", performedBy, userId, $"Nhập NCC {po.SupplierName}");
                p.SyncStockFromVariants();
            }
            else
            {
                var old = p.Stock; p.Stock += item.Quantity;
                AddLog(p.Id, null, item.Quantity, old, p.Stock, StockChangeType.Import, $"PO#{po.Id}", performedBy, userId, $"Nhập NCC {po.SupplierName}");
            }
            p.ConcurrencyStamp = NewConcurrencyStamp();
        }
        InvalidateSuggestCache();
    }

    /// <summary>Hoàn kho 1 dòng hàng (đổi trả duyệt). Ghi StockLog Type=CancelReturn.</summary>
    public async Task ReturnItemsAsync(int productId, int variantId, int qty, string reference, string note, string performedBy, string? userId)
    {
        var p = await _db.Products.Include(x => x.Variants).FirstOrDefaultAsync(x => x.Id == productId);
        if (p is null || qty <= 0) return;

        var matchedVariant = variantId > 0 ? p.Variants.FirstOrDefault(x => x.Id == variantId) : null;
        var productLevel = matchedVariant is null && p.Variants.Count == 0;
        var restockVariant = matchedVariant;
        string? logMarker = null;
        if (restockVariant is null && !productLevel)
        {
            // VariantId null/0 hoặc trỏ tới variant đã xóa nhưng SP nay có biến thể: hoàn vào một
            // biến thể cụ thể để không mất số lượng hoàn kho và giữ invariant Product.Stock == SUM(variants).
            restockVariant = ResolveRestockVariant(p, null);
            logMarker = variantId > 0 ? $"variant #{variantId} đã xóa" : "không có VariantId";
        }
        else if (productLevel && variantId > 0)
        {
            logMarker = $"variant #{variantId} đã xóa";
        }

        var targetVariantId = restockVariant?.Id;
        // Idempotency theo ReferenceId: không cộng kho lần 2 nếu dòng hàng này đã được hoàn
        // cho cùng reference (ví dụ Return#id bị gọi lại). Kiểm tra cả log đang chờ SaveChanges.
        bool MatchesExistingLog(StockLog l) =>
            l.Type == StockChangeType.CancelReturn &&
            l.ReferenceId == reference &&
            l.ProductId == productId &&
            l.VariantId == targetVariantId &&
            (logMarker is null || (l.Note != null && l.Note.Contains(logMarker, StringComparison.Ordinal))) &&
            (targetVariantId is not null || l.Note is null || !l.Note.StartsWith("Sync từ variant", StringComparison.Ordinal));
        if (_db.StockLogs.Local.Any(MatchesExistingLog))
            return;

        var existingLogQuery = _db.StockLogs.AsNoTracking().Where(l =>
            l.Type == StockChangeType.CancelReturn &&
            l.ReferenceId == reference &&
            l.ProductId == productId &&
            l.VariantId == targetVariantId);
        if (logMarker is not null)
            existingLogQuery = existingLogQuery.Where(l => l.Note != null && l.Note.Contains(logMarker));
        if (targetVariantId is null)
            existingLogQuery = existingLogQuery.Where(l => l.Note == null || !l.Note.StartsWith("Sync từ variant"));
        if (await existingLogQuery.AnyAsync())
            return;

        if (restockVariant is not null)
        {
            var oldV = restockVariant.Stock;
            restockVariant.Stock += qty;
            var restockNote = matchedVariant is not null
                ? note
                : $"{note} ({logMarker} — hoàn vào biến thể #{restockVariant.Id} {restockVariant.Color} - {restockVariant.OptionName})";
            AddLog(p.Id, restockVariant.Id, qty, oldV, restockVariant.Stock, StockChangeType.CancelReturn, reference, performedBy, userId, restockNote);
            p.SyncStockFromVariants();
        }
        else
        {
            var old = p.Stock;
            p.Stock += qty;
            var productNote = logMarker is null ? note : $"{note} ({logMarker})";
            AddLog(p.Id, null, qty, old, p.Stock, StockChangeType.CancelReturn, reference, performedBy, userId, productNote);
        }
        p.ConcurrencyStamp = NewConcurrencyStamp();
        InvalidateSuggestCache();
    }

    /// <summary>
    /// Điều chỉnh thủ công (kiểm kê). Ghi StockLog Type=Adjust và trả old/new thực tế đã áp dụng.
    /// Ném <see cref="InvalidOperationException"/> khi không tìm thấy sản phẩm/biến thể, biến thể
    /// không thuộc sản phẩm, variantId không hợp lệ, hoặc điều chỉnh product-level trên sản phẩm
    /// có biến thể; ném <see cref="ArgumentOutOfRangeException"/> khi newStock âm.
    /// </summary>
    public async Task<StockAdjustResult> AdjustAsync(int productId, int variantId, int newStock, string performedBy, string? userId, string? note, bool invalidateCache = true)
    {
        if (newStock < 0)
            throw new ArgumentOutOfRangeException(nameof(newStock), "Tồn kho không được âm.");

        var p = await _db.Products.Include(x => x.Variants).FirstOrDefaultAsync(x => x.Id == productId);
        if (p is null)
            throw new InvalidOperationException($"Không tìm thấy sản phẩm #{productId}.");

        if (variantId < 0)
            throw new InvalidOperationException($"Biến thể #{variantId} không hợp lệ cho sản phẩm \"{p.Name}\".");

        if (variantId > 0)
        {
            var v = p.Variants.FirstOrDefault(x => x.Id == variantId);
            if (v is null)
                throw new InvalidOperationException($"Không tìm thấy biến thể #{variantId} thuộc sản phẩm \"{p.Name}\".");
            var oldV = v.Stock;
            AddLog(p.Id, v.Id, newStock - oldV, oldV, newStock, StockChangeType.Adjust, null, performedBy, userId, note);
            v.Stock = newStock;
            var oldP = p.Stock;
            p.SyncStockFromVariants();
            p.ConcurrencyStamp = NewConcurrencyStamp();
            if (invalidateCache) InvalidateSuggestCache();
            return new StockAdjustResult(p.Id, v.Id, oldV, newStock, oldP, p.Stock);
        }

        // variantId == 0: sản phẩm có biến thể thì Product.Stock là aggregate SUM(variants),
        // không được ghi đè trực tiếp.
        if (p.Variants.Count > 0)
            throw new InvalidOperationException("Sản phẩm có biến thể — vui lòng điều chỉnh tồn kho theo từng biến thể.");
        var old = p.Stock;
        AddLog(p.Id, null, newStock - old, old, newStock, StockChangeType.Adjust, null, performedBy, userId, note);
        p.Stock = newStock;
        p.ConcurrencyStamp = NewConcurrencyStamp();
        if (invalidateCache) InvalidateSuggestCache();
        return new StockAdjustResult(p.Id, 0, old, newStock, old, newStock);
    }
}

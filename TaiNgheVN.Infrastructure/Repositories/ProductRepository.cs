using Microsoft.EntityFrameworkCore;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Core.Interfaces;
using TaiNgheVN.Core.Models;
using TaiNgheVN.Infrastructure.Data;

namespace TaiNgheVN.Infrastructure.Repositories;

public class ProductRepository : Repository<Product>, IProductRepository
{
    public ProductRepository(AppDbContext context) : base(context) { }

    // Nạp kèm Variants + Category để các computed property (DisplayPrice, IsSale theo biến thể)
    // luôn chính xác ở mọi nơi dùng GetByIdAsync (Compare, Cart, QuickView...).
    public override async Task<Product?> GetByIdAsync(int id)
        => await _dbSet.Include(p => p.Variants).Include(p => p.Category).FirstOrDefaultAsync(p => p.Id == id);

    public async Task<IEnumerable<Product>> GetInStockAsync()
        => await _dbSet.Where(p => p.IsActive).Where(Product.InStockExpression)
            .Include(p => p.Category).Include(p => p.Variants).ToListAsync();

    public async Task<IEnumerable<Product>> GetInStockAsync(int take)
        => await _dbSet.AsNoTracking()
            .Where(p => p.IsActive)
            .Where(Product.InStockExpression)
            .OrderBy(p => p.Id)
            .Take(take)
            .Include(p => p.Category)
            .Include(p => p.Variants)
            .ToListAsync();

    public async Task<bool> HasOrdersAsync(int productId)
        => await _context.OrderItems.AnyAsync(oi => oi.ProductId == productId);

    // ISSUE-CATALOG-010 / ISSUE-DB-008: mọi FK Restrict tham chiếu Product (hoặc variant của nó)
    // phải được kiểm tra trước khi xóa để trả thông báo nghiệp vụ thay vì DbUpdateException 500.
    // - OrderItems.ProductId / PurchaseOrderItems.ProductId: Restrict trực tiếp tới Product.
    // - OrderItems.VariantId / PurchaseOrderItems.VariantId: Restrict tới ProductVariant;
    //   xóa Product sẽ cascade ProductVariants nên variant bị tham chiếu (kể cả dòng lệch
    //   ProductId legacy) cũng phải chặn.
    // Các bảng còn lại (ProductImage/Review/WishlistItem/UserCartItem/ProductVariant) Cascade,
    // StockLog SetNull — không chặn xóa.
    public async Task<bool> HasReferencesAsync(int productId)
    {
        if (await _context.OrderItems.AnyAsync(oi => oi.ProductId == productId))
            return true;
        if (await _context.PurchaseOrderItems.AnyAsync(pi => pi.ProductId == productId))
            return true;

        var variantIds = await _context.ProductVariants
            .Where(v => v.ProductId == productId)
            .Select(v => v.Id)
            .ToListAsync();
        if (variantIds.Count == 0)
            return false;

        if (await _context.OrderItems.AnyAsync(oi =>
                oi.VariantId.HasValue && variantIds.Contains(oi.VariantId.Value)))
            return true;
        if (await _context.PurchaseOrderItems.AnyAsync(pi =>
                pi.VariantId.HasValue && variantIds.Contains(pi.VariantId.Value)))
            return true;

        return false;
    }

    // Giá hiển thị (variant-aware) dùng trong LINQ-to-SQL:
    // có variant => MIN(giá hiệu lực từng variant); không có => CurrentPrice của sản phẩm.
    // Variant "base"/"extra" theo giá sale sản phẩm, "fixed" giữ nguyên Price.
    private static IQueryable<Product> WhereDisplayPriceAtLeast(IQueryable<Product> q, long min, DateTime now)
        => q.Where(p =>
            (p.Variants.Any()
                ? p.Variants.Min(v => v.PriceType == "base"
                    ? (p.SalePrice.HasValue && p.SalePrice > 0 && p.SalePrice < p.Price && (!p.SaleEndDate.HasValue || p.SaleEndDate > now) ? p.SalePrice.Value : p.Price)
                    : v.PriceType == "extra"
                        ? (p.SalePrice.HasValue && p.SalePrice > 0 && p.SalePrice < p.Price && (!p.SaleEndDate.HasValue || p.SaleEndDate > now) ? p.SalePrice.Value : p.Price) + v.ExtraPrice
                        : v.Price)
                : (p.SalePrice.HasValue && p.SalePrice > 0 && p.SalePrice < p.Price && (!p.SaleEndDate.HasValue || p.SaleEndDate > now) ? p.SalePrice.Value : p.Price)) >= min);

    private static IQueryable<Product> WhereDisplayPriceAtMost(IQueryable<Product> q, long max, DateTime now)
        => q.Where(p =>
            (p.Variants.Any()
                ? p.Variants.Min(v => v.PriceType == "base"
                    ? (p.SalePrice.HasValue && p.SalePrice > 0 && p.SalePrice < p.Price && (!p.SaleEndDate.HasValue || p.SaleEndDate > now) ? p.SalePrice.Value : p.Price)
                    : v.PriceType == "extra"
                        ? (p.SalePrice.HasValue && p.SalePrice > 0 && p.SalePrice < p.Price && (!p.SaleEndDate.HasValue || p.SaleEndDate > now) ? p.SalePrice.Value : p.Price) + v.ExtraPrice
                        : v.Price)
                : (p.SalePrice.HasValue && p.SalePrice > 0 && p.SalePrice < p.Price && (!p.SaleEndDate.HasValue || p.SaleEndDate > now) ? p.SalePrice.Value : p.Price)) <= max);

    private static IOrderedQueryable<Product> OrderByDisplayPrice(IQueryable<Product> q, DateTime now, bool descending)
    {
        if (descending)
            return q.OrderByDescending(p =>
                p.Variants.Any()
                    ? p.Variants.Min(v => v.PriceType == "base"
                        ? (p.SalePrice.HasValue && p.SalePrice > 0 && p.SalePrice < p.Price && (!p.SaleEndDate.HasValue || p.SaleEndDate > now) ? p.SalePrice.Value : p.Price)
                        : v.PriceType == "extra"
                            ? (p.SalePrice.HasValue && p.SalePrice > 0 && p.SalePrice < p.Price && (!p.SaleEndDate.HasValue || p.SaleEndDate > now) ? p.SalePrice.Value : p.Price) + v.ExtraPrice
                            : v.Price)
                    : (p.SalePrice.HasValue && p.SalePrice > 0 && p.SalePrice < p.Price && (!p.SaleEndDate.HasValue || p.SaleEndDate > now) ? p.SalePrice.Value : p.Price));
        return q.OrderBy(p =>
            p.Variants.Any()
                ? p.Variants.Min(v => v.PriceType == "base"
                    ? (p.SalePrice.HasValue && p.SalePrice > 0 && p.SalePrice < p.Price && (!p.SaleEndDate.HasValue || p.SaleEndDate > now) ? p.SalePrice.Value : p.Price)
                    : v.PriceType == "extra"
                        ? (p.SalePrice.HasValue && p.SalePrice > 0 && p.SalePrice < p.Price && (!p.SaleEndDate.HasValue || p.SaleEndDate > now) ? p.SalePrice.Value : p.Price) + v.ExtraPrice
                        : v.Price)
                : (p.SalePrice.HasValue && p.SalePrice > 0 && p.SalePrice < p.Price && (!p.SaleEndDate.HasValue || p.SaleEndDate > now) ? p.SalePrice.Value : p.Price));
    }

    // Sale thực sự áp dụng: dùng chung predicate với Product.IsSaleApplicable
    // (variant fixed không theo sale; admin filter và storefront luôn khớp nhau).
    private static IQueryable<Product> WhereSaleApplicable(IQueryable<Product> q, DateTime now)
        => q.Where(Product.IsSaleApplicableAt(now));

    private static IQueryable<Product> ApplyCommonFilters(IQueryable<Product> query, string? keyword, int? categoryId, long? minPrice, long? maxPrice, string? brand, DateTime now)
    {
        if (!string.IsNullOrWhiteSpace(keyword))
        {
            var kw = keyword.Trim().ToLower();
            query = query.Where(p => p.Name.ToLower().Contains(kw) || (p.Brand != null && p.Brand.ToLower().Contains(kw)));
        }

        if (categoryId.HasValue)
            query = query.Where(p => p.CategoryId == categoryId);

        if (minPrice.HasValue)
            query = WhereDisplayPriceAtLeast(query, minPrice.Value, now);

        if (maxPrice.HasValue)
            query = WhereDisplayPriceAtMost(query, maxPrice.Value, now);

        if (!string.IsNullOrWhiteSpace(brand))
            query = query.Where(p => p.Brand == brand);

        return query;
    }

    public async Task<IEnumerable<Product>> SearchAsync(string? keyword, int? categoryId, long? minPrice, long? maxPrice, string? brand, string? sort, int page, int pageSize)
    {
        // Card chỉ hiển thị review đã duyệt → chỉ nạp approved để tránh kéo toàn bộ review.
        var query = _dbSet
            .Where(p => p.IsActive)
            .Include(p => p.Category)
            .Include(p => p.Reviews.Where(r => r.IsApproved))
            .Include(p => p.Variants)
            .AsQueryable();
        var now = DateTime.UtcNow;
        query = ApplyCommonFilters(query, keyword, categoryId, minPrice, maxPrice, brand, now);

        query = ProductSort.Normalize(sort) switch
        {
            ProductSort.PriceAsc => OrderByDisplayPrice(query, now, descending: false),
            ProductSort.PriceDesc => OrderByDisplayPrice(query, now, descending: true),
            ProductSort.Name => query.OrderBy(p => p.Name),
            ProductSort.Newest => query.OrderByDescending(p => p.CreatedDate),
            ProductSort.Sale => WhereSaleApplicable(query, now).OrderByDescending(p => p.SaleEndDate),
            _ => query.OrderByDescending(p => p.Id)
        };

        return await query.Skip((page - 1) * pageSize).Take(pageSize).ToListAsync();
    }

    public async Task<int> CountAsync(string? keyword, int? categoryId, long? minPrice, long? maxPrice, string? brand, string? sort = null)
    {
        var now = DateTime.UtcNow;
        var query = ApplyCommonFilters(_dbSet.Where(p => p.IsActive), keyword, categoryId, minPrice, maxPrice, brand, now);
        if (ProductSort.Normalize(sort) == ProductSort.Sale)
            query = WhereSaleApplicable(query, now);
        return await query.CountAsync();
    }

    public async Task<IEnumerable<Product>> GetRelatedAsync(int productId, int? categoryId, int count = 4)
    {
        var candidates = await _dbSet
            .Where(p => p.IsActive && p.Id != productId && p.CategoryId == categoryId)
            .Where(Product.InStockExpression)
            .Include(p => p.Variants)
            .Include(p => p.Category)
            // _ProductCard cần rating từ review đã duyệt trên card "Sản phẩm liên quan".
            .Include(p => p.Reviews.Where(r => r.IsApproved))
            .Take(count * 3)
            .ToListAsync();

        return candidates.OrderBy(_ => Random.Shared.Next()).Take(count);
    }

    public async Task<IEnumerable<Product>> GetOnSaleAsync(int count = 8)
    {
        var now = DateTime.UtcNow;
        var candidates = await WhereSaleApplicable(_dbSet.Where(p => p.IsActive), now)
            .Where(Product.InStockExpression)
            .Include(p => p.Variants)
            .Include(p => p.Category)
            .ToListAsync();

        return candidates
            .Where(p => p.DisplayIsOnSale)
            .OrderByDescending(p => p.DisplayDiscountPercentage)
            .ThenBy(p => p.DisplayPrice)
            .Take(count);
    }

    public async Task<IEnumerable<string>> GetBrandsAsync()
    {
        return await _dbSet
            .Where(p => p.IsActive && p.Brand != null)
            .Select(p => p.Brand!)
            .Distinct()
            .OrderBy(b => b)
            .ToListAsync();
    }
}

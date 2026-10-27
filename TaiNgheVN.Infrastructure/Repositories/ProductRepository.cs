using Microsoft.EntityFrameworkCore;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Core.Interfaces;
using TaiNgheVN.Infrastructure.Data;

namespace TaiNgheVN.Infrastructure.Repositories;

public class ProductRepository : Repository<Product>, IProductRepository
{
    public ProductRepository(AppDbContext context) : base(context) { }

    public async Task<IEnumerable<Product>> GetInStockAsync()
        => await _dbSet.Where(p => p.Stock > 0).Include(p => p.Category).Include(p => p.Variants).ToListAsync();

    public async Task<bool> HasOrdersAsync(int productId)
        => await _context.OrderItems.AnyAsync(oi => oi.ProductId == productId);

    // Inline expression for the effective (displayed) price, usable in EF LINQ-to-SQL.
    // Mirrors the C# computed CurrentPrice property: if on sale, use SalePrice; otherwise use Price.
    private static long EffectivePrice(Product p, DateTime now)
        => (p.SalePrice.HasValue && p.SalePrice < p.Price && (!p.SaleEndDate.HasValue || p.SaleEndDate > now))
            ? p.SalePrice.Value : p.Price;

    public async Task<IEnumerable<Product>> SearchAsync(string? keyword, int? categoryId, long? minPrice, long? maxPrice, string? brand, string? sort, int page, int pageSize)
    {
        var query = _dbSet.Include(p => p.Category).Include(p => p.Reviews).Include(p => p.Variants).AsQueryable();
        var now = DateTime.UtcNow;

        if (!string.IsNullOrWhiteSpace(keyword))
        {
            var kw = keyword.Trim().ToLower();
            query = query.Where(p => p.Name.ToLower().Contains(kw) || (p.Brand != null && p.Brand.ToLower().Contains(kw)));
        }

        if (categoryId.HasValue)
            query = query.Where(p => p.CategoryId == categoryId);

        if (minPrice.HasValue)
            query = query.Where(p =>
                (p.SalePrice.HasValue && p.SalePrice < p.Price && (!p.SaleEndDate.HasValue || p.SaleEndDate > now)
                    ? p.SalePrice.Value : p.Price) >= minPrice);

        if (maxPrice.HasValue)
            query = query.Where(p =>
                (p.SalePrice.HasValue && p.SalePrice < p.Price && (!p.SaleEndDate.HasValue || p.SaleEndDate > now)
                    ? p.SalePrice.Value : p.Price) <= maxPrice);

        if (!string.IsNullOrWhiteSpace(brand))
            query = query.Where(p => p.Brand == brand);

        query = sort switch
        {
            "price_asc" => query.OrderBy(p =>
                p.SalePrice.HasValue && p.SalePrice < p.Price && (!p.SaleEndDate.HasValue || p.SaleEndDate > now)
                    ? p.SalePrice.Value : p.Price),
            "price_desc" => query.OrderByDescending(p =>
                p.SalePrice.HasValue && p.SalePrice < p.Price && (!p.SaleEndDate.HasValue || p.SaleEndDate > now)
                    ? p.SalePrice.Value : p.Price),
            "name" => query.OrderBy(p => p.Name),
            "newest" => query.OrderByDescending(p => p.CreatedDate),
            "sale" => query.Where(p => p.SalePrice != null && p.SalePrice < p.Price && (!p.SaleEndDate.HasValue || p.SaleEndDate > now))
                           .OrderByDescending(p => p.SaleEndDate),
            _ => query.OrderByDescending(p => p.Id)
        };

        return await query.Skip((page - 1) * pageSize).Take(pageSize).ToListAsync();
    }

    public async Task<int> CountAsync(string? keyword, int? categoryId, long? minPrice, long? maxPrice, string? brand)
    {
        var query = _dbSet.AsQueryable();
        var now = DateTime.UtcNow;

        if (!string.IsNullOrWhiteSpace(keyword))
        {
            var kw = keyword.Trim().ToLower();
            query = query.Where(p => p.Name.ToLower().Contains(kw) || (p.Brand != null && p.Brand.ToLower().Contains(kw)));
        }

        if (categoryId.HasValue)
            query = query.Where(p => p.CategoryId == categoryId);

        if (minPrice.HasValue)
            query = query.Where(p =>
                (p.SalePrice.HasValue && p.SalePrice < p.Price && (!p.SaleEndDate.HasValue || p.SaleEndDate > now)
                    ? p.SalePrice.Value : p.Price) >= minPrice);

        if (maxPrice.HasValue)
            query = query.Where(p =>
                (p.SalePrice.HasValue && p.SalePrice < p.Price && (!p.SaleEndDate.HasValue || p.SaleEndDate > now)
                    ? p.SalePrice.Value : p.Price) <= maxPrice);

        if (!string.IsNullOrWhiteSpace(brand))
            query = query.Where(p => p.Brand == brand);

        return await query.CountAsync();
    }

    public async Task<IEnumerable<Product>> GetRelatedAsync(int productId, int? categoryId, int count = 4)
    {
        var candidates = await _dbSet
            .Where(p => p.Id != productId && p.CategoryId == categoryId && p.Stock > 0)
            .Include(p => p.Variants)
            .Take(count * 3)
            .ToListAsync();

        return candidates.OrderBy(_ => Random.Shared.Next()).Take(count);
    }

    public async Task<IEnumerable<Product>> GetOnSaleAsync(int count = 8)
    {
        var now = DateTime.UtcNow;
        // Fetch candidates, then sort in-memory by discount % (computed property)
        var candidates = await _dbSet
            .Where(p => p.SalePrice != null && p.SalePrice < p.Price && (!p.SaleEndDate.HasValue || p.SaleEndDate > now) && p.Stock > 0)
            .Include(p => p.Variants)
            .ToListAsync();

        return candidates
            .OrderByDescending(p => p.DiscountPercentage) // biggest discount first
            .Take(count);
    }

    public async Task<IEnumerable<string>> GetBrandsAsync()
    {
        return await _dbSet
            .Where(p => p.Brand != null)
            .Select(p => p.Brand!)
            .Distinct()
            .OrderBy(b => b)
            .ToListAsync();
    }
}

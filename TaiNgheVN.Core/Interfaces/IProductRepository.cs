using TaiNgheVN.Core.Entities;

namespace TaiNgheVN.Core.Interfaces;

public interface IProductRepository : IRepository<Product>
{
    Task<IEnumerable<Product>> GetInStockAsync();
    Task<IEnumerable<Product>> GetInStockAsync(int take);
    Task<bool> HasOrdersAsync(int productId);
    Task<bool> HasReferencesAsync(int productId);
    Task<IEnumerable<Product>> SearchAsync(string? keyword, int? categoryId, long? minPrice, long? maxPrice, string? brand, string? sort, int page, int pageSize);
    Task<int> CountAsync(string? keyword, int? categoryId, long? minPrice, long? maxPrice, string? brand, string? sort = null);
    Task<IEnumerable<Product>> GetRelatedAsync(int productId, int? categoryId, int count = 4);
    Task<IEnumerable<Product>> GetOnSaleAsync(int count = 8);
    Task<IEnumerable<string>> GetBrandsAsync();
}

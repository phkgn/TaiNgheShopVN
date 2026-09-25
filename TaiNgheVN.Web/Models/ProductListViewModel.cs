using TaiNgheVN.Core.Entities;

namespace TaiNgheVN.Web.Models;

public class ProductListViewModel
{
    public IEnumerable<Product> Products { get; set; } = [];
    public IEnumerable<Category> Categories { get; set; } = [];
    public IEnumerable<string> Brands { get; set; } = [];
    public List<int> WishlistIds { get; set; } = [];

    // Filters
    public string? Keyword { get; set; }
    public int? CategoryId { get; set; }
    public long? MinPrice { get; set; }
    public long? MaxPrice { get; set; }
    public string? Brand { get; set; }
    public string? Sort { get; set; }

    // Pagination
    public int CurrentPage { get; set; } = 1;
    public int TotalPages { get; set; }
    public int TotalCount { get; set; }
    public int PageSize { get; set; } = 12;
}

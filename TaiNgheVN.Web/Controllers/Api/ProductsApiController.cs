using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TaiNgheVN.Core.Interfaces;
using TaiNgheVN.Core.Models;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Web.Services;

namespace TaiNgheVN.Web.Controllers.Api;

[ApiController]
[Route("api/products")]
public class ProductsApiController : ControllerBase
{
    private readonly IProductRepository _repo;
    private readonly AppDbContext _db;
    private readonly ProductSuggestionService _suggest;

    public ProductsApiController(IProductRepository repo, AppDbContext db, ProductSuggestionService suggest)
    {
        _repo = repo; _db = db; _suggest = suggest;
    }

    /// <summary>Danh sách sản phẩm (tìm kiếm + phân trang).</summary>
    [HttpGet]
    public async Task<IActionResult> List([FromQuery] string? keyword, [FromQuery] int? category,
        [FromQuery] long? minPrice, [FromQuery] long? maxPrice, [FromQuery] string? brand,
        [FromQuery] string? sort, [FromQuery] int page = 1, [FromQuery] int pageSize = 12)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 50);
        // Chuẩn hóa sort một lần (SSOT) cho cả CountAsync và SearchAsync.
        sort = ProductSort.Normalize(sort);
        var total = await _repo.CountAsync(keyword, category, minPrice, maxPrice, brand, sort);
        var totalPages = (int)Math.Ceiling(total / (double)pageSize);
        if (totalPages > 0 && page > totalPages) page = totalPages;
        var items = await _repo.SearchAsync(keyword, category, minPrice, maxPrice, brand, sort, page, pageSize);
        return Ok(new
        {
            total,
            page,
            pageSize,
            totalPages,
            hasNext = page < totalPages,
            items = items.Select(p => new
            {
                p.Id, p.Name, p.Brand, p.ImageUrl, p.CategoryId,
                category = p.Category?.Name,
                price = p.Price, salePrice = p.SalePrice, displayPrice = p.DisplayPrice,
                displayOriginalPrice = p.DisplayOriginalPrice,
                isOnSale = p.DisplayIsOnSale, discountPercentage = p.DisplayDiscountPercentage,
                Stock = p.Variants.Any() ? p.Variants.Where(v => v.IsActive).Sum(v => v.Stock) : p.Stock
            })
        });
    }

    /// <summary>Chi tiết 1 sản phẩm.</summary>
    [HttpGet("{id:int}")]
    public async Task<IActionResult> Details(int id)
    {
        var p = await _db.Products
            .Include(x => x.Category)
            .Include(x => x.Variants)
            .Include(x => x.Images)
            .FirstOrDefaultAsync(x => x.Id == id && x.IsActive);
        if (p is null) return NotFound(new { message = "Không tìm thấy sản phẩm." });
        var activeVariants = p.Variants.Where(v => v.IsActive).ToList();
        return Ok(new
        {
            p.Id, p.Name, p.Brand, p.Description, p.ImageUrl, p.CategoryId,
            price = p.Price, salePrice = p.SalePrice, displayPrice = p.DisplayPrice,
            displayOriginalPrice = p.DisplayOriginalPrice,
            isOnSale = p.DisplayIsOnSale, discountPercentage = p.DisplayDiscountPercentage,
            Stock = p.Variants.Any() ? activeVariants.Sum(v => v.Stock) : p.Stock,
            specs = p.TechSpecsJson,
            variants = activeVariants.Select(v => new { v.Id, v.Color, v.OptionName, v.PriceType, v.Price, v.ExtraPrice, v.Stock, v.SKU, effectivePrice = v.EffectivePrice }),
            images = p.Images.OrderBy(i => i.SortOrder).Select(i => i.ImageUrl)
        });
    }

    /// <summary>
    /// Gợi ý ngữ nghĩa (dùng chung service với web); query tối thiểu
    /// <see cref="ProductSuggestionService.MinQueryLength"/> ký tự, dưới ngưỡng trả rỗng.
    /// </summary>
    [HttpGet("suggest")]
    public async Task<IActionResult> Suggest([FromQuery] string q, [FromQuery] int limit = 8)
    {
        var items = await _suggest.SuggestAsync(q, Math.Clamp(limit, 1, ProductSuggestionService.MaxLimit));
        return Ok(items.Select(x => new
        {
            x.Id, x.Name, x.Brand, x.ImageUrl,
            price = x.Price,
            priceFormatted = x.Price.ToString("N0") + "₫",
            originalPriceFormatted = x.OriginalPrice.HasValue ? x.OriginalPrice.Value.ToString("N0") + " ₫" : null,
            isOnSale = x.IsOnSale,
            x.Stock,
            x.Score,
            url = Url.Action("Details", "Products", new { id = x.Id })
        }));
    }
}

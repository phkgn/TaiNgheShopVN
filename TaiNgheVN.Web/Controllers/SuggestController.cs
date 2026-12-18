using Microsoft.AspNetCore.Mvc;
using TaiNgheVN.Web.Services;

namespace TaiNgheVN.Web.Controllers;

/// <summary>API gợi ý ngữ nghĩa cho ô tìm kiếm.</summary>
[Route("api/suggest")]
public class SuggestController : Controller
{
    private readonly SemanticSuggestService _suggest;
    public SuggestController(SemanticSuggestService suggest) => _suggest = suggest;

    /// <summary>
    /// Query tối thiểu <see cref="SemanticSuggestService.MinQueryLength"/> ký tự (sau trim);
    /// dưới ngưỡng trả danh sách rỗng, không chạm DB/cache.
    /// </summary>
    [HttpGet]
    public async Task<IActionResult> Get([FromQuery] string q, [FromQuery] int limit = 8)
    {
        var items = await _suggest.SuggestAsync(q, Math.Clamp(limit, 1, SemanticSuggestService.MaxLimit));
        return Json(new
        {
            q,
            count = items.Count,
            items = items.Select(x => new
            {
                x.Id, x.Name, x.Brand, x.ImageUrl,
                price = x.Price, priceFormatted = x.Price.ToString("N0") + " ₫",
                originalPriceFormatted = x.OriginalPrice.HasValue ? x.OriginalPrice.Value.ToString("N0") + " ₫" : null,
                x.IsOnSale, x.Stock, x.Score,
                url = Url.Action("Details", "Products", new { id = x.Id })
            })
        });
    }
}

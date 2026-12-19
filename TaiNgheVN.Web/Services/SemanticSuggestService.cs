using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Infrastructure.Data;

namespace TaiNgheVN.Web.Services;

public record SuggestItem(int Id, string Name, string? Brand, string? ImageUrl, long Price, bool IsOnSale, int Stock, double Score, long? OriginalPrice = null);

/// <summary>Gợi ý ngữ nghĩa offline: TF-IDF trên Name^3 + Brand^2 + Desc + Specs + lọc giá TV.</summary>
public class SemanticSuggestService
{
    /// <summary>
    /// SSOT cho độ dài query tối thiểu của live-search/suggest (2 ký tự sau khi trim).
    /// Dùng chung bởi SemanticSuggestService, ProductsController.SearchSuggest và FE site.js
    /// (minSearchQueryLength = 2): query rỗng/1 ký tự/toàn khoảng trắng trả rỗng, không truy vấn DB.
    /// </summary>
    public const int MinQueryLength = 2;

    /// <summary>Giới hạn tối đa của semantic suggest (API clamp 1..12).</summary>
    public const int MaxLimit = 12;

    // Trọng số field cho TF-IDF: Name^3 + Brand^2 + Desc + Specs.
    public const double NameFieldWeight = 3;
    public const double BrandFieldWeight = 2;
    public const double DescriptionFieldWeight = 1;
    public const double TechSpecsFieldWeight = 1;

    // Namespace riêng để không đụng key "suggest:{keyword}:{limit}" của SearchSuggest.
    private const string CacheKeyPrefix = "semantic-suggest:";
    private static readonly TimeSpan CacheDuration = TimeSpan.FromMinutes(10);

    private readonly AppDbContext _db;
    private readonly IMemoryCache _cache;

    public SemanticSuggestService(AppDbContext db, IMemoryCache cache) { _db = db; _cache = cache; }

    public async Task<List<SuggestItem>> SuggestAsync(string? q, int limit = 8)
    {
        q = (q ?? "").Trim();
        if (q.Length < MinQueryLength || limit <= 0) return new();
        limit = Math.Min(limit, MaxLimit);

        // Dùng một canonical query duy nhất cho cả cache key lẫn token/price computation.
        var canonicalQuery = VietnameseText.CanonicalKey(q);
        var cacheKey = CacheKeyPrefix + canonicalQuery;
        if (_cache.TryGetValue(cacheKey, out List<SuggestItem>? cached) && cached is not null)
            return cached.Take(limit).ToList();

        // ISSUE-CATALOG-016: chụp generation trước khi đọc DB; nếu catalog đổi giữa chừng,
        // SetIfCurrent từ chối ghi kết quả cũ vào cache (tránh repopulate stale sau invalidate).
        var catalogSnapshot = CatalogSuggestCache.Capture(_cache);

        var queryTokens = new HashSet<string>(VietnameseText.Tokens(canonicalQuery));
        queryTokens = VietnameseText.Expand(queryTokens);
        var (minPrice, maxPrice) = VietnameseText.ParsePriceRange(canonicalQuery);

        // Nạp toàn bộ danh mục theo thứ tự Id xác định (không cắt tùy ý 500 dòng) với
        // projection gọn + AsNoTracking để scoring reproducible và không bỏ sót sản phẩm.
        var rows = await _db.Products
            .AsNoTracking()
            .OrderBy(p => p.Id)
            .Select(p => new
            {
                p.Id,
                p.Name,
                p.Brand,
                p.Description,
                p.TechSpecsJson,
                p.Price,
                p.SalePrice,
                p.SaleEndDate,
                p.Stock,
                p.ImageUrl,
                Variants = p.Variants
                    .OrderBy(v => v.Id)
                    .Select(v => new
                    {
                        v.Id,
                        v.PriceType,
                        v.Price,
                        v.ExtraPrice,
                        v.Stock
                    })
                    .ToList()
            })
            .ToListAsync();

        // Field-weighted term frequency (Name x3, Brand x2, Desc/Specs x1) cho TF-IDF.
        var docs = rows.Select(r =>
        {
            var p = new Product
            {
                Id = r.Id,
                Name = r.Name,
                Brand = r.Brand,
                Description = r.Description,
                TechSpecsJson = r.TechSpecsJson,
                Price = r.Price,
                SalePrice = r.SalePrice,
                SaleEndDate = r.SaleEndDate,
                Stock = r.Stock,
                ImageUrl = r.ImageUrl,
                Variants = r.Variants.Select(v => new ProductVariant
                {
                    Id = v.Id,
                    ProductId = r.Id,
                    PriceType = v.PriceType,
                    Price = v.Price,
                    ExtraPrice = v.ExtraPrice,
                    Stock = v.Stock
                }).ToList()
            };
            return new { P = p, Terms = BuildWeightedTerms(p) };
        }).ToList();
        int N = Math.Max(1, docs.Count);
        var df = new Dictionary<string, int>();
        foreach (var d in docs) foreach (var t in d.Terms.Keys) df[t] = df.GetValueOrDefault(t) + 1;

        var result = new List<SuggestItem>();
        foreach (var d in docs)
        {
            double score = 0;
            foreach (var t in queryTokens)
                if (d.Terms.TryGetValue(t, out var weightedTf))
                    score += weightedTf * Math.Log(1 + N / (double)(1 + df.GetValueOrDefault(t, N)));
            if (score <= 0) continue;
            var price = d.P.DisplayPrice;
            if (minPrice.HasValue && price < minPrice) continue;
            if (maxPrice.HasValue && price > maxPrice) continue;
            var effectiveStock = d.P.EffectiveStock;
            if (effectiveStock <= 0) score *= 0.3; // hết hàng tụt hạng
            if (d.P.DisplayIsOnSale) score *= 1.2;
            result.Add(new SuggestItem(d.P.Id, d.P.Name, d.P.Brand, d.P.ImageUrl, price, d.P.DisplayIsOnSale, effectiveStock, Math.Round(score, 2), d.P.DisplayOriginalPrice));
        }
        // Cache toàn bộ top MaxLimit theo query đã chuẩn hóa; mỗi request tự cắt theo limit.
        // Tie-break theo Id để thứ hạng luôn xác định dù điểm bằng nhau.
        var top = result.OrderByDescending(x => x.Score).ThenBy(x => x.Id).Take(MaxLimit).ToList();
        CatalogSuggestCache.SetIfCurrent(_cache, catalogSnapshot, cacheKey, top, CacheDuration);
        return top.Take(limit).ToList();
    }

    private static Dictionary<string, double> BuildWeightedTerms(Product p)
    {
        var terms = new Dictionary<string, double>();
        AddField(terms, p.Name, NameFieldWeight);
        AddField(terms, p.Brand, BrandFieldWeight);
        AddField(terms, p.Description, DescriptionFieldWeight);
        AddField(terms, p.TechSpecsJson, TechSpecsFieldWeight);
        return terms;
    }

    private static void AddField(Dictionary<string, double> terms, string? text, double weight)
    {
        foreach (var (token, count) in VietnameseText.TokenCounts(text))
            terms[token] = terms.GetValueOrDefault(token) + weight * count;
    }
}

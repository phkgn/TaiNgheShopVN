using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Infrastructure.Data;

namespace TaiNgheVN.Web.Services;

public record SuggestItem(int Id, string Name, string? Brand, string? ImageUrl, long Price, bool IsOnSale, int Stock, double Score, long? OriginalPrice = null);

/// <summary>Tìm kiếm gợi ý (TF-IDF có trọng số + đồng nghĩa + lọc giá) và gợi ý sản phẩm liên quan (TF-IDF + Cosine Similarity) ngoại tuyến.</summary>
public class ProductSuggestionService
{
    /// <summary>
    /// SSOT cho độ dài query tối thiểu của live-search/suggest (2 ký tự sau khi trim).
    /// Dùng chung bởi ProductSuggestionService, ProductsController.SearchSuggest và FE site.js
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
    private const string CacheKeyPrefix = "product-suggest:";
    private const string RelatedCacheKeyPrefix = "related-cosine:";
    private static readonly TimeSpan CacheDuration = TimeSpan.FromMinutes(10);

    private readonly AppDbContext _db;
    private readonly IMemoryCache _cache;

    public ProductSuggestionService(AppDbContext db, IMemoryCache cache) { _db = db; _cache = cache; }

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
            .Where(p => p.IsActive)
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

    /// <summary>
    /// Gợi ý sản phẩm liên quan theo Content-Based Filtering (TF-IDF có trọng số + Cosine Similarity).
    /// </summary>
    public async Task<List<Product>> RecommendRelatedAsync(int productId, int limit = 4)
    {
        if (productId <= 0 || limit <= 0) return new();
        limit = Math.Min(limit, MaxLimit);

        var cacheKey = RelatedCacheKeyPrefix + productId;
        if (!_cache.TryGetValue(cacheKey, out List<int>? topIds) || topIds is null)
        {
            var catalogSnapshot = CatalogSuggestCache.Capture(_cache);
            var rows = await _db.Products
                .AsNoTracking()
                .Where(p => p.IsActive || p.Id == productId)
                .OrderBy(p => p.Id)
                .Select(p => new
                {
                    p.Id,
                    p.Name,
                    p.Brand,
                    CategoryName = p.Category != null ? p.Category.Name : null,
                    p.Description,
                    p.TechSpecsJson,
                    p.Stock,
                    HasVariants = p.Variants.Any(),
                    VariantStock = p.Variants.Sum(v => v.Stock)
                })
                .ToListAsync();

            var targetRow = rows.FirstOrDefault(r => r.Id == productId);
            if (targetRow is null) return new();

            var docs = rows.Select(r =>
            {
                var terms = new Dictionary<string, double>();
                AddField(terms, r.CategoryName, 2.0);
                AddField(terms, r.Brand, 2.0);
                AddField(terms, r.Name, 2.0);
                AddField(terms, r.TechSpecsJson, 1.5);
                AddField(terms, r.Description, 1.0);
                var inStock = r.HasVariants ? r.VariantStock > 0 : r.Stock > 0;
                return new { r.Id, InStock = inStock, Terms = terms };
            }).ToList();

            int n = Math.Max(1, docs.Count);
            var df = new Dictionary<string, int>();
            foreach (var d in docs)
                foreach (var t in d.Terms.Keys)
                    df[t] = df.GetValueOrDefault(t) + 1;

            double Idf(string term) => Math.Log(1.0 + n / (double)(1 + df.GetValueOrDefault(term, n)));

            var targetDoc = docs.First(d => d.Id == productId);
            var targetVec = new Dictionary<string, double>();
            double targetNormSq = 0;
            foreach (var (term, tf) in targetDoc.Terms)
            {
                var w = tf * Idf(term);
                targetVec[term] = w;
                targetNormSq += w * w;
            }
            if (targetNormSq <= 0) return new();
            var targetNorm = Math.Sqrt(targetNormSq);

            var scored = new List<(int Id, double Cosine)>();
            foreach (var d in docs)
            {
                if (d.Id == productId || !d.InStock) continue;
                double dot = 0, candNormSq = 0;
                foreach (var (term, tf) in d.Terms)
                {
                    var w = tf * Idf(term);
                    candNormSq += w * w;
                    if (targetVec.TryGetValue(term, out var tw))
                        dot += tw * w;
                }
                if (dot <= 0 || candNormSq <= 0) continue;
                var cosine = dot / (targetNorm * Math.Sqrt(candNormSq));
                scored.Add((d.Id, cosine));
            }

            topIds = scored
                .OrderByDescending(x => x.Cosine)
                .ThenBy(x => x.Id)
                .Take(MaxLimit)
                .Select(x => x.Id)
                .ToList();
            CatalogSuggestCache.SetIfCurrent(_cache, catalogSnapshot, cacheKey, topIds, CacheDuration);
        }

        if (topIds.Count == 0) return new();
        var selectedIds = topIds.Take(limit).ToList();
        var hydrated = await _db.Products
            .AsNoTracking()
            .Where(p => p.IsActive && selectedIds.Contains(p.Id))
            .Where(Product.InStockExpression)
            .Include(p => p.Variants)
            .Include(p => p.Category)
            .Include(p => p.Reviews.Where(r => r.IsApproved))
            .ToListAsync();

        var rank = selectedIds.Select((id, idx) => (id, idx)).ToDictionary(x => x.id, x => x.idx);
        return hydrated.OrderBy(p => rank[p.Id]).ToList();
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

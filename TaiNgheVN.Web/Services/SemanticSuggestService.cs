using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using TaiNgheVN.Infrastructure.Data;

namespace TaiNgheVN.Web.Services;

public record SuggestItem(int Id, string Name, string? Brand, string? ImageUrl, long Price, bool IsOnSale, int Stock, double Score, long? OriginalPrice = null);

/// <summary>Gợi ý ngữ nghĩa offline: TF-IDF trên Name^3 + Brand^2 + Desc + Specs + lọc giá TV.</summary>
public class SemanticSuggestService
{
    private readonly AppDbContext _db;
    private readonly IMemoryCache _cache;

    public SemanticSuggestService(AppDbContext db, IMemoryCache cache) { _db = db; _cache = cache; }

    public async Task<List<SuggestItem>> SuggestAsync(string? q, int limit = 8)
    {
        q = (q ?? "").Trim();
        if (q.Length < 2) return new();
        var cacheKey = "suggest:" + VietnameseText.Normalize(q);
        if (_cache.TryGetValue(cacheKey, out List<SuggestItem>? cached) && cached is not null) return cached;

        var queryTokens = new HashSet<string>(VietnameseText.Tokens(q));
        queryTokens = VietnameseText.Expand(queryTokens);
        var (minPrice, maxPrice) = VietnameseText.ParsePriceRange(q);

        var products = await _db.Products.Include(p => p.Variants).Take(500).ToListAsync();
        // DF cho IDF
        var docs = products.Select(p => new
        {
            P = p,
            Tokens = new HashSet<string>(
                VietnameseText.Tokens(p.Name).SelectMany(t => new[] { t, t, t }) // Name x3
                .Concat(VietnameseText.Tokens(p.Brand).SelectMany(t => new[] { t, t }))
                .Concat(VietnameseText.Tokens(p.Description))
                .Concat(VietnameseText.Tokens(p.TechSpecsJson)))
        }).ToList();
        int N = Math.Max(1, docs.Count);
        var df = new Dictionary<string, int>();
        foreach (var d in docs) foreach (var t in d.Tokens.Distinct()) df[t] = df.GetValueOrDefault(t) + 1;

        var result = new List<SuggestItem>();
        foreach (var d in docs)
        {
            double score = 0;
            foreach (var t in queryTokens)
                if (d.Tokens.Contains(t))
                    score += Math.Log(1 + N / (double)(1 + df.GetValueOrDefault(t, N)));
            if (score <= 0) continue;
            var price = d.P.DisplayPrice;
            if (minPrice.HasValue && price < minPrice) continue;
            if (maxPrice.HasValue && price > maxPrice) continue;
            var effectiveStock = d.P.EffectiveStock;
            if (effectiveStock <= 0) score *= 0.3; // hết hàng tụt hạng
            if (d.P.DisplayIsOnSale) score *= 1.2;
            result.Add(new SuggestItem(d.P.Id, d.P.Name, d.P.Brand, d.P.ImageUrl, price, d.P.DisplayIsOnSale, effectiveStock, Math.Round(score, 2), d.P.DisplayOriginalPrice));
        }
        var top = result.OrderByDescending(x => x.Score).Take(limit).ToList();
        _cache.Set(cacheKey, top, TimeSpan.FromMinutes(10));
        return top;
    }
}

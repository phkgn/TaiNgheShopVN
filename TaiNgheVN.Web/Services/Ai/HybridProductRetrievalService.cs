using System.Globalization;
using System.Linq.Expressions;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Core.Interfaces.Ai;
using TaiNgheVN.Core.Models;
using TaiNgheVN.Infrastructure.Data;

namespace TaiNgheVN.Web.Services.Ai;

/// <summary>
/// Hybrid product retrieval: khớp chính xác model/SKU bằng SQL, mở rộng ngữ nghĩa Qdrant
/// (Top-8 → Top-24), rồi fallback SQL theo token. Luôn áp dụng live filter trên DB
/// (IsActive + brand + category + giá/tồn kho trên cùng một biến thể) và không bao giờ ném lỗi
/// từ Qdrant/Ollama (trừ khi caller hủy).
/// </summary>
public sealed class HybridProductRetrievalService : IHybridProductRetrievalService
{
    private const int MaxFallbackTokens = 6;
    private const int MaxTokenLength = 64;
    private const int MaxScanCharacters = 4000;
    private const int MaxSqlCandidates = 60;

    private readonly AppDbContext _db;
    private readonly IEmbeddingService _embedding;
    private readonly IVectorStore _vectorStore;
    private readonly AiAssistantOptions _options;
    private readonly ILogger<HybridProductRetrievalService>? _logger;

    public HybridProductRetrievalService(
        AppDbContext db,
        IEmbeddingService embedding,
        IVectorStore vectorStore,
        IOptions<AiAssistantOptions> options,
        ILogger<HybridProductRetrievalService>? logger = null)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _embedding = embedding ?? throw new ArgumentNullException(nameof(embedding));
        _vectorStore = vectorStore ?? throw new ArgumentNullException(nameof(vectorStore));
        _options = options?.Value ?? new AiAssistantOptions();
        _logger = logger;
    }

    public async Task<IReadOnlyList<Product>> SearchProductsAsync(
        string query,
        int maxResults = 8,
        long? maxBudget = null,
        string? brand = null,
        int? categoryId = null,
        bool inStockOnly = true,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query))
            return Array.Empty<Product>();

        cancellationToken.ThrowIfCancellationRequested();

        if (maxResults < 1) maxResults = 1;
        else if (maxResults > 50) maxResults = 50;

        var trimmedQuery = query.Trim();
        var queryLower = trimmedQuery.ToLowerInvariant();
        var brandFilter = string.IsNullOrWhiteSpace(brand) ? null : brand.Trim();

        var results = new List<Product>();
        var seen = new HashSet<int>();

        // a) SQL exact matches (tên sản phẩm hoặc SKU biến thể đang hoạt động).
        var exactProducts = await ApplySqlLiveFilters(
                QueryWithIncludes()
                    .Where(p => p.Name.ToLower().Contains(queryLower)
                        || p.Variants.Any(v => v.IsActive
                            && (v.SKU.ToLower() == queryLower || v.SKU.ToLower().Contains(queryLower)))),
                maxBudget,
                brandFilter,
                categoryId,
                inStockOnly)
            .Take(MaxSqlCandidates)
            .ToListAsync(cancellationToken);

        foreach (var product in exactProducts
            .Where(p => MatchesLiveFilter(p, maxBudget, brandFilter, categoryId, inStockOnly))
            .OrderByDescending(p => ComputeExactRank(p, queryLower))
            .ThenBy(p => p.Id))
        {
            if (results.Count >= maxResults) break;
            if (seen.Add(product.Id)) results.Add(product);
        }

        // b) Semantic retrieval (Qdrant) — bỏ qua nếu đã đủ kết quả.
        if (results.Count < maxResults)
        {
            await TrySemanticMergeAsync(
                trimmedQuery,
                maxResults,
                maxBudget,
                brandFilter,
                categoryId,
                inStockOnly,
                results,
                seen,
                cancellationToken);
        }

        // c) SQL fallback theo token để lấp đầy tới maxResults.
        if (results.Count < maxResults)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var tokens = TokenizeQuery(trimmedQuery);
            if (tokens.Count > 0)
            {
                var predicate = BuildFallbackPredicate(tokens);
                var fallbackProducts = await ApplySqlLiveFilters(
                        QueryWithIncludes().Where(predicate),
                        maxBudget,
                        brandFilter,
                        categoryId,
                        inStockOnly)
                    .Take(MaxSqlCandidates)
                    .ToListAsync(cancellationToken);

                var ranked = fallbackProducts
                    .Where(p => MatchesLiveFilter(p, maxBudget, brandFilter, categoryId, inStockOnly))
                    .Select(p => new { Product = p, Hits = CountTokenHits(p, tokens) })
                    .Where(x => x.Hits > 0)
                    .OrderByDescending(x => x.Hits)
                    .ThenBy(x => x.Product.Id);

                foreach (var item in ranked)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (results.Count >= maxResults) break;
                    if (seen.Add(item.Product.Id)) results.Add(item.Product);
                }
            }
        }

        return results.Count <= maxResults ? results : results.Take(maxResults).ToList();
    }

    private IQueryable<Product> QueryWithIncludes()
        => _db.Products
            .AsNoTracking()
            .Include(p => p.Category)
            .Include(p => p.Variants);

    /// <summary>
    /// Đẩy các bộ lọc live (IsActive, brand, categoryId, inStockOnly, maxBudget trên cùng biến thể)
    /// và thứ tự sắp xếp xác định (Id) xuống SQL trước Take(MaxSqlCandidates) để tránh cắt sót
    /// sản phẩm phù hợp khi danh mục vượt quá 60 sản phẩm.
    /// </summary>
    private static IQueryable<Product> ApplySqlLiveFilters(
        IQueryable<Product> query,
        long? maxBudget,
        string? brandFilter,
        int? categoryId,
        bool inStockOnly)
    {
        query = query.Where(p => p.IsActive);

        if (brandFilter is not null)
        {
            var brandLower = brandFilter.ToLowerInvariant();
            query = query.Where(p => p.Brand != null && p.Brand.Trim().ToLower() == brandLower);
        }

        if (categoryId.HasValue)
        {
            var cid = categoryId.Value;
            query = query.Where(p => p.CategoryId == cid);
        }

        if (inStockOnly || maxBudget.HasValue)
        {
            var nowUtc = DateTime.UtcNow;
            var budget = maxBudget;
            query = query.Where(p =>
                p.Variants.Any()
                    ? p.Variants.Any(v =>
                        v.IsActive
                        && (!inStockOnly || v.Stock > 0)
                        && (!budget.HasValue
                            || ((v.PriceType == "base"
                                    ? (p.SalePrice.HasValue && p.SalePrice.Value > 0 && p.SalePrice.Value < p.Price
                                       && (!p.SaleEndDate.HasValue || p.SaleEndDate.Value > nowUtc)
                                        ? p.SalePrice.Value : p.Price)
                                    : v.PriceType == "extra"
                                        ? ((p.SalePrice.HasValue && p.SalePrice.Value > 0 && p.SalePrice.Value < p.Price
                                            && (!p.SaleEndDate.HasValue || p.SaleEndDate.Value > nowUtc)
                                            ? p.SalePrice.Value : p.Price) + v.ExtraPrice)
                                        : v.Price) <= budget.Value)))
                    : (!inStockOnly || p.Stock > 0)
                      && (!budget.HasValue
                          || ((p.SalePrice.HasValue && p.SalePrice.Value > 0 && p.SalePrice.Value < p.Price
                               && (!p.SaleEndDate.HasValue || p.SaleEndDate.Value > nowUtc)
                                ? p.SalePrice.Value : p.Price) <= budget.Value)));
        }

        return query.OrderBy(p => p.Id);
    }

    private async Task TrySemanticMergeAsync(
        string query,
        int maxResults,
        long? maxBudget,
        string? brandFilter,
        int? categoryId,
        bool inStockOnly,
        List<Product> results,
        HashSet<int> seen,
        CancellationToken cancellationToken)
    {
        try
        {
            var available = await _vectorStore.IsAvailableAsync(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (!available)
            {
                _logger?.LogDebug("Qdrant không khả dụng — bỏ qua tìm kiếm ngữ nghĩa sản phẩm.");
                return;
            }

            var queryVector = await _embedding.EmbedAsync(query, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();

            var filter = new VectorSearchFilter
            {
                DocType = "product",
                Visibility = "public",
                IsActive = true
            };

            var initialLimit = Math.Max(1, _options.EffectiveInitialTopK);
            var initialHits = await _vectorStore.SearchAsync(
                queryVector,
                filter,
                initialLimit,
                _options.EffectiveSimilarityThreshold,
                cancellationToken);
            await MergeVectorHitsAsync(
                initialHits,
                results,
                seen,
                maxResults,
                maxBudget,
                brandFilter,
                categoryId,
                inStockOnly,
                cancellationToken);

            if (results.Count >= maxResults)
                return;

            var expandedLimit = Math.Max(1, _options.EffectiveExpandedTopK);
            cancellationToken.ThrowIfCancellationRequested();
            var expandedHits = await _vectorStore.SearchAsync(
                queryVector,
                filter,
                expandedLimit,
                _options.EffectiveSimilarityThreshold,
                cancellationToken);
            await MergeVectorHitsAsync(
                expandedHits,
                results,
                seen,
                maxResults,
                maxBudget,
                brandFilter,
                categoryId,
                inStockOnly,
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Tìm kiếm ngữ nghĩa sản phẩm thất bại — chuyển sang fallback SQL.");
        }
    }

    private async Task MergeVectorHitsAsync(
        IReadOnlyList<VectorSearchResult>? hits,
        List<Product> results,
        HashSet<int> seen,
        int maxResults,
        long? maxBudget,
        string? brandFilter,
        int? categoryId,
        bool inStockOnly,
        CancellationToken cancellationToken)
    {
        if (hits is null || hits.Count == 0 || results.Count >= maxResults)
            return;

        var orderedIds = new List<int>();
        var orderedIdSet = new HashSet<int>();
        foreach (var hit in hits)
        {
            if (hit is null) continue;
            var productId = TryGetProductId(hit);
            if (productId is null) continue;
            if (seen.Contains(productId.Value)) continue;
            if (!orderedIdSet.Add(productId.Value)) continue;
            orderedIds.Add(productId.Value);
        }

        if (orderedIds.Count == 0)
            return;

        cancellationToken.ThrowIfCancellationRequested();
        var products = await QueryWithIncludes()
            .Where(p => orderedIds.Contains(p.Id))
            .ToListAsync(cancellationToken);

        var byId = new Dictionary<int, Product>(products.Count);
        foreach (var product in products)
            byId[product.Id] = product;

        foreach (var id in orderedIds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (results.Count >= maxResults) break;
            if (!byId.TryGetValue(id, out var product)) continue;
            if (!MatchesLiveFilter(product, maxBudget, brandFilter, categoryId, inStockOnly)) continue;
            if (seen.Add(product.Id)) results.Add(product);
        }
    }

    private static bool MatchesLiveFilter(
        Product product,
        long? maxBudget,
        string? brandFilter,
        int? categoryId,
        bool inStockOnly)
    {
        if (product is null || !product.IsActive)
            return false;

        if (brandFilter is not null
            && !string.Equals(product.Brand?.Trim(), brandFilter, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (categoryId.HasValue && product.CategoryId != categoryId.Value)
            return false;

        var variants = product.Variants;
        if (variants is { Count: > 0 })
        {
            foreach (var variant in variants)
            {
                if (variant is null || !variant.IsActive) continue;
                if (inStockOnly && variant.Stock <= 0) continue;
                if (maxBudget.HasValue && product.GetVariantEffectivePrice(variant) > maxBudget.Value) continue;
                return true;
            }
            return false;
        }

        if (inStockOnly && product.Stock <= 0)
            return false;
        if (maxBudget.HasValue && product.CurrentPrice > maxBudget.Value)
            return false;
        return true;
    }

    private static int ComputeExactRank(Product product, string queryLower)
    {
        var rank = 0;

        var variants = product.Variants;
        if (variants is not null)
        {
            foreach (var variant in variants)
            {
                if (variant is null || !variant.IsActive || string.IsNullOrWhiteSpace(variant.SKU))
                    continue;
                var skuLower = variant.SKU.Trim().ToLowerInvariant();
                if (string.Equals(skuLower, queryLower, StringComparison.Ordinal))
                {
                    rank += 4;
                    break;
                }
                if (skuLower.Contains(queryLower, StringComparison.Ordinal))
                {
                    rank += 1;
                    break;
                }
            }
        }

        var name = (product.Name ?? string.Empty).Trim();
        var nameLower = name.ToLowerInvariant();
        if (string.Equals(nameLower, queryLower, StringComparison.Ordinal))
        {
            rank += 4;
        }
        else if (nameLower.Contains(queryLower, StringComparison.Ordinal))
        {
            rank += 2;
        }
        else
        {
            var brand = (product.Brand ?? string.Empty).Trim().ToLowerInvariant();
            var category = (product.Category?.Name ?? string.Empty).Trim().ToLowerInvariant();
            if (brand.Contains(queryLower, StringComparison.Ordinal)
                || category.Contains(queryLower, StringComparison.Ordinal))
            {
                rank += 1;
            }
        }

        return rank;
    }

    private static int? TryGetProductId(VectorSearchResult hit)
    {
        if (hit.Payload is null || !hit.Payload.TryGetValue("entityId", out var raw))
            return null;
        return TryParsePositiveInt(raw);
    }

    private static int? TryParsePositiveInt(object? raw)
    {
        if (raw is null) return null;
        if (raw is int intValue) return intValue > 0 ? intValue : null;
        if (raw is long longValue) return longValue > 0 && longValue <= int.MaxValue ? (int)longValue : null;
        if (raw is short shortValue) return shortValue > 0 ? shortValue : null;
        if (raw is byte byteValue) return byteValue > 0 ? byteValue : null;
        if (raw is uint uintValue) return uintValue > 0 && uintValue <= int.MaxValue ? (int)uintValue : null;
        if (raw is double doubleValue)
        {
            return doubleValue > 0 && doubleValue <= int.MaxValue
                   && Math.Abs(doubleValue - Math.Round(doubleValue)) < 1e-9
                ? (int)doubleValue
                : null;
        }
        if (raw is float floatValue)
        {
            return floatValue > 0 && floatValue <= int.MaxValue
                   && Math.Abs(floatValue - MathF.Round(floatValue)) < 1e-4f
                ? (int)floatValue
                : null;
        }
        if (raw is decimal decimalValue)
        {
            return decimalValue > 0 && decimalValue <= int.MaxValue && decimalValue == decimal.Truncate(decimalValue)
                ? (int)decimalValue
                : null;
        }
        if (raw is string textValue)
        {
            return int.TryParse(textValue.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                   && parsed > 0
                ? parsed
                : null;
        }
        if (raw is JsonElement element)
        {
            if (element.ValueKind == JsonValueKind.String)
            {
                return int.TryParse(
                           (element.GetString() ?? string.Empty).Trim(),
                           NumberStyles.Integer,
                           CultureInfo.InvariantCulture,
                           out var parsedString)
                       && parsedString > 0
                    ? parsedString
                    : null;
            }
            if (element.ValueKind == JsonValueKind.Number)
            {
                if (element.TryGetInt32(out var number)) return number > 0 ? number : null;
                if (element.TryGetInt64(out var longNumber))
                    return longNumber > 0 && longNumber <= int.MaxValue ? (int)longNumber : null;
                if (element.TryGetDouble(out var doubleNumber)
                    && doubleNumber > 0
                    && doubleNumber <= int.MaxValue
                    && Math.Abs(doubleNumber - Math.Round(doubleNumber)) < 1e-9)
                {
                    return (int)doubleNumber;
                }
            }
        }
        return null;
    }

    private static List<string> TokenizeQuery(string query)
    {
        var tokens = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var buffer = new StringBuilder();
        var scanLength = Math.Min(query.Length, MaxScanCharacters);

        for (var i = 0; i < scanLength && tokens.Count < MaxFallbackTokens; i++)
        {
            var ch = query[i];
            if (char.IsLetterOrDigit(ch))
            {
                if (buffer.Length < MaxTokenLength)
                    buffer.Append(char.ToLowerInvariant(ch));
            }
            else
            {
                FlushToken(buffer, tokens, seen);
            }
        }
        FlushToken(buffer, tokens, seen);
        return tokens;
    }

    private static void FlushToken(StringBuilder buffer, List<string> tokens, HashSet<string> seen)
    {
        if (buffer.Length == 0 || tokens.Count >= MaxFallbackTokens)
            return;

        var token = buffer.ToString();
        buffer.Clear();
        if (token.Length < 2)
            return;
        if (seen.Add(token))
            tokens.Add(token);
    }

    private static Expression<Func<Product, bool>> BuildFallbackPredicate(IReadOnlyList<string> tokens)
    {
        var productParam = Expression.Parameter(typeof(Product), "p");
        var toLowerMethod = typeof(string).GetMethod(nameof(string.ToLower), Type.EmptyTypes)!;
        var containsMethod = typeof(string).GetMethod(nameof(string.Contains), new[] { typeof(string) })!;
        var anyVariantMethod = typeof(Enumerable)
            .GetMethods()
            .First(m => m.Name == nameof(Enumerable.Any)
                        && m.IsGenericMethodDefinition
                        && m.GetParameters().Length == 2)
            .MakeGenericMethod(typeof(ProductVariant));

        Expression? combined = null;
        foreach (var token in tokens)
        {
            Expression ContainsIgnoreCase(Expression stringExpression)
                => Expression.Call(
                    Expression.Call(stringExpression, toLowerMethod),
                    containsMethod,
                    Expression.Constant(token));

            // p.Name.ToLower().Contains(token)
            Expression tokenExpression = ContainsIgnoreCase(
                Expression.Property(productParam, nameof(Product.Name)));

            // p.Brand != null && p.Brand.ToLower().Contains(token)
            var brandProperty = Expression.Property(productParam, nameof(Product.Brand));
            tokenExpression = Expression.OrElse(
                tokenExpression,
                Expression.AndAlso(
                    Expression.NotEqual(brandProperty, Expression.Constant(null, typeof(string))),
                    ContainsIgnoreCase(brandProperty)));

            // p.Category != null && p.Category.Name.ToLower().Contains(token)
            var categoryProperty = Expression.Property(productParam, nameof(Product.Category));
            var categoryName = Expression.Property(categoryProperty, nameof(Category.Name));
            tokenExpression = Expression.OrElse(
                tokenExpression,
                Expression.AndAlso(
                    Expression.NotEqual(categoryProperty, Expression.Constant(null, typeof(Category))),
                    ContainsIgnoreCase(categoryName)));

            // p.Variants.Any(v => v.IsActive && (SKU/Color/OptionName contains token))
            var variantParam = Expression.Parameter(typeof(ProductVariant), "v");
            var variantActive = Expression.Property(variantParam, nameof(ProductVariant.IsActive));
            var variantContains = Expression.OrElse(
                Expression.OrElse(
                    ContainsIgnoreCase(Expression.Property(variantParam, nameof(ProductVariant.SKU))),
                    ContainsIgnoreCase(Expression.Property(variantParam, nameof(ProductVariant.Color)))),
                ContainsIgnoreCase(Expression.Property(variantParam, nameof(ProductVariant.OptionName))));
            var variantPredicate = Expression.Lambda<Func<ProductVariant, bool>>(
                Expression.AndAlso(variantActive, variantContains),
                variantParam);

            var variantsExpression = Expression.Property(productParam, nameof(Product.Variants));
            tokenExpression = Expression.OrElse(
                tokenExpression,
                Expression.Call(anyVariantMethod, variantsExpression, variantPredicate));

            combined = combined is null ? tokenExpression : Expression.OrElse(combined, tokenExpression);
        }

        var body = combined ?? Expression.Constant(false);
        return Expression.Lambda<Func<Product, bool>>(body, productParam);
    }

    private static int CountTokenHits(Product product, IReadOnlyList<string> tokens)
    {
        if (tokens.Count == 0)
            return 0;

        var name = (product.Name ?? string.Empty).ToLowerInvariant();
        var brand = (product.Brand ?? string.Empty).ToLowerInvariant();
        var category = (product.Category?.Name ?? string.Empty).ToLowerInvariant();
        var variants = product.Variants;
        var hits = 0;

        foreach (var token in tokens)
        {
            var matched = name.Contains(token, StringComparison.Ordinal)
                || brand.Contains(token, StringComparison.Ordinal)
                || category.Contains(token, StringComparison.Ordinal);

            if (!matched && variants is not null)
            {
                foreach (var variant in variants)
                {
                    if (variant is null || !variant.IsActive) continue;
                    if ((variant.SKU ?? string.Empty).ToLowerInvariant().Contains(token, StringComparison.Ordinal)
                        || (variant.Color ?? string.Empty).ToLowerInvariant().Contains(token, StringComparison.Ordinal)
                        || (variant.OptionName ?? string.Empty).ToLowerInvariant().Contains(token, StringComparison.Ordinal))
                    {
                        matched = true;
                        break;
                    }
                }
            }

            if (matched) hits++;
        }

        return hits;
    }
}

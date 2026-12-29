using System.Globalization;
using System.Linq.Expressions;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TaiNgheVN.Core;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Core.Interfaces.Ai;
using TaiNgheVN.Core.Models;
using TaiNgheVN.Core.Pricing;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Web.Services;

namespace TaiNgheVN.Web.Services.Ai;

public static class AiToolNames
{
    public const string SearchProductsSemantic = "search_products_semantic";
    public const string FilterProductsCatalog = "filter_products_catalog";
    public const string GetProductDetails = "get_product_details";
    public const string CompareProducts = "compare_products";
    public const string SearchStorePolicies = "search_store_policies";
    public const string GetMyOrdersAndReturns = "get_my_orders_and_returns";
    public const string GetMyMembershipAndCoupons = "get_my_membership_and_coupons";
    public const string GetMyCartSummary = "get_my_cart_summary";
    public const string QueryShopOrdersNeedingAction = "query_shop_orders_needing_action";
    public const string GetLowStockProducts = "get_low_stock_products";
    public const string GetPendingReturnsAndReviews = "get_pending_returns_and_reviews";
    public const string GetPurchaseOrdersAndRestock = "get_purchase_orders_and_restock";
    public const string GetRevenueSummary = "get_revenue_summary";
    public const string GetAuditAndStockLogs = "get_audit_and_stock_logs";
    public const string GetAiSystemStatus = "get_ai_system_status";
    public const string GetCustomerAnalytics = "get_customer_analytics";
    public const string GetCouponAndPromotionPerformance = "get_coupon_and_promotion_performance";
}

public interface IAiToolRegistry
{
    IReadOnlyList<LlmToolDefinition> GetToolDefinitions(AiEffectiveRole role);
    IReadOnlyCollection<string> GetAllowedToolNames(AiEffectiveRole role);
    bool IsToolAllowed(AiEffectiveRole role, string? toolName);
    Task<AiToolResult> ExecuteToolAsync(
        AiEffectiveRole role,
        string? toolName,
        string? argumentsJson,
        string userId,
        CancellationToken cancellationToken = default);
}

public sealed class AiToolRegistry : IAiToolRegistry
{
    private const int MaxOllamaHealthTimeoutSeconds = 3;
    private const int MaxOutputListCap = 20;

    private static readonly string[] CustomerToolNames =
    {
        AiToolNames.SearchProductsSemantic,
        AiToolNames.FilterProductsCatalog,
        AiToolNames.GetProductDetails,
        AiToolNames.CompareProducts,
        AiToolNames.SearchStorePolicies,
        AiToolNames.GetMyOrdersAndReturns,
        AiToolNames.GetMyMembershipAndCoupons,
        AiToolNames.GetMyCartSummary
    };

    private static readonly string[] ManagerOnlyToolNames =
    {
        AiToolNames.QueryShopOrdersNeedingAction,
        AiToolNames.GetLowStockProducts,
        AiToolNames.GetPendingReturnsAndReviews,
        AiToolNames.GetPurchaseOrdersAndRestock
    };

    private static readonly string[] AdminOnlyToolNames =
    {
        AiToolNames.GetRevenueSummary,
        AiToolNames.GetAuditAndStockLogs,
        AiToolNames.GetAiSystemStatus,
        AiToolNames.GetCustomerAnalytics,
        AiToolNames.GetCouponAndPromotionPerformance
    };

    private static readonly IReadOnlyList<string> CustomerTools =
        Array.AsReadOnly(CustomerToolNames);

    private static readonly IReadOnlyList<string> ManagerTools =
        Array.AsReadOnly(CustomerToolNames.Concat(ManagerOnlyToolNames).ToArray());

    private static readonly IReadOnlyList<string> AdminTools =
        Array.AsReadOnly(CustomerToolNames.Concat(ManagerOnlyToolNames).Concat(AdminOnlyToolNames).ToArray());

    private static readonly IReadOnlyDictionary<string, LlmToolDefinition> ToolDefinitions =
        BuildToolDefinitions();

    private static readonly HashSet<string> SafeAuditEntityNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Product",
        "Order",
        "OrderItem",
        "Category",
        "Coupon",
        "ReturnRequest",
        "ReturnRequestItem",
        "ProductVariant",
        "Banner",
        "Review",
        "PurchaseOrder",
        "PurchaseOrderItem",
        "StockLog"
    };

    private static readonly Regex HtmlTagRegex = new("<[^>]*>", RegexOptions.Compiled);
    private static readonly Regex WhitespaceRegex = new("\\s+", RegexOptions.Compiled);

    private readonly AppDbContext _db;
    private readonly IHybridProductRetrievalService? _hybridRetrieval;
    private readonly IPolicyRetrievalService? _policyRetrieval;
    private readonly StockService? _stockService;
    private readonly IVectorStore? _vectorStore;
    private readonly IHttpClientFactory? _httpClientFactory;
    private readonly AiAssistantOptions _options;
    private readonly ILogger<AiToolRegistry>? _logger;

    public AiToolRegistry(
        AppDbContext db,
        IHybridProductRetrievalService hybridRetrieval,
        IPolicyRetrievalService policyRetrieval,
        StockService stockService,
        IVectorStore vectorStore,
        IHttpClientFactory? httpClientFactory = null,
        IOptions<AiAssistantOptions>? options = null,
        ILogger<AiToolRegistry>? logger = null)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _hybridRetrieval = hybridRetrieval;
        _policyRetrieval = policyRetrieval;
        _stockService = stockService;
        _vectorStore = vectorStore;
        _httpClientFactory = httpClientFactory;
        _options = options?.Value ?? new AiAssistantOptions();
        _logger = logger;
    }

    public IReadOnlyList<LlmToolDefinition> GetToolDefinitions(AiEffectiveRole role)
    {
        var names = GetAllowedNames(role);
        var definitions = new List<LlmToolDefinition>(names.Count);
        foreach (var name in names)
        {
            if (ToolDefinitions.TryGetValue(name, out var definition))
                definitions.Add(definition);
        }
        return definitions;
    }

    public IReadOnlyCollection<string> GetAllowedToolNames(AiEffectiveRole role)
        => GetAllowedNames(role);

    public bool IsToolAllowed(AiEffectiveRole role, string? toolName)
    {
        if (string.IsNullOrWhiteSpace(toolName))
            return false;

        var normalized = toolName.Trim();
        foreach (var allowed in GetAllowedNames(role))
        {
            if (string.Equals(allowed, normalized, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public async Task<AiToolResult> ExecuteToolAsync(
        AiEffectiveRole role,
        string? toolName,
        string? argumentsJson,
        string userId,
        CancellationToken cancellationToken = default)
    {
        if (!IsToolAllowed(role, toolName))
            return AiToolResult.Fail(toolName ?? string.Empty, "forbidden");

        var normalizedName = (toolName ?? string.Empty).Trim().ToLowerInvariant();
        var contextUserId = userId ?? string.Empty;

        try
        {
            var effectiveJson = string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson;
            using var document = JsonDocument.Parse(effectiveJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return AiToolResult.Fail(normalizedName, "invalid_arguments_json: arguments phải là JSON object.");

            return await DispatchAsync(role, normalizedName, root, contextUserId, cancellationToken);
        }
        catch (ToolArgumentException ex)
        {
            return AiToolResult.Fail(normalizedName, ex.Message);
        }
        catch (JsonException)
        {
            return AiToolResult.Fail(normalizedName, "invalid_arguments_json: JSON không hợp lệ.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return AiToolResult.Fail(normalizedName, "timeout");
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "AI tool {ToolName} thất bại ngoài dự kiến.", normalizedName);
            return AiToolResult.Fail(normalizedName, "tool_execution_failed");
        }
    }

    private async Task<AiToolResult> DispatchAsync(
        AiEffectiveRole role,
        string toolName,
        JsonElement args,
        string userId,
        CancellationToken cancellationToken)
    {
        return toolName switch
        {
            AiToolNames.SearchProductsSemantic => await SearchProductsSemanticAsync(args, cancellationToken),
            AiToolNames.FilterProductsCatalog => await FilterProductsCatalogAsync(args, cancellationToken),
            AiToolNames.GetProductDetails => await GetProductDetailsAsync(args, cancellationToken),
            AiToolNames.CompareProducts => await CompareProductsAsync(args, cancellationToken),
            AiToolNames.SearchStorePolicies => await SearchStorePoliciesAsync(args, cancellationToken),
            AiToolNames.GetMyOrdersAndReturns => await GetMyOrdersAndReturnsAsync(args, userId, cancellationToken),
            AiToolNames.GetMyMembershipAndCoupons => await GetMyMembershipAndCouponsAsync(userId, cancellationToken),
            AiToolNames.GetMyCartSummary => await GetMyCartSummaryAsync(userId, cancellationToken),
            AiToolNames.QueryShopOrdersNeedingAction => await QueryShopOrdersNeedingActionAsync(args, cancellationToken),
            AiToolNames.GetLowStockProducts => await GetLowStockProductsAsync(cancellationToken),
            AiToolNames.GetPendingReturnsAndReviews => await GetPendingReturnsAndReviewsAsync(args, cancellationToken),
            AiToolNames.GetPurchaseOrdersAndRestock => await GetPurchaseOrdersAndRestockAsync(args, cancellationToken),
            AiToolNames.GetRevenueSummary => await GetRevenueSummaryAsync(args, cancellationToken),
            AiToolNames.GetAuditAndStockLogs => await GetAuditAndStockLogsAsync(args, cancellationToken),
            AiToolNames.GetAiSystemStatus => await GetAiSystemStatusAsync(cancellationToken),
            AiToolNames.GetCustomerAnalytics => await GetCustomerAnalyticsAsync(args, cancellationToken),
            AiToolNames.GetCouponAndPromotionPerformance => await GetCouponAndPromotionPerformanceAsync(args, cancellationToken),
            _ => AiToolResult.Fail(toolName, "forbidden")
        };
    }

    private static IReadOnlyList<string> GetAllowedNames(AiEffectiveRole role) => role switch
    {
        AiEffectiveRole.Customer => CustomerTools,
        AiEffectiveRole.Manager => ManagerTools,
        AiEffectiveRole.Admin => AdminTools,
        _ => Array.Empty<string>()
    };

    // ---------------------------------------------------------------------
    // Tool 1: search_products_semantic
    // ---------------------------------------------------------------------
    private async Task<AiToolResult> SearchProductsSemanticAsync(JsonElement args, CancellationToken cancellationToken)
    {
        const string tool = AiToolNames.SearchProductsSemantic;

        var query = GetRequiredString(args, "query");
        if (string.IsNullOrWhiteSpace(query))
            throw new ToolArgumentException("Tham số 'query' không được rỗng.");

        var maxResults = Math.Clamp(GetOptionalInt(args, "maxResults") ?? 8, 1, 10);
        var maxBudget = GetOptionalLong(args, "maxBudget");
        if (maxBudget is < 0)
            throw new ToolArgumentException("Tham số 'maxBudget' phải lớn hơn hoặc bằng 0.");

        var brand = NormalizeOptionalString(GetOptionalString(args, "brand"));
        var categoryId = GetOptionalInt(args, "categoryId");
        if (categoryId is <= 0)
            throw new ToolArgumentException("Tham số 'categoryId' phải lớn hơn 0.");
        var inStockOnly = GetOptionalBool(args, "inStockOnly") ?? true;

        if (_hybridRetrieval is null)
            return AiToolResult.Fail(tool, "service_unavailable");

        var products = await _hybridRetrieval.SearchProductsAsync(
            query.Trim(),
            maxResults,
            maxBudget,
            brand,
            categoryId,
            inStockOnly,
            cancellationToken);

        var items = new List<AiProductSummary>();
        var cards = new List<AiProductCard>();
        var citations = new List<AiCitation>();

        if (products is not null)
        {
            foreach (var product in products)
            {
                if (items.Count >= maxResults) break;
                if (product is null || !product.IsActive) continue;

                var summary = BuildProductSummary(product);
                items.Add(summary);
                cards.Add(BuildProductCard(product));
                citations.Add(new AiCitation(summary.Name, summary.Url, "product"));
            }
        }

        return AiToolResult.Ok(
            tool,
            new
            {
                query = query.Trim(),
                count = items.Count,
                items
            },
            citations,
            cards);
    }

    // ---------------------------------------------------------------------
    // Tool 2: filter_products_catalog
    // ---------------------------------------------------------------------
    private async Task<AiToolResult> FilterProductsCatalogAsync(JsonElement args, CancellationToken cancellationToken)
    {
        const string tool = AiToolNames.FilterProductsCatalog;

        var minPrice = GetOptionalLong(args, "minPrice");
        if (minPrice is < 0)
            throw new ToolArgumentException("Tham số 'minPrice' phải lớn hơn hoặc bằng 0.");

        var maxPrice = GetOptionalLong(args, "maxPrice");
        if (maxPrice is < 0)
            throw new ToolArgumentException("Tham số 'maxPrice' phải lớn hơn hoặc bằng 0.");

        if (minPrice.HasValue && maxPrice.HasValue && minPrice.Value > maxPrice.Value)
        {
            var swap = minPrice;
            minPrice = maxPrice;
            maxPrice = swap;
        }

        var brandInput = NormalizeOptionalString(GetOptionalString(args, "brand"));
        var categoryId = GetOptionalInt(args, "categoryId");
        if (categoryId is <= 0)
            throw new ToolArgumentException("Tham số 'categoryId' phải lớn hơn 0.");
        var inStockOnly = GetOptionalBool(args, "inStockOnly") ?? true;
        var maxResults = Math.Clamp(GetOptionalInt(args, "maxResults") ?? 10, 1, 20);

        var now = DateTime.UtcNow;

        var baseQuery = _db.Products
            .AsNoTracking()
            .Include(p => p.Category)
            .Include(p => p.Variants)
            .Where(p => p.IsActive);

        if (categoryId.HasValue)
        {
            var categoryValue = categoryId.Value;
            baseQuery = baseQuery.Where(p => p.CategoryId == categoryValue);
        }

        if (brandInput is not null)
        {
            var brandLower = brandInput.ToLowerInvariant();
            baseQuery = baseQuery.Where(p => p.Brand != null && p.Brand.ToLower() == brandLower);
        }

        int totalMatched;
        List<Product> matched;

        try
        {
            var filtered =
                from p in baseQuery
                let saleActive = p.SalePrice != null
                    && p.SalePrice > 0
                    && p.SalePrice < p.Price
                    && (p.SaleEndDate == null || p.SaleEndDate > now)
                let currentPrice = saleActive ? (p.SalePrice ?? p.Price) : p.Price
                let lowestVariantPrice = p.Variants.Any(v => v.IsActive)
                    ? p.Variants
                        .Where(v => v.IsActive)
                        .Min(v => v.PriceType == "base"
                            ? currentPrice
                            : (v.PriceType == "extra" ? currentPrice + v.ExtraPrice : v.Price))
                    : currentPrice
                where (p.Variants.Any()
                    ? p.Variants.Any(v => v.IsActive
                        && (!inStockOnly || v.Stock > 0)
                        && (!minPrice.HasValue
                            || (v.PriceType == "base"
                                ? currentPrice
                                : (v.PriceType == "extra" ? currentPrice + v.ExtraPrice : v.Price)) >= minPrice.Value)
                        && (!maxPrice.HasValue
                            || (v.PriceType == "base"
                                ? currentPrice
                                : (v.PriceType == "extra" ? currentPrice + v.ExtraPrice : v.Price)) <= maxPrice.Value))
                    : ((!inStockOnly || p.Stock > 0)
                        && (!minPrice.HasValue || currentPrice >= minPrice.Value)
                        && (!maxPrice.HasValue || currentPrice <= maxPrice.Value)))
                orderby lowestVariantPrice, p.Id
                select p;

            totalMatched = await filtered.CountAsync(cancellationToken);
            matched = await filtered.Take(maxResults).ToListAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Truy vấn lọc catalog bằng LINQ thất bại; chuyển sang lọc trong bộ nhớ.");
            var activeProducts = await baseQuery.ToListAsync(cancellationToken);
            var eligible = activeProducts
                .Where(p => MatchesCatalogFilter(p, minPrice, maxPrice, inStockOnly))
                .ToList();
            totalMatched = eligible.Count;
            matched = eligible
                .OrderBy(GetLowestActiveEffectivePrice)
                .ThenBy(p => p.Id)
                .Take(maxResults)
                .ToList();
        }

        var items = new List<AiProductSummary>();
        var cards = new List<AiProductCard>();
        var citations = new List<AiCitation>();

        foreach (var product in matched)
        {
            var summary = BuildProductSummary(product);
            items.Add(summary);
            cards.Add(BuildProductCard(product));
            citations.Add(new AiCitation(summary.Name, summary.Url, "product"));
        }

        return AiToolResult.Ok(
            tool,
            new
            {
                appliedFilters = new
                {
                    minPrice,
                    maxPrice,
                    brand = brandInput,
                    categoryId,
                    inStockOnly,
                    maxResults
                },
                totalMatched,
                returned = items.Count,
                items
            },
            citations,
            cards);
    }

    // ---------------------------------------------------------------------
    // Tool 3: get_product_details
    // ---------------------------------------------------------------------
    private async Task<AiToolResult> GetProductDetailsAsync(JsonElement args, CancellationToken cancellationToken)
    {
        const string tool = AiToolNames.GetProductDetails;

        var productId = GetRequiredInt(args, "productId");
        if (productId <= 0)
            throw new ToolArgumentException("Tham số 'productId' phải lớn hơn 0.");

        var product = await _db.Products
            .AsNoTracking()
            .Include(p => p.Category)
            .Include(p => p.Variants)
            .FirstOrDefaultAsync(p => p.Id == productId && p.IsActive, cancellationToken);

        if (product is null)
            return AiToolResult.Fail(tool, "not_found");

        var activeVariants = GetActiveVariants(product);
        var variants = activeVariants
            .Select(v => new AiVariantDetail(
                v.Id,
                v.SKU ?? string.Empty,
                v.Color ?? string.Empty,
                v.OptionName ?? string.Empty,
                v.PriceType ?? string.Empty,
                product.GetVariantEffectivePrice(v),
                product.GetVariantOriginalPrice(v),
                v.Stock,
                StockService.IsLowStock(v.Stock)))
            .ToList();

        var pricing = GetPricingAndStock(product, activeVariants);

        var approvedReviews = _db.Reviews.AsNoTracking()
            .Where(r => r.ProductId == productId && r.IsApproved);

        var reviewCount = await approvedReviews.CountAsync(cancellationToken);
        double averageRating = 0d;
        if (reviewCount > 0)
        {
            var average = await approvedReviews.AverageAsync(r => (double)r.Rating, cancellationToken);
            averageRating = Math.Round(average, 2, MidpointRounding.AwayFromZero);
        }

        var reviewRows = await approvedReviews
            .OrderByDescending(r => r.CreatedDate)
            .ThenByDescending(r => r.Id)
            .Take(10)
            .Select(r => new { r.Rating, r.Comment, r.CreatedDate })
            .ToListAsync(cancellationToken);

        var reviews = reviewRows
            .Select(r => new AiReviewDto(
                r.Rating,
                WrapOptional(r.Comment, Review.CommentMaxLength),
                r.CreatedDate.AsUtc()))
            .ToList();

        var specs = FlattenSpecs(product.TechSpecsJson);
        var imageUrl = SafeImageUrl(product.ImageUrl);
        var url = $"/Products/Details/{product.Id}";
        var card = BuildProductCard(product);

        var payload = new
        {
            productId = product.Id,
            name = product.Name ?? string.Empty,
            brand = NormalizeOptionalString(product.Brand),
            categoryName = product.Category?.Name,
            priceFrom = pricing.PriceFrom,
            priceTo = pricing.PriceTo,
            discountPercent = pricing.DiscountPercent,
            inStock = pricing.InStock,
            stock = pricing.Stock,
            description = AiUntrusted.Wrap(StripHtml(product.Description, 1000), 1000),
            specs = specs.ToDictionary(kv => kv.Key, kv => AiUntrusted.Wrap(kv.Value, 300), StringComparer.Ordinal),
            variants,
            averageRating,
            reviewCount,
            reviews,
            imageUrl,
            url
        };

        return AiToolResult.Ok(
            tool,
            payload,
            new[] { new AiCitation(product.Name ?? string.Empty, url, "product") },
            new[] { card });
    }

    // ---------------------------------------------------------------------
    // Tool 4: compare_products
    // ---------------------------------------------------------------------
    private async Task<AiToolResult> CompareProductsAsync(JsonElement args, CancellationToken cancellationToken)
    {
        const string tool = AiToolNames.CompareProducts;

        var rawIds = GetRequiredIntArray(args, "productIds");
        var distinctIds = new List<int>();
        var seen = new HashSet<int>();
        foreach (var id in rawIds)
        {
            if (id <= 0)
                throw new ToolArgumentException("Mỗi phần tử trong 'productIds' phải là số nguyên lớn hơn 0.");
            if (seen.Add(id))
                distinctIds.Add(id);
        }

        if (distinctIds.Count < 2 || distinctIds.Count > 3)
            throw new ToolArgumentException("Tham số 'productIds' phải chứa từ 2 đến 3 sản phẩm khác nhau.");

        var products = await _db.Products
            .AsNoTracking()
            .Include(p => p.Category)
            .Include(p => p.Variants)
            .Where(p => p.IsActive && distinctIds.Contains(p.Id))
            .ToListAsync(cancellationToken);

        var byId = new Dictionary<int, Product>();
        foreach (var product in products)
            byId[product.Id] = product;

        var ordered = new List<Product>();
        foreach (var id in distinctIds)
        {
            if (byId.TryGetValue(id, out var product))
                ordered.Add(product);
        }

        if (ordered.Count < 2)
            return AiToolResult.Fail(tool, "not_enough_products");

        var items = new List<AiProductComparisonDto>();
        var cards = new List<AiProductCard>();
        var citations = new List<AiCitation>();

        foreach (var product in ordered)
        {
            var activeVariants = GetActiveVariants(product);
            var pricing = GetPricingAndStock(product, activeVariants);
            var variants = activeVariants
                .Select(v => new AiVariantDetail(
                    v.Id,
                    v.SKU ?? string.Empty,
                    v.Color ?? string.Empty,
                    v.OptionName ?? string.Empty,
                    v.PriceType ?? string.Empty,
                    product.GetVariantEffectivePrice(v),
                    product.GetVariantOriginalPrice(v),
                    v.Stock,
                    StockService.IsLowStock(v.Stock)))
                .ToList();

            var url = $"/Products/Details/{product.Id}";
            items.Add(new AiProductComparisonDto(
                product.Id,
                product.Name ?? string.Empty,
                NormalizeOptionalString(product.Brand),
                product.Category?.Name,
                FlattenSpecs(product.TechSpecsJson)
                    .ToDictionary(kv => kv.Key, kv => AiUntrusted.Wrap(kv.Value, 300), StringComparer.Ordinal),
                pricing.PriceFrom,
                pricing.PriceTo,
                pricing.Stock,
                pricing.InStock,
                variants,
                SafeImageUrl(product.ImageUrl),
                url));

            cards.Add(BuildProductCard(product));
            citations.Add(new AiCitation(product.Name ?? string.Empty, url, "product"));
        }

        return AiToolResult.Ok(
            tool,
            new
            {
                count = items.Count,
                items
            },
            citations,
            cards);
    }

    // ---------------------------------------------------------------------
    // Tool 5: search_store_policies
    // ---------------------------------------------------------------------
    private async Task<AiToolResult> SearchStorePoliciesAsync(JsonElement args, CancellationToken cancellationToken)
    {
        const string tool = AiToolNames.SearchStorePolicies;

        var query = GetOptionalString(args, "query") ?? string.Empty;
        var slug = NormalizeOptionalString(GetOptionalString(args, "slug"));
        var maxResults = Math.Clamp(GetOptionalInt(args, "maxResults") ?? 5, 1, 10);

        if (_policyRetrieval is null)
            return AiToolResult.Fail(tool, "service_unavailable");

        var snippets = await _policyRetrieval.SearchPoliciesAsync(
            query.Trim(),
            maxResults,
            slug,
            cancellationToken);

        var items = new List<AiPolicyItemDto>();
        if (snippets is not null)
        {
            foreach (var snippet in snippets)
            {
                if (items.Count >= maxResults) break;
                if (snippet is null) continue;
                items.Add(new AiPolicyItemDto(
                    snippet.Slug,
                    snippet.Title,
                    snippet.Text,
                    snippet.Source,
                    snippet.Score));
            }
        }

        return AiToolResult.Ok(
            tool,
            new
            {
                query = query.Trim(),
                slug,
                count = items.Count,
                items
            });
    }

    // ---------------------------------------------------------------------
    // Tool 6: get_my_orders_and_returns
    // ---------------------------------------------------------------------
    private async Task<AiToolResult> GetMyOrdersAndReturnsAsync(
        JsonElement args,
        string userId,
        CancellationToken cancellationToken)
    {
        const string tool = AiToolNames.GetMyOrdersAndReturns;

        if (string.IsNullOrWhiteSpace(userId))
            return AiToolResult.Fail(tool, "missing_user_context");

        var limit = Math.Clamp(GetOptionalInt(args, "limit") ?? 5, 1, 10);
        var statusRaw = NormalizeOptionalString(GetOptionalString(args, "status"));
        OrderStatus? statusFilter = null;
        if (statusRaw is not null
            && Enum.TryParse<OrderStatus>(statusRaw, true, out var parsedStatus)
            && Enum.IsDefined(typeof(OrderStatus), parsedStatus))
        {
            statusFilter = parsedStatus;
        }

        var ordersQuery = _db.Orders.AsNoTracking().Where(o => o.UserId == userId);
        if (statusFilter.HasValue)
        {
            var statusValue = statusFilter.Value;
            ordersQuery = ordersQuery.Where(o => o.Status == statusValue);
        }

        var orderRows = await ordersQuery
            .OrderByDescending(o => o.OrderDate)
            .ThenByDescending(o => o.Id)
            .Take(limit)
            .Select(o => new
            {
                o.Id,
                o.OrderDate,
                o.Status,
                o.PaymentMethod,
                o.PaymentStatus,
                o.Total,
                o.DiscountedTotal,
                o.ShippingFee,
                o.RefundedAmount,
                Items = o.OrderItems
                    .OrderBy(i => i.Id)
                    .Select(i => new
                    {
                        i.ProductId,
                        i.ProductName,
                        i.VariantInfo,
                        i.Quantity,
                        i.ReturnedQuantity,
                        i.UnitPrice
                    })
                    .ToList()
            })
            .ToListAsync(cancellationToken);

        var orders = new List<AiCustomerOrderDto>(orderRows.Count);
        var citations = new List<AiCitation>();
        var citationSeen = new HashSet<int>();

        foreach (var row in orderRows)
        {
            var items = row.Items
                .Select(i => new AiCustomerOrderItemDto(
                    i.ProductId,
                    i.ProductName ?? string.Empty,
                    string.IsNullOrWhiteSpace(i.VariantInfo) ? null : i.VariantInfo,
                    i.Quantity,
                    i.ReturnedQuantity,
                    i.UnitPrice))
                .ToList();

            orders.Add(new AiCustomerOrderDto(
                row.Id,
                row.OrderDate.AsUtc(),
                row.Status.ToString(),
                row.PaymentMethod.ToString(),
                row.PaymentStatus.ToString(),
                row.Total,
                row.DiscountedTotal,
                row.ShippingFee,
                row.RefundedAmount,
                NetRevenue(row.DiscountedTotal, row.RefundedAmount),
                items));

            foreach (var item in items)
            {
                if (item.ProductId <= 0 || !citationSeen.Add(item.ProductId)) continue;
                citations.Add(new AiCitation(
                    item.ProductName,
                    $"/Products/Details/{item.ProductId}",
                    "product"));
            }
        }

        var returnRows = await _db.ReturnRequests.AsNoTracking()
            .Where(r => r.UserId == userId)
            .OrderByDescending(r => r.RequestedAt)
            .ThenByDescending(r => r.Id)
            .Take(limit)
            .Select(r => new
            {
                r.Id,
                r.OrderId,
                r.Status,
                r.RefundAmount,
                r.RefundMethod,
                r.RequestedAt,
                r.ResolvedAt,
                r.CompletedAt,
                r.Reason
            })
            .ToListAsync(cancellationToken);

        var returns = returnRows
            .Select(r => new AiReturnRequestDto(
                r.Id,
                r.OrderId,
                r.Status.ToString(),
                r.RefundAmount,
                NormalizeOptionalString(r.RefundMethod),
                r.RequestedAt.AsUtc(),
                r.ResolvedAt.HasValue ? r.ResolvedAt.Value.AsUtc() : null,
                r.CompletedAt.HasValue ? r.CompletedAt.Value.AsUtc() : null,
                WrapOptional(r.Reason, ReturnRequest.ReasonMaxLength)))
            .ToList();

        return AiToolResult.Ok(
            tool,
            new
            {
                statusFilter = statusFilter?.ToString(),
                orders,
                returns
            },
            citations.Take(MaxOutputListCap));
    }

    // ---------------------------------------------------------------------
    // Tool 7: get_my_membership_and_coupons
    // ---------------------------------------------------------------------
    private async Task<AiToolResult> GetMyMembershipAndCouponsAsync(
        string userId,
        CancellationToken cancellationToken)
    {
        const string tool = AiToolNames.GetMyMembershipAndCoupons;

        if (string.IsNullOrWhiteSpace(userId))
            return AiToolResult.Fail(tool, "missing_user_context");

        var user = await _db.Users.AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => new { u.MembershipPoints, u.PointsDebt })
            .FirstOrDefaultAsync(cancellationToken);

        if (user is null)
            return AiToolResult.Fail(tool, "user_not_found");

        var level = MembershipHelper.GetLevel(user.MembershipPoints);
        MembershipLevel? nextLevel = level switch
        {
            MembershipLevel.Bronze => MembershipLevel.Silver,
            MembershipLevel.Silver => MembershipLevel.Gold,
            _ => null
        };

        var membership = new AiMembershipDto(
            level.ToString(),
            MembershipHelper.GetDisplayName(level),
            MembershipHelper.GetDiscountPercent(level),
            MembershipHelper.GetMaxDiscountCap(level),
            MembershipHelper.GetFreeShippingThreshold(level),
            user.MembershipPoints,
            user.PointsDebt,
            MembershipHelper.PointsToNextLevel(user.MembershipPoints),
            nextLevel.HasValue ? MembershipHelper.GetDisplayName(nextLevel.Value) : null);

        var nowUtc = DateTime.UtcNow;
        var couponRows = await _db.Coupons.AsNoTracking()
            .Where(Coupon.IsUsableAt(nowUtc))
            .OrderBy(c => c.ExpiryDate)
            .ThenBy(c => c.Code)
            .Take(20)
            .Select(c => new
            {
                c.Code,
                c.DiscountPercent,
                c.MaxDiscountAmount,
                c.MinOrderAmount,
                c.ExpiryDate,
                c.IsActive
            })
            .ToListAsync(cancellationToken);

        var coupons = couponRows
            .Select(c => new AiCouponDto(
                c.Code,
                c.DiscountPercent,
                c.MaxDiscountAmount,
                c.MinOrderAmount,
                c.ExpiryDate.HasValue ? c.ExpiryDate.Value.AsUtc() : null,
                c.IsActive))
            .ToList();

        return AiToolResult.Ok(
            tool,
            new
            {
                membership,
                coupons,
                note = "Ưu đãi thành viên và mã giảm giá (coupon) được áp dụng đồng thời trên cùng một đơn hàng; mỗi coupon cần đạt giá trị đơn tối thiểu (minOrderAmount)."
            });
    }

    // ---------------------------------------------------------------------
    // Tool 8: query_shop_orders_needing_action (Manager+)
    // ---------------------------------------------------------------------
    private async Task<AiToolResult> QueryShopOrdersNeedingActionAsync(
        JsonElement args,
        CancellationToken cancellationToken)
    {
        const string tool = AiToolNames.QueryShopOrdersNeedingAction;

        var limit = Math.Clamp(GetOptionalInt(args, "limit") ?? 10, 1, 20);

        var pendingCod = await LoadActionBucketAsync(
            "pendingCod",
            o => o.Status == OrderStatus.Pending && o.PaymentMethod == PaymentMethod.COD,
            limit,
            cancellationToken);

        var bankTransferAwaitingReconciliation = await LoadActionBucketAsync(
            "bankTransferAwaitingReconciliation",
            o => o.Status == OrderStatus.Pending
                 && o.PaymentMethod == PaymentMethod.BankTransfer
                 && (o.PaymentStatus == PaymentStatus.PendingConfirmation || o.TransferNotifiedAtUtc != null),
            limit,
            cancellationToken);

        var bankTransferAwaitingTransfer = await LoadActionBucketAsync(
            "bankTransferAwaitingTransfer",
            o => o.Status == OrderStatus.Pending
                 && o.PaymentMethod == PaymentMethod.BankTransfer
                 && o.PaymentStatus == PaymentStatus.Pending
                 && o.TransferNotifiedAtUtc == null,
            limit,
            cancellationToken);

        var confirmed = await LoadActionBucketAsync(
            "confirmed",
            o => o.Status == OrderStatus.Confirmed,
            limit,
            cancellationToken);

        var processing = await LoadActionBucketAsync(
            "processing",
            o => o.Status == OrderStatus.Processing,
            limit,
            cancellationToken);

        var cancelledRefundPending = await LoadActionBucketAsync(
            "cancelledRefundPending",
            o => o.Status == OrderStatus.Cancelled && o.PaymentStatus == PaymentStatus.RefundPending,
            limit,
            cancellationToken);

        var allBuckets = new[]
        {
            pendingCod,
            bankTransferAwaitingReconciliation,
            bankTransferAwaitingTransfer,
            confirmed,
            processing,
            cancelledRefundPending
        };

        var citations = new List<AiCitation>();
        var seenOrderIds = new HashSet<int>();
        foreach (var bucket in allBuckets)
        {
            foreach (var order in bucket.Orders)
            {
                if (citations.Count >= MaxOutputListCap) break;
                if (!seenOrderIds.Add(order.Id)) continue;
                citations.Add(new AiCitation(
                    $"Đơn hàng #{order.Id}",
                    order.DetailsUrl,
                    "order"));
            }
        }

        return AiToolResult.Ok(
            tool,
            new
            {
                limit,
                buckets = new
                {
                    pendingCod,
                    bankTransferAwaitingReconciliation,
                    bankTransferAwaitingTransfer,
                    confirmed,
                    processing,
                    cancelledRefundPending
                }
            },
            citations);
    }

    private async Task<AiActionBucketDto> LoadActionBucketAsync(
        string key,
        Expression<Func<Order, bool>> predicate,
        int limit,
        CancellationToken cancellationToken)
    {
        var query = _db.Orders.AsNoTracking().Where(predicate);
        var count = await query.CountAsync(cancellationToken);

        var rows = await query
            .OrderByDescending(o => o.OrderDate)
            .ThenByDescending(o => o.Id)
            .Take(limit)
            .Select(o => new
            {
                o.Id,
                o.OrderDate,
                o.Status,
                o.PaymentMethod,
                o.PaymentStatus,
                o.Total,
                o.DiscountedTotal,
                ItemCount = o.OrderItems.Select(i => (int?)i.Quantity).Sum() ?? 0
            })
            .ToListAsync(cancellationToken);

        var orders = rows
            .Select(o => new AiActionOrderDto(
                o.Id,
                o.OrderDate.AsUtc(),
                o.Status.ToString(),
                o.PaymentMethod.ToString(),
                o.PaymentStatus.ToString(),
                o.Total,
                o.DiscountedTotal,
                o.ItemCount,
                $"/Admin/Orders/Details/{o.Id}"))
            .ToList();

        return new AiActionBucketDto(key, count, orders);
    }

    // ---------------------------------------------------------------------
    // Tool 9: get_low_stock_products (Manager+)
    // ---------------------------------------------------------------------
    private async Task<AiToolResult> GetLowStockProductsAsync(CancellationToken cancellationToken)
    {
        const string tool = AiToolNames.GetLowStockProducts;

        if (_stockService is null)
            return AiToolResult.Fail(tool, "service_unavailable");

        var threshold = StockService.LowStockThreshold;
        var products = await _stockService.GetLowStockAsync(threshold);

        var items = new List<AiLowStockItemDto>();
        var cards = new List<AiProductCard>();
        var citations = new List<AiCitation>();
        var seenProducts = new HashSet<int>();

        if (products is not null)
        {
            foreach (var product in products)
            {
                if (product is null || !product.IsActive) continue;

                var url = $"/Products/Details/{product.Id}";
                var brand = NormalizeOptionalString(product.Brand);
                var addedForProduct = false;

                if (product.Variants is { Count: > 0 })
                {
                    foreach (var variant in product.Variants)
                    {
                        if (variant is null || !variant.IsActive || variant.Stock >= threshold) continue;
                        items.Add(new AiLowStockItemDto(
                            product.Id,
                            product.Name ?? string.Empty,
                            brand,
                            variant.Id,
                            string.IsNullOrWhiteSpace(variant.SKU) ? null : variant.SKU,
                            NormalizeOptionalString(variant.Color),
                            NormalizeOptionalString(variant.OptionName),
                            variant.Stock,
                            threshold,
                            variant.IsActive,
                            url));
                        addedForProduct = true;
                    }
                }
                else if (product.Stock < threshold)
                {
                    items.Add(new AiLowStockItemDto(
                        product.Id,
                        product.Name ?? string.Empty,
                        brand,
                        null,
                        null,
                        null,
                        null,
                        product.Stock,
                        threshold,
                        product.IsActive,
                        url));
                    addedForProduct = true;
                }

                if (addedForProduct && seenProducts.Add(product.Id))
                {
                    cards.Add(BuildProductCard(product));
                    citations.Add(new AiCitation(product.Name ?? string.Empty, url, "product"));
                }
            }
        }

        return AiToolResult.Ok(
            tool,
            new
            {
                threshold,
                count = items.Count,
                items
            },
            citations,
            cards);
    }

    // ---------------------------------------------------------------------
    // Tool 10: get_pending_returns_and_reviews (Manager+)
    // ---------------------------------------------------------------------
    private async Task<AiToolResult> GetPendingReturnsAndReviewsAsync(
        JsonElement args,
        CancellationToken cancellationToken)
    {
        const string tool = AiToolNames.GetPendingReturnsAndReviews;

        var limit = Math.Clamp(GetOptionalInt(args, "limit") ?? 10, 1, 20);

        var returnRows = await _db.ReturnRequests.AsNoTracking()
            .Where(r => r.Status == ReturnStatus.Pending || r.Status == ReturnStatus.Approved)
            .OrderByDescending(r => r.RequestedAt)
            .ThenByDescending(r => r.Id)
            .Take(limit)
            .Select(r => new
            {
                r.Id,
                r.OrderId,
                r.Status,
                r.RefundAmount,
                r.RefundMethod,
                r.RequestedAt,
                r.ResolvedAt,
                r.CompletedAt,
                r.Reason
            })
            .ToListAsync(cancellationToken);

        var returns = returnRows
            .Select(r => new AiReturnRequestDto(
                r.Id,
                r.OrderId,
                r.Status.ToString(),
                r.RefundAmount,
                NormalizeOptionalString(r.RefundMethod),
                r.RequestedAt.AsUtc(),
                r.ResolvedAt.HasValue ? r.ResolvedAt.Value.AsUtc() : null,
                r.CompletedAt.HasValue ? r.CompletedAt.Value.AsUtc() : null,
                WrapOptional(r.Reason, ReturnRequest.ReasonMaxLength)))
            .ToList();

        var pendingReviewsQuery =
            from r in _db.Reviews.AsNoTracking()
            join p in _db.Products.AsNoTracking() on r.ProductId equals p.Id
            where !r.IsApproved
            orderby r.CreatedDate descending, r.Id descending
            select new
            {
                r.Id,
                r.ProductId,
                ProductName = p.Name,
                r.Rating,
                r.Comment,
                r.CreatedDate
            };

        var reviewRows = await pendingReviewsQuery
            .Take(limit)
            .ToListAsync(cancellationToken);

        var pendingReviews = reviewRows
            .Select(r => new AiPendingReviewDto(
                r.Id,
                r.ProductId,
                r.ProductName ?? string.Empty,
                r.Rating,
                WrapOptional(r.Comment, Review.CommentMaxLength),
                r.CreatedDate.AsUtc()))
            .ToList();

        return AiToolResult.Ok(
            tool,
            new
            {
                returns,
                pendingReviews,
                links = new
                {
                    returns = "/Admin/Returns",
                    reviews = "/Admin/Reviews"
                }
            });
    }

    // ---------------------------------------------------------------------
    // Tool 11: get_revenue_summary (Admin)
    // ---------------------------------------------------------------------
    private async Task<AiToolResult> GetRevenueSummaryAsync(JsonElement args, CancellationToken cancellationToken)
    {
        const string tool = AiToolNames.GetRevenueSummary;

        var allTime = GetOptionalBool(args, "allTime") ?? false;

        DateTime? fromDate = null;
        DateTime? toDate = null;

        if (!allTime)
        {
            var fromRaw = NormalizeOptionalString(GetOptionalString(args, "from"));
            if (fromRaw is not null)
            {
                if (!TryParseStoreDate(fromRaw, out var parsedFrom))
                    throw new ToolArgumentException("Tham số 'from' phải có định dạng ngày hợp lệ (yyyy-MM-dd).");
                fromDate = parsedFrom;
            }

            var toRaw = NormalizeOptionalString(GetOptionalString(args, "to"));
            if (toRaw is not null)
            {
                if (!TryParseStoreDate(toRaw, out var parsedTo))
                    throw new ToolArgumentException("Tham số 'to' phải có định dạng ngày hợp lệ (yyyy-MM-dd).");
                toDate = parsedTo;
            }
        }

        var todayLocal = DateTime.UtcNow.ToLocalFromUtc().Date;
        var fromDay = (fromDate ?? todayLocal.AddDays(-29)).Date;
        var toDay = toDate.HasValue
            ? toDate.Value.Date
            : (fromDate.HasValue && fromDate.Value.Date > todayLocal ? fromDate.Value.Date : todayLocal);
        if (fromDay > toDay)
        {
            var swap = fromDay;
            fromDay = toDay;
            toDay = swap;
        }

        var ordersQuery = _db.Orders.AsNoTracking()
            .Where(o => o.Status == OrderStatus.Confirmed
                        || o.Status == OrderStatus.Processing
                        || o.Status == OrderStatus.Shipped
                        || o.Status == OrderStatus.Delivered);

        if (!allTime)
        {
            var fromUtc = fromDay.StoreDateStartUtc();
            var toUtcExclusive = toDay.AddDays(1).StoreDateStartUtc();
            ordersQuery = ordersQuery.Where(o => o.OrderDate >= fromUtc && o.OrderDate < toUtcExclusive);
        }

        var orderRows = await ordersQuery
            .Select(o => new
            {
                o.Id,
                o.OrderDate,
                o.Total,
                o.DiscountedTotal,
                o.ShippingFee,
                o.RefundedAmount,
                Items = o.OrderItems
                    .Select(i => new
                    {
                        i.ProductId,
                        i.ProductName,
                        i.Quantity,
                        i.ReturnedQuantity,
                        i.UnitPrice
                    })
                    .ToList()
            })
            .ToListAsync(cancellationToken);

        long totalNetRevenue = 0;
        var accumulators = new Dictionary<int, TopProductAccumulator>();

        foreach (var row in orderRows)
        {
            var orderProxy = new Order
            {
                Total = row.Total,
                DiscountedTotal = row.DiscountedTotal,
                ShippingFee = row.ShippingFee,
                RefundedAmount = row.RefundedAmount
            };

            totalNetRevenue += OrderMath.NetRevenue(orderProxy);
            var goodsPaidTotal = OrderMath.GoodsPaidTotal(orderProxy);

            foreach (var item in row.Items)
            {
                var netQty = item.Quantity - item.ReturnedQuantity;
                if (netQty <= 0) continue;

                if (!accumulators.TryGetValue(item.ProductId, out var accumulator))
                {
                    accumulator = new TopProductAccumulator { ProductId = item.ProductId };
                    accumulators[item.ProductId] = accumulator;
                }

                accumulator.TotalQuantity += netQty;
                var lineGross = item.UnitPrice * (long)netQty;
                accumulator.TotalRevenue += OrderMath.AllocatedGoodsRevenue(
                    lineGross,
                    row.Total,
                    goodsPaidTotal);

                if (string.IsNullOrWhiteSpace(accumulator.Name) && !string.IsNullOrWhiteSpace(item.ProductName))
                    accumulator.Name = item.ProductName.Trim();
            }
        }

        var totalOrders = orderRows.Count;
        var averageOrderValue = totalOrders > 0
            ? (long)Math.Round((decimal)totalNetRevenue / totalOrders, MidpointRounding.AwayFromZero)
            : 0L;

        var topAccumulators = accumulators.Values
            .OrderByDescending(a => a.TotalQuantity)
            .ThenByDescending(a => a.TotalRevenue)
            .ThenBy(a => a.ProductId)
            .Take(5)
            .ToList();

        var topProductIds = topAccumulators.Select(a => a.ProductId).ToList();
        var catalogProducts = new Dictionary<int, Product>();
        if (topProductIds.Count > 0)
        {
            var products = await _db.Products.AsNoTracking()
                .Include(p => p.Variants)
                .Where(p => topProductIds.Contains(p.Id))
                .ToListAsync(cancellationToken);
            foreach (var product in products)
                catalogProducts[product.Id] = product;
        }

        var topProducts = topAccumulators
            .Select(a =>
            {
                catalogProducts.TryGetValue(a.ProductId, out var catalogProduct);
                var name = !string.IsNullOrWhiteSpace(a.Name)
                    ? a.Name
                    : (catalogProduct?.Name ?? string.Empty);
                var card = catalogProduct is not null ? BuildProductCard(catalogProduct) : null;
                return new AiTopProductDto(
                    a.ProductId,
                    name,
                    a.TotalQuantity,
                    a.TotalRevenue,
                    card);
            })
            .ToList();

        string? periodFrom;
        string? periodTo;
        if (allTime)
        {
            if (orderRows.Count > 0)
            {
                var minDate = orderRows.Min(o => o.OrderDate).ToLocalFromUtc().Date;
                var maxDate = orderRows.Max(o => o.OrderDate).ToLocalFromUtc().Date;
                periodFrom = minDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                periodTo = maxDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            }
            else
            {
                periodFrom = null;
                periodTo = null;
            }
        }
        else
        {
            periodFrom = fromDay.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            periodTo = toDay.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }

        return AiToolResult.Ok(
            tool,
            new
            {
                period = new
                {
                    allTime,
                    from = periodFrom,
                    to = periodTo
                },
                totalNetRevenue,
                totalOrders,
                averageOrderValue,
                topProducts
            });
    }

    // ---------------------------------------------------------------------
    // Tool 12: get_audit_and_stock_logs (Admin)
    // ---------------------------------------------------------------------
    private async Task<AiToolResult> GetAuditAndStockLogsAsync(JsonElement args, CancellationToken cancellationToken)
    {
        const string tool = AiToolNames.GetAuditAndStockLogs;

        var entityName = NormalizeOptionalString(GetOptionalString(args, "entityName"));
        var action = NormalizeOptionalString(GetOptionalString(args, "action"));
        var limit = Math.Clamp(GetOptionalInt(args, "limit") ?? 20, 1, 20);

        var auditQuery = _db.AuditLogs.AsNoTracking();

        if (entityName is not null)
        {
            var entityLower = entityName.ToLowerInvariant();
            auditQuery = auditQuery.Where(a => a.EntityName.ToLower() == entityLower);
        }

        if (action is not null)
        {
            var actionLower = action.ToLowerInvariant();
            auditQuery = auditQuery.Where(a => a.Action.ToLower() == actionLower);
        }

        var auditRows = await auditQuery
            .OrderByDescending(a => a.Timestamp)
            .ThenByDescending(a => a.Id)
            .Take(limit)
            .Select(a => new
            {
                a.Timestamp,
                a.Action,
                a.EntityName,
                a.EntityId
            })
            .ToListAsync(cancellationToken);

        var auditLogs = auditRows
            .Select(a =>
            {
                var safeEntity = !string.IsNullOrWhiteSpace(a.EntityName)
                    && SafeAuditEntityNames.Contains(a.EntityName.Trim());
                var safeEntityId = safeEntity && !string.IsNullOrWhiteSpace(a.EntityId)
                    ? a.EntityId.Trim()
                    : null;
                return new AiAuditLogDto(
                    a.Timestamp.AsUtc(),
                    a.Action ?? string.Empty,
                    a.EntityName ?? string.Empty,
                    safeEntityId);
            })
            .ToList();

        var stockRows = await _db.StockLogs.AsNoTracking()
            .OrderByDescending(s => s.CreatedAt)
            .ThenByDescending(s => s.Id)
            .Take(limit)
            .Select(s => new
            {
                s.CreatedAt,
                s.ProductId,
                s.VariantId,
                ProductName = s.Product != null ? s.Product.Name : null,
                s.ChangeQty,
                s.OldStock,
                s.NewStock,
                s.Type,
                s.ReferenceId
            })
            .ToListAsync(cancellationToken);

        var stockLogs = stockRows
            .Select(s => new AiStockLogDto(
                s.CreatedAt.AsUtc(),
                s.ProductId,
                s.VariantId,
                s.ProductName,
                s.ChangeQty,
                s.OldStock,
                s.NewStock,
                s.Type.ToString(),
                string.IsNullOrWhiteSpace(s.ReferenceId) ? null : s.ReferenceId))
            .ToList();

        return AiToolResult.Ok(
            tool,
            new
            {
                filters = new { entityName, action, limit },
                auditLogs,
                stockLogs
            });
    }

    // ---------------------------------------------------------------------
    // Tool 13: get_ai_system_status (Admin)
    // ---------------------------------------------------------------------
    private async Task<AiToolResult> GetAiSystemStatusAsync(CancellationToken cancellationToken)
    {
        const string tool = AiToolNames.GetAiSystemStatus;

        var ollama = await CheckOllamaAsync(cancellationToken);
        var qdrant = await CheckQdrantAsync(cancellationToken);

        var outboxQuery = _db.VectorSyncOutbox.AsNoTracking();
        var total = await outboxQuery.CountAsync(cancellationToken);
        var pending = await outboxQuery.CountAsync(x => x.Status == VectorSyncStatus.Pending, cancellationToken);
        var processing = await outboxQuery.CountAsync(x => x.Status == VectorSyncStatus.Processing, cancellationToken);
        var completed = await outboxQuery.CountAsync(x => x.Status == VectorSyncStatus.Completed, cancellationToken);
        var deadLetter = await outboxQuery.CountAsync(x => x.Status == VectorSyncStatus.DeadLetter, cancellationToken);

        var oldestPendingAtUtc = await outboxQuery
            .Where(x => x.Status == VectorSyncStatus.Pending)
            .OrderBy(x => x.OccurredAtUtc)
            .Select(x => (DateTime?)x.OccurredAtUtc)
            .FirstOrDefaultAsync(cancellationToken);

        var outbox = new AiOutboxStatusDto(
            total,
            pending,
            processing,
            completed,
            deadLetter,
            oldestPendingAtUtc.HasValue ? oldestPendingAtUtc.Value.AsUtc() : null);

        var checkpointRow = await _db.VectorSyncCheckpoints.AsNoTracking()
            .Where(c => c.Name == VectorSyncCheckpoint.InitialIndexingName)
            .Select(c => new { c.Name, c.StartedAtUtc, c.CompletedAtUtc })
            .FirstOrDefaultAsync(cancellationToken);

        AiCheckpointDto? checkpoint = null;
        if (checkpointRow is not null)
        {
            checkpoint = new AiCheckpointDto(
                checkpointRow.Name,
                checkpointRow.StartedAtUtc.AsUtc(),
                checkpointRow.CompletedAtUtc.HasValue ? checkpointRow.CompletedAtUtc.Value.AsUtc() : null,
                checkpointRow.CompletedAtUtc != null);
        }

        return AiToolResult.Ok(
            tool,
            new
            {
                ollama,
                qdrant,
                outbox,
                checkpoint
            });
    }

    private async Task<AiOllamaStatusDto> CheckOllamaAsync(CancellationToken cancellationToken)
    {
        var model = _options.EmbeddingModel;

        if (_httpClientFactory is null)
            return new AiOllamaStatusDto(false, model, "not_configured");

        var baseUrl = _options.OllamaBaseUrl?.Trim();
        if (string.IsNullOrWhiteSpace(baseUrl)
            || !Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return new AiOllamaStatusDto(false, model, "invalid_base_url");
        }

        try
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            linkedCts.CancelAfter(TimeSpan.FromSeconds(MaxOllamaHealthTimeoutSeconds));

            var client = _httpClientFactory.CreateClient();
            using var request = new HttpRequestMessage(
                HttpMethod.Get,
                baseUrl.TrimEnd('/') + "/api/tags");
            using var response = await client.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                linkedCts.Token);

            if (response.IsSuccessStatusCode)
                return new AiOllamaStatusDto(true, model, null);

            return new AiOllamaStatusDto(false, model, $"http_{(int)response.StatusCode}");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return new AiOllamaStatusDto(false, model, "timeout");
        }
        catch (HttpRequestException)
        {
            return new AiOllamaStatusDto(false, model, "unreachable");
        }
        catch (Exception)
        {
            return new AiOllamaStatusDto(false, model, "error");
        }
    }

    private async Task<AiQdrantStatusDto> CheckQdrantAsync(CancellationToken cancellationToken)
    {
        var collection = _options.EffectiveQdrantCollection;

        if (_vectorStore is null)
            return new AiQdrantStatusDto(false, null, collection, "not_configured");

        bool available;
        try
        {
            available = await _vectorStore.IsAvailableAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return new AiQdrantStatusDto(false, null, collection, "timeout");
        }
        catch (Exception)
        {
            return new AiQdrantStatusDto(false, null, collection, "unreachable");
        }

        if (!available)
            return new AiQdrantStatusDto(false, null, collection, "unavailable");

        try
        {
            var count = await _vectorStore.CountAsync(cancellationToken);
            return new AiQdrantStatusDto(true, count, collection, null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return new AiQdrantStatusDto(false, null, collection, "timeout");
        }
        catch (Exception)
        {
            return new AiQdrantStatusDto(false, null, collection, "count_failed");
        }
    }

    // ---------------------------------------------------------------------
    // Tool 14: get_my_cart_summary (Customer+)
    // ---------------------------------------------------------------------
    private async Task<AiToolResult> GetMyCartSummaryAsync(
        string userId,
        CancellationToken cancellationToken)
    {
        const string tool = AiToolNames.GetMyCartSummary;

        if (string.IsNullOrWhiteSpace(userId))
            return AiToolResult.Fail(tool, "missing_user_context");

        var cart = await _db.UserCarts
            .AsNoTracking()
            .Include(c => c.Items)
                .ThenInclude(i => i.Product)
            .Include(c => c.Items)
                .ThenInclude(i => i.Variant)
            .FirstOrDefaultAsync(c => c.UserId == userId, cancellationToken);

        var membershipPoints = await _db.Users
            .AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => (int?)u.MembershipPoints)
            .FirstOrDefaultAsync(cancellationToken) ?? 0;

        var items = new List<AiCartItemDto>();
        var citations = new List<AiCitation> { new("Giỏ hàng của tôi", "/Cart", "cart") };
        var cards = new List<AiProductCard>();
        var seenProductIds = new HashSet<int>();

        long subtotal = 0;
        var itemCount = 0;
        var unavailableCount = 0;

        if (cart?.Items is { Count: > 0 })
        {
            foreach (var item in cart.Items.OrderBy(i => i.AddedDate).ThenBy(i => i.Id))
            {
                var product = item.Product;
                var variant = item.Variant;
                var quantity = Math.Max(0, item.Quantity);
                itemCount += quantity;

                long unitPrice = 0;
                int availableStock = 0;
                bool isAvailable;
                string? unavailableReason = null;

                if (product is null || !product.IsActive)
                {
                    isAvailable = false;
                    unavailableReason = "product_unavailable";
                }
                else if (item.VariantId.HasValue)
                {
                    if (variant is null || !variant.IsActive)
                    {
                        isAvailable = false;
                        unavailableReason = "variant_unavailable";
                    }
                    else
                    {
                        unitPrice = product.GetVariantEffectivePrice(variant);
                        availableStock = Math.Max(0, variant.Stock);
                        if (availableStock <= 0)
                        {
                            isAvailable = false;
                            unavailableReason = "out_of_stock";
                        }
                        else if (quantity > availableStock)
                        {
                            isAvailable = false;
                            unavailableReason = "insufficient_stock";
                        }
                        else
                        {
                            isAvailable = true;
                        }
                    }
                }
                else
                {
                    unitPrice = product.CurrentPrice;
                    availableStock = Math.Max(0, product.Stock);
                    if (availableStock <= 0)
                    {
                        isAvailable = false;
                        unavailableReason = "out_of_stock";
                    }
                    else if (quantity > availableStock)
                    {
                        isAvailable = false;
                        unavailableReason = "insufficient_stock";
                    }
                    else
                    {
                        isAvailable = true;
                    }
                }

                var lineTotal = unitPrice * quantity;
                if (isAvailable)
                    subtotal += lineTotal;
                else
                    unavailableCount++;

                var variantLabel = BuildVariantLabel(variant);
                var productUrl = $"/Products/Details/{item.ProductId}";

                items.Add(new AiCartItemDto(
                    item.ProductId,
                    product?.Name ?? string.Empty,
                    NormalizeOptionalString(product?.Brand),
                    item.VariantId,
                    variantLabel,
                    quantity,
                    unitPrice,
                    lineTotal,
                    availableStock,
                    isAvailable,
                    unavailableReason,
                    productUrl));

                if (product is not null && product.IsActive && seenProductIds.Add(product.Id))
                {
                    citations.Add(new AiCitation(product.Name ?? string.Empty, productUrl, "product"));
                    cards.Add(BuildProductCard(product));
                }
            }
        }

        var level = MembershipHelper.GetLevel(membershipPoints);
        var discountPercent = MembershipHelper.GetDiscountPercent(level);
        var maxDiscountCap = MembershipHelper.GetMaxDiscountCap(level);
        var freeShippingThreshold = MembershipHelper.GetFreeShippingThreshold(level);
        var estimatedMembershipDiscount = OrderMath.MembershipDiscountAmount(subtotal, level);
        var qualifiesForFreeShipping = subtotal > 0 && (freeShippingThreshold <= 0 || subtotal >= freeShippingThreshold);
        var amountNeededForFreeShipping = freeShippingThreshold <= 0
            ? 0L
            : Math.Max(0L, freeShippingThreshold - subtotal);

        var membership = new AiCartMembershipDto(
            level.ToString(),
            MembershipHelper.GetDisplayName(level),
            discountPercent,
            maxDiscountCap,
            estimatedMembershipDiscount,
            freeShippingThreshold,
            qualifiesForFreeShipping,
            amountNeededForFreeShipping);

        var nowUtc = DateTime.UtcNow;
        var couponRows = await _db.Coupons
            .AsNoTracking()
            .Where(Coupon.IsUsableAt(nowUtc))
            .OrderBy(c => c.MinOrderAmount)
            .ThenBy(c => c.ExpiryDate)
            .ThenBy(c => c.Code)
            .Take(MaxOutputListCap)
            .Select(c => new
            {
                c.Code,
                c.DiscountPercent,
                c.MaxDiscountAmount,
                c.MinOrderAmount,
                c.ExpiryDate
            })
            .ToListAsync(cancellationToken);

        var coupons = couponRows
            .Select(c =>
            {
                var isEligible = subtotal > 0 && subtotal >= c.MinOrderAmount;
                var needed = Math.Max(0L, c.MinOrderAmount - subtotal);
                var estimatedDiscount = isEligible
                    ? OrderMath.CouponDiscountAmount(subtotal, c.DiscountPercent, c.MaxDiscountAmount)
                    : 0L;
                return new AiCartCouponEligibilityDto(
                    c.Code,
                    c.DiscountPercent,
                    c.MaxDiscountAmount,
                    c.MinOrderAmount,
                    c.ExpiryDate.HasValue ? c.ExpiryDate.Value.AsUtc() : null,
                    isEligible,
                    needed,
                    estimatedDiscount);
            })
            .ToList();

        return AiToolResult.Ok(
            tool,
            new
            {
                isEmpty = items.Count == 0,
                itemCount,
                lineCount = items.Count,
                subtotal,
                hasUnavailableItems = unavailableCount > 0,
                unavailableCount,
                items,
                membership,
                coupons,
                cartUrl = "/Cart"
            },
            citations.Take(MaxOutputListCap),
            cards.Take(MaxOutputListCap));
    }

    // ---------------------------------------------------------------------
    // Tool 15: get_purchase_orders_and_restock (Manager+)
    // ---------------------------------------------------------------------
    private async Task<AiToolResult> GetPurchaseOrdersAndRestockAsync(
        JsonElement args,
        CancellationToken cancellationToken)
    {
        const string tool = AiToolNames.GetPurchaseOrdersAndRestock;

        var statusRaw = NormalizeOptionalString(GetOptionalString(args, "status")) ?? "all";
        PurchaseOrderStatus? statusFilter = null;
        if (!string.Equals(statusRaw, "all", StringComparison.OrdinalIgnoreCase))
        {
            if (!Enum.TryParse<PurchaseOrderStatus>(statusRaw, ignoreCase: true, out var parsed)
                || !Enum.IsDefined(typeof(PurchaseOrderStatus), parsed))
            {
                throw new ToolArgumentException("Tham số 'status' phải là 'Draft', 'Completed', 'Cancelled' hoặc 'all'.");
            }
            statusFilter = parsed;
        }

        var productId = GetOptionalInt(args, "productId");
        if (productId is <= 0)
            throw new ToolArgumentException("Tham số 'productId' phải lớn hơn 0.");

        var limit = Math.Clamp(GetOptionalInt(args, "limit") ?? 10, 1, MaxOutputListCap);

        var query = _db.PurchaseOrders
            .AsNoTracking()
            .Include(po => po.Items)
                .ThenInclude(i => i.Product)
            .AsQueryable();

        if (statusFilter.HasValue)
        {
            var statusValue = statusFilter.Value;
            query = query.Where(po => po.Status == statusValue);
        }

        if (productId.HasValue)
        {
            var pid = productId.Value;
            query = query.Where(po => po.Items.Any(i => i.ProductId == pid));
        }

        var rows = await query
            .OrderByDescending(po => po.CreatedAt)
            .ThenByDescending(po => po.Id)
            .Take(limit)
            .ToListAsync(cancellationToken);

        var purchaseOrders = rows
            .Select(po => new AiPurchaseOrderDto(
                po.Id,
                AiUntrusted.Wrap(po.SupplierName, 200),
                po.Status.ToString(),
                po.TotalQty,
                po.TotalCost,
                po.CreatedAt.AsUtc(),
                po.CompletedAt.HasValue ? po.CompletedAt.Value.AsUtc() : null,
                po.Items
                    .OrderBy(i => i.Id)
                    .Select(i => new AiPurchaseOrderItemDto(
                        i.ProductId,
                        i.Product?.Name ?? string.Empty,
                        i.VariantId,
                        i.Quantity,
                        i.CostPrice))
                    .ToList()))
            .ToList();

        return AiToolResult.Ok(
            tool,
            new
            {
                filters = new
                {
                    status = statusFilter?.ToString() ?? "all",
                    productId,
                    limit
                },
                count = purchaseOrders.Count,
                purchaseOrders,
                inventoryUrl = "/Admin/Inventory"
            },
            new[] { new AiCitation("Quản lý tồn kho & phiếu nhập", "/Admin/Inventory", "admin") });
    }

    // ---------------------------------------------------------------------
    // Tool 16: get_customer_analytics (Admin only, ZERO PII)
    // ---------------------------------------------------------------------
    private async Task<AiToolResult> GetCustomerAnalyticsAsync(
        JsonElement args,
        CancellationToken cancellationToken)
    {
        const string tool = AiToolNames.GetCustomerAnalytics;

        var metricRaw = (NormalizeOptionalString(GetOptionalString(args, "metric")) ?? "both").ToLowerInvariant();
        if (metricRaw is not ("top_buyers" or "top_returns" or "both"))
            throw new ToolArgumentException("Tham số 'metric' phải là 'top_buyers', 'top_returns' hoặc 'both'.");

        var days = GetOptionalInt(args, "days") ?? 30;
        if (days < 0)
            throw new ToolArgumentException("Tham số 'days' phải lớn hơn hoặc bằng 0 (0 = toàn bộ thời gian).");

        var limit = Math.Clamp(GetOptionalInt(args, "limit") ?? 5, 1, 10);

        DateTime? cutoffUtc = days > 0
            ? DateTime.UtcNow.ToLocalFromUtc().Date.AddDays(-(days - 1)).StoreDateStartUtc()
            : null;

        var includeBuyers = metricRaw is "top_buyers" or "both";
        var includeReturns = metricRaw is "top_returns" or "both";

        var buyerBuckets = new List<(string UserId, int OrderCount, long TotalNetSpent)>();
        if (includeBuyers)
        {
            var ordersQuery = _db.Orders
                .AsNoTracking()
                .Where(o => o.UserId != null
                            && o.UserId != ""
                            && (o.Status == OrderStatus.Confirmed
                                || o.Status == OrderStatus.Processing
                                || o.Status == OrderStatus.Shipped
                                || o.Status == OrderStatus.Delivered));

            if (cutoffUtc.HasValue)
            {
                var startUtc = cutoffUtc.Value;
                ordersQuery = ordersQuery.Where(o => o.OrderDate >= startUtc);
            }

            var orderRows = await ordersQuery
                .Select(o => new { UserId = o.UserId!, o.DiscountedTotal, o.RefundedAmount })
                .ToListAsync(cancellationToken);

            buyerBuckets = orderRows
                .GroupBy(o => o.UserId, StringComparer.Ordinal)
                .Select(g => (
                    UserId: g.Key,
                    OrderCount: g.Count(),
                    TotalNetSpent: g.Sum(x => NetRevenue(x.DiscountedTotal, x.RefundedAmount))))
                .OrderByDescending(x => x.TotalNetSpent)
                .ThenByDescending(x => x.OrderCount)
                .ThenBy(x => x.UserId, StringComparer.Ordinal)
                .Take(limit)
                .ToList();
        }

        var returnBuckets = new List<(string UserId, int ReturnRequestCount, long TotalRefundAmount, int CancelledOrderCount, long TotalCancelledAmount)>();
        if (includeReturns)
        {
            var returnQuery = _db.ReturnRequests
                .AsNoTracking()
                .Where(r => r.UserId != null
                            && r.UserId != ""
                            && r.Status != ReturnStatus.Rejected);

            var cancelledQuery = _db.Orders
                .AsNoTracking()
                .Where(o => o.UserId != null && o.UserId != "" && o.Status == OrderStatus.Cancelled);

            if (cutoffUtc.HasValue)
            {
                var startUtc = cutoffUtc.Value;
                returnQuery = returnQuery.Where(r => r.RequestedAt >= startUtc);
                cancelledQuery = cancelledQuery.Where(o => o.OrderDate >= startUtc);
            }

            var returnRows = await returnQuery
                .Select(r => new { r.UserId, r.RefundAmount })
                .ToListAsync(cancellationToken);

            var cancelledRows = await cancelledQuery
                .Select(o => new { UserId = o.UserId!, o.DiscountedTotal })
                .ToListAsync(cancellationToken);

            var map = new Dictionary<string, (int ReturnCount, long RefundSum, int CancelCount, long CancelSum)>(StringComparer.Ordinal);
            foreach (var r in returnRows)
            {
                map.TryGetValue(r.UserId, out var acc);
                map[r.UserId] = (acc.ReturnCount + 1, acc.RefundSum + Math.Max(0L, r.RefundAmount), acc.CancelCount, acc.CancelSum);
            }
            foreach (var c in cancelledRows)
            {
                map.TryGetValue(c.UserId, out var acc);
                map[c.UserId] = (acc.ReturnCount, acc.RefundSum, acc.CancelCount + 1, acc.CancelSum + Math.Max(0L, c.DiscountedTotal));
            }

            returnBuckets = map
                .Select(kv => (
                    UserId: kv.Key,
                    ReturnRequestCount: kv.Value.ReturnCount,
                    TotalRefundAmount: kv.Value.RefundSum,
                    CancelledOrderCount: kv.Value.CancelCount,
                    TotalCancelledAmount: kv.Value.CancelSum))
                .OrderByDescending(x => x.ReturnRequestCount)
                .ThenByDescending(x => x.TotalRefundAmount + x.TotalCancelledAmount)
                .ThenByDescending(x => x.CancelledOrderCount)
                .ThenBy(x => x.UserId, StringComparer.Ordinal)
                .Take(limit)
                .ToList();
        }

        var involvedUserIds = buyerBuckets.Select(b => b.UserId)
            .Concat(returnBuckets.Select(r => r.UserId))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var pointsByUserId = new Dictionary<string, int>(StringComparer.Ordinal);
        if (involvedUserIds.Count > 0)
        {
            var userPoints = await _db.Users
                .AsNoTracking()
                .Where(u => involvedUserIds.Contains(u.Id))
                .Select(u => new { u.Id, u.MembershipPoints })
                .ToListAsync(cancellationToken);
            foreach (var up in userPoints)
                pointsByUserId[up.Id] = up.MembershipPoints;
        }

        List<AiTopBuyerDto>? topBuyers = null;
        if (includeBuyers)
        {
            topBuyers = new List<AiTopBuyerDto>(buyerBuckets.Count);
            for (var i = 0; i < buyerBuckets.Count; i++)
            {
                var b = buyerBuckets[i];
                pointsByUserId.TryGetValue(b.UserId, out var pts);
                var level = MembershipHelper.GetLevel(pts);
                topBuyers.Add(new AiTopBuyerDto(
                    $"Khách hàng #{i + 1}",
                    level.ToString(),
                    MembershipHelper.GetDisplayName(level),
                    b.OrderCount,
                    b.TotalNetSpent,
                    "/Admin/Users"));
            }
        }

        List<AiTopReturnCustomerDto>? topReturns = null;
        if (includeReturns)
        {
            topReturns = new List<AiTopReturnCustomerDto>(returnBuckets.Count);
            for (var i = 0; i < returnBuckets.Count; i++)
            {
                var r = returnBuckets[i];
                pointsByUserId.TryGetValue(r.UserId, out var pts);
                var level = MembershipHelper.GetLevel(pts);
                topReturns.Add(new AiTopReturnCustomerDto(
                    $"Khách hàng hoàn #{i + 1}",
                    level.ToString(),
                    MembershipHelper.GetDisplayName(level),
                    r.ReturnRequestCount,
                    r.TotalRefundAmount,
                    r.CancelledOrderCount,
                    "/Admin/Returns"));
            }
        }

        var citations = new List<AiCitation>();
        if (includeBuyers)
            citations.Add(new AiCitation("Quản lý người dùng", "/Admin/Users", "admin"));
        if (includeReturns)
            citations.Add(new AiCitation("Quản lý đổi trả", "/Admin/Returns", "admin"));

        return AiToolResult.Ok(
            tool,
            new
            {
                metric = metricRaw,
                days,
                limit,
                topBuyers,
                topReturns,
                note = "Dữ liệu khách hàng được ẩn danh hoàn toàn (không PII). Vui lòng mở /Admin/Users hoặc /Admin/Returns để xem thông tin chi tiết."
            },
            citations);
    }

    // ---------------------------------------------------------------------
    // Tool 17: get_coupon_and_promotion_performance (Admin only)
    // ---------------------------------------------------------------------
    private async Task<AiToolResult> GetCouponAndPromotionPerformanceAsync(
        JsonElement args,
        CancellationToken cancellationToken)
    {
        const string tool = AiToolNames.GetCouponAndPromotionPerformance;

        var rawDays = GetOptionalInt(args, "expiringWithinDays");
        if (rawDays is < 1)
            throw new ToolArgumentException("Tham số 'expiringWithinDays' phải lớn hơn hoặc bằng 1.");

        var expiringWithinDays = Math.Clamp(rawDays ?? 7, 1, 90);
        var nowUtc = DateTime.UtcNow;
        var soonCutoffUtc = nowUtc.AddDays(expiringWithinDays);

        var couponRows = await _db.Coupons
            .AsNoTracking()
            .OrderByDescending(c => c.IsActive)
            .ThenBy(c => c.ExpiryDate == null ? 1 : 0)
            .ThenBy(c => c.ExpiryDate)
            .ThenBy(c => c.Code)
            .ToListAsync(cancellationToken);

        var coupons = couponRows
            .Select(c =>
            {
                var expiryUtc = c.ExpiryDate.HasValue ? c.ExpiryDate.Value.AsUtc() : (DateTime?)null;
                int? remainingUsage = c.MaxUsage > 0 ? Math.Max(0, c.MaxUsage - c.TimesUsed) : null;
                var isExhausted = c.MaxUsage > 0 && c.TimesUsed >= c.MaxUsage;
                var isUsableNow = c.IsValidAt(nowUtc);
                var isExpiringSoon = c.IsActive
                    && expiryUtc.HasValue
                    && expiryUtc.Value > nowUtc
                    && expiryUtc.Value <= soonCutoffUtc;

                return new AiCouponPerformanceDto(
                    c.Code,
                    c.DiscountPercent,
                    c.MaxDiscountAmount,
                    c.MinOrderAmount,
                    c.TimesUsed,
                    c.MaxUsage,
                    remainingUsage,
                    expiryUtc,
                    c.IsActive,
                    isUsableNow,
                    isExpiringSoon,
                    isExhausted);
            })
            .ToList();

        var promoProducts = await _db.Products
            .AsNoTracking()
            .Include(p => p.Variants)
            .Where(p => p.IsActive)
            .Where(Product.IsSaleApplicableAt(nowUtc))
            .OrderBy(p => p.SaleEndDate == null ? 1 : 0)
            .ThenBy(p => p.SaleEndDate)
            .ThenBy(p => p.Id)
            .Take(MaxOutputListCap)
            .ToListAsync(cancellationToken);

        var activePromotions = new List<AiActivePromotionDto>(promoProducts.Count);
        var citations = new List<AiCitation> { new("Quản lý mã giảm giá", "/Admin/Coupons", "admin") };
        var cards = new List<AiProductCard>(promoProducts.Count);

        foreach (var p in promoProducts)
        {
            var saleEndUtc = p.SaleEndDate.HasValue ? p.SaleEndDate.Value.AsUtc() : (DateTime?)null;
            var isExpiringSoon = saleEndUtc.HasValue
                && saleEndUtc.Value > nowUtc
                && saleEndUtc.Value <= soonCutoffUtc;
            var url = $"/Products/Details/{p.Id}";

            activePromotions.Add(new AiActivePromotionDto(
                p.Id,
                p.Name ?? string.Empty,
                NormalizeOptionalString(p.Brand),
                p.Price,
                p.SalePrice!.Value,
                saleEndUtc,
                isExpiringSoon,
                url));

            citations.Add(new AiCitation(p.Name ?? string.Empty, url, "product"));
            cards.Add(BuildProductCard(p));
        }

        return AiToolResult.Ok(
            tool,
            new
            {
                expiringWithinDays,
                couponCount = coupons.Count,
                activePromotionCount = activePromotions.Count,
                coupons,
                activePromotions
            },
            citations.Take(MaxOutputListCap),
            cards.Take(MaxOutputListCap));
    }

    private static string? BuildVariantLabel(ProductVariant? variant)
    {
        if (variant is null) return null;
        var parts = new List<string>(2);
        if (!string.IsNullOrWhiteSpace(variant.Color))
            parts.Add(variant.Color.Trim());
        if (!string.IsNullOrWhiteSpace(variant.OptionName))
            parts.Add(variant.OptionName.Trim());
        return parts.Count > 0 ? string.Join(" / ", parts) : null;
    }

    // ---------------------------------------------------------------------
    // Shared mapping / sanitizing helpers
    // ---------------------------------------------------------------------
    private static (long PriceFrom, long PriceTo, int Stock, bool InStock, int DiscountPercent) GetPricingAndStock(
        Product product,
        IReadOnlyList<ProductVariant> activeVariants)
    {
        var hasAnyVariants = product.Variants is { Count: > 0 };

        if (activeVariants.Count > 0)
        {
            long priceFrom = long.MaxValue;
            long priceTo = long.MinValue;
            long totalStock = 0;

            foreach (var variant in activeVariants)
            {
                var price = product.GetVariantEffectivePrice(variant);
                if (price < priceFrom) priceFrom = price;
                if (price > priceTo) priceTo = price;
                if (variant.Stock > 0) totalStock += variant.Stock;
            }

            if (priceFrom == long.MaxValue) priceFrom = 0;
            if (priceTo == long.MinValue) priceTo = 0;

            var stock = totalStock > int.MaxValue ? int.MaxValue : (int)totalStock;
            var lowestVariant = activeVariants
                .OrderBy(v => product.GetVariantEffectivePrice(v))
                .ThenBy(v => v.Id)
                .First();
            var discount = product.GetVariantDiscountPercentage(lowestVariant);

            return (priceFrom, priceTo, stock, stock > 0, discount);
        }

        var currentPrice = product.CurrentPrice;

        if (hasAnyVariants)
            return (currentPrice, currentPrice, 0, false, 0);

        var productStock = Math.Max(0, product.Stock);
        var productDiscount = product.IsOnSale ? product.DiscountPercentage : 0;
        return (currentPrice, currentPrice, productStock, productStock > 0, productDiscount);
    }

    private static IReadOnlyList<ProductVariant> GetActiveVariants(Product product)
    {
        if (product.Variants is not { Count: > 0 })
            return Array.Empty<ProductVariant>();

        return product.Variants
            .Where(v => v is not null && v.IsActive)
            .OrderBy(v => v.Id)
            .ToList();
    }

    private static AiProductSummary BuildProductSummary(Product product)
    {
        var activeVariants = GetActiveVariants(product);
        var pricing = GetPricingAndStock(product, activeVariants);

        var skus = activeVariants
            .Select(v => v.SKU)
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(20)
            .ToList();

        return new AiProductSummary(
            product.Id,
            product.Name ?? string.Empty,
            NormalizeOptionalString(product.Brand),
            product.Category?.Name,
            pricing.PriceFrom,
            pricing.PriceTo,
            pricing.DiscountPercent,
            pricing.InStock,
            pricing.Stock,
            skus,
            SafeImageUrl(product.ImageUrl),
            $"/Products/Details/{product.Id}");
    }

    private static AiProductCard BuildProductCard(Product product)
    {
        var activeVariants = GetActiveVariants(product);
        var pricing = GetPricingAndStock(product, activeVariants);

        return new AiProductCard(
            product.Id,
            product.Name ?? string.Empty,
            NormalizeOptionalString(product.Brand),
            SafeImageUrl(product.ImageUrl),
            pricing.PriceFrom,
            pricing.PriceTo,
            pricing.InStock,
            $"/Products/Details/{product.Id}");
    }

    private static long GetLowestActiveEffectivePrice(Product product)
    {
        var activeVariants = GetActiveVariants(product);
        if (activeVariants.Count == 0)
            return product.CurrentPrice;

        var lowest = long.MaxValue;
        foreach (var variant in activeVariants)
        {
            var price = product.GetVariantEffectivePrice(variant);
            if (price < lowest) lowest = price;
        }
        return lowest == long.MaxValue ? product.CurrentPrice : lowest;
    }

    private static bool MatchesCatalogFilter(Product product, long? minPrice, long? maxPrice, bool inStockOnly)
    {
        if (product is null || !product.IsActive)
            return false;

        if (product.Variants is { Count: > 0 })
        {
            foreach (var variant in product.Variants)
            {
                if (variant is null || !variant.IsActive) continue;
                if (inStockOnly && variant.Stock <= 0) continue;

                var effectivePrice = product.GetVariantEffectivePrice(variant);
                if (minPrice.HasValue && effectivePrice < minPrice.Value) continue;
                if (maxPrice.HasValue && effectivePrice > maxPrice.Value) continue;
                return true;
            }
            return false;
        }

        if (inStockOnly && product.Stock <= 0)
            return false;

        var currentPrice = product.CurrentPrice;
        if (minPrice.HasValue && currentPrice < minPrice.Value) return false;
        if (maxPrice.HasValue && currentPrice > maxPrice.Value) return false;
        return true;
    }

    private static long NetRevenue(long discountedTotal, long refundedAmount)
        => OrderMath.NetRevenue(new Order
        {
            DiscountedTotal = discountedTotal,
            RefundedAmount = refundedAmount
        });

    private static string? NormalizeOptionalString(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string? WrapOptional(string? value, int maxLength)
        => string.IsNullOrWhiteSpace(value) ? null : AiUntrusted.Wrap(value, maxLength);

    private static string? SafeImageUrl(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        var value = raw.Trim();
        if (value.Length == 0 || value[0] != '/')
            return null;
        if (value.Length > 1 && value[1] == '/')
            return null;
        if (value.Contains('\\'))
            return null;

        foreach (var ch in value)
        {
            if (char.IsControl(ch) || char.IsWhiteSpace(ch))
                return null;
            if (ch is '"' or '\'' or '<' or '>' or '`')
                return null;
        }

        return value;
    }

    private static string StripHtml(string? html, int maxChars)
    {
        if (string.IsNullOrWhiteSpace(html))
            return string.Empty;

        var decoded = WebUtility.HtmlDecode(html) ?? string.Empty;
        var withoutTags = HtmlTagRegex.Replace(decoded, " ");
        var collapsed = WhitespaceRegex.Replace(withoutTags, " ").Trim();
        if (maxChars > 0 && collapsed.Length > maxChars)
            collapsed = TextLimit.Truncate(collapsed, maxChars).TrimEnd();
        return collapsed;
    }

    private static Dictionary<string, string> FlattenSpecs(string? techSpecsJson)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(techSpecsJson))
            return result;

        try
        {
            using var document = JsonDocument.Parse(techSpecsJson.Trim());
            FlattenJsonElement(document.RootElement, string.Empty, result, 0);
        }
        catch (JsonException)
        {
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }

        return result;
    }

    private static void FlattenJsonElement(
        JsonElement element,
        string prefix,
        Dictionary<string, string> result,
        int depth)
    {
        if (depth > 6 || result.Count >= 50)
            return;

        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    if (depth > 6 || result.Count >= 50) break;
                    var name = property.Name?.Trim() ?? string.Empty;
                    var key = string.IsNullOrEmpty(prefix)
                        ? name
                        : (name.Length == 0 ? prefix : prefix + "." + name);
                    if (key.Length == 0) key = "item";
                    FlattenJsonElement(property.Value, key, result, depth + 1);
                }
                break;

            case JsonValueKind.Array:
                var index = 0;
                foreach (var item in element.EnumerateArray())
                {
                    if (depth > 6 || result.Count >= 50) break;
                    var key = string.IsNullOrEmpty(prefix) ? $"[{index}]" : $"{prefix}[{index}]";
                    FlattenJsonElement(item, key, result, depth + 1);
                    index++;
                }
                break;

            case JsonValueKind.String:
            {
                var value = StripHtml(element.GetString(), 300);
                if (value.Length > 0 && !string.IsNullOrEmpty(prefix))
                    result[prefix] = value;
                break;
            }

            case JsonValueKind.Number:
                if (!string.IsNullOrEmpty(prefix))
                    result[prefix] = element.GetRawText();
                break;

            case JsonValueKind.True:
                if (!string.IsNullOrEmpty(prefix))
                    result[prefix] = "true";
                break;

            case JsonValueKind.False:
                if (!string.IsNullOrEmpty(prefix))
                    result[prefix] = "false";
                break;
        }
    }

    private static bool TryParseStoreDate(string raw, out DateTime date)
    {
        var trimmed = raw.Trim();
        if (DateTime.TryParseExact(
                trimmed,
                "yyyy-MM-dd",
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out date))
        {
            date = date.Date;
            return true;
        }

        if (DateTime.TryParse(
                trimmed,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AllowWhiteSpaces,
                out date))
        {
            date = date.Date;
            return true;
        }

        date = default;
        return false;
    }

    // ---------------------------------------------------------------------
    // JSON argument parsing (strict, fail với thông báo rõ ràng)
    // ---------------------------------------------------------------------
    private static bool TryGetProperty(JsonElement obj, string name, out JsonElement value)
    {
        if (obj.ValueKind == JsonValueKind.Object)
        {
            if (obj.TryGetProperty(name, out value))
                return true;

            foreach (var property in obj.EnumerateObject())
            {
                if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = property.Value;
                    return true;
                }
            }
        }

        value = default;
        return false;
    }

    private static string? GetOptionalString(JsonElement args, string name)
    {
        if (!TryGetProperty(args, name, out var value))
            return null;
        if (value.ValueKind == JsonValueKind.Null || value.ValueKind == JsonValueKind.Undefined)
            return null;

        if (value.ValueKind != JsonValueKind.String)
            throw new ToolArgumentException($"Tham số '{name}' phải là chuỗi.");

        return value.GetString();
    }

    private static string GetRequiredString(JsonElement args, string name)
    {
        var value = GetOptionalString(args, name);
        if (value is null)
            throw new ToolArgumentException($"Thiếu tham số bắt buộc '{name}'.");
        return value;
    }

    private static int? GetOptionalInt(JsonElement args, string name)
    {
        if (!TryGetProperty(args, name, out var value))
            return null;
        if (value.ValueKind == JsonValueKind.Null || value.ValueKind == JsonValueKind.Undefined)
            return null;
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var parsed))
            throw new ToolArgumentException($"Tham số '{name}' phải là số nguyên.");
        return parsed;
    }

    private static int GetRequiredInt(JsonElement args, string name)
    {
        var value = GetOptionalInt(args, name);
        if (value is null)
            throw new ToolArgumentException($"Thiếu tham số bắt buộc '{name}'.");
        return value.Value;
    }

    private static long? GetOptionalLong(JsonElement args, string name)
    {
        if (!TryGetProperty(args, name, out var value))
            return null;
        if (value.ValueKind == JsonValueKind.Null || value.ValueKind == JsonValueKind.Undefined)
            return null;
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out var parsed))
            throw new ToolArgumentException($"Tham số '{name}' phải là số nguyên.");
        return parsed;
    }

    private static bool? GetOptionalBool(JsonElement args, string name)
    {
        if (!TryGetProperty(args, name, out var value))
            return null;
        if (value.ValueKind == JsonValueKind.Null || value.ValueKind == JsonValueKind.Undefined)
            return null;

        if (value.ValueKind == JsonValueKind.True) return true;
        if (value.ValueKind == JsonValueKind.False) return false;
        throw new ToolArgumentException($"Tham số '{name}' phải là boolean.");
    }

    private static IReadOnlyList<int> GetRequiredIntArray(JsonElement args, string name)
    {
        if (!TryGetProperty(args, name, out var value))
            throw new ToolArgumentException($"Thiếu tham số bắt buộc '{name}'.");
        if (value.ValueKind == JsonValueKind.Null || value.ValueKind == JsonValueKind.Undefined)
            throw new ToolArgumentException($"Thiếu tham số bắt buộc '{name}'.");
        if (value.ValueKind != JsonValueKind.Array)
            throw new ToolArgumentException($"Tham số '{name}' phải là mảng số nguyên.");

        var result = new List<int>();
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Number || !item.TryGetInt32(out var parsed))
                throw new ToolArgumentException($"Tham số '{name}' phải là mảng số nguyên.");
            result.Add(parsed);
        }
        return result;
    }

    // ---------------------------------------------------------------------
    // Tool definitions (schema JSON object hợp lệ)
    // ---------------------------------------------------------------------
    private static IReadOnlyDictionary<string, LlmToolDefinition> BuildToolDefinitions()
    {
        var list = new[]
        {
            new LlmToolDefinition
            {
                Name = AiToolNames.SearchProductsSemantic,
                Description = "Tìm kiếm tai nghe theo ngữ nghĩa kết hợp khớp tên/hãng/SKU trên dữ liệu đang bán, có lọc ngân sách, thương hiệu, danh mục và tồn kho. Tự động fallback SQL khi Qdrant/Ollama không khả dụng.",
                ParametersJsonSchema = """{"type":"object","properties":{"query":{"type":"string","description":"Câu truy vấn tìm kiếm (tên tai nghe, hãng, SKU hoặc nhu cầu sử dụng)."},"maxResults":{"type":"integer","minimum":1,"maximum":10,"default":8,"description":"Số kết quả tối đa (1-10)."},"maxBudget":{"type":"integer","minimum":0,"description":"Ngân sách tối đa tính bằng VND."},"brand":{"type":"string","description":"Lọc theo thương hiệu."},"categoryId":{"type":"integer","minimum":1,"description":"Lọc theo mã danh mục."},"inStockOnly":{"type":"boolean","default":true,"description":"Chỉ trả sản phẩm còn hàng."}},"required":["query"],"additionalProperties":false}"""
            },
            new LlmToolDefinition
            {
                Name = AiToolNames.FilterProductsCatalog,
                Description = "Lọc danh mục sản phẩm đang bán theo khoảng giá, thương hiệu, danh mục và tình trạng còn hàng. Giá và tồn kho được kiểm tra trên cùng một biến thể đang hoạt động.",
                ParametersJsonSchema = """{"type":"object","properties":{"minPrice":{"type":"integer","minimum":0,"description":"Giá tối thiểu (VND)."},"maxPrice":{"type":"integer","minimum":0,"description":"Giá tối đa (VND)."},"brand":{"type":"string","description":"Lọc theo thương hiệu."},"categoryId":{"type":"integer","minimum":1,"description":"Lọc theo mã danh mục."},"inStockOnly":{"type":"boolean","default":true,"description":"Chỉ trả sản phẩm còn hàng."},"maxResults":{"type":"integer","minimum":1,"maximum":20,"default":10,"description":"Số kết quả tối đa (1-20)."}},"additionalProperties":false}"""
            },
            new LlmToolDefinition
            {
                Name = AiToolNames.GetProductDetails,
                Description = "Lấy chi tiết một sản phẩm đang bán: thông số kỹ thuật đã làm phẳng, các biến thể đang hoạt động kèm giá/tồn kho, mô tả đã gỡ HTML và đánh giá đã được duyệt.",
                ParametersJsonSchema = """{"type":"object","properties":{"productId":{"type":"integer","minimum":1,"description":"Mã sản phẩm."}},"required":["productId"],"additionalProperties":false}"""
            },
            new LlmToolDefinition
            {
                Name = AiToolNames.CompareProducts,
                Description = "So sánh 2 đến 3 tai nghe đang bán theo thông số kỹ thuật, khoảng giá, tồn kho và các biến thể đang hoạt động.",
                ParametersJsonSchema = """{"type":"object","properties":{"productIds":{"type":"array","items":{"type":"integer","minimum":1},"minItems":2,"maxItems":3,"description":"Danh sách 2-3 mã sản phẩm cần so sánh."}},"required":["productIds"],"additionalProperties":false}"""
            },
            new LlmToolDefinition
            {
                Name = AiToolNames.SearchStorePolicies,
                Description = "Tra cứu chính sách công khai của cửa hàng (đổi trả, vận chuyển, thanh toán, thành viên, bảo mật, FAQ, thông tin cửa hàng). Tự động fallback dữ liệu chuẩn khi Qdrant tắt.",
                ParametersJsonSchema = """{"type":"object","properties":{"query":{"type":"string","description":"Câu hỏi hoặc từ khóa về chính sách (có thể rỗng nếu truyền slug)."},"slug":{"type":"string","description":"Mã chính sách cụ thể (tùy chọn)."},"maxResults":{"type":"integer","minimum":1,"maximum":10,"default":5,"description":"Số đoạn chính sách tối đa (1-10)."}},"additionalProperties":false}"""
            },
            new LlmToolDefinition
            {
                Name = AiToolNames.GetMyOrdersAndReturns,
                Description = "Lấy danh sách đơn hàng và yêu cầu đổi trả của chính người dùng đang đăng nhập (hệ thống tự xác định người dùng từ phiên đăng nhập, không cần tham số người dùng).",
                ParametersJsonSchema = """{"type":"object","properties":{"limit":{"type":"integer","minimum":1,"maximum":10,"default":5,"description":"Số đơn/yêu cầu tối đa (1-10)."},"status":{"type":"string","description":"Lọc theo trạng thái đơn hàng (Pending, Confirmed, Processing, Shipped, Delivered, Cancelled)."}},"additionalProperties":false}"""
            },
            new LlmToolDefinition
            {
                Name = AiToolNames.GetMyMembershipAndCoupons,
                Description = "Xem hạng thành viên, điểm thưởng hiện có, điểm cần để lên hạng kế tiếp và danh sách mã giảm giá còn dùng được của chính người dùng đang đăng nhập.",
                ParametersJsonSchema = """{"type":"object","properties":{},"additionalProperties":false}"""
            },
            new LlmToolDefinition
            {
                Name = AiToolNames.QueryShopOrdersNeedingAction,
                Description = "Dành cho Manager/Admin: thống kê và liệt kê đơn hàng toàn shop cần xử lý, tách nhóm COD chờ xác nhận, chuyển khoản chờ đối soát, chuyển khoản chờ khách chuyển tiền, đã xác nhận, đang xử lý và đã hủy chờ hoàn tiền.",
                ParametersJsonSchema = """{"type":"object","properties":{"limit":{"type":"integer","minimum":1,"maximum":20,"default":10,"description":"Số đơn tối đa mỗi nhóm (1-20)."}},"additionalProperties":false}"""
            },
            new LlmToolDefinition
            {
                Name = AiToolNames.GetLowStockProducts,
                Description = "Dành cho Manager/Admin: liệt kê các đơn vị tồn kho sắp hết hàng theo từng biến thể (hoặc theo sản phẩm nếu không có biến thể) theo ngưỡng cảnh báo chuẩn của cửa hàng.",
                ParametersJsonSchema = """{"type":"object","properties":{},"additionalProperties":false}"""
            },
            new LlmToolDefinition
            {
                Name = AiToolNames.GetPendingReturnsAndReviews,
                Description = "Dành cho Manager/Admin: liệt kê yêu cầu đổi trả đang chờ duyệt/đã duyệt và các đánh giá sản phẩm đang chờ duyệt.",
                ParametersJsonSchema = """{"type":"object","properties":{"limit":{"type":"integer","minimum":1,"maximum":20,"default":10,"description":"Số yêu cầu/đánh giá tối đa mỗi danh sách (1-20)."}},"additionalProperties":false}"""
            },
            new LlmToolDefinition
            {
                Name = AiToolNames.GetRevenueSummary,
                Description = "Dành cho Admin: thống kê doanh thu thuần, số đơn, giá trị đơn trung bình và top sản phẩm bán chạy theo khoảng ngày (giờ Việt Nam) hoặc toàn bộ thời gian (allTime=true). Doanh thu thuần đã trừ phần hoàn tiền.",
                ParametersJsonSchema = """{"type":"object","properties":{"allTime":{"type":"boolean","default":false,"description":"Đặt true để thống kê toàn bộ doanh thu từ trước đến nay trong database (không giới hạn 30 ngày, bỏ qua from/to). Mặc định false."},"from":{"type":"string","description":"Ngày bắt đầu theo định dạng yyyy-MM-dd (mặc định 30 ngày gần nhất khi allTime=false)."},"to":{"type":"string","description":"Ngày kết thúc theo định dạng yyyy-MM-dd (mặc định hôm nay khi allTime=false)."}},"additionalProperties":false}"""
            },
            new LlmToolDefinition
            {
                Name = AiToolNames.GetAuditAndStockLogs,
                Description = "Dành cho Admin: tra cứu nhật ký kiểm toán và lịch sử biến động tồn kho gần nhất, có lọc theo tên đối tượng và hành động.",
                ParametersJsonSchema = """{"type":"object","properties":{"entityName":{"type":"string","description":"Lọc theo tên đối tượng (ví dụ Product, Order, Coupon)."},"action":{"type":"string","description":"Lọc theo hành động (ví dụ Create, Update, Delete)."},"limit":{"type":"integer","minimum":1,"maximum":20,"default":20,"description":"Số dòng tối đa mỗi danh sách (1-20)."}},"additionalProperties":false}"""
            },
            new LlmToolDefinition
            {
                Name = AiToolNames.GetAiSystemStatus,
                Description = "Dành cho Admin: kiểm tra trạng thái hệ thống AI chỉ đọc gồm Ollama, Qdrant, hàng đợi đồng bộ vector và checkpoint lập chỉ mục ban đầu.",
                ParametersJsonSchema = """{"type":"object","properties":{},"additionalProperties":false}"""
            },
            new LlmToolDefinition
            {
                Name = AiToolNames.GetMyCartSummary,
                Description = "Xem giỏ hàng hiện tại của chính người dùng đang đăng nhập: danh sách sản phẩm với giá sống, tạm tính, cảnh báo sản phẩm hết hàng/ngừng bán, ngưỡng freeship & chiết khấu theo hạng thành viên, và các mã giảm giá khả dụng kèm điều kiện đơn tối thiểu.",
                ParametersJsonSchema = """{"type":"object","properties":{},"additionalProperties":false}"""
            },
            new LlmToolDefinition
            {
                Name = AiToolNames.GetPurchaseOrdersAndRestock,
                Description = "Dành cho Manager/Admin: tra cứu các phiếu nhập kho (PurchaseOrders) và chi tiết dòng hàng nhập theo trạng thái hoặc mã sản phẩm để kiểm tra hàng sắp về kho.",
                ParametersJsonSchema = """{"type":"object","properties":{"status":{"type":"string","enum":["Draft","Completed","Cancelled","all"],"default":"all","description":"Lọc theo trạng thái phiếu nhập (Draft, Completed, Cancelled, all)."},"productId":{"type":"integer","minimum":1,"description":"Lọc phiếu nhập có chứa mã sản phẩm cụ thể."},"limit":{"type":"integer","minimum":1,"maximum":20,"default":10,"description":"Số phiếu nhập tối đa (1-20)."}},"additionalProperties":false}"""
            },
            new LlmToolDefinition
            {
                Name = AiToolNames.GetCustomerAnalytics,
                Description = "Dành cho Admin: thống kê ẩn danh (không PII) top khách hàng mua nhiều nhất theo doanh thu thuần và/hoặc top khách hàng đổi trả/hủy đơn nhiều nhất, kèm liên kết trang quản trị.",
                ParametersJsonSchema = """{"type":"object","properties":{"metric":{"type":"string","enum":["top_buyers","top_returns","both"],"default":"both","description":"Loại thống kê: top_buyers, top_returns hoặc both."},"days":{"type":"integer","minimum":0,"default":30,"description":"Số ngày gần nhất (0 = toàn bộ thời gian)."},"limit":{"type":"integer","minimum":1,"maximum":10,"default":5,"description":"Số khách hàng tối đa mỗi bảng xếp hạng (1-10)."}},"additionalProperties":false}"""
            },
            new LlmToolDefinition
            {
                Name = AiToolNames.GetCouponAndPromotionPerformance,
                Description = "Dành cho Admin: theo dõi hiệu quả sử dụng mã giảm giá (lượt đã dùng, lượt còn lại, trạng thái hết hạn/sắp hết hạn) và danh sách sản phẩm đang khuyến mãi kèm ngày kết thúc sale.",
                ParametersJsonSchema = """{"type":"object","properties":{"expiringWithinDays":{"type":"integer","minimum":1,"maximum":90,"default":7,"description":"Số ngày tới để đánh dấu mã giảm giá/khuyến mãi sắp hết hạn (1-90, mặc định 7)."}},"additionalProperties":false}"""
            }
        };

        var dictionary = new Dictionary<string, LlmToolDefinition>(StringComparer.Ordinal);
        foreach (var definition in list)
            dictionary[definition.Name] = definition;
        return dictionary;
    }

    private sealed class ToolArgumentException : Exception
    {
        public ToolArgumentException(string message) : base(message) { }
    }

    private sealed class TopProductAccumulator
    {
        public int ProductId { get; init; }
        public string Name { get; set; } = string.Empty;
        public int TotalQuantity { get; set; }
        public long TotalRevenue { get; set; }
    }
}

internal sealed record AiProductSummary(
    int Id,
    string Name,
    string? Brand,
    string? CategoryName,
    long PriceFrom,
    long PriceTo,
    int DiscountPercent,
    bool InStock,
    int Stock,
    IReadOnlyList<string> Skus,
    string? ImageUrl,
    string Url);

internal sealed record AiVariantDetail(
    int Id,
    string Sku,
    string Color,
    string OptionName,
    string PriceType,
    long EffectivePrice,
    long? OriginalPrice,
    int Stock,
    bool IsLowStock);

internal sealed record AiReviewDto(int Rating, string? Comment, DateTime CreatedDate);

internal sealed record AiProductComparisonDto(
    int Id,
    string Name,
    string? Brand,
    string? CategoryName,
    IReadOnlyDictionary<string, string> Specs,
    long PriceFrom,
    long PriceTo,
    int Stock,
    bool InStock,
    IReadOnlyList<AiVariantDetail> ActiveVariants,
    string? ImageUrl,
    string Url);

internal sealed record AiPolicyItemDto(
    string Slug,
    string Title,
    string Text,
    string Source,
    double Score);

internal sealed record AiCustomerOrderItemDto(
    int ProductId,
    string ProductName,
    string? VariantInfo,
    int Quantity,
    int ReturnedQuantity,
    long UnitPrice);

internal sealed record AiCustomerOrderDto(
    int Id,
    DateTime OrderDate,
    string Status,
    string PaymentMethod,
    string PaymentStatus,
    long Total,
    long DiscountedTotal,
    long ShippingFee,
    long RefundedAmount,
    long NetRevenue,
    IReadOnlyList<AiCustomerOrderItemDto> Items);

internal sealed record AiReturnRequestDto(
    int Id,
    int OrderId,
    string Status,
    long RefundAmount,
    string? RefundMethod,
    DateTime RequestedAt,
    DateTime? ResolvedAt,
    DateTime? CompletedAt,
    string? Reason);

internal sealed record AiMembershipDto(
    string Level,
    string LevelDisplayName,
    int DiscountPercent,
    long MaxDiscountCap,
    long FreeShippingThreshold,
    int MembershipPoints,
    int PointsDebt,
    int PointsToNextLevel,
    string? NextLevelName);

internal sealed record AiCouponDto(
    string Code,
    int DiscountPercent,
    long MaxDiscountAmount,
    long MinOrderAmount,
    DateTime? ExpiryDate,
    bool IsActive);

internal sealed record AiActionOrderDto(
    int Id,
    DateTime OrderDate,
    string Status,
    string PaymentMethod,
    string PaymentStatus,
    long Total,
    long DiscountedTotal,
    int ItemCount,
    string DetailsUrl);

internal sealed record AiActionBucketDto(
    string Key,
    int Count,
    IReadOnlyList<AiActionOrderDto> Orders);

internal sealed record AiLowStockItemDto(
    int ProductId,
    string ProductName,
    string? Brand,
    int? VariantId,
    string? Sku,
    string? Color,
    string? OptionName,
    int Stock,
    int Threshold,
    bool IsActive,
    string Url);

internal sealed record AiPendingReviewDto(
    int Id,
    int ProductId,
    string ProductName,
    int Rating,
    string? Comment,
    DateTime CreatedDate);

internal sealed record AiTopProductDto(
    int ProductId,
    string ProductName,
    int TotalQuantity,
    long TotalRevenue,
    AiProductCard? Card);

internal sealed record AiAuditLogDto(
    DateTime Timestamp,
    string Action,
    string EntityName,
    string? EntityId);

internal sealed record AiStockLogDto(
    DateTime CreatedAt,
    int? ProductId,
    int? VariantId,
    string? ProductName,
    int ChangeQty,
    int OldStock,
    int NewStock,
    string Type,
    string? ReferenceId);

internal sealed record AiOllamaStatusDto(bool Available, string Model, string? Error);

internal sealed record AiQdrantStatusDto(
    bool Available,
    long? VectorCount,
    string Collection,
    string? Error);

internal sealed record AiOutboxStatusDto(
    int Total,
    int Pending,
    int Processing,
    int Completed,
    int DeadLetter,
    DateTime? OldestPendingAtUtc);

internal sealed record AiCheckpointDto(
    string Name,
    DateTime StartedAtUtc,
    DateTime? CompletedAtUtc,
    bool IsCompleted);

internal sealed record AiCartItemDto(
    int ProductId,
    string ProductName,
    string? Brand,
    int? VariantId,
    string? VariantLabel,
    int Quantity,
    long UnitPrice,
    long LineTotal,
    int AvailableStock,
    bool IsAvailable,
    string? UnavailableReason,
    string Url);

internal sealed record AiCartMembershipDto(
    string Level,
    string LevelDisplayName,
    int DiscountPercent,
    long MaxDiscountCap,
    long EstimatedMembershipDiscount,
    long FreeShippingThreshold,
    bool QualifiesForFreeShipping,
    long AmountNeededForFreeShipping);

internal sealed record AiCartCouponEligibilityDto(
    string Code,
    int DiscountPercent,
    long MaxDiscountAmount,
    long MinOrderAmount,
    DateTime? ExpiryDate,
    bool IsEligibleForCurrentCart,
    long AmountNeededToQualify,
    long EstimatedCouponDiscount);

internal sealed record AiPurchaseOrderItemDto(
    int ProductId,
    string ProductName,
    int? VariantId,
    int Quantity,
    long CostPrice);

internal sealed record AiPurchaseOrderDto(
    int Id,
    string SupplierName,
    string Status,
    int TotalQty,
    long TotalCost,
    DateTime CreatedAt,
    DateTime? CompletedAt,
    IReadOnlyList<AiPurchaseOrderItemDto> Items);

internal sealed record AiTopBuyerDto(
    string Label,
    string MembershipLevel,
    string MembershipDisplayName,
    int OrderCount,
    long TotalNetSpent,
    string AdminUsersUrl);

internal sealed record AiTopReturnCustomerDto(
    string Label,
    string MembershipLevel,
    string MembershipDisplayName,
    int ReturnRequestCount,
    long TotalRefundAmount,
    int CancelledOrderCount,
    string AdminReturnsUrl);

internal sealed record AiCouponPerformanceDto(
    string Code,
    int DiscountPercent,
    long MaxDiscountAmount,
    long MinOrderAmount,
    int TimesUsed,
    int MaxUsage,
    int? RemainingUsage,
    DateTime? ExpiryDate,
    bool IsActive,
    bool IsUsableNow,
    bool IsExpiringSoon,
    bool IsExhausted);

internal sealed record AiActivePromotionDto(
    int ProductId,
    string Name,
    string? Brand,
    long RegularPrice,
    long SalePrice,
    DateTime? SaleEndDate,
    bool IsExpiringSoon,
    string Url);

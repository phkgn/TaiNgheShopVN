using TaiNgheVN.Core.Entities;

namespace TaiNgheVN.Core.Interfaces.Ai;

public interface IHybridProductRetrievalService
{
    Task<IReadOnlyList<Product>> SearchProductsAsync(
        string query,
        int maxResults = 8,
        long? maxBudget = null,
        string? brand = null,
        int? categoryId = null,
        bool inStockOnly = true,
        CancellationToken cancellationToken = default);
}

public sealed record PolicySnippet(string Slug, string Title, string Text, double Score, string Source);

public interface IPolicyRetrievalService
{
    Task<IReadOnlyList<PolicySnippet>> SearchPoliciesAsync(
        string query,
        int maxResults = 5,
        string? slug = null,
        CancellationToken cancellationToken = default);
}

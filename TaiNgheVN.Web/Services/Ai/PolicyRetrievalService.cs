using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TaiNgheVN.Core.Interfaces.Ai;
using TaiNgheVN.Core.Models;

namespace TaiNgheVN.Web.Services.Ai;

/// <summary>
/// Truy xuất chính sách công khai: ưu tiên Qdrant (docType=policy, visibility=public), fallback
/// chấm điểm token trực tiếp trên tài liệu dựng từ SSOT khi Qdrant/Ollama không khả dụng.
/// Không bao giờ ném lỗi từ Qdrant/Ollama (trừ khi caller hủy).
/// </summary>
public sealed class PolicyRetrievalService : IPolicyRetrievalService
{
    private const int MaxFallbackTokens = 12;
    private const int MaxTokenLength = 64;
    private const int MaxScanCharacters = 4000;

    private readonly IEmbeddingService _embedding;
    private readonly IVectorStore _vectorStore;
    private readonly AiDocumentBuilder _documentBuilder;
    private readonly AiAssistantOptions _options;
    private readonly ILogger<PolicyRetrievalService>? _logger;

    public PolicyRetrievalService(
        IEmbeddingService embedding,
        IVectorStore vectorStore,
        AiDocumentBuilder documentBuilder,
        IOptions<AiAssistantOptions> options,
        ILogger<PolicyRetrievalService>? logger = null)
    {
        _embedding = embedding ?? throw new ArgumentNullException(nameof(embedding));
        _vectorStore = vectorStore ?? throw new ArgumentNullException(nameof(vectorStore));
        _documentBuilder = documentBuilder ?? throw new ArgumentNullException(nameof(documentBuilder));
        _options = options?.Value ?? new AiAssistantOptions();
        _logger = logger;
    }

    public async Task<IReadOnlyList<PolicySnippet>> SearchPoliciesAsync(
        string query,
        int maxResults = 5,
        string? slug = null,
        CancellationToken cancellationToken = default)
    {
        if (maxResults < 1) maxResults = 1;
        else if (maxResults > 20) maxResults = 20;

        cancellationToken.ThrowIfCancellationRequested();

        var slugFilter = string.IsNullOrWhiteSpace(slug) ? null : slug.Trim();

        if (string.IsNullOrWhiteSpace(query))
            return BuildDirectPolicySnippets(slugFilter, maxResults);

        var trimmedQuery = query.Trim();
        var semanticResults = await TrySemanticSearchAsync(
            trimmedQuery, maxResults, slugFilter, cancellationToken);
        if (semanticResults.Count > 0)
            return semanticResults;

        cancellationToken.ThrowIfCancellationRequested();
        return BuildFallbackSnippets(trimmedQuery, maxResults, slugFilter);
    }

    private async Task<IReadOnlyList<PolicySnippet>> TrySemanticSearchAsync(
        string query,
        int maxResults,
        string? slugFilter,
        CancellationToken cancellationToken)
    {
        try
        {
            var available = await _vectorStore.IsAvailableAsync(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (!available)
                return Array.Empty<PolicySnippet>();

            float[] queryVector;
            using (var embeddingCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                var timeout = _options.QueryEmbeddingTimeout;
                embeddingCts.CancelAfter(timeout > TimeSpan.Zero ? timeout : TimeSpan.FromSeconds(30));
                queryVector = await _embedding.EmbedAsync(query, embeddingCts.Token);
            }
            cancellationToken.ThrowIfCancellationRequested();

            var hits = await _vectorStore.SearchAsync(
                queryVector,
                new VectorSearchFilter { DocType = "policy", Visibility = "public" },
                maxResults * 2,
                _options.EffectiveSimilarityThreshold,
                cancellationToken);

            if (hits is null || hits.Count == 0)
                return Array.Empty<PolicySnippet>();

            var results = new List<PolicySnippet>();
            var seenIds = new HashSet<string>(StringComparer.Ordinal);
            var seenContent = new HashSet<string>(StringComparer.Ordinal);

            foreach (var hit in hits)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (results.Count >= maxResults) break;
                if (hit?.Payload is null) continue;

                var hitSlug = ReadPayloadString(hit.Payload, "slug").Trim();
                var text = ReadPayloadString(hit.Payload, "text").Trim();
                if (hitSlug.Length == 0 || text.Length == 0)
                    continue;

                if (slugFilter is not null
                    && !string.Equals(hitSlug, slugFilter, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var title = ReadPayloadString(hit.Payload, "title").Trim();
                if (title.Length == 0)
                    title = hitSlug;

                var idKey = string.IsNullOrWhiteSpace(hit.Id)
                    ? $"content:{hitSlug}:{text}"
                    : hit.Id.Trim();
                if (!seenIds.Add(idKey))
                    continue;

                var contentKey = hitSlug + "\u001f" + text;
                if (!seenContent.Add(contentKey))
                    continue;

                results.Add(new PolicySnippet(hitSlug, title, text, hit.Score, "qdrant"));
            }

            return results;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Tìm kiếm chính sách ngữ nghĩa thất bại — chuyển sang fallback SSOT.");
            return Array.Empty<PolicySnippet>();
        }
    }

    private IReadOnlyList<PolicySnippet> BuildDirectPolicySnippets(string? slugFilter, int maxResults)
    {
        if (slugFilter is null)
            return Array.Empty<PolicySnippet>();

        var document = _documentBuilder.BuildPolicy(slugFilter);
        if (document.Chunks.Count == 0)
            return Array.Empty<PolicySnippet>();

        return document.Chunks
            .Take(maxResults)
            .Select(chunk => new PolicySnippet(
                document.Slug,
                string.IsNullOrWhiteSpace(chunk.Title) ? document.Title : chunk.Title,
                chunk.Text,
                0d,
                "fallback"))
            .ToList();
    }

    private IReadOnlyList<PolicySnippet> BuildFallbackSnippets(
        string query,
        int maxResults,
        string? slugFilter)
    {
        IReadOnlyList<AiDocumentBuilder.PolicyDocument> documents = slugFilter is null
            ? _documentBuilder.BuildAllPolicies()
            : new[] { _documentBuilder.BuildPolicy(slugFilter) };

        var chunks = new List<AiDocumentBuilder.PolicyChunkDocument>();
        foreach (var document in documents)
        {
            foreach (var chunk in document.Chunks)
            {
                if (slugFilter is not null
                    && !string.Equals(chunk.Slug, slugFilter, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                chunks.Add(chunk);
            }
        }

        if (chunks.Count == 0)
            return Array.Empty<PolicySnippet>();

        var tokens = TokenizeQuery(query);
        if (tokens.Count == 0)
        {
            return slugFilter is null
                ? Array.Empty<PolicySnippet>()
                : chunks
                    .OrderBy(c => c.Index)
                    .Take(maxResults)
                    .Select(c => new PolicySnippet(c.Slug, c.Title, c.Text, 0d, "fallback"))
                    .ToList();
        }

        var scored = new List<(AiDocumentBuilder.PolicyChunkDocument Chunk, double Score)>();
        foreach (var chunk in chunks)
        {
            var haystack = (chunk.Title + " " + chunk.Text).ToLowerInvariant();
            var hits = 0;
            foreach (var token in tokens)
            {
                if (haystack.Contains(token, StringComparison.Ordinal))
                    hits++;
            }

            var score = (double)hits / tokens.Count;

            var slugWords = chunk.Slug.ToLowerInvariant().Split('-', StringSplitOptions.RemoveEmptyEntries);
            var slugHits = 0;
            foreach (var token in tokens)
            {
                foreach (var word in slugWords)
                {
                    if (token == word
                        || (word.Length >= 3 && token.Contains(word, StringComparison.Ordinal))
                        || (token.Length >= 3 && word.Contains(token, StringComparison.Ordinal)))
                    {
                        slugHits++;
                        break;
                    }
                }
            }

            if (slugHits > 0)
                score += 0.1 * slugHits / tokens.Count;

            if (score > 1d) score = 1d;

            if (score > 0d)
                scored.Add((chunk, score));
        }

        if (scored.Count == 0)
        {
            if (slugFilter is null)
                return Array.Empty<PolicySnippet>();

            return chunks
                .OrderBy(c => c.Index)
                .Take(maxResults)
                .Select(c => new PolicySnippet(c.Slug, c.Title, c.Text, 0d, "fallback"))
                .ToList();
        }

        return scored
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.Chunk.Slug, StringComparer.Ordinal)
            .ThenBy(x => x.Chunk.Index)
            .Take(maxResults)
            .Select(x => new PolicySnippet(
                x.Chunk.Slug,
                x.Chunk.Title,
                x.Chunk.Text,
                x.Score,
                "fallback"))
            .ToList();
    }

    private static string ReadPayloadString(IReadOnlyDictionary<string, object?> payload, string key)
    {
        if (payload is null || !payload.TryGetValue(key, out var raw) || raw is null)
            return string.Empty;

        if (raw is string stringValue)
            return stringValue;

        if (raw is JsonElement element)
        {
            if (element.ValueKind == JsonValueKind.String)
                return element.GetString() ?? string.Empty;
            if (element.ValueKind == JsonValueKind.Number)
                return element.GetRawText();
        }

        return raw.ToString() ?? string.Empty;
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
        if (token.Length == 0)
            return;
        if (seen.Add(token))
            tokens.Add(token);
    }
}

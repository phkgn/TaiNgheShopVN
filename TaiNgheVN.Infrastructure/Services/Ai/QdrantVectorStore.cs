using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TaiNgheVN.Core.Interfaces.Ai;
using TaiNgheVN.Core.Models;

namespace TaiNgheVN.Infrastructure.Services.Ai;

/// <summary>
/// Client Qdrant REST API cho vector store (cosine, payload phẳng).
/// Không dispose HttpClient được inject (vòng đời do DI quản lý).
/// </summary>
public sealed class QdrantVectorStore : IVectorStore
{
    private const string DefaultQdrantBaseUrl = "http://localhost:6333";
    private static readonly TimeSpan AvailabilityTimeout = TimeSpan.FromSeconds(3);

    private readonly HttpClient _http;
    private readonly AiAssistantOptions _options;
    private readonly ILogger<QdrantVectorStore>? _logger;
    private readonly string _baseUrl;
    private readonly string _collection;
    private readonly string _apiKey;

    public QdrantVectorStore(
        HttpClient http,
        IOptions<AiAssistantOptions> options,
        ILogger<QdrantVectorStore>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(options);

        _http = http;
        _options = options.Value ?? new AiAssistantOptions();
        _logger = logger;

        var configuredBaseUrl = string.IsNullOrWhiteSpace(_options.QdrantBaseUrl)
            ? DefaultQdrantBaseUrl
            : _options.QdrantBaseUrl.Trim();
        _baseUrl = configuredBaseUrl.TrimEnd('/');
        _collection = _options.EffectiveQdrantCollection;
        _apiKey = string.IsNullOrWhiteSpace(_options.QdrantApiKey) ? string.Empty : _options.QdrantApiKey.Trim();
    }

    public async Task EnsureCollectionAsync(CancellationToken cancellationToken = default)
    {
        var path = CollectionPath();
        using (var getRequest = CreateRequest(HttpMethod.Get, path))
        using (var getResponse = await _http.SendAsync(getRequest, cancellationToken).ConfigureAwait(false))
        {
            if (getResponse.IsSuccessStatusCode)
                return;

            if (getResponse.StatusCode != HttpStatusCode.NotFound)
            {
                var error = await BuildErrorAsync("Qdrant", getResponse, cancellationToken).ConfigureAwait(false);
                throw new HttpRequestException(error, null, getResponse.StatusCode);
            }
        }

        var dimensions = _options.EffectiveEmbeddingDimensions;
        var body = new Dictionary<string, object?>
        {
            ["vectors"] = new Dictionary<string, object?>
            {
                ["size"] = dimensions,
                ["distance"] = "Cosine"
            }
        };

        using var putRequest = CreateRequest(HttpMethod.Put, path, body);
        using var putResponse = await _http.SendAsync(putRequest, cancellationToken).ConfigureAwait(false);
        if (putResponse.StatusCode == HttpStatusCode.Conflict)
        {
            _logger?.LogDebug("Qdrant collection '{Collection}' đã tồn tại (HTTP 409).", _collection);
            return;
        }

        if (!putResponse.IsSuccessStatusCode)
        {
            var error = await BuildErrorAsync("Qdrant", putResponse, cancellationToken).ConfigureAwait(false);
            throw new HttpRequestException(error, null, putResponse.StatusCode);
        }

        _logger?.LogInformation(
            "Đã tạo Qdrant collection '{Collection}' (size={Dimensions}, distance=Cosine).",
            _collection,
            dimensions);
    }

    public async Task UpsertPointsAsync(IReadOnlyList<VectorPoint> points, CancellationToken cancellationToken = default)
    {
        if (points is null || points.Count == 0)
            return;

        var serializedPoints = new object[points.Count];
        for (var i = 0; i < points.Count; i++)
        {
            var point = points[i] ?? throw new ArgumentException($"VectorPoint tại vị trí {i} bị null.", nameof(points));
            if (string.IsNullOrWhiteSpace(point.Id))
                throw new ArgumentException($"VectorPoint tại vị trí {i} có Id rỗng.", nameof(points));
            if (point.Vector is null || point.Vector.Length == 0)
                throw new ArgumentException($"VectorPoint '{point.Id}' có vector rỗng.", nameof(points));

            var payload = new Dictionary<string, object?>();
            if (point.Payload is not null)
            {
                foreach (var pair in point.Payload)
                    payload[pair.Key] = pair.Value;
            }

            serializedPoints[i] = new Dictionary<string, object?>
            {
                ["id"] = point.Id.Trim(),
                ["vector"] = point.Vector,
                ["payload"] = payload
            };
        }

        var body = new Dictionary<string, object?>
        {
            ["points"] = serializedPoints
        };

        using var request = CreateRequest(HttpMethod.Put, CollectionPath("/points?wait=true"), body);
        using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var error = await BuildErrorAsync("Qdrant", response, cancellationToken).ConfigureAwait(false);
            throw new HttpRequestException(error, null, response.StatusCode);
        }
    }

    public async Task DeletePointsAsync(IReadOnlyList<string> pointIds, CancellationToken cancellationToken = default)
    {
        if (pointIds is null || pointIds.Count == 0)
            return;

        var ids = new string[pointIds.Count];
        for (var i = 0; i < pointIds.Count; i++)
        {
            var id = pointIds[i];
            if (string.IsNullOrWhiteSpace(id))
                throw new ArgumentException($"pointIds[{i}] không được để trống.", nameof(pointIds));
            ids[i] = id.Trim();
        }

        var body = new Dictionary<string, object?>
        {
            ["points"] = ids
        };

        using var request = CreateRequest(HttpMethod.Post, CollectionPath("/points/delete?wait=true"), body);
        using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var error = await BuildErrorAsync("Qdrant", response, cancellationToken).ConfigureAwait(false);
            throw new HttpRequestException(error, null, response.StatusCode);
        }
    }

    public async Task DeleteByEntityAsync(string entityType, string entityId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(entityType))
            throw new ArgumentException("entityType không được để trống.", nameof(entityType));
        if (string.IsNullOrWhiteSpace(entityId))
            throw new ArgumentException("entityId không được để trống.", nameof(entityId));

        var body = new Dictionary<string, object?>
        {
            ["filter"] = new Dictionary<string, object?>
            {
                ["must"] = new object[]
                {
                    new Dictionary<string, object?>
                    {
                        ["key"] = "entityType",
                        ["match"] = new Dictionary<string, object?> { ["value"] = entityType.Trim() }
                    },
                    new Dictionary<string, object?>
                    {
                        ["key"] = "entityId",
                        ["match"] = new Dictionary<string, object?> { ["value"] = entityId.Trim() }
                    }
                }
            }
        };

        using var request = CreateRequest(HttpMethod.Post, CollectionPath("/points/delete?wait=true"), body);
        using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var error = await BuildErrorAsync("Qdrant", response, cancellationToken).ConfigureAwait(false);
            throw new HttpRequestException(error, null, response.StatusCode);
        }
    }

    public async Task<IReadOnlyList<VectorSearchResult>> SearchAsync(
        float[] queryVector,
        VectorSearchFilter? filter,
        int limit,
        double? scoreThreshold = null,
        CancellationToken cancellationToken = default)
    {
        if (queryVector is null || queryVector.Length == 0 || limit <= 0)
            return Array.Empty<VectorSearchResult>();

        var expectedDimensions = _options.EffectiveEmbeddingDimensions;
        if (queryVector.Length != expectedDimensions)
        {
            throw new ArgumentException(
                $"Vector truy vấn có {queryVector.Length} chiều, nhưng cấu hình yêu cầu {expectedDimensions} chiều (AiAssistant:EmbeddingDimensions).",
                nameof(queryVector));
        }

        var body = new Dictionary<string, object?>
        {
            ["vector"] = queryVector,
            ["limit"] = limit,
            ["with_payload"] = true
        };

        if (scoreThreshold is double threshold && double.IsFinite(threshold))
            body["score_threshold"] = threshold;

        var must = BuildFilterConditions(filter);
        if (must.Count > 0)
            body["filter"] = new Dictionary<string, object?> { ["must"] = must };

        using var request = CreateRequest(HttpMethod.Post, CollectionPath("/points/search"), body);
        using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            _logger?.LogDebug("Qdrant collection '{Collection}' chưa tồn tại — trả kết quả search rỗng.", _collection);
            return Array.Empty<VectorSearchResult>();
        }

        if (!response.IsSuccessStatusCode)
        {
            var error = await BuildErrorAsync("Qdrant", response, cancellationToken).ConfigureAwait(false);
            throw new HttpRequestException(error, null, response.StatusCode);
        }

        var responseBody = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return ParseSearchResults(responseBody);
    }

    public async Task<long> CountAsync(CancellationToken cancellationToken = default)
    {
        var body = new Dictionary<string, object?> { ["exact"] = true };
        using var request = CreateRequest(HttpMethod.Post, CollectionPath("/points/count"), body);
        using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return 0;

        if (!response.IsSuccessStatusCode)
        {
            var error = await BuildErrorAsync("Qdrant", response, cancellationToken).ConfigureAwait(false);
            throw new HttpRequestException(error, null, response.StatusCode);
        }

        var responseBody = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var doc = JsonDocument.Parse(responseBody);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("result", out var result) &&
                result.ValueKind == JsonValueKind.Object &&
                result.TryGetProperty("count", out var count) &&
                count.ValueKind == JsonValueKind.Number &&
                count.TryGetInt64(out var value))
            {
                return value;
            }
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException("Qdrant trả JSON không hợp lệ khi count points.", ex);
        }

        throw new InvalidOperationException("Qdrant trả phản hồi count thiếu 'result.count' hợp lệ.");
    }

    public async Task<bool> IsAvailableAsync(CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
            return false;

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(AvailabilityTimeout);

            using var request = CreateRequest(HttpMethod.Get, "/");
            using var response = await _http
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token)
                .ConfigureAwait(false);

            return response.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "Qdrant không khả dụng hoặc health check thất bại.");
            return false;
        }
    }

    private string CollectionPath(string suffix = "")
    {
        if (string.IsNullOrWhiteSpace(_collection))
            throw new InvalidOperationException("AiAssistant:QdrantCollection chưa được cấu hình.");

        return $"/collections/{Uri.EscapeDataString(_collection)}{suffix}";
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, string relativePath, object? body = null)
    {
        var fullUrl = _baseUrl + relativePath;
        if (!Uri.TryCreate(fullUrl, UriKind.Absolute, out var uri))
            throw new InvalidOperationException($"Địa chỉ Qdrant không hợp lệ: '{_baseUrl}'.");

        var request = new HttpRequestMessage(method, uri);
        if (_apiKey.Length > 0)
            request.Headers.TryAddWithoutValidation("api-key", _apiKey);

        if (body is not null)
        {
            var json = JsonSerializer.Serialize(body);
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        return request;
    }

    private static List<object> BuildFilterConditions(VectorSearchFilter? filter)
    {
        var must = new List<object>();
        if (filter is null)
            return must;

        if (filter.Visibility is not null)
        {
            must.Add(new Dictionary<string, object?>
            {
                ["key"] = "visibility",
                ["match"] = new Dictionary<string, object?> { ["value"] = filter.Visibility }
            });
        }

        if (filter.DocType is not null)
        {
            must.Add(new Dictionary<string, object?>
            {
                ["key"] = "docType",
                ["match"] = new Dictionary<string, object?> { ["value"] = filter.DocType }
            });
        }

        if (filter.IsActive is bool isActive)
        {
            must.Add(new Dictionary<string, object?>
            {
                ["key"] = "isActive",
                ["match"] = new Dictionary<string, object?> { ["value"] = isActive }
            });
        }

        return must;
    }

    private static IReadOnlyList<VectorSearchResult> ParseSearchResults(string responseBody)
    {
        try
        {
            using var doc = JsonDocument.Parse(responseBody);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("result", out var result) ||
                result.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidOperationException("Qdrant trả phản hồi search thiếu mảng 'result'.");
            }

            var items = new List<VectorSearchResult>(result.GetArrayLength());
            foreach (var item in result.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    throw new InvalidOperationException("Qdrant trả phần tử 'result' không phải object.");

                if (!item.TryGetProperty("id", out var idElement))
                    throw new InvalidOperationException("Qdrant trả phần tử search thiếu 'id'.");

                string id;
                if (idElement.ValueKind == JsonValueKind.String)
                    id = idElement.GetString() ?? string.Empty;
                else if (idElement.ValueKind == JsonValueKind.Number)
                    id = idElement.GetRawText();
                else
                    throw new InvalidOperationException("Qdrant trả 'id' không hợp lệ (không phải string/number).");

                if (!item.TryGetProperty("score", out var scoreElement) || scoreElement.ValueKind != JsonValueKind.Number)
                    throw new InvalidOperationException($"Qdrant trả 'score' không hợp lệ cho point '{id}'.");

                var score = scoreElement.GetDouble();
                var payload = item.TryGetProperty("payload", out var payloadElement)
                    ? ReadPayload(payloadElement)
                    : new Dictionary<string, object?>(StringComparer.Ordinal);

                items.Add(new VectorSearchResult(id, score, payload));
            }

            return items;
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException("Qdrant trả JSON không hợp lệ khi search points.", ex);
        }
    }

    private static Dictionary<string, object?> ReadPayload(JsonElement payload)
    {
        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (payload.ValueKind != JsonValueKind.Object)
            return result;

        foreach (var property in payload.EnumerateObject())
            result[property.Name] = ConvertJsonValue(property.Value);

        return result;
    }

    private static object? ConvertJsonValue(JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.String:
                return value.GetString();
            case JsonValueKind.True:
                return true;
            case JsonValueKind.False:
                return false;
            case JsonValueKind.Number:
                if (value.TryGetInt64(out var integer))
                    return integer;
                return value.GetDouble();
            case JsonValueKind.Null:
            case JsonValueKind.Undefined:
                return null;
            case JsonValueKind.Object:
            case JsonValueKind.Array:
                return value.Clone();
            default:
                return null;
        }
    }

    private static async Task<string> BuildErrorAsync(
        string service,
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        string body = string.Empty;
        try
        {
            body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // Không đọc được body lỗi thì vẫn phải giữ mã HTTP gốc trong thông báo.
            body = string.Empty;
        }

        var snippet = TruncateSingleLine(body, 300);
        var status = $"HTTP {(int)response.StatusCode} ({response.ReasonPhrase})";
        return snippet.Length == 0
            ? $"{service} trả lỗi {status}."
            : $"{service} trả lỗi {status}: {snippet}";
    }

    private static string TruncateSingleLine(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;

        var normalized = value.Replace('\r', ' ').Replace('\n', ' ').Trim();
        while (normalized.Contains("  ", StringComparison.Ordinal))
            normalized = normalized.Replace("  ", " ", StringComparison.Ordinal);

        return normalized.Length <= maxLength ? normalized : normalized[..maxLength] + "...";
    }
}

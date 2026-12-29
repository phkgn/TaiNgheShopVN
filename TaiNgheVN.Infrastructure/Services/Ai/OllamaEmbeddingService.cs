using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TaiNgheVN.Core.Interfaces.Ai;
using TaiNgheVN.Core.Models;

namespace TaiNgheVN.Infrastructure.Services.Ai;

/// <summary>
/// Gọi Ollama /api/embed để tạo vector embedding (mặc định bge-m3, 1024 chiều).
/// Không bao giờ cắt ngắn hay bịa vector khi response sai số chiều/số lượng.
/// </summary>
public sealed class OllamaEmbeddingService : IEmbeddingService
{
    private const string DefaultOllamaBaseUrl = "http://localhost:11434";
    private const int BatchChunkSize = 16;

    private readonly HttpClient _http;
    private readonly AiAssistantOptions _options;
    private readonly ILogger<OllamaEmbeddingService>? _logger;

    public OllamaEmbeddingService(
        HttpClient http,
        IOptions<AiAssistantOptions> options,
        ILogger<OllamaEmbeddingService>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(options);

        _http = http;
        _options = options.Value ?? new AiAssistantOptions();
        _logger = logger;
    }

    public string Model => _options.EffectiveEmbeddingModel;

    public int Dimensions => _options.EffectiveEmbeddingDimensions;

    public async Task<float[]> EmbedAsync(string text, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(text);

        var endpoint = BuildEndpoint("/api/embed");
        var body = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["model"] = Model,
            ["input"] = text,
            ["truncate"] = true
        });

        var timeout = _options.QueryEmbeddingTimeout;
        var responseBody = await PostJsonAsync(
            endpoint,
            body,
            timeout,
            "Ollama /api/embed",
            cancellationToken).ConfigureAwait(false);

        var embeddings = ParseEmbeddings(responseBody, expectedCount: 1);
        ValidateDimensions(embeddings[0], Dimensions);
        return embeddings[0];
    }

    public async Task<IReadOnlyList<float[]>> EmbedBatchAsync(IReadOnlyList<string> texts, CancellationToken cancellationToken = default)
    {
        if (texts is null || texts.Count == 0)
            return Array.Empty<float[]>();

        for (var i = 0; i < texts.Count; i++)
        {
            if (texts[i] is null)
                throw new ArgumentException($"Phần tử texts[{i}] bị null.", nameof(texts));
        }

        cancellationToken.ThrowIfCancellationRequested();

        var endpoint = BuildEndpoint("/api/embed");
        var timeout = _options.BatchEmbeddingTimeout;
        var expectedDimensions = Dimensions;
        var results = new List<float[]>(texts.Count);

        for (var offset = 0; offset < texts.Count; offset += BatchChunkSize)
        {
            var count = Math.Min(BatchChunkSize, texts.Count - offset);
            var chunk = new string[count];
            for (var i = 0; i < count; i++)
                chunk[i] = texts[offset + i];

            var body = JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["model"] = Model,
                ["input"] = chunk,
                ["truncate"] = true
            });

            var responseBody = await PostJsonAsync(
                endpoint,
                body,
                timeout,
                $"Ollama /api/embed batch [{offset}-{offset + count - 1}]",
                cancellationToken).ConfigureAwait(false);

            var embeddings = ParseEmbeddings(responseBody, expectedCount: count);
            foreach (var vector in embeddings)
            {
                ValidateDimensions(vector, expectedDimensions);
                results.Add(vector);
            }
        }

        return results;
    }

    private Uri BuildEndpoint(string path)
    {
        var baseUrl = string.IsNullOrWhiteSpace(_options.OllamaBaseUrl)
            ? DefaultOllamaBaseUrl
            : _options.OllamaBaseUrl.Trim();

        baseUrl = baseUrl.TrimEnd('/');
        if (!Uri.TryCreate(baseUrl + path, UriKind.Absolute, out var uri))
            throw new InvalidOperationException($"Địa chỉ Ollama không hợp lệ: '{baseUrl}'.");

        return uri;
    }

    private async Task<string> PostJsonAsync(
        Uri endpoint,
        string jsonBody,
        TimeSpan timeout,
        string operation,
        CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = new StringContent(jsonBody, Encoding.UTF8, "application/json")
            };
            using var response = await _http.SendAsync(request, timeoutCts.Token).ConfigureAwait(false);
            var responseBody = await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                var snippet = TruncateSingleLine(responseBody, 300);
                var message = snippet.Length == 0
                    ? $"{operation}: HTTP {(int)response.StatusCode} ({response.ReasonPhrase})."
                    : $"{operation}: HTTP {(int)response.StatusCode} ({response.ReasonPhrase}) - {snippet}";
                _logger?.LogWarning("{Operation} thất bại với HTTP {StatusCode}.", operation, (int)response.StatusCode);
                throw new HttpRequestException(message, null, response.StatusCode);
            }

            return responseBody;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            var timeoutSeconds = Math.Max(1, (int)Math.Ceiling(timeout.TotalSeconds));
            _logger?.LogWarning(ex, "{Operation} timeout sau {TimeoutSeconds}s.", operation, timeoutSeconds);
            throw new TimeoutException($"{operation}: không phản hồi trong {timeoutSeconds} giây.", ex);
        }
    }

    private static List<float[]> ParseEmbeddings(string responseBody, int expectedCount)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(responseBody);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException("Ollama trả JSON không hợp lệ cho /api/embed.", ex);
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("embeddings", out var embeddingsElement) ||
                embeddingsElement.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidOperationException("Ollama /api/embed response thiếu mảng 'embeddings'.");
            }

            var actualCount = embeddingsElement.GetArrayLength();
            if (actualCount != expectedCount)
            {
                throw new InvalidOperationException(
                    $"Ollama /api/embed trả về {actualCount} embedding, nhưng yêu cầu {expectedCount}.");
            }

            var result = new List<float[]>(actualCount);
            foreach (var item in embeddingsElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Array)
                    throw new InvalidOperationException("Ollama /api/embed trả embedding không phải mảng số.");

                var vector = new float[item.GetArrayLength()];
                var index = 0;
                foreach (var number in item.EnumerateArray())
                {
                    if (number.ValueKind != JsonValueKind.Number ||
                        !number.TryGetSingle(out var value) ||
                        !float.IsFinite(value))
                    {
                        throw new InvalidOperationException("Ollama /api/embed trả giá trị vector không phải số hữu hạn hợp lệ.");
                    }

                    vector[index++] = value;
                }

                result.Add(vector);
            }

            return result;
        }
    }

    private static void ValidateDimensions(float[] vector, int expectedDimensions)
    {
        if (vector.Length != expectedDimensions)
        {
            throw new InvalidOperationException(
                $"Vector embedding từ Ollama có {vector.Length} chiều, nhưng cấu hình yêu cầu {expectedDimensions} chiều (AiAssistant:EmbeddingDimensions).");
        }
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

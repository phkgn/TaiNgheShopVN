using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TaiNgheVN.Core.Interfaces.Ai;
using TaiNgheVN.Core.Models;

namespace TaiNgheVN.Infrastructure.Services.Ai;

/// <summary>
/// Client DeepSeek (OpenAI-compatible /chat/completions) có tool-calling.
/// Không ném exception cho lỗi API/mạng — luôn trả LlmChatResponse với Success=false mô tả lỗi;
/// chỉ ném OperationCanceledException khi chính token của caller bị hủy.
/// </summary>
public sealed class DeepSeekClient : ILlmClient
{
    private const string DefaultBaseUrl = "https://api.deepseek.com";
    private const string EmptyObjectSchemaJson = "{\"type\":\"object\",\"properties\":{}}";
    private const int MaxBodySnippetLength = 300;

    private readonly HttpClient _http;
    private readonly AiAssistantOptions _options;
    private readonly ILogger<DeepSeekClient>? _logger;

    public DeepSeekClient(
        HttpClient http,
        IOptions<AiAssistantOptions> options,
        ILogger<DeepSeekClient>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(options);

        _http = http;
        _options = options.Value ?? new AiAssistantOptions();
        _logger = logger;
    }

    public async Task<LlmChatResponse> ChatAsync(LlmChatRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        var apiKey = string.IsNullOrWhiteSpace(_options.DeepSeekApiKey) ? string.Empty : _options.DeepSeekApiKey.Trim();
        if (apiKey.Length == 0)
        {
            _logger?.LogWarning("DeepSeekApiKey chưa được cấu hình — không gọi DeepSeek API.");
            return Failure(
                "DeepSeek API key chưa được cấu hình. Đặt AiAssistant:DeepSeekApiKey " +
                "(hoặc biến môi trường AiAssistant__DeepSeekApiKey / user-secrets) rồi thử lại.");
        }

        var configuredBaseUrl = string.IsNullOrWhiteSpace(_options.DeepSeekBaseUrl)
            ? DefaultBaseUrl
            : _options.DeepSeekBaseUrl.Trim();
        configuredBaseUrl = configuredBaseUrl.TrimEnd('/');
        if (!Uri.TryCreate(configuredBaseUrl + "/chat/completions", UriKind.Absolute, out var endpoint))
        {
            _logger?.LogWarning("DeepSeekBaseUrl không hợp lệ: '{BaseUrl}'.", configuredBaseUrl);
            return Failure($"DeepSeekBaseUrl không hợp lệ: '{configuredBaseUrl}'.");
        }

        var timeoutSeconds = _options.LlmTimeoutSeconds > 0 ? _options.LlmTimeoutSeconds : 60;
        var timeout = TimeSpan.FromSeconds(timeoutSeconds);

        string requestJson;
        try
        {
            requestJson = BuildRequestJson(request);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger?.LogWarning(ex, "Không thể tạo JSON request gửi DeepSeek API.");
            return Failure("Không thể tạo request gửi DeepSeek API: " + ex.Message);
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);

        try
        {
            using var httpRequest = new HttpRequestMessage(HttpMethod.Post, endpoint);
            httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            httpRequest.Content = new StringContent(requestJson, Encoding.UTF8, "application/json");

            using var response = await _http.SendAsync(httpRequest, timeoutCts.Token).ConfigureAwait(false);
            var responseBody = await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                var failure = MapErrorResponse(response, responseBody);
                _logger?.LogWarning(
                    "DeepSeek API trả lỗi HTTP {StatusCode} (rateLimited={RateLimited}, quotaExceeded={QuotaExceeded}).",
                    (int)response.StatusCode,
                    failure.IsRateLimited,
                    failure.IsQuotaExceeded);
                return failure;
            }

            var parsed = ParseSuccessResponse(responseBody);
            if (!parsed.Success)
                _logger?.LogWarning("DeepSeek API trả HTTP 2xx nhưng không phân tích được: {Error}", parsed.Error);

            return parsed;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            _logger?.LogWarning(ex, "DeepSeek API timeout sau {TimeoutSeconds}s.", timeoutSeconds);
            return Failure($"DeepSeek API không phản hồi trong {timeoutSeconds} giây (timeout).", isTimeout: true);
        }
        catch (HttpRequestException ex)
        {
            _logger?.LogWarning(ex, "Lỗi mạng khi gọi DeepSeek API.");
            if (IsTimeoutException(ex))
                return Failure($"DeepSeek API không phản hồi trong {timeoutSeconds} giây (timeout).", isTimeout: true);

            return Failure("Không thể kết nối đến DeepSeek API. Vui lòng kiểm tra kết nối mạng và cấu hình AiAssistant:DeepSeekBaseUrl.");
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Lỗi không mong đợi khi gọi DeepSeek API.");
            return Failure("Lỗi không mong đợi khi gọi DeepSeek API: " + ex.Message);
        }
    }

    public async Task<LlmChatResponse> ChatStreamAsync(
        LlmChatRequest request,
        Func<string, Task>? onContentDelta,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        var apiKey = string.IsNullOrWhiteSpace(_options.DeepSeekApiKey) ? string.Empty : _options.DeepSeekApiKey.Trim();
        if (apiKey.Length == 0)
        {
            _logger?.LogWarning("DeepSeekApiKey chưa được cấu hình — không gọi DeepSeek API (stream).");
            return Failure(
                "DeepSeek API key chưa được cấu hình. Đặt AiAssistant:DeepSeekApiKey " +
                "(hoặc biến môi trường AiAssistant__DeepSeekApiKey / user-secrets) rồi thử lại.");
        }

        var configuredBaseUrl = string.IsNullOrWhiteSpace(_options.DeepSeekBaseUrl)
            ? DefaultBaseUrl
            : _options.DeepSeekBaseUrl.Trim();
        configuredBaseUrl = configuredBaseUrl.TrimEnd('/');
        if (!Uri.TryCreate(configuredBaseUrl + "/chat/completions", UriKind.Absolute, out var endpoint))
        {
            _logger?.LogWarning("DeepSeekBaseUrl không hợp lệ: '{BaseUrl}'.", configuredBaseUrl);
            return Failure($"DeepSeekBaseUrl không hợp lệ: '{configuredBaseUrl}'.");
        }

        var timeoutSeconds = _options.LlmTimeoutSeconds > 0 ? _options.LlmTimeoutSeconds : 60;
        var timeout = TimeSpan.FromSeconds(timeoutSeconds);

        string requestJson;
        try
        {
            requestJson = BuildRequestJson(request, stream: true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger?.LogWarning(ex, "Không thể tạo JSON request gửi DeepSeek API (stream).");
            return Failure("Không thể tạo request gửi DeepSeek API: " + ex.Message);
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);

        try
        {
            using var httpRequest = new HttpRequestMessage(HttpMethod.Post, endpoint);
            httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            httpRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
            httpRequest.Content = new StringContent(requestJson, Encoding.UTF8, "application/json");

            using var response = await _http.SendAsync(
                httpRequest,
                HttpCompletionOption.ResponseHeadersRead,
                timeoutCts.Token).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                var errorBody = await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
                var failure = MapErrorResponse(response, errorBody);
                _logger?.LogWarning(
                    "DeepSeek API (stream) trả lỗi HTTP {StatusCode} (rateLimited={RateLimited}, quotaExceeded={QuotaExceeded}).",
                    (int)response.StatusCode,
                    failure.IsRateLimited,
                    failure.IsQuotaExceeded);
                return failure;
            }

            await using var bodyStream = await response.Content.ReadAsStreamAsync(timeoutCts.Token).ConfigureAwait(false);
            using var reader = new StreamReader(bodyStream, Encoding.UTF8);

            var contentBuilder = new StringBuilder();
            var toolCallAccumulators = new SortedDictionary<int, (string Id, string Name, StringBuilder Args)>();
            string? finishReason = null;

            while (!reader.EndOfStream)
            {
                timeoutCts.Token.ThrowIfCancellationRequested();
                var line = await reader.ReadLineAsync(timeoutCts.Token).ConfigureAwait(false);
                if (line is null)
                    break;
                if (!line.StartsWith("data:", StringComparison.Ordinal))
                    continue;

                var data = line["data:".Length..].Trim();
                if (data.Length == 0)
                    continue;
                if (string.Equals(data, "[DONE]", StringComparison.Ordinal))
                    break;

                try
                {
                    using var doc = JsonDocument.Parse(data);
                    var root = doc.RootElement;
                    if (!root.TryGetProperty("choices", out var choices)
                        || choices.ValueKind != JsonValueKind.Array
                        || choices.GetArrayLength() == 0)
                    {
                        continue;
                    }

                    var choice = choices[0];
                    if (choice.TryGetProperty("finish_reason", out var finishEl)
                        && finishEl.ValueKind == JsonValueKind.String)
                    {
                        finishReason = finishEl.GetString();
                    }

                    if (!choice.TryGetProperty("delta", out var delta) || delta.ValueKind != JsonValueKind.Object)
                        continue;

                    if (delta.TryGetProperty("content", out var contentEl)
                        && contentEl.ValueKind == JsonValueKind.String)
                    {
                        var token = contentEl.GetString();
                        if (!string.IsNullOrEmpty(token))
                        {
                            contentBuilder.Append(token);
                            if (onContentDelta is not null)
                                await onContentDelta(token).ConfigureAwait(false);
                        }
                    }

                    if (delta.TryGetProperty("tool_calls", out var tcArray)
                        && tcArray.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var tc in tcArray.EnumerateArray())
                        {
                            var idx = tc.TryGetProperty("index", out var idxEl) && idxEl.TryGetInt32(out var parsedIdx)
                                ? parsedIdx
                                : toolCallAccumulators.Count;

                            if (!toolCallAccumulators.TryGetValue(idx, out var acc))
                                acc = (string.Empty, string.Empty, new StringBuilder());

                            if (tc.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String)
                            {
                                var idPart = idEl.GetString();
                                if (!string.IsNullOrEmpty(idPart))
                                    acc.Id += idPart;
                            }

                            if (tc.TryGetProperty("function", out var fnEl) && fnEl.ValueKind == JsonValueKind.Object)
                            {
                                if (fnEl.TryGetProperty("name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String)
                                {
                                    var namePart = nameEl.GetString();
                                    if (!string.IsNullOrEmpty(namePart))
                                        acc.Name += namePart;
                                }
                                if (fnEl.TryGetProperty("arguments", out var argsEl) && argsEl.ValueKind == JsonValueKind.String)
                                {
                                    var argsPart = argsEl.GetString();
                                    if (!string.IsNullOrEmpty(argsPart))
                                        acc.Args.Append(argsPart);
                                }
                            }

                            toolCallAccumulators[idx] = acc;
                        }
                    }
                }
                catch (JsonException)
                {
                    // Skip malformed SSE frame gracefully
                }
            }

            var toolCalls = toolCallAccumulators.Count > 0
                ? toolCallAccumulators.Values
                    .Select((acc, i) => new LlmToolCall(
                        string.IsNullOrWhiteSpace(acc.Id) ? $"call_{i}" : acc.Id,
                        acc.Name,
                        acc.Args.Length > 0 ? acc.Args.ToString() : "{}"))
                    .ToArray()
                : Array.Empty<LlmToolCall>();

            return new LlmChatResponse
            {
                Success = true,
                Content = contentBuilder.Length > 0 ? contentBuilder.ToString() : null,
                ToolCalls = toolCalls,
                FinishReason = finishReason
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            _logger?.LogWarning(ex, "DeepSeek API (stream) timeout sau {TimeoutSeconds}s.", timeoutSeconds);
            return Failure($"DeepSeek API không phản hồi trong {timeoutSeconds} giây (timeout).", isTimeout: true);
        }
        catch (HttpRequestException ex)
        {
            _logger?.LogWarning(ex, "Lỗi mạng khi gọi DeepSeek API (stream).");
            if (IsTimeoutException(ex))
                return Failure($"DeepSeek API không phản hồi trong {timeoutSeconds} giây (timeout).", isTimeout: true);
            return Failure("Không thể kết nối đến DeepSeek API. Vui lòng kiểm tra kết nối mạng và cấu hình AiAssistant:DeepSeekBaseUrl.");
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Lỗi không mong đợi khi gọi DeepSeek API (stream).");
            return Failure("Lỗi không mong đợi khi gọi DeepSeek API: " + ex.Message);
        }
    }

    private string BuildRequestJson(LlmChatRequest request, bool stream = false)
    {
        var sourceMessages = request.Messages ?? Array.Empty<LlmMessage>();
        var messages = new object[sourceMessages.Count];
        for (var i = 0; i < sourceMessages.Count; i++)
        {
            var message = sourceMessages[i] ?? throw new ArgumentException($"Message tại vị trí {i} bị null.");
            messages[i] = SerializeMessage(message);
        }

        var payload = new Dictionary<string, object?>
        {
            ["model"] = string.IsNullOrWhiteSpace(request.Model) ? _options.EffectiveDeepSeekModel : request.Model.Trim(),
            ["messages"] = messages,
            ["stream"] = stream
        };

        if (request.Tools is { Count: > 0 })
            payload["tools"] = SerializeTools(request.Tools);

        if (!string.IsNullOrWhiteSpace(request.ToolChoice))
            payload["tool_choice"] = request.ToolChoice.Trim();

        if (request.Temperature is double temperature && double.IsFinite(temperature))
            payload["temperature"] = temperature;

        if (request.MaxTokens is int maxTokens && maxTokens > 0)
            payload["max_tokens"] = maxTokens;

        return JsonSerializer.Serialize(payload);
    }

    private static Dictionary<string, object?> SerializeMessage(LlmMessage message)
    {
        var role = string.IsNullOrWhiteSpace(message.Role) ? "user" : message.Role.Trim();

        if (role == "assistant")
        {
            var toolCalls = message.ToolCalls;
            var hasToolCalls = toolCalls is { Count: > 0 };
            var result = new Dictionary<string, object?>
            {
                ["role"] = role,
                ["content"] = message.Content ?? (hasToolCalls ? null : string.Empty)
            };

            if (hasToolCalls)
            {
                var calls = toolCalls!;
                var serializedCalls = new object[calls.Count];
                for (var i = 0; i < calls.Count; i++)
                {
                    var call = calls[i] ?? throw new ArgumentException($"ToolCall tại vị trí {i} bị null.");
                    serializedCalls[i] = new Dictionary<string, object?>
                    {
                        ["id"] = call.Id ?? string.Empty,
                        ["type"] = "function",
                        ["function"] = new Dictionary<string, object?>
                        {
                            ["name"] = call.Name ?? string.Empty,
                            ["arguments"] = call.ArgumentsJson ?? "{}"
                        }
                    };
                }

                result["tool_calls"] = serializedCalls;
            }

            return result;
        }

        if (role == "tool")
        {
            return new Dictionary<string, object?>
            {
                ["role"] = role,
                ["content"] = message.Content ?? string.Empty,
                ["tool_call_id"] = message.ToolCallId ?? string.Empty
            };
        }

        return new Dictionary<string, object?>
        {
            ["role"] = role,
            ["content"] = message.Content ?? string.Empty
        };
    }

    private static object[] SerializeTools(IReadOnlyList<LlmToolDefinition> tools)
    {
        var result = new object[tools.Count];
        for (var i = 0; i < tools.Count; i++)
        {
            var tool = tools[i] ?? throw new ArgumentException($"Tool tại vị trí {i} bị null.");
            if (string.IsNullOrWhiteSpace(tool.Name))
                throw new ArgumentException($"Tool tại vị trí {i} thiếu tên.");

            result[i] = new Dictionary<string, object?>
            {
                ["type"] = "function",
                ["function"] = new Dictionary<string, object?>
                {
                    ["name"] = tool.Name.Trim(),
                    ["description"] = tool.Description ?? string.Empty,
                    ["parameters"] = ParseParametersSchema(tool.ParametersJsonSchema)
                }
            };
        }

        return result;
    }

    private static JsonElement ParseParametersSchema(string? schema)
    {
        var raw = string.IsNullOrWhiteSpace(schema) ? EmptyObjectSchemaJson : schema;
        try
        {
            using var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
                return doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            // Schema không hợp lệ -> fallback về JSON schema object rỗng theo hợp đồng của tool definition.
        }

        using var fallbackDoc = JsonDocument.Parse(EmptyObjectSchemaJson);
        return fallbackDoc.RootElement.Clone();
    }

    private static LlmChatResponse MapErrorResponse(HttpResponseMessage response, string? body)
    {
        var status = (int)response.StatusCode;
        var bodyText = body ?? string.Empty;

        if (status is 401 or 403)
        {
            return Failure(
                $"DeepSeek API key không hợp lệ hoặc không có quyền truy cập (HTTP {status}). " +
                "Vui lòng kiểm tra cấu hình AiAssistant:DeepSeekApiKey.");
        }

        if (status == 402 || MentionsQuotaOrBalance(bodyText))
        {
            return Failure(
                $"DeepSeek API báo hết số dư hoặc vượt hạn mức sử dụng (HTTP {status}). " +
                "Vui lòng kiểm tra số dư/hạn mức tài khoản DeepSeek.",
                isRateLimited: status == 429,
                isQuotaExceeded: true);
        }

        if (status == 429)
        {
            return Failure(
                "DeepSeek API đang giới hạn tần suất gọi (HTTP 429). Vui lòng thử lại sau ít phút.",
                isRateLimited: true);
        }

        var snippet = TruncateSingleLine(bodyText, MaxBodySnippetLength);
        var error = snippet.Length == 0
            ? $"DeepSeek API trả lỗi HTTP {status}."
            : $"DeepSeek API trả lỗi HTTP {status}: {snippet}";
        return Failure(error);
    }

    private static LlmChatResponse ParseSuccessResponse(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
            return Failure("DeepSeek API trả phản hồi rỗng.");

        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return Failure("DeepSeek API trả JSON không hợp lệ (root không phải object).");

            if (root.TryGetProperty("error", out var errorElement) &&
                errorElement.ValueKind is not JsonValueKind.Null and not JsonValueKind.Undefined)
            {
                string combined;
                if (errorElement.ValueKind == JsonValueKind.String)
                    combined = errorElement.GetString() ?? string.Empty;
                else if (errorElement.ValueKind == JsonValueKind.Object &&
                         errorElement.TryGetProperty("message", out var messageElement) &&
                         messageElement.ValueKind == JsonValueKind.String)
                    combined = messageElement.GetString() ?? string.Empty;
                else
                    combined = errorElement.GetRawText();

                if (MentionsQuotaOrBalance(combined) || MentionsQuotaOrBalance(body))
                {
                    return Failure(
                        "DeepSeek API báo hết số dư hoặc vượt hạn mức sử dụng: " +
                        TruncateSingleLine(combined, 200),
                        isQuotaExceeded: true);
                }

                return Failure("DeepSeek API trả lỗi: " + TruncateSingleLine(combined, MaxBodySnippetLength));
            }

            if (!root.TryGetProperty("choices", out var choices) ||
                choices.ValueKind != JsonValueKind.Array ||
                choices.GetArrayLength() == 0)
            {
                return Failure("DeepSeek API trả phản hồi thiếu 'choices'.");
            }

            var firstChoice = choices.EnumerateArray().First();
            if (firstChoice.ValueKind != JsonValueKind.Object)
                return Failure("DeepSeek API trả 'choices[0]' không hợp lệ.");

            string? finishReason = null;
            if (firstChoice.TryGetProperty("finish_reason", out var finishReasonElement) &&
                finishReasonElement.ValueKind == JsonValueKind.String)
            {
                finishReason = finishReasonElement.GetString();
            }

            string? content = null;
            List<LlmToolCall>? toolCalls = null;

            if (firstChoice.TryGetProperty("message", out var messageNode) &&
                messageNode.ValueKind == JsonValueKind.Object)
            {
                if (messageNode.TryGetProperty("content", out var contentElement) &&
                    contentElement.ValueKind == JsonValueKind.String)
                {
                    content = contentElement.GetString();
                }

                if (messageNode.TryGetProperty("tool_calls", out var toolCallsElement) &&
                    toolCallsElement.ValueKind == JsonValueKind.Array)
                {
                    toolCalls = new List<LlmToolCall>();
                    foreach (var callElement in toolCallsElement.EnumerateArray())
                    {
                        if (callElement.ValueKind != JsonValueKind.Object)
                            continue;

                        if (!callElement.TryGetProperty("function", out var functionElement) ||
                            functionElement.ValueKind != JsonValueKind.Object)
                        {
                            continue;
                        }

                        var name = functionElement.TryGetProperty("name", out var nameElement) &&
                                   nameElement.ValueKind == JsonValueKind.String
                            ? nameElement.GetString()
                            : null;
                        if (string.IsNullOrWhiteSpace(name))
                            continue;

                        var id = callElement.TryGetProperty("id", out var idElement) &&
                                 idElement.ValueKind == JsonValueKind.String
                            ? idElement.GetString() ?? string.Empty
                            : string.Empty;

                        var arguments = "{}";
                        if (functionElement.TryGetProperty("arguments", out var argumentsElement))
                        {
                            if (argumentsElement.ValueKind == JsonValueKind.String)
                                arguments = argumentsElement.GetString() ?? "{}";
                            else if (argumentsElement.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                                arguments = argumentsElement.GetRawText();
                        }

                        if (string.IsNullOrWhiteSpace(arguments))
                            arguments = "{}";

                        toolCalls.Add(new LlmToolCall(id, name, arguments));
                    }
                }
            }

            var promptTokens = 0;
            var completionTokens = 0;
            if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
            {
                if (usage.TryGetProperty("prompt_tokens", out var promptElement) &&
                    promptElement.ValueKind == JsonValueKind.Number &&
                    promptElement.TryGetInt32(out var promptValue))
                {
                    promptTokens = promptValue;
                }

                if (usage.TryGetProperty("completion_tokens", out var completionElement) &&
                    completionElement.ValueKind == JsonValueKind.Number &&
                    completionElement.TryGetInt32(out var completionValue))
                {
                    completionTokens = completionValue;
                }
            }

            return new LlmChatResponse
            {
                Success = true,
                Content = content,
                ToolCalls = toolCalls ?? new List<LlmToolCall>(),
                FinishReason = finishReason,
                PromptTokens = promptTokens,
                CompletionTokens = completionTokens
            };
        }
        catch (JsonException ex)
        {
            return Failure("DeepSeek API trả JSON không hợp lệ: " + ex.Message);
        }
    }

    private static LlmChatResponse Failure(
        string error,
        bool isRateLimited = false,
        bool isTimeout = false,
        bool isQuotaExceeded = false)
    {
        return new LlmChatResponse
        {
            Success = false,
            Error = error,
            IsRateLimited = isRateLimited,
            IsTimeout = isTimeout,
            IsQuotaExceeded = isQuotaExceeded
        };
    }

    private static bool MentionsQuotaOrBalance(string text)
    {
        if (string.IsNullOrEmpty(text))
            return false;

        return ContainsIgnoreCase(text, "insufficient_quota")
            || ContainsIgnoreCase(text, "insufficient balance")
            || ContainsIgnoreCase(text, "insufficient_balance")
            || ContainsIgnoreCase(text, "quota")
            || ContainsIgnoreCase(text, "số dư không đủ")
            || ContainsIgnoreCase(text, "hết số dư")
            || ContainsIgnoreCase(text, "vượt hạn mức")
            || ContainsIgnoreCase(text, "hạn mức");
    }

    private static bool ContainsIgnoreCase(string haystack, string needle) =>
        haystack.Contains(needle, StringComparison.OrdinalIgnoreCase);

    private static bool IsTimeoutException(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is TimeoutException)
                return true;
        }

        return false;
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

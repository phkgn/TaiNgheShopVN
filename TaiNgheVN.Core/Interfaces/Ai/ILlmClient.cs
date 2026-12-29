namespace TaiNgheVN.Core.Interfaces.Ai;

public sealed class LlmMessage
{
    public string Role { get; init; } = "user";
    public string? Content { get; init; }
    public string? ToolCallId { get; init; }
    public string? Name { get; init; }
    public IReadOnlyList<LlmToolCall>? ToolCalls { get; init; }
}

public sealed record LlmToolCall(string Id, string Name, string ArgumentsJson);

public sealed class LlmToolDefinition
{
    public string Name { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public string ParametersJsonSchema { get; init; } = "{\"type\":\"object\",\"properties\":{}}";
}

public sealed class LlmChatRequest
{
    public IReadOnlyList<LlmMessage> Messages { get; init; } = Array.Empty<LlmMessage>();
    public IReadOnlyList<LlmToolDefinition>? Tools { get; init; }
    public string? Model { get; init; }
    public double? Temperature { get; init; }
    public int? MaxTokens { get; init; }
    public string? ToolChoice { get; init; }
}

public sealed class LlmChatResponse
{
    public bool Success { get; init; }
    public string? Content { get; init; }
    public IReadOnlyList<LlmToolCall> ToolCalls { get; init; } = Array.Empty<LlmToolCall>();
    public string? FinishReason { get; init; }
    public int PromptTokens { get; init; }
    public int CompletionTokens { get; init; }
    public string? Error { get; init; }
    public bool IsRateLimited { get; init; }
    public bool IsTimeout { get; init; }
    public bool IsQuotaExceeded { get; init; }
}

public interface ILlmClient
{
    Task<LlmChatResponse> ChatAsync(LlmChatRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// Streams content tokens as they arrive from the LLM provider when supported.
    /// Default implementation falls back to <see cref="ChatAsync"/> so test fakes remain compatible.
    /// </summary>
    async Task<LlmChatResponse> ChatStreamAsync(
        LlmChatRequest request,
        Func<string, Task>? onContentDelta,
        CancellationToken cancellationToken = default)
    {
        var response = await ChatAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.Success
            && (response.ToolCalls is null || response.ToolCalls.Count == 0)
            && !string.IsNullOrEmpty(response.Content)
            && onContentDelta is not null)
        {
            await onContentDelta(response.Content).ConfigureAwait(false);
        }
        return response;
    }
}

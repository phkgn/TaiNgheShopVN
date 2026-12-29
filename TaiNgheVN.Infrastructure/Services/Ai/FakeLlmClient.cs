using TaiNgheVN.Core.Interfaces.Ai;

namespace TaiNgheVN.Infrastructure.Services.Ai;

/// <summary>
/// LLM offline cố định cho môi trường dev/test (không gọi mạng), dùng khi AiAssistant:UseFakeLlm=true.
/// </summary>
public sealed class FakeLlmClient : ILlmClient
{
    private const string OfflineGreeting = "Xin chào! Tôi là trợ lý AI của TaiNgheVN (chế độ offline).";

    public Task<LlmChatResponse> ChatAsync(LlmChatRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        var response = new LlmChatResponse
        {
            Success = true,
            Content = OfflineGreeting,
            ToolCalls = Array.Empty<LlmToolCall>(),
            FinishReason = "stop"
        };

        return Task.FromResult(response);
    }
}

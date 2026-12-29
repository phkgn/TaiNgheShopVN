using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using TaiNgheVN.Core;

namespace TaiNgheVN.Web.Services.Ai;

public sealed record AiCitation(string Title, string Url, string? Source = null);

public sealed record AiProductCard(
    int ProductId,
    string Name,
    string? Brand,
    string? ImageUrl,
    long PriceFrom,
    long PriceTo,
    bool InStock,
    string Url);

public sealed record AiToolResult(
    string ToolName,
    bool Success,
    object? Payload,
    IReadOnlyList<AiCitation> Citations,
    IReadOnlyList<AiProductCard> ProductCards,
    string? Error = null)
{
    public object? Data => Payload;

    public static AiToolResult Ok(
        string toolName,
        object payload,
        IEnumerable<AiCitation>? citations = null,
        IEnumerable<AiProductCard>? productCards = null)
    {
        var citationList = citations is null
            ? Array.Empty<AiCitation>()
            : citations.Where(c => c is not null).ToArray();
        var cardList = productCards is null
            ? Array.Empty<AiProductCard>()
            : productCards.Where(c => c is not null).ToArray();

        return new AiToolResult(toolName, true, payload, citationList, cardList);
    }

    public static AiToolResult Fail(string toolName, string error)
        => new(
            toolName ?? string.Empty,
            false,
            null,
            Array.Empty<AiCitation>(),
            Array.Empty<AiProductCard>(),
            string.IsNullOrWhiteSpace(error) ? "tool_failed" : error);
}

public static class AiToolJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static string Serialize(object? value) => JsonSerializer.Serialize(value, Options);
}

/// <summary>
/// Bọc văn bản tự do (review, lý do đổi trả...) trong thẻ &lt;untrusted_data&gt; để hỗ trợ
/// giảm rủi ro prompt injection. Chỉ bọc dữ liệu thô, không HTML-encode toàn bộ nội dung,
/// nhưng chặn mọi chuỗi đóng thẻ để không phá vỡ ranh giới dữ liệu.
/// </summary>
public static class AiUntrusted
{
    private static readonly Regex ClosingTagRegex = new(
        "</untrusted_data>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static string Wrap(string? value, int maxLength = 1000)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;

        var trimmed = value.Trim();
        var limit = maxLength > 0 ? maxLength : 0;
        if (limit == 0)
            return string.Empty;

        var truncated = TextLimit.Truncate(trimmed, limit);
        var safe = ClosingTagRegex.Replace(truncated, "&lt;/untrusted_data&gt;");
        return string.Concat("<untrusted_data>", safe, "</untrusted_data>");
    }
}

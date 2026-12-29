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
/// Khử thông tin định danh cá nhân (PII) trong văn bản tự do (tin nhắn người dùng, đánh giá,
/// lý do đổi trả...) trước khi gửi sang LLM bên ngoài. Fail-closed khi regex vượt timeout.
/// Không bao giờ áp dụng lên chuỗi JSON đã serialize để tránh làm hỏng số tiền VND 9-11 chữ số.
/// </summary>
public static class AiPiiRedactor
{
    public const string RedactedPlaceholder = "[redacted]";

    private static readonly Regex EmailRegex = new(
        @"[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(200));

    private static readonly Regex CardNumberRegex = new(
        @"(?<!\d)(?:\d[\s.\-]?){12,19}(?!\d)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(200));

    private static readonly Regex VietnamPhoneRegex = new(
        @"(?<!\d)(?:\+?84|0)(?:[\s.\-]?\d){8,10}(?!\d)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(200));

    private static readonly Regex LongDigitSequenceRegex = new(
        @"(?<!\d)\d{9,11}(?!\d)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(200));

    public static string Redact(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;

        var result = value;
        try
        {
            result = EmailRegex.Replace(result, RedactedPlaceholder);
            result = CardNumberRegex.Replace(result, RedactedPlaceholder);
            result = VietnamPhoneRegex.Replace(result, RedactedPlaceholder);
            result = LongDigitSequenceRegex.Replace(result, RedactedPlaceholder);
            return result;
        }
        catch (RegexMatchTimeoutException)
        {
            // Fail-closed: nếu regex vượt timeout, ẩn toàn bộ đoạn văn bản thay vì để lọt PII.
            return RedactedPlaceholder;
        }
    }
}

/// <summary>
/// Bọc văn bản tự do (review, lý do đổi trả, mô tả...) trong thẻ &lt;untrusted_data&gt; để hỗ trợ
/// giảm rủi ro prompt injection, đồng thời khử PII trong dữ liệu tự do trước khi gửi LLM.
/// </summary>
public static class AiUntrusted
{
    private static readonly Regex ClosingTagRegex = new(
        @"</\s*untrusted_data\s*>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        TimeSpan.FromMilliseconds(200));

    public static string Wrap(string? value, int maxLength = 1000)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;

        var trimmed = value.Trim();
        var limit = maxLength > 0 ? maxLength : 0;
        if (limit == 0)
            return string.Empty;

        var truncated = TextLimit.Truncate(trimmed, limit);
        var redacted = AiPiiRedactor.Redact(truncated);
        var safe = ClosingTagRegex.Replace(redacted, "&lt;/untrusted_data&gt;");
        return string.Concat("<untrusted_data>", safe, "</untrusted_data>");
    }
}

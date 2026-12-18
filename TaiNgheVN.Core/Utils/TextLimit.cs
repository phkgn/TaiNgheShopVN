namespace TaiNgheVN.Core;

/// <summary>
/// Truncation helper for server-derived display/audit snapshots that must respect
/// entity column max-length contracts (SQLite does not enforce EF HasMaxLength).
/// User-supplied input fields are validated/rejected instead of silently truncated.
/// </summary>
public static class TextLimit
{
    public static string Truncate(string? value, int maxLength)
    {
        if (maxLength < 0)
            throw new ArgumentOutOfRangeException(nameof(maxLength));

        var text = value ?? string.Empty;
        if (text.Length <= maxLength) return text;
        if (maxLength == 0) return string.Empty;

        // Không cắt đôi cặp surrogate UTF-16.
        var cut = maxLength;
        if (char.IsHighSurrogate(text[cut - 1])) cut--;
        return text[..cut];
    }
}

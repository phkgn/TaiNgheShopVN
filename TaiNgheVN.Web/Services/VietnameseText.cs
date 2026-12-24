using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace TaiNgheVN.Web.Services;

/// <summary>Chuẩn hóa tiếng Việt: bỏ dấu + lower cho tìm kiếm gợi ý ngoại tuyến.</summary>
public static class VietnameseText
{
    public static string Normalize(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "";
        s = s.ToLowerInvariant().Replace('đ', 'd').Replace('Đ', 'd');
        var normalized = s.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder();
        foreach (var c in normalized)
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
                sb.Append(c);
        return Regex.Replace(sb.ToString().Normalize(NormalizationForm.FormC), @"[^a-z0-9\s]", " ");
    }

    /// <summary>Chuẩn hóa + gộp mọi khoảng trắng (space/tab/newline/NBSP) thành một space để key/tokens/price range nhất quán.</summary>
    public static string CanonicalKey(string? s)
        => Regex.Replace(Normalize(s), @"\s+", " ").Trim();

    private static string[] CanonicalTokenArray(string? s)
        => CanonicalKey(s).Split(' ', StringSplitOptions.RemoveEmptyEntries);

    public static List<string> Tokens(string? s)
        => CanonicalTokenArray(s).Distinct().ToList();

    /// <summary>
    /// Đếm tần suất từng token đã chuẩn hóa (giữ lặp để tính TF), dùng cho field-weighted TF-IDF.
    /// Dùng cùng canonical tokenization với query/cache key (gộp tab/newline/NBSP/multi-space).
    /// </summary>
    public static Dictionary<string, int> TokenCounts(string? s)
    {
        var counts = new Dictionary<string, int>();
        foreach (var token in CanonicalTokenArray(s))
            counts[token] = counts.GetValueOrDefault(token) + 1;
        return counts;
    }

    /// <summary>Parse khoảng giá từ câu TV: "duoi 2tr", "2-5 trieu", "tren 10tr". Trả về (min,max) VND.</summary>
    public static (long? min, long? max) ParsePriceRange(string q)
    {
        q = Normalize(q);
        long Unit(string num, string unit)
        {
            if (!double.TryParse(num.Replace(',', '.'), NumberStyles.Any, CultureInfo.InvariantCulture, out var n)) return 0;
            if (unit.Contains("tr")) return (long)(n * 1_000_000);
            if (unit.Contains("k")) return (long)(n * 1_000);
            return (long)n;
        }
        var m = Regex.Match(q, @"duoi\s+([\d\.]+)\s*(tr|trieu|k|nghin|d)?");
        if (m.Success) return (null, Unit(m.Groups[1].Value, m.Groups[2].Value is "" ? "tr" : m.Groups[2].Value));
        m = Regex.Match(q, @"(tren|tu)\s+([\d\.]+)\s*(tr|trieu|k|nghin)?");
        if (m.Success && q.Contains("tren")) return (Unit(m.Groups[2].Value, m.Groups[3].Value is "" ? "tr" : m.Groups[3].Value), null);
        m = Regex.Match(q, @"([\d\.]+)\s*-\s*([\d\.]+)\s*(tr|trieu|k)?");
        if (m.Success)
        {
            var u = m.Groups[3].Value is "" ? "tr" : m.Groups[3].Value;
            return (Unit(m.Groups[1].Value, u), Unit(m.Groups[2].Value, u));
        }
        return (null, null);
    }

    public static readonly Dictionary<string, string[]> Synonyms = new()
    {
        ["chong on"] = ["anc", "chong on", "noise cancelling"],
        ["anc"] = ["chong on", "anc"],
        ["tws"] = ["in ear", "true wireless", "earbuds"],
        ["in ear"] = ["tws", "earbuds"],
        ["gaming"] = ["game", "mic"],
        ["bass"] = ["bass", "am tram"],
        ["bluetooth"] = ["bluetooth", "khong day"],
        ["khong day"] = ["bluetooth", "true wireless"],
        ["the thao"] = ["sport", "chay bo", "gym"],
    };

    public static HashSet<string> Expand(HashSet<string> tokens)
    {
        var out_ = new HashSet<string>(tokens);
        // bigram mở rộng đồng nghĩa
        foreach (var kv in Synonyms)
        {
            var keyTokens = kv.Key.Split(' ');
            if (keyTokens.All(tokens.Contains))
                foreach (var s in kv.Value) foreach (var tt in s.Split(' ')) out_.Add(tt);
        }
        return out_;
    }
}

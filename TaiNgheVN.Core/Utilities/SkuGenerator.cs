using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace TaiNgheVN.Core.Utilities;

/// <summary>
/// Tạo mã SKU theo quy tắc {BRAND4}-{MODEL6}-{STT2} không dùng bảng từ điển hardcode.
/// </summary>
public static partial class SkuGenerator
{
    private const int BrandLength = 4;
    private const int ModelLength = 6;

    [GeneratedRegex("[^A-Z0-9]+", RegexOptions.Compiled)]
    private static partial Regex NonAlnumRunsRegex();

    [GeneratedRegex("[^A-Z0-9]", RegexOptions.Compiled)]
    private static partial Regex NonAlnumCharRegex();

    public static string BuildPrefix(string? brand, string? productName)
    {
        var brandCode = BuildBrandCode(brand, productName);
        var modelCode = BuildModelCode(brand, productName);
        return $"{brandCode}-{modelCode}";
    }

    public static string GenerateNext(string? brand, string? productName, ISet<string> existingSkus)
    {
        ArgumentNullException.ThrowIfNull(existingSkus);

        var prefix = BuildPrefix(brand, productName);
        var seq = 1;
        while (true)
        {
            var candidate = $"{prefix}-{seq:D2}";
            if (!ContainsIgnoreCase(existingSkus, candidate))
            {
                existingSkus.Add(candidate);
                return candidate;
            }
            seq++;
        }
    }

    private static bool ContainsIgnoreCase(ISet<string> existingSkus, string candidate)
    {
        if (existingSkus.Contains(candidate))
            return true;

        foreach (var item in existingSkus)
        {
            if (string.Equals(item, candidate, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static string BuildBrandCode(string? brand, string? productName)
    {
        var normalizedBrand = NormalizeAlnum(brand);
        if (string.IsNullOrEmpty(normalizedBrand))
        {
            var firstWord = SplitWords(productName).FirstOrDefault();
            normalizedBrand = firstWord ?? string.Empty;
        }

        if (string.IsNullOrEmpty(normalizedBrand))
            return "ITEM";

        return normalizedBrand.Length > BrandLength
            ? normalizedBrand[..BrandLength]
            : normalizedBrand;
    }

    private static string BuildModelCode(string? brand, string? productName)
    {
        var brandWords = SplitWords(brand);
        var nameWords = SplitWords(productName);

        IEnumerable<string> remainingWords = nameWords;
        if (brandWords.Count > 0 && nameWords.Count >= brandWords.Count)
        {
            var startsWithBrandWords = true;
            for (var i = 0; i < brandWords.Count; i++)
            {
                if (!string.Equals(nameWords[i], brandWords[i], StringComparison.Ordinal))
                {
                    startsWithBrandWords = false;
                    break;
                }
            }

            if (startsWithBrandWords)
                remainingWords = nameWords.Skip(brandWords.Count);
        }

        var remaining = string.Concat(remainingWords);

        if (remaining.Length == nameWords.Sum(w => w.Length))
        {
            var brandAlnum = NormalizeAlnum(brand);
            var nameAlnum = NormalizeAlnum(productName);
            if (!string.IsNullOrEmpty(brandAlnum) && nameAlnum.StartsWith(brandAlnum, StringComparison.Ordinal))
            {
                remaining = nameAlnum[brandAlnum.Length..];
            }
        }

        if (string.IsNullOrEmpty(remaining))
            return "MODEL";

        return remaining.Length > ModelLength
            ? remaining[..ModelLength]
            : remaining;
    }

    private static List<string> SplitWords(string? text)
    {
        var asciiUpper = StripDiacriticsUpper(text);
        var spaced = NonAlnumRunsRegex().Replace(asciiUpper, " ").Trim();
        if (string.IsNullOrEmpty(spaced))
            return [];

        return spaced.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
    }

    private static string NormalizeAlnum(string? text)
    {
        var asciiUpper = StripDiacriticsUpper(text);
        return NonAlnumCharRegex().Replace(asciiUpper, string.Empty);
    }

    private static string StripDiacriticsUpper(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return string.Empty;

        var formD = text.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(formD.Length);
        foreach (var ch in formD)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark)
                continue;

            sb.Append(ch switch
            {
                'đ' or 'Đ' => 'D',
                _ => ch
            });
        }
        return sb.ToString().Normalize(NormalizationForm.FormC).ToUpperInvariant();
    }
}

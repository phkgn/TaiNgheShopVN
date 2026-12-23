using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Infrastructure.Data;

namespace TaiNgheVN.Web.Services.ProductImport;

/// <summary>
/// In-memory catalog lookup snapshot used for row validation and stale-preview detection.
/// All name/SKU matching is Unicode NFC + case-insensitive in memory; SQLite collation is not used.
/// </summary>
public sealed class ProductImportCatalog
{
    public string Fingerprint { get; private set; } = string.Empty;
    public IReadOnlyList<Category> Categories { get; private set; } = Array.Empty<Category>();
    public IReadOnlyList<Product> Products { get; private set; } = Array.Empty<Product>();

    public Dictionary<string, int> CategoryIdByName { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, List<Product>> ProductsByName { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, List<(Product Product, ProductVariant Variant)>> VariantsBySku { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<int, Product> ProductById { get; } = new();

    public static string NormalizeKey(string? value)
        => (value ?? string.Empty).Trim().Normalize(NormalizationForm.FormC);

    public static async Task<ProductImportCatalog> LoadAsync(AppDbContext db)
    {
        var categories = await db.Categories.AsNoTracking().OrderBy(c => c.Id).ToListAsync();
        var products = await db.Products.AsNoTracking()
            .Include(p => p.Category)
            .Include(p => p.Variants)
            .OrderBy(p => p.Id)
            .ToListAsync();

        var catalog = new ProductImportCatalog
        {
            Categories = categories,
            Products = products,
            Fingerprint = ComputeFingerprint(categories, products)
        };

        foreach (var category in categories)
        {
            var key = NormalizeKey(category.Name);
            if (key.Length > 0 && !catalog.CategoryIdByName.ContainsKey(key))
                catalog.CategoryIdByName[key] = category.Id;
        }

        foreach (var product in products)
        {
            catalog.ProductById[product.Id] = product;
            var nameKey = NormalizeKey(product.Name);
            if (!catalog.ProductsByName.TryGetValue(nameKey, out var list))
                catalog.ProductsByName[nameKey] = list = new List<Product>();
            list.Add(product);

            foreach (var variant in product.Variants)
            {
                foreach (var key in new[] { NormalizeKey(variant.SKU) }.Where(k => k.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    if (!catalog.VariantsBySku.TryGetValue(key, out var variants))
                        catalog.VariantsBySku[key] = variants = new List<(Product, ProductVariant)>();
                    variants.Add((product, variant));
                }
            }
        }

        return catalog;
    }

    public static string ComputeFingerprint(IEnumerable<Category> categories, IEnumerable<Product> products)
    {
        var payload = new
        {
            Categories = categories.OrderBy(c => c.Id).Select(c => new { c.Id, c.Name }),
            Products = products.OrderBy(p => p.Id).Select(p => new
            {
                p.Id, p.Name, p.Brand, p.CategoryId, p.Description, p.TechSpecsJson,
                p.Price, p.SalePrice, p.SaleEndDate, p.Stock, p.ImageUrl, p.ConcurrencyStamp,
                Variants = p.Variants.OrderBy(v => v.Id).Select(v => new
                {
                    v.Id, v.SKU, v.Color, v.OptionName, v.PriceType, v.Price, v.ExtraPrice, v.Stock
                })
            })
        };
        var json = JsonSerializer.Serialize(payload);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json)));
    }
}

public static class ProductImportValueParser
{
    public static bool TryParseAmount(string? raw, out long value)
    {
        value = 0;
        var s = (raw ?? string.Empty).Trim();
        if (s.Length == 0) return false;

        if (s.All(char.IsAsciiDigit))
            return long.TryParse(s, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out value);

        char? separator = null;
        var firstSep = s.IndexOfAny(['.', ',']);
        if (firstSep < 1) return false;
        separator = s[firstSep];
        if (!IsValidGroupedDigits(s, firstSep, separator.Value)) return false;

        var digits = s.Replace(separator.Value.ToString(), string.Empty);
        return long.TryParse(digits, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out value);
    }

    private static bool IsValidGroupedDigits(string s, int firstSep, char separator)
    {
        var firstGroupLen = firstSep;
        if (firstGroupLen is < 1 or > 3) return false;
        var pos = firstSep;
        while (pos < s.Length)
        {
            if (s[pos] != separator || pos + 4 > s.Length) return false;
            for (var i = 1; i <= 3; i++)
            {
                if (!char.IsAsciiDigit(s[pos + i])) return false;
            }
            pos += 4;
        }
        return true;
    }

    public static bool TryParseStock(string? raw, out int value)
    {
        value = 0;
        var s = (raw ?? string.Empty).Trim();
        if (s.Length == 0 || !s.All(char.IsAsciiDigit)) return false;
        return int.TryParse(s, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out value);
    }

    public static bool TryParseTechSpecs(string? raw, out Dictionary<string, string> specs, out string? error)
    {
        specs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        error = null;
        var text = (raw ?? string.Empty).Trim();
        if (text.Length == 0) return true;

        foreach (var part in text.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var segment = part.Trim();
            if (segment.Length == 0) continue;
            var colon = segment.IndexOf(':');
            if (colon <= 0)
            {
                error = "Thông số kỹ thuật phải có dạng \"Tên: Giá trị; Tên 2: Giá trị 2\".";
                return false;
            }
            var key = segment[..colon].Trim();
            var value = segment[(colon + 1)..].Trim();
            if (key.Length == 0)
            {
                error = "Tên thông số kỹ thuật không được để trống.";
                return false;
            }
            if (specs.ContainsKey(key))
            {
                error = $"Thông số kỹ thuật bị trùng tên \"{key}\".";
                return false;
            }
            specs[key] = value;
        }
        return true;
    }

    public static bool TryParseTechSpecsJson(string? json, out Dictionary<string, string> specs)
    {
        specs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(json)) return true;
        try
        {
            var parsed = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
            if (parsed is null) return false;
            foreach (var kv in parsed)
                specs[kv.Key.Trim()] = (kv.Value ?? string.Empty).Trim();
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public static bool TechSpecsEqual(Dictionary<string, string> a, Dictionary<string, string> b)
    {
        if (a.Count != b.Count) return false;
        foreach (var kv in a)
        {
            if (!b.TryGetValue(kv.Key, out var other) || !string.Equals(kv.Value, other, StringComparison.Ordinal))
                return false;
        }
        return true;
    }

    public static string SerializeTechSpecs(Dictionary<string, string> specs)
        => JsonSerializer.Serialize(specs.ToDictionary(kv => kv.Key, kv => kv.Value));
}

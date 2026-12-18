using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using TaiNgheVN.Core.Pricing;

namespace TaiNgheVN.Web.Services;

public sealed record VnWardDto(
    [property: JsonPropertyName("code")] int Code,
    [property: JsonPropertyName("name")] string Name);

public sealed record VnDistrictDto(
    [property: JsonPropertyName("code")] int Code,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("wards")] List<VnWardDto> Wards);

public sealed record VnProvinceDto(
    [property: JsonPropertyName("code")] int Code,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("districts")] List<VnDistrictDto> Districts);

public sealed record LocationOptionDto(int Code, string Name);

public enum ShippingLocationError
{
    None = 0,
    ProvinceRequired = 1,
    ProvinceInvalid = 2,
    DistrictRequired = 3,
    DistrictInvalid = 4
}

public static class ShippingLocationMessages
{
    public const string ProvinceRequired = "Vui lòng chọn Tỉnh / Thành phố.";
    public const string ProvinceInvalid = "Tỉnh / Thành phố không hợp lệ. Vui lòng chọn từ danh sách.";
    public const string DistrictRequired = "Vui lòng chọn Quận / Huyện.";
    public const string DistrictInvalid = "Quận / Huyện không thuộc Tỉnh / Thành phố đã chọn.";
    public const string AddressMismatch = "Địa chỉ giao hàng không khớp với Tỉnh / Quận đã chọn. Vui lòng kiểm tra lại.";

    public static string GetMessage(ShippingLocationError error) => error switch
    {
        ShippingLocationError.ProvinceRequired => ProvinceRequired,
        ShippingLocationError.ProvinceInvalid => ProvinceInvalid,
        ShippingLocationError.DistrictRequired => DistrictRequired,
        ShippingLocationError.DistrictInvalid => DistrictInvalid,
        _ => string.Empty
    };
}

public sealed record ShippingLocationResolution(
    VnProvinceDto? Province,
    VnDistrictDto? District,
    ShippingLocationError Error)
{
    public bool IsValid => Error == ShippingLocationError.None && Province is not null && District is not null;
    public string? ErrorMessage => Error == ShippingLocationError.None ? null : ShippingLocationMessages.GetMessage(Error);
}

public sealed record ParsedShippingAddress(
    string Detail,
    string? Ward,
    VnProvinceDto Province,
    VnDistrictDto? District)
{
    public string ProvinceName => Province.Name;
    public string? DistrictName => District?.Name;
}

/// <summary>
/// Cung cấp dữ liệu địa giới hành chính Việt Nam (63 Tỉnh/Thành → Quận/Huyện → Phường/Xã)
/// từ bộ dữ liệu JSON nội bộ (nguồn provinces.open-api.vn), đảm bảo nhanh, ổn định và chạy offline/Docker.
/// </summary>
public class VnLocationsService
{
    private static readonly int[] PriorityProvinceCodes = [79, 1, 48, 31, 92]; // TP.HCM, Hà Nội, Đà Nẵng, Hải Phòng, Cần Thơ

    private readonly List<VnProvinceDto> _provinces;
    private readonly Dictionary<int, VnProvinceDto> _byProvinceCode;
    private readonly Dictionary<int, VnDistrictDto> _byDistrictCode;
    private readonly Dictionary<string, VnProvinceDto> _byProvinceKey;

    public VnLocationsService(IWebHostEnvironment env, ILogger<VnLocationsService> logger)
        : this(ResolveDataPath(env), logger)
    {
    }

    public VnLocationsService(string jsonFilePath, ILogger<VnLocationsService>? logger = null)
    {
        List<VnProvinceDto>? loaded = null;
        try
        {
            if (File.Exists(jsonFilePath))
            {
                using var stream = File.OpenRead(jsonFilePath);
                loaded = JsonSerializer.Deserialize<List<VnProvinceDto>>(stream, new JsonSerializerOptions
                {
                    PropertyNameCaseInsensitive = true
                });
            }
            else
            {
                logger?.LogWarning("Vietnam locations data file not found at {Path}", jsonFilePath);
            }
        }
        catch (Exception ex)
        {
            logger?.LogError(ex, "Failed to load Vietnam locations data from {Path}", jsonFilePath);
        }

        var raw = loaded ?? new List<VnProvinceDto>();

        // Ưu tiên 5 thành phố trực thuộc TW lên đầu, phần còn lại sắp xếp theo bảng chữ cái tiếng Việt
        var priorityOrder = PriorityProvinceCodes
            .Select((code, idx) => (code, idx))
            .ToDictionary(x => x.code, x => x.idx);

        _provinces = raw
            .OrderBy(p => priorityOrder.TryGetValue(p.Code, out var idx) ? idx : int.MaxValue)
            .ThenBy(p => p.Name, StringComparer.Create(new System.Globalization.CultureInfo("vi-VN"), ignoreCase: true))
            .ToList();

        _byProvinceCode = _provinces.ToDictionary(p => p.Code);
        _byDistrictCode = _provinces
            .SelectMany(p => p.Districts)
            .GroupBy(d => d.Code)
            .ToDictionary(g => g.Key, g => g.First());

        _byProvinceKey = new Dictionary<string, VnProvinceDto>(StringComparer.Ordinal);
        foreach (var p in _provinces)
        {
            var key = ShippingFeeCalculator.NormalizeKey(p.Name);
            if (!string.IsNullOrEmpty(key) && !_byProvinceKey.ContainsKey(key))
                _byProvinceKey[key] = p;
        }
    }

    private static string ResolveDataPath(IWebHostEnvironment? env)
    {
        if (!string.IsNullOrWhiteSpace(env?.ContentRootPath))
        {
            var contentPath = Path.Combine(env.ContentRootPath, "Data", "vn-locations.json");
            if (File.Exists(contentPath)) return contentPath;
        }
        return Path.Combine(AppContext.BaseDirectory, "Data", "vn-locations.json");
    }

    public IReadOnlyList<LocationOptionDto> GetProvinces() =>
        _provinces.Select(p => new LocationOptionDto(p.Code, p.Name)).ToList();

    public IReadOnlyList<LocationOptionDto>? GetDistricts(int provinceCode)
    {
        if (!_byProvinceCode.TryGetValue(provinceCode, out var province))
            return null;
        return province.Districts.Select(d => new LocationOptionDto(d.Code, d.Name)).ToList();
    }

    public IReadOnlyList<LocationOptionDto>? GetWards(int districtCode)
    {
        if (!_byDistrictCode.TryGetValue(districtCode, out var district))
            return null;
        return district.Wards.Select(w => new LocationOptionDto(w.Code, w.Name)).ToList();
    }

    /// <summary>
    /// Tìm tỉnh/thành theo tên bất kỳ (hỗ trợ tên rút gọn/cũ như "TP.HCM", "Hồ Chí Minh", "Hà Nội").
    /// </summary>
    public VnProvinceDto? MatchProvince(string? input)
    {
        var key = ShippingFeeCalculator.NormalizeKey(input);
        if (string.IsNullOrEmpty(key)) return null;
        if (key == "hcm") key = "ho chi minh";
        if (key == "hn") key = "ha noi";
        return _byProvinceKey.TryGetValue(key, out var found) ? found : null;
    }

    /// <summary>
    /// Tìm quận/huyện thuộc đúng tỉnh/thành đã chọn theo tên (hỗ trợ tên cũ/rút gọn như "Q.3", "Quận 3").
    /// </summary>
    public VnDistrictDto? MatchDistrict(VnProvinceDto province, string? input)
    {
        var key = ShippingFeeCalculator.NormalizeDistrictKey(input);
        if (string.IsNullOrEmpty(key)) return null;
        return province.Districts.FirstOrDefault(d =>
            string.Equals(ShippingFeeCalculator.NormalizeDistrictKey(d.Name), key, StringComparison.Ordinal));
    }

    /// <summary>Tìm phường/xã thuộc đúng quận/huyện theo tên (hỗ trợ tên rút gọn).</summary>
    public VnWardDto? MatchWard(VnDistrictDto district, string? input)
    {
        var key = ShippingFeeCalculator.NormalizeWardKey(input);
        if (string.IsNullOrEmpty(key)) return null;
        return district.Wards.FirstOrDefault(w =>
            string.Equals(ShippingFeeCalculator.NormalizeWardKey(w.Name), key, StringComparison.Ordinal));
    }

    /// <summary>
    /// Xác thực cặp (Tỉnh/Thành, Quận/Huyện) theo danh mục 63 tỉnh và quan hệ cha-con.
    /// Dùng chung cho Checkout/SummaryJson/PlaceOrder/PlaceOrderJson và API phí vận chuyển.
    /// </summary>
    public ShippingLocationResolution ResolveProvinceDistrict(string? provinceInput, string? districtInput)
    {
        if (string.IsNullOrWhiteSpace(provinceInput))
            return new ShippingLocationResolution(null, null, ShippingLocationError.ProvinceRequired);

        var province = MatchProvince(provinceInput);
        if (province is null)
            return new ShippingLocationResolution(null, null, ShippingLocationError.ProvinceInvalid);

        if (string.IsNullOrWhiteSpace(districtInput))
            return new ShippingLocationResolution(province, null, ShippingLocationError.DistrictRequired);

        var district = MatchDistrict(province, districtInput);
        if (district is null)
            return new ShippingLocationResolution(province, null, ShippingLocationError.DistrictInvalid);

        return new ShippingLocationResolution(province, district, ShippingLocationError.None);
    }

    /// <summary>
    /// Kiểm tra text địa chỉ giao hàng có mâu thuẫn với tỉnh/quận đã xác thực hay không
    /// (ví dụ chọn TP.HCM/Quận Tân Phú nhưng địa chỉ ghi Hà Giang hoặc Quận 1).
    /// Không yêu cầu địa chỉ phải chứa đủ tên hành chính; chỉ chặn khi trỏ sang địa giới khác đã biết.
    /// </summary>
    public bool IsAddressConsistent(VnProvinceDto province, VnDistrictDto district, string? addressText)
    {
        if (string.IsNullOrWhiteSpace(addressText)) return true;

        var parts = addressText.Split([',', ';', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var part in parts)
        {
            var matchedProvince = MatchProvince(part);
            if (matchedProvince is not null && matchedProvince.Code != province.Code) return false;

            var matchedDistrict = MatchDistrict(province, part);
            if (matchedDistrict is not null && matchedDistrict.Code != district.Code) return false;
        }

        var normalized = NormalizeAddressText(addressText);
        if (normalized.Length == 0) return true;

        foreach (var candidate in _provinces)
        {
            if (candidate.Code == province.Code) continue;
            var key = ShippingFeeCalculator.NormalizeKey(candidate.Name);
            if (!string.IsNullOrEmpty(key) && ContainsWholePhrase(normalized, key)) return false;
        }

        // "TP.HCM"/"HCM" alias ngoài tên chính thức.
        if (province.Code != 79 && ContainsWholePhrase(normalized, "hcm")) return false;
        return true;
    }

    /// <summary>
    /// Suy ra (Tỉnh, Quận, Phường, chi tiết) từ chuỗi địa chỉ cũ dạng "45 Lê Lợi, Q.3, TP.HCM".
    /// Trả về null nếu không nhận diện được tỉnh/thành trong danh mục.
    /// </summary>
    public ParsedShippingAddress? ParseAddress(string? rawAddress)
    {
        if (string.IsNullOrWhiteSpace(rawAddress)) return null;
        var parts = rawAddress
            .Split([',', ';', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();
        if (parts.Count == 0) return null;

        int provinceIndex = -1;
        VnProvinceDto? province = null;
        for (var i = parts.Count - 1; i >= 0; i--)
        {
            var match = MatchProvince(parts[i]);
            if (match is null) continue;
            province = match;
            provinceIndex = i;
            break;
        }
        if (province is null) return null;

        int districtIndex = -1;
        VnDistrictDto? district = null;
        for (var i = provinceIndex - 1; i >= 0; i--)
        {
            var match = MatchDistrict(province, parts[i]);
            if (match is null) continue;
            district = match;
            districtIndex = i;
            break;
        }

        int wardIndex = -1;
        VnWardDto? ward = null;
        if (district is not null)
        {
            for (var i = districtIndex - 1; i >= 0; i--)
            {
                var match = MatchWard(district, parts[i]);
                if (match is null) continue;
                ward = match;
                wardIndex = i;
                break;
            }
        }

        var firstLocationIndex = wardIndex >= 0
            ? wardIndex
            : districtIndex >= 0
                ? districtIndex
                : provinceIndex;
        var detail = firstLocationIndex > 0
            ? string.Join(", ", parts.Take(firstLocationIndex))
            : string.Empty;

        return new ParsedShippingAddress(detail, ward?.Name, province, district);
    }

    private static string NormalizeAddressText(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return string.Empty;
        var decomposed = input.Trim().Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);
        var previousWasSpace = false;
        foreach (var ch in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark) continue;
            var lower = ch switch
            {
                'đ' or 'Đ' => 'd',
                _ => char.ToLowerInvariant(ch)
            };
            if (char.IsLetterOrDigit(lower))
            {
                sb.Append(lower);
                previousWasSpace = false;
            }
            else if (!previousWasSpace)
            {
                sb.Append(' ');
                previousWasSpace = true;
            }
        }
        return sb.ToString().Trim();
    }

    private static bool ContainsWholePhrase(string normalizedText, string phrase)
        => !string.IsNullOrEmpty(phrase)
           && (" " + normalizedText + " ").Contains(" " + phrase + " ", StringComparison.Ordinal);

    /// <summary>
    /// Chuẩn hóa tên tỉnh/thành về tên chính thức nếu khớp; giữ nguyên giá trị cắt khoảng trắng nếu không khớp.
    /// </summary>
    public string? CanonicalizeProvince(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return null;
        return MatchProvince(input)?.Name ?? input.Trim();
    }
}

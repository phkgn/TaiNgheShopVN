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

    private static string ResolveDataPath(IWebHostEnvironment env)
    {
        var contentPath = Path.Combine(env.ContentRootPath, "Data", "vn-locations.json");
        if (File.Exists(contentPath)) return contentPath;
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
    /// Chuẩn hóa tên tỉnh/thành về tên chính thức nếu khớp; giữ nguyên giá trị cắt khoảng trắng nếu không khớp.
    /// </summary>
    public string? CanonicalizeProvince(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return null;
        return MatchProvince(input)?.Name ?? input.Trim();
    }
}

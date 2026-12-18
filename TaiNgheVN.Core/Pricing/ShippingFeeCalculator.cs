using System.Globalization;
using System.Text;
using TaiNgheVN.Core.Entities;

namespace TaiNgheVN.Core.Pricing;

public sealed record ShippingQuote(long Fee, string Zone, string EstimatedDays, bool IsFreeShipping);

/// <summary>
/// Tính phí vận chuyển và thời gian giao hàng dự kiến xuất phát từ kho mặc định
/// tại 31 Trịnh Đình Thảo, Quận Tân Phú, TP. Hồ Chí Minh.
/// Dùng chung giữa CheckoutController, LocationsApiController và unit tests.
/// </summary>
public static class ShippingFeeCalculator
{
    public const long FreeShippingThreshold = MembershipHelper.BronzeFreeShippingThreshold;
    public const long NearWarehouseFee = 15_000;
    public const long InnerCityFee = 20_000;
    public const long MetroNearbyFee = 25_000;
    public const long StandardProvinceFee = 30_000;
    public const long RemoteAreaFee = 35_000;

    // Quận Tân Phú (kho 31 Trịnh Đình Thảo) và các quận giáp ranh TP.HCM
    private static readonly string[] HcmNearWarehouseDistricts =
    [
        "tan phu", "tan binh", "binh tan", "6", "10", "11", "12"
    ];

    // Các huyện ngoại thành TP.HCM
    private static readonly string[] HcmSuburbanDistricts =
    [
        "binh chanh", "hoc mon", "cu chi", "nha be", "can gio"
    ];

    private static readonly string[] HcmKeys = ["ho chi minh", "hcm"];
    private static readonly string[] HaNoiKeys = ["ha noi", "hn"];

    private static readonly string[] MetroNearbyKeys =
    [
        "da nang", "hai phong", "can tho",
        "binh duong", "dong nai", "long an", "ba ria - vung tau", "ba ria vung tau",
        "bac ninh", "hung yen", "vinh phuc", "hai duong"
    ];

    private static readonly string[] RemoteAreaKeys =
    [
        "ha giang", "cao bang", "bac kan", "dien bien", "lai chau", "son la",
        "lao cai", "yen bai", "ca mau", "kien giang",
        "kon tum", "gia lai", "dak lak", "dak nong", "lam dong",
        "quang tri", "quang binh"
    ];

    public static ShippingQuote Calculate(string? province, long subtotal)
        => Calculate(province, null, subtotal, MembershipLevel.Bronze);

    public static ShippingQuote Calculate(string? province, long subtotal, MembershipLevel membershipLevel)
        => Calculate(province, null, subtotal, membershipLevel);

    public static ShippingQuote Calculate(string? province, string? district, long subtotal, MembershipLevel membershipLevel = MembershipLevel.Bronze)
    {
        var (baseFee, zone, eta) = ResolveZone(province, district);
        var threshold = MembershipHelper.GetFreeShippingThreshold(membershipLevel);
        if (threshold <= 0 || subtotal >= threshold)
        {
            return new ShippingQuote(0, zone, eta, true);
        }

        return new ShippingQuote(baseFee, zone, eta, false);
    }

    private static (long fee, string zone, string eta) ResolveZone(string? province, string? district)
    {
        if (string.IsNullOrWhiteSpace(province))
            return (StandardProvinceFee, "Toàn quốc", "2–4 ngày");

        var normProv = NormalizeKey(province);
        if (string.IsNullOrEmpty(normProv))
            return (StandardProvinceFee, "Toàn quốc", "2–4 ngày");

        // TP.HCM: phân tầng theo khoảng cách từ kho 31 Trịnh Đình Thảo, Quận Tân Phú
        if (HcmKeys.Any(k => normProv == k || normProv.Contains(k, StringComparison.Ordinal)))
        {
            var normDist = NormalizeDistrictKey(district);
            if (!string.IsNullOrEmpty(normDist))
            {
                if (HcmNearWarehouseDistricts.Contains(normDist, StringComparer.Ordinal))
                    return (NearWarehouseFee, "Lân cận kho Tân Phú (TP.HCM)", "2–4 giờ");

                if (HcmSuburbanDistricts.Contains(normDist, StringComparer.Ordinal))
                    return (MetroNearbyFee, "Ngoại thành TP.HCM", "1–2 ngày");
            }
            return (InnerCityFee, "Nội thành TP.HCM", "1 ngày");
        }

        if (HaNoiKeys.Any(k => normProv == k || normProv.Contains(k, StringComparison.Ordinal)))
            return (InnerCityFee, "Nội thành Hà Nội", "1–2 ngày");

        if (MetroNearbyKeys.Any(k => normProv == k || normProv.Contains(k, StringComparison.Ordinal)))
            return (MetroNearbyFee, "Đô thị & vùng lân cận", "2–3 ngày");

        if (RemoteAreaKeys.Any(k => normProv == k || normProv.Contains(k, StringComparison.Ordinal)))
            return (RemoteAreaFee, "Vùng xa / Miền núi / Hải đảo", "4–5 ngày");

        return (StandardProvinceFee, "Liên tỉnh tiêu chuẩn", "3–4 ngày");
    }

    /// <summary>
    /// Chuẩn hóa tên tỉnh/thành về chữ thường không dấu, bỏ tiền tố hành chính (Tỉnh, Thành phố, TP.).
    /// </summary>
    public static string NormalizeKey(string? input)
    {
        var s = RemoveDiacriticsLower(input);
        if (string.IsNullOrEmpty(s)) return string.Empty;

        string[] prefixes = ["thanh pho ", "tp. ", "tp.", "tp ", "tinh "];
        foreach (var p in prefixes)
        {
            if (s.StartsWith(p, StringComparison.Ordinal))
            {
                s = s[p.Length..].TrimStart();
                break;
            }
        }

        return string.Join(' ', s.Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    /// <summary>
    /// Chuẩn hóa tên quận/huyện (bỏ tiền tố Quận, Huyện, Thành phố, Thị xã, Q.).
    /// </summary>
    public static string NormalizeDistrictKey(string? input)
    {
        var s = RemoveDiacriticsLower(input);
        if (string.IsNullOrEmpty(s)) return string.Empty;

        string[] prefixes = ["quan ", "q. ", "q.", "huyen ", "h. ", "thanh pho ", "tp. ", "tp ", "thi xa "];
        foreach (var p in prefixes)
        {
            if (s.StartsWith(p, StringComparison.Ordinal))
            {
                s = s[p.Length..].TrimStart();
                break;
            }
        }

        return string.Join(' ', s.Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    /// <summary>
    /// Chuẩn hóa tên phường/xã (bỏ tiền tố Phường, Xã, Thị trấn, P., X., TT.).
    /// </summary>
    public static string NormalizeWardKey(string? input)
    {
        var s = RemoveDiacriticsLower(input);
        if (string.IsNullOrEmpty(s)) return string.Empty;

        string[] prefixes = ["phuong ", "p. ", "p.", "xa ", "x. ", "x.", "thi tran ", "tt. ", "tt "];
        foreach (var p in prefixes)
        {
            if (s.StartsWith(p, StringComparison.Ordinal))
            {
                s = s[p.Length..].TrimStart();
                break;
            }
        }

        return string.Join(' ', s.Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    private static string RemoveDiacriticsLower(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return string.Empty;

        var decomposed = input.Trim().Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);
        foreach (var ch in decomposed)
        {
            var cat = CharUnicodeInfo.GetUnicodeCategory(ch);
            if (cat != UnicodeCategory.NonSpacingMark)
            {
                sb.Append(ch switch
                {
                    'đ' or 'Đ' => 'd',
                    _ => char.ToLowerInvariant(ch)
                });
            }
        }
        return sb.ToString();
    }
}

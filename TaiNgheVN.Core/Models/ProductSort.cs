namespace TaiNgheVN.Core.Models;

/// <summary>
/// Nguồn sự thật duy nhất (SSOT) cho tham số <c>sort</c> của catalog (storefront, REST API,
/// repository): chuẩn hóa chữ thường + whitelist. Giá trị rỗng/không hợp lệ trả về
/// <c>null</c> = mặc định (Id giảm dần) để SearchAsync, CountAsync, controller và view
/// luôn dùng cùng một semantics.
/// </summary>
public static class ProductSort
{
    public const string PriceAsc = "price_asc";
    public const string PriceDesc = "price_desc";
    public const string Name = "name";
    public const string Newest = "newest";
    public const string Sale = "sale";

    public static string? Normalize(string? sort)
    {
        if (string.IsNullOrWhiteSpace(sort)) return null;
        return sort.Trim().ToLowerInvariant() switch
        {
            PriceAsc => PriceAsc,
            PriceDesc => PriceDesc,
            Name => Name,
            Newest => Newest,
            Sale => Sale,
            _ => null
        };
    }

    public static bool IsSale(string? sort) => Normalize(sort) == Sale;
}

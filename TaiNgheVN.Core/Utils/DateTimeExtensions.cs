namespace TaiNgheVN.Core;

/// <summary>
/// SQLite lưu DateTime dạng UTC nhưng EF materialize Kind=Unspecified.
/// Các helper này chuẩn hóa việc hiển thị/parse thời gian UTC → giờ địa phương.
/// </summary>
public static class DateTimeExtensions
{
    public static DateTime AsUtc(this DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc)
    };

    public static DateTime? AsUtc(this DateTime? value) => value?.AsUtc();

    /// <summary>Chuyển thời gian lưu UTC trong DB sang giờ địa phương của server.</summary>
    public static DateTime ToLocalFromUtc(this DateTime value) => value.AsUtc().ToLocalTime();

    public static DateTime? ToLocalFromUtc(this DateTime? value) => value?.ToLocalFromUtc();
}

using System.Globalization;

namespace TaiNgheVN.Core;

/// <summary>
/// SQLite lưu DateTime dạng UTC nhưng EF materialize Kind=Unspecified.
/// Các helper này chuẩn hóa việc hiển thị/parse thời gian UTC → giờ địa phương.
/// </summary>
public static class DateTimeExtensions
{
    // Múi giờ nghiệp vụ của cửa hàng (Việt Nam, UTC+7, không DST) dùng cho input datetime-local.
    private static readonly TimeZoneInfo StoreTimeZone = ResolveStoreTimeZone();

    private static TimeZoneInfo ResolveStoreTimeZone()
    {
        foreach (var id in new[] { "Asia/Ho_Chi_Minh", "SE Asia Standard Time" })
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
            catch (TimeZoneNotFoundException) { }
            catch (InvalidTimeZoneException) { }
        }
        return TimeZoneInfo.CreateCustomTimeZone("VN", TimeSpan.FromHours(7), "Vietnam", "Vietnam");
    }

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

    /// <summary>
    /// Chuyển giá trị input <c>datetime-local</c> (Kind=Unspecified, giờ cửa hàng UTC+7)
    /// sang UTC để lưu/so sánh. Giá trị đã là UTC/Local được giữ đúng nghĩa.
    /// </summary>
    public static DateTime StoreLocalToUtc(this DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(value, DateTimeKind.Unspecified), StoreTimeZone)
    };

    public static DateTime? StoreLocalToUtc(this DateTime? value) => value?.StoreLocalToUtc();

    /// <summary>Chuyển thời gian UTC lưu trong DB sang giờ cửa hàng (UTC+7).</summary>
    public static DateTime UtcToStoreLocal(this DateTime value)
        => TimeZoneInfo.ConvertTimeFromUtc(value.AsUtc(), StoreTimeZone);

    public static DateTime? UtcToStoreLocal(this DateTime? value) => value?.UtcToStoreLocal();

    /// <summary>Format UTC từ DB thành giá trị cho input <c>datetime-local</c> theo giờ cửa hàng.</summary>
    public static string FormatStoreLocalInput(this DateTime utcValue)
        => utcValue.UtcToStoreLocal().ToString("yyyy-MM-ddTHH:mm", CultureInfo.InvariantCulture);

    public static string? FormatStoreLocalInput(this DateTime? utcValue)
        => utcValue.HasValue ? utcValue.Value.FormatStoreLocalInput() : null;
}

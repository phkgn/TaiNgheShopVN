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

    /// <summary>
    /// Chuyển thời gian lưu UTC trong DB sang giờ cửa hàng (Việt Nam, UTC+7) cố định,
    /// không phụ thuộc múi giờ của host/container.
    /// </summary>
    public static DateTime ToLocalFromUtc(this DateTime value) => value.UtcToStoreLocal();

    public static DateTime? ToLocalFromUtc(this DateTime? value) => value?.ToLocalFromUtc();

    /// <summary>
    /// Mốc UTC của 00:00 ngày cửa hàng (Việt Nam, UTC+7) tương ứng với <paramref name="storeDate"/>.
    /// Dùng cho các cửa sổ lọc/group theo ngày nghiệp vụ, độc lập với múi giờ server.
    /// </summary>
    public static DateTime StoreDateStartUtc(this DateTime storeDate)
    {
        var local = DateTime.SpecifyKind(storeDate.Date, DateTimeKind.Unspecified);
        if (StoreTimeZone.IsInvalidTime(local))
            local = local.AddHours(1); // first valid instant of the day during a DST gap
        return TimeZoneInfo.ConvertTimeToUtc(local, StoreTimeZone);
    }

    /// <summary>
    /// Mốc UTC của cuối ngày cửa hàng (Việt Nam, UTC+7) — bao gồm trọn ngày, tức 23:59:59.9999999
    /// giờ cửa hàng (1 tick trước 00:00 ngày kế tiếp). Dùng cho khoảng kết thúc inclusive.
    /// </summary>
    public static DateTime StoreDateEndUtc(this DateTime storeDate)
    {
        var dayStart = DateTime.SpecifyKind(storeDate.Date, DateTimeKind.Unspecified);
        if (dayStart.Date == DateTime.MaxValue.Date)
            return TimeZoneInfo.ConvertTimeToUtc(
                DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Unspecified), StoreTimeZone);
        return dayStart.AddDays(1).StoreDateStartUtc().AddTicks(-1);
    }

    /// <summary>
    /// Chuẩn hóa input date-only từ form admin (Kind=Unspecified, ngày theo múi giờ cửa hàng UTC+7)
    /// thành mốc UTC đầu ngày (00:00 VN). Giá trị đã có Kind Utc/Local giữ nguyên nghĩa UTC instant
    /// (Local đổi sang UTC). Dùng cho các trường date-only như Banner.StartDate.
    /// </summary>
    public static DateTime? StoreDateInputToStartUtc(this DateTime? value) => value switch
    {
        null => null,
        { Kind: DateTimeKind.Unspecified } d => d.Date.StoreDateStartUtc(),
        { } d => d.AsUtc()
    };

    /// <summary>
    /// Chuẩn hóa input date-only từ form admin (Kind=Unspecified, ngày theo múi giờ cửa hàng UTC+7)
    /// thành mốc UTC cuối ngày cửa hàng (bao gồm trọn ngày, tức 1 tick trước 00:00 VN ngày kế tiếp).
    /// Giá trị đã có Kind Utc/Local giữ nguyên nghĩa UTC instant (Local đổi sang UTC).
    /// Dùng cho các trường date-only inclusive như Coupon.ExpiryDate và Banner.EndDate.
    /// </summary>
    public static DateTime? StoreDateInputToEndUtc(this DateTime? value) => value switch
    {
        null => null,
        { Kind: DateTimeKind.Unspecified } d => d.Date.StoreDateEndUtc(),
        { } d => d.AsUtc()
    };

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

    /// <summary>Format UTC từ DB thành giá trị cho input <c>date</c> theo ngày cửa hàng (UTC+7).</summary>
    public static string FormatStoreDateInput(this DateTime utcValue)
        => utcValue.UtcToStoreLocal().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    public static string? FormatStoreDateInput(this DateTime? utcValue)
        => utcValue.HasValue ? utcValue.Value.FormatStoreDateInput() : null;
}

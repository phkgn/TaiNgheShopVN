namespace TaiNgheVN.Core.Models;

/// <summary>
/// Cấu hình vòng đời thanh toán trực tuyến (bind từ appsettings.json mục "Payment").
/// Đơn Pending thanh toán online (chuyển khoản ngân hàng) được gán hạn thanh toán
/// Order.PaymentExpiresAtUtc = now + PendingExpiryMinutes; COD không có hạn.
/// </summary>
public class PaymentOptions
{
    public const string SectionName = "Payment";
    public const int DefaultPendingExpiryMinutes = 20;
    public const int DefaultCleanupIntervalSeconds = 60;
    public const int DefaultCleanupBatchSize = 100;
    public const int MaxCleanupBatchSize = 500;

    /// <summary>Số phút giữ kho/coupon cho đơn online Pending trước khi tự động hủy (mặc định 20).</summary>
    public int PendingExpiryMinutes { get; set; } = DefaultPendingExpiryMinutes;

    /// <summary>Chu kỳ quét job dọn đơn hết hạn (giây, tối thiểu 5, mặc định 60).</summary>
    public int CleanupIntervalSeconds { get; set; } = DefaultCleanupIntervalSeconds;

    /// <summary>Số đơn tối đa mỗi lượt quét (tối đa 500, mặc định 100).</summary>
    public int CleanupBatchSize { get; set; } = DefaultCleanupBatchSize;

    /// <summary>TTL thực tế sau khi chặn giá trị cấu hình bất hợp lệ.</summary>
    public TimeSpan GetPendingExpiryTtl()
    {
        var minutes = PendingExpiryMinutes is >= 1 and <= 1440
            ? PendingExpiryMinutes
            : DefaultPendingExpiryMinutes;
        return TimeSpan.FromMinutes(minutes);
    }

    /// <summary>Chu kỳ quét thực tế, luôn &gt;= 5 giây để không tạo busy loop.</summary>
    public TimeSpan GetCleanupInterval()
    {
        var seconds = CleanupIntervalSeconds is >= 5 and <= 86400
            ? CleanupIntervalSeconds
            : DefaultCleanupIntervalSeconds;
        return TimeSpan.FromSeconds(seconds);
    }

    /// <summary>Kích thước batch thực tế trong [1, MaxCleanupBatchSize].</summary>
    public int GetCleanupBatchSize() =>
        CleanupBatchSize is >= 1 and <= MaxCleanupBatchSize
            ? CleanupBatchSize
            : DefaultCleanupBatchSize;
}

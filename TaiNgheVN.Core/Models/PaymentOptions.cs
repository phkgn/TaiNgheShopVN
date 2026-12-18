namespace TaiNgheVN.Core.Models;

/// <summary>
/// Cấu hình vòng đời thanh toán trực tuyến (bind từ appsettings.json mục "Payment").
/// Đơn Pending thanh toán online (MoMo/BankTransfer) được gán hạn thanh toán
/// Order.PaymentExpiresAtUtc = now + PendingExpiryMinutes; COD không có hạn.
/// </summary>
public class PaymentOptions
{
    public const string SectionName = "Payment";
    public const int DefaultPendingExpiryMinutes = 20;
    public const int DefaultCleanupIntervalSeconds = 60;
    public const int DefaultCleanupBatchSize = 100;
    public const int MaxCleanupBatchSize = 500;
    public const int DefaultMoMoQueryMinIntervalSeconds = 15;
    public const int DefaultMoMoQueryMaxPerWindow = 8;
    public const int DefaultMoMoQueryWindowMinutes = 10;

    /// <summary>Số phút giữ kho/coupon cho đơn online Pending trước khi tự động hủy (mặc định 20).</summary>
    public int PendingExpiryMinutes { get; set; } = DefaultPendingExpiryMinutes;

    /// <summary>Chu kỳ quét job dọn đơn hết hạn (giây, tối thiểu 5, mặc định 60).</summary>
    public int CleanupIntervalSeconds { get; set; } = DefaultCleanupIntervalSeconds;

    /// <summary>Số đơn tối đa mỗi lượt quét (tối đa 500, mặc định 100).</summary>
    public int CleanupBatchSize { get; set; } = DefaultCleanupBatchSize;

    /// <summary>
    /// Khoảng cách tối thiểu giữa hai lần truy vấn MoMo Query API cho cùng một đơn (giây,
    /// mặc định 15, hợp lệ 5..300). ISSUE-PAYMENT-010: chặn poll GET gọi MoMo liên tục.
    /// </summary>
    public int MoMoQueryMinIntervalSeconds { get; set; } = DefaultMoMoQueryMinIntervalSeconds;

    /// <summary>Số lần truy vấn MoMo tối đa cho cùng một đơn trong một cửa sổ (mặc định 8, hợp lệ 1..100).</summary>
    public int MoMoQueryMaxPerWindow { get; set; } = DefaultMoMoQueryMaxPerWindow;

    /// <summary>Độ dài cửa sổ giới hạn số lần truy vấn MoMo theo đơn (phút, mặc định 10, hợp lệ 1..1440).</summary>
    public int MoMoQueryWindowMinutes { get; set; } = DefaultMoMoQueryWindowMinutes;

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

    /// <summary>Khoảng cách tối thiểu thực tế giữa hai lần query MoMo theo đơn (>= 5s, mặc định 15s).</summary>
    public TimeSpan GetMoMoQueryMinInterval()
    {
        var seconds = MoMoQueryMinIntervalSeconds is >= 5 and <= 300
            ? MoMoQueryMinIntervalSeconds
            : DefaultMoMoQueryMinIntervalSeconds;
        return TimeSpan.FromSeconds(seconds);
    }

    /// <summary>Số lần query MoMo tối đa thực tế cho một đơn trong một cửa sổ (>= 1, mặc định 8).</summary>
    public int GetMoMoQueryMaxPerWindow() =>
        MoMoQueryMaxPerWindow is >= 1 and <= 100
            ? MoMoQueryMaxPerWindow
            : DefaultMoMoQueryMaxPerWindow;

    /// <summary>Độ dài cửa sổ thực tế (>= 1 phút, mặc định 10 phút).</summary>
    public TimeSpan GetMoMoQueryWindow()
    {
        var minutes = MoMoQueryWindowMinutes is >= 1 and <= 1440
            ? MoMoQueryWindowMinutes
            : DefaultMoMoQueryWindowMinutes;
        return TimeSpan.FromMinutes(minutes);
    }
}

using TaiNgheVN.Core.Entities;

namespace TaiNgheVN.Web.Models;

/// <summary>
/// Single source of truth for which payment methods checkout can actually accept given the
/// bound VietQR options and the host environment. COD is always accepted; BankTransfer requires
/// a configured VietQR account, except in Development where the existing bank simulator remains
/// available (PAYMENT-001 rule). Legacy MoMo rows remain readable in order history but the method
/// is permanently unavailable for new orders/payments.
/// </summary>
public sealed class PaymentMethodAvailability
{
    public const string LegacyMoMoUnavailableMessage =
        "Phương thức thanh toán MoMo đã ngừng hỗ trợ. Vui lòng chọn COD hoặc Chuyển khoản ngân hàng.";
    public const string VietQrUnavailableMessage =
        "Chuyển khoản ngân hàng (VietQR) chưa được cấu hình. Vui lòng chọn phương thức thanh toán khác.";
    public const string UnsupportedMethodMessage = "Phương thức thanh toán không hợp lệ.";

    public bool VietQrAvailable { get; init; }

    public string? VietQrUnavailableMessageText => VietQrAvailable ? null : VietQrUnavailableMessage;

    public static PaymentMethodAvailability Create(bool vietQrConfigured, bool isDevelopment) => new()
    {
        VietQrAvailable = vietQrConfigured || isDevelopment
    };

    public bool IsAvailable(PaymentMethod method) => method switch
    {
        PaymentMethod.COD => true,
        PaymentMethod.BankTransfer => VietQrAvailable,
        _ => false
    };

    public string? GetUnavailableMessage(PaymentMethod method) => method switch
    {
        PaymentMethod.COD => null,
        PaymentMethod.BankTransfer => VietQrUnavailableMessageText,
        PaymentMethod.MoMo => LegacyMoMoUnavailableMessage,
        _ => UnsupportedMethodMessage
    };
}

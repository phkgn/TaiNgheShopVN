using TaiNgheVN.Core.Entities;

namespace TaiNgheVN.Web.Models;

/// <summary>
/// Single source of truth for which payment methods checkout can actually accept given the
/// bound MoMo/VietQR options and the host environment. COD is always accepted. MoMo requires
/// complete MoMoOptions credentials; BankTransfer requires a configured VietQR account, except
/// in Development where the existing bank simulator remains available (PAYMENT-001 rule).
/// </summary>
public sealed class PaymentMethodAvailability
{
    public const string MoMoUnavailableMessage =
        "Cổng thanh toán MoMo chưa được cấu hình. Vui lòng chọn phương thức thanh toán khác.";
    public const string VietQrUnavailableMessage =
        "Chuyển khoản ngân hàng (VietQR) chưa được cấu hình. Vui lòng chọn phương thức thanh toán khác.";
    public const string UnsupportedMethodMessage = "Phương thức thanh toán không hợp lệ.";

    public bool MoMoAvailable { get; init; }
    public bool VietQrAvailable { get; init; }

    public string? MoMoUnavailableMessageText => MoMoAvailable ? null : MoMoUnavailableMessage;
    public string? VietQrUnavailableMessageText => VietQrAvailable ? null : VietQrUnavailableMessage;

    public static PaymentMethodAvailability Create(bool moMoConfigured, bool vietQrConfigured, bool isDevelopment) => new()
    {
        MoMoAvailable = moMoConfigured,
        VietQrAvailable = vietQrConfigured || isDevelopment
    };

    public bool IsAvailable(PaymentMethod method) => method switch
    {
        PaymentMethod.COD => true,
        PaymentMethod.MoMo => MoMoAvailable,
        PaymentMethod.BankTransfer => VietQrAvailable,
        _ => false
    };

    public string? GetUnavailableMessage(PaymentMethod method) => method switch
    {
        PaymentMethod.COD => null,
        PaymentMethod.MoMo => MoMoUnavailableMessageText,
        PaymentMethod.BankTransfer => VietQrUnavailableMessageText,
        _ => UnsupportedMethodMessage
    };
}

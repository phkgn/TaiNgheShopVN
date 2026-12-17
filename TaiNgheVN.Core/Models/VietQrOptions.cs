using System.Globalization;

namespace TaiNgheVN.Core.Models;

/// <summary>
/// Cấu hình tạo mã chuyển khoản VietQR (img.vietqr.io — chuẩn Napas247).
/// Bind từ appsettings.json mục "VietQR" hoặc dotnet user-secrets / biến môi trường VietQR__*.
/// </summary>
public sealed class VietQrOptions
{
    public const string SectionName = "VietQR";

    public string BankId { get; set; } = "MB";
    public string BankName { get; set; } = "MBBank";
    public string AccountNo { get; set; } = string.Empty;
    public string AccountName { get; set; } = string.Empty;
    public string Template { get; set; } = "compact2";
    public string TransferPrefix { get; set; } = "TAINGHEVN";

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(BankId)
        && !string.IsNullOrWhiteSpace(AccountNo)
        && !string.IsNullOrWhiteSpace(AccountName);

    public string BuildTransferContent(int orderId)
    {
        var prefix = string.IsNullOrWhiteSpace(TransferPrefix) ? "TAINGHEVN" : TransferPrefix.Trim().ToUpperInvariant();
        return $"{prefix} {orderId}";
    }

    public string BuildQrImageUrl(int orderId, long amount)
    {
        var bank = Uri.EscapeDataString(BankId.Trim());
        var acc = Uri.EscapeDataString(AccountNo.Trim());
        var tpl = Uri.EscapeDataString(string.IsNullOrWhiteSpace(Template) ? "compact2" : Template.Trim());
        var addInfo = Uri.EscapeDataString(BuildTransferContent(orderId));
        var accName = Uri.EscapeDataString(AccountName.Trim().ToUpperInvariant());
        var safeAmount = Math.Max(0L, amount).ToString(CultureInfo.InvariantCulture);

        return $"https://img.vietqr.io/image/{bank}-{acc}-{tpl}.png?amount={safeAmount}&addInfo={addInfo}&accountName={accName}";
    }
}

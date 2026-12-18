namespace TaiNgheVN.Core.Validation;

/// <summary>
/// Quy tắc số điện thoại Việt Nam dùng chung cho form checkout và JSON API:
/// 10-11 chữ số, bắt đầu bằng 0 (bỏ qua khoảng trắng, dấu chấm, gạch nối).
/// </summary>
public static class VnPhone
{
    /// <summary>Thông báo lỗi dùng chung cho attribute server/client và JSON checkout.</summary>
    public const string ValidationMessage = "Số điện thoại không hợp lệ (10-11 chữ số, bắt đầu bằng 0; VD: 0901234567).";

    public static string DigitsOnly(string? phone)
    {
        if (string.IsNullOrEmpty(phone)) return string.Empty;
        var sb = new System.Text.StringBuilder(phone.Length);
        foreach (var ch in phone)
        {
            if (char.IsDigit(ch)) sb.Append(ch);
        }
        return sb.ToString();
    }

    public static bool IsValid(string? phone)
    {
        var digits = DigitsOnly(phone);
        return (digits.Length == 10 || digits.Length == 11) && digits[0] == '0';
    }
}

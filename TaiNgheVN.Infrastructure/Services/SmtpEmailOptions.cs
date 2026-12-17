namespace TaiNgheVN.Infrastructure.Services;

/// <summary>
/// Cấu hình gửi email thật qua SMTP (mặc định tối ưu cho Gmail SMTP: smtp.gmail.com:587 + App Password).
/// Bind từ appsettings.json mục "Email:Smtp" hoặc user-secrets / biến môi trường Email__Smtp__*.
/// </summary>
public sealed class SmtpEmailOptions
{
    public const string SectionName = "Email:Smtp";

    public string Host { get; set; } = "smtp.gmail.com";
    public int Port { get; set; } = 587;
    public bool EnableSsl { get; set; } = true;
    public string Username { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
    public string FromEmail { get; set; } = string.Empty;
    public string FromName { get; set; } = "TaiNgheVN";
    public int TimeoutSeconds { get; set; } = 15;

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(Host)
        && Port > 0
        && !string.IsNullOrWhiteSpace(Username)
        && !string.IsNullOrWhiteSpace(Password);

    /// <summary>
    /// Gmail App Password thường hiển thị dạng 4 cụm "xxxx xxxx xxxx xxxx" — tự bỏ khoảng trắng.
    /// </summary>
    public string NormalizedPassword => string.IsNullOrWhiteSpace(Password)
        ? string.Empty
        : Password.Replace(" ", string.Empty).Trim();

    public string EffectiveFromEmail => !string.IsNullOrWhiteSpace(FromEmail)
        ? FromEmail.Trim()
        : Username.Trim();
}

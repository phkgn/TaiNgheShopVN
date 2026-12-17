using System.Net;
using System.Net.Mail;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TaiNgheVN.Core.Interfaces;

namespace TaiNgheVN.Infrastructure.Services;

/// <summary>
/// Gửi email thật qua SMTP (Gmail / Outlook / Resend SMTP / Brevo...).
/// Nếu chưa cấu hình Email:Smtp (Username/Password trống):
/// - Development/Testing: fallback sang LocalFileEmailSender để dev/test không bị lỗi.
/// - Môi trường khác (Production/Staging): fail-closed bằng InvalidOperationException,
///   không ghi email/token/PII ra file.
/// </summary>
public sealed class SmtpEmailSender : IEmailSender
{
    private readonly SmtpEmailOptions _options;
    private readonly LocalFileEmailSender _fallback;
    private readonly ILogger<SmtpEmailSender> _logger;

    public SmtpEmailSender(
        IOptions<SmtpEmailOptions> options,
        LocalFileEmailSender fallback,
        ILogger<SmtpEmailSender> logger)
    {
        _options = options.Value;
        _fallback = fallback;
        _logger = logger;
    }

    public async Task SendEmailAsync(string toEmail, string subject, string htmlBody)
    {
        if (string.IsNullOrWhiteSpace(toEmail))
            throw new ArgumentException("Địa chỉ email người nhận không được để trống.", nameof(toEmail));

        if (!_options.IsConfigured)
        {
            if (!_fallback.IsFileFallbackEnabled)
            {
                _logger.LogError("SMTP (Email:Smtp) chưa được cấu hình — đã từ chối fallback ghi file email ngoài Development/Testing.");
                throw new InvalidOperationException(
                    "SMTP (Email:Smtp) chưa được cấu hình. Vui lòng cấu hình Email__Smtp__Username và Email__Smtp__Password " +
                    "(hoặc user-secrets) — môi trường này không cho phép ghi email/token ra file.");
            }

            _logger.LogWarning("SMTP chưa cấu hình — dùng LocalFileEmailSender (chỉ Development/Testing).");
            await _fallback.SendEmailAsync(toEmail, subject, htmlBody);
            return;
        }

        using var message = new MailMessage
        {
            From = new MailAddress(_options.EffectiveFromEmail, _options.FromName, Encoding.UTF8),
            Subject = subject,
            SubjectEncoding = Encoding.UTF8,
            Body = htmlBody,
            BodyEncoding = Encoding.UTF8,
            IsBodyHtml = true
        };
        message.To.Add(new MailAddress(toEmail.Trim()));

        using var client = new SmtpClient(_options.Host.Trim(), _options.Port)
        {
            DeliveryMethod = SmtpDeliveryMethod.Network,
            UseDefaultCredentials = false,
            Credentials = new NetworkCredential(_options.Username.Trim(), _options.NormalizedPassword),
            EnableSsl = _options.EnableSsl,
            Timeout = Math.Clamp(_options.TimeoutSeconds, 5, 60) * 1000
        };

        await client.SendMailAsync(message);
        _logger.LogInformation("Đã gửi email SMTP ({Host}:{Port}) thành công.", _options.Host, _options.Port);
    }
}

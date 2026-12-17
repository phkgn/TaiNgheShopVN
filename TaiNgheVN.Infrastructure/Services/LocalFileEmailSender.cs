using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using TaiNgheVN.Core.Interfaces;

namespace TaiNgheVN.Infrastructure.Services;

/// <summary>
/// Offline-first email sender that saves HTML emails as files
/// to wwwroot/sent-emails/ for local Development/Testing only.
/// Production/Staging fail closed instead of writing tokens/PII to disk.
/// </summary>
public class LocalFileEmailSender : IEmailSender
{
    public const string TestingEnvironmentName = "Testing";

    private readonly IWebHostEnvironment _env;
    private readonly string _outputDir;
    private readonly ILogger<LocalFileEmailSender> _logger;

    public LocalFileEmailSender(IWebHostEnvironment env, ILogger<LocalFileEmailSender> logger)
    {
        _env = env;
        _outputDir = Path.Combine(env.WebRootPath, "sent-emails");
        _logger = logger;
    }

    /// <summary>
    /// Local file fallback is allowed only in Development/Testing. Every other environment
    /// must configure real SMTP and fails closed rather than persisting email tokens/PII.
    /// </summary>
    public static bool IsFileFallbackAllowed(IWebHostEnvironment env)
    {
        ArgumentNullException.ThrowIfNull(env);
        return env.IsDevelopment()
            || string.Equals(env.EnvironmentName, TestingEnvironmentName, StringComparison.OrdinalIgnoreCase);
    }

    public bool IsFileFallbackEnabled => IsFileFallbackAllowed(_env);

    public async Task SendEmailAsync(string toEmail, string subject, string htmlBody)
    {
        if (!IsFileFallbackEnabled)
        {
            throw new InvalidOperationException(
                "LocalFileEmailSender chỉ được phép ở môi trường Development/Testing. " +
                "Môi trường hiện tại bắt buộc cấu hình SMTP (Email:Smtp) và không cho phép ghi email/token ra file.");
        }

        Directory.CreateDirectory(_outputDir);

        var timestamp = DateTime.Now.ToString("yyyyMMdd_HHmmss_fff");
        var safeSubject = string.Join("_", subject.Split(Path.GetInvalidFileNameChars()));
        var fileName = $"{timestamp}_{safeSubject}.html";
        var filePath = Path.Combine(_outputDir, fileName);

        var safeTitle = System.Net.WebUtility.HtmlEncode(subject);
        var safeTo = System.Net.WebUtility.HtmlEncode(toEmail);
        var fullHtml = "<!DOCTYPE html>\n<html lang=\"vi\">\n<head>\n" +
            "<meta charset=\"UTF-8\" />\n" +
            $"<title>{safeTitle}</title>\n" +
            "<style>\n" +
            "body { font-family: 'Segoe UI', sans-serif; margin: 20px; background: #f8f9fa; }\n" +
            ".email-meta { background: #fff3cd; border: 1px solid #ffc107; padding: 12px 16px; border-radius: 8px; margin-bottom: 20px; font-size: 14px; }\n" +
            ".email-meta strong { color: #856404; }\n" +
            ".email-body { background: #fff; border: 1px solid #dee2e6; padding: 24px; border-radius: 8px; }\n" +
            "</style>\n</head>\n<body>\n" +
            "<div class=\"email-meta\">\n" +
            "<strong>📧 Local Email (không gửi thật)</strong><br/>\n" +
            $"<strong>To:</strong> {safeTo}<br/>\n" +
            $"<strong>Subject:</strong> {safeTitle}<br/>\n" +
            $"<strong>Sent at:</strong> {DateTime.Now:dd/MM/yyyy HH:mm:ss}\n" +
            "</div>\n" +
            $"<div class=\"email-body\">\n{htmlBody}\n</div>\n" +
            "</body>\n</html>";

        await File.WriteAllTextAsync(filePath, fullHtml);
        _logger.LogInformation("📧 Email saved to: /sent-emails/{FileName}", fileName);
    }
}

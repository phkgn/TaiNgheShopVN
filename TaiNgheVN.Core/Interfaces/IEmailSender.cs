namespace TaiNgheVN.Core.Interfaces;

/// <summary>
/// Abstraction for sending emails. Implementations may send real emails
/// or save them to local files for offline development.
/// </summary>
public interface IEmailSender
{
    Task SendEmailAsync(string toEmail, string subject, string htmlBody);
}

using Microsoft.EntityFrameworkCore;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Core.Interfaces;
using TaiNgheVN.Infrastructure.Data;

namespace TaiNgheVN.Web.Services;

public sealed record QueuedEmail(string ToEmail, string Subject, string HtmlBody);

public interface IBackgroundEmailQueue
{
    bool TryEnqueue(QueuedEmail email);
    Task EnqueueAsync(QueuedEmail email, CancellationToken cancellationToken = default);
}

/// <summary>
/// Hàng đợi gửi email bền vững dựa trên bảng <see cref="EmailOutboxMessage"/> (DB Outbox).
/// Không mất email khi hàng đợi đông hoặc website restart; tự retry có giới hạn và chuyển
/// sang <see cref="EmailOutboxStatus.DeadLetter"/> khi lỗi kéo dài.
/// </summary>
public sealed class BackgroundEmailQueue : BackgroundService, IBackgroundEmailQueue
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan LeaseDuration = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromMinutes(5);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<BackgroundEmailQueue> _logger;
    private readonly SemaphoreSlim _signal = new(0, 1);

    public BackgroundEmailQueue(IServiceScopeFactory scopeFactory, ILogger<BackgroundEmailQueue> logger)
    {
        _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public bool TryEnqueue(QueuedEmail email)
    {
        if (email is null || string.IsNullOrWhiteSpace(email.ToEmail))
            return false;

        try
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.EmailOutbox.Add(CreateMessage(email));
            db.SaveChanges();
            SignalWorker();
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to persist queued email to EmailOutbox for subject {Subject}", email.Subject);
            return false;
        }
    }

    public async Task EnqueueAsync(QueuedEmail email, CancellationToken cancellationToken = default)
    {
        if (email is null || string.IsNullOrWhiteSpace(email.ToEmail))
            return;

        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.EmailOutbox.Add(CreateMessage(email));
        await db.SaveChangesAsync(cancellationToken);
        SignalWorker();
    }

    public static EmailOutboxMessage CreateMessage(QueuedEmail email, DateTime? nowUtc = null)
    {
        var toEmail = (email.ToEmail ?? string.Empty).Trim();
        var subject = (email.Subject ?? string.Empty).Trim();
        if (toEmail.Length > EmailOutboxMessage.ToEmailMaxLength)
            toEmail = toEmail[..EmailOutboxMessage.ToEmailMaxLength];
        if (subject.Length > EmailOutboxMessage.SubjectMaxLength)
            subject = subject[..EmailOutboxMessage.SubjectMaxLength];

        return new EmailOutboxMessage
        {
            ToEmail = toEmail,
            Subject = subject,
            HtmlBody = email.HtmlBody ?? string.Empty,
            Status = EmailOutboxStatus.Pending,
            RetryCount = 0,
            CreatedAtUtc = nowUtc ?? DateTime.UtcNow
        };
    }

    private void SignalWorker()
    {
        try
        {
            if (_signal.CurrentCount == 0)
                _signal.Release();
        }
        catch (SemaphoreFullException)
        {
            // Đã có tín hiệu chờ xử lý.
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var processed = await ProcessOnceAsync(stoppingToken);
                if (processed)
                    continue;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "EmailOutbox worker cycle failed; will retry on next poll.");
            }

            try
            {
                await _signal.WaitAsync(PollInterval, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    /// <summary>
    /// Xử lý một bản ghi đến hạn trong <see cref="EmailOutboxMessage"/> (kèm thu hồi lease quá hạn).
    /// Trả về <c>true</c> nếu đã xử lý một bản ghi, <c>false</c> nếu hàng đợi trống/chưa tới hạn.
    /// </summary>
    public async Task<bool> ProcessOnceAsync(CancellationToken cancellationToken = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var sender = scope.ServiceProvider.GetRequiredService<IEmailSender>();

        var nowUtc = DateTime.UtcNow;

        // 1. Thu hồi các job bị kẹt ở trạng thái Processing do app restart giữa chừng
        await db.EmailOutbox
            .Where(m => m.Status == EmailOutboxStatus.Processing
                        && m.LockedUntilUtc != null
                        && m.LockedUntilUtc < nowUtc)
            .ExecuteUpdateAsync(
                s => s.SetProperty(m => m.Status, EmailOutboxStatus.Pending)
                      .SetProperty(m => m.LockedUntilUtc, (DateTime?)null),
                cancellationToken);

        // 2. Claim nguyên tử 1 bản ghi đến hạn (Pending + NextRetryAtUtc <= now)
        var candidate = await db.EmailOutbox
            .AsNoTracking()
            .Where(m => m.Status == EmailOutboxStatus.Pending
                        && (m.NextRetryAtUtc == null || m.NextRetryAtUtc <= nowUtc))
            .OrderBy(m => m.CreatedAtUtc)
            .ThenBy(m => m.Id)
            .FirstOrDefaultAsync(cancellationToken);

        if (candidate is null)
            return false;

        var leaseUntil = nowUtc.Add(LeaseDuration);
        var claimed = await db.EmailOutbox
            .Where(m => m.Id == candidate.Id && m.Status == EmailOutboxStatus.Pending)
            .ExecuteUpdateAsync(
                s => s.SetProperty(m => m.Status, EmailOutboxStatus.Processing)
                      .SetProperty(m => m.LockedUntilUtc, (DateTime?)leaseUntil),
                cancellationToken);

        if (claimed == 0)
            return false;

        // 3. Gửi email và cập nhật kết quả
        try
        {
            await sender.SendEmailAsync(candidate.ToEmail, candidate.Subject, candidate.HtmlBody);

            await db.EmailOutbox
                .Where(m => m.Id == candidate.Id)
                .ExecuteUpdateAsync(
                    s => s.SetProperty(m => m.Status, EmailOutboxStatus.Sent)
                          .SetProperty(m => m.SentAtUtc, (DateTime?)DateTime.UtcNow)
                          .SetProperty(m => m.LockedUntilUtc, (DateTime?)null)
                          .SetProperty(m => m.LastError, (string?)null),
                    cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Trả job về Pending khi ứng dụng đang shutdown
            await db.EmailOutbox
                .Where(m => m.Id == candidate.Id)
                .ExecuteUpdateAsync(
                    s => s.SetProperty(m => m.Status, EmailOutboxStatus.Pending)
                          .SetProperty(m => m.LockedUntilUtc, (DateTime?)null),
                    CancellationToken.None);
            throw;
        }
        catch (Exception ex)
        {
            var nextRetryCount = candidate.RetryCount + 1;
            var errorMessage = TruncateError(ex.Message);
            var isDeadLetter = nextRetryCount >= EmailOutboxMessage.MaxRetryCount;
            var nextStatus = isDeadLetter ? EmailOutboxStatus.DeadLetter : EmailOutboxStatus.Pending;
            DateTime? nextRetryAt = isDeadLetter ? null : DateTime.UtcNow.Add(ComputeBackoff(nextRetryCount));

            _logger.LogWarning(
                ex,
                "EmailOutbox send failed for id={Id} subject={Subject} attempt={Attempt}/{Max}. NextStatus={NextStatus}",
                candidate.Id,
                candidate.Subject,
                nextRetryCount,
                EmailOutboxMessage.MaxRetryCount,
                nextStatus);

            await db.EmailOutbox
                .Where(m => m.Id == candidate.Id)
                .ExecuteUpdateAsync(
                    s => s.SetProperty(m => m.Status, nextStatus)
                          .SetProperty(m => m.RetryCount, nextRetryCount)
                          .SetProperty(m => m.NextRetryAtUtc, nextRetryAt)
                          .SetProperty(m => m.LockedUntilUtc, (DateTime?)null)
                          .SetProperty(m => m.LastError, errorMessage),
                    CancellationToken.None);
        }

        return true;
    }

    private static TimeSpan ComputeBackoff(int retryCount)
    {
        // Chuỗi backoff giãn rộng (15s, 30s, 60s, 180s, 300s) để chịu được sự cố SMTP thoáng qua ~10 phút.
        var seconds = retryCount switch
        {
            <= 1 => 15,
            2 => 30,
            3 => 60,
            4 => 180,
            _ => 300
        };
        return TimeSpan.FromSeconds(Math.Min(MaxBackoff.TotalSeconds, seconds));
    }

    private static string TruncateError(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
            return "Unknown SMTP error";
        var trimmed = message.Trim();
        return trimmed.Length <= EmailOutboxMessage.LastErrorMaxLength
            ? trimmed
            : trimmed[..EmailOutboxMessage.LastErrorMaxLength];
    }
}

using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Core.Interfaces;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Web.Services;

namespace TaiNgheVN.Tests;

public class EmailOutboxQueueTests
{
    private sealed class FlakyEmailSender : IEmailSender
    {
        private readonly int _failuresBeforeSuccess;
        public int Attempts { get; private set; }
        public List<(string To, string Subject, string Body)> Sent { get; } = new();

        public FlakyEmailSender(int failuresBeforeSuccess)
        {
            _failuresBeforeSuccess = failuresBeforeSuccess;
        }

        public Task SendEmailAsync(string toEmail, string subject, string htmlMessage)
        {
            Attempts++;
            if (Attempts <= _failuresBeforeSuccess)
                throw new InvalidOperationException($"Simulated SMTP transient error #{Attempts}");

            Sent.Add((toEmail, subject, htmlMessage));
            return Task.CompletedTask;
        }
    }

    private static async Task<(SqliteConnection Conn, ServiceProvider Provider, FlakyEmailSender Sender)> BuildEnvAsync(int failuresBeforeSuccess)
    {
        var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();

        var sender = new FlakyEmailSender(failuresBeforeSuccess);
        var services = new ServiceCollection();
        services.AddDbContext<AppDbContext>(opt => opt.UseSqlite(conn));
        services.AddSingleton<IEmailSender>(sender);
        var provider = services.BuildServiceProvider();

        using (var scope = provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.Database.MigrateAsync();
        }

        return (conn, provider, sender);
    }

    [Fact]
    public async Task Enqueue_PersistsToDatabase_AndSurvivesWorkerRestart()
    {
        var (conn, provider, sender) = await BuildEnvAsync(failuresBeforeSuccess: 0);
        await using var _ = conn;
        await using var __ = provider;

        var workerBeforeRestart = new BackgroundEmailQueue(
            provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<BackgroundEmailQueue>.Instance);

        var ok = workerBeforeRestart.TryEnqueue(new QueuedEmail("khach@example.com", "Đơn hàng #101", "<p>OK</p>"));
        Assert.True(ok);

        // Simulate app restart with a brand new worker instance reading the same DB
        var workerAfterRestart = new BackgroundEmailQueue(
            provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<BackgroundEmailQueue>.Instance);

        var processed = await workerAfterRestart.ProcessOnceAsync();
        Assert.True(processed);
        Assert.Single(sender.Sent);
        Assert.Equal("khach@example.com", sender.Sent[0].To);

        using var scope = provider.CreateScope();
        var row = await scope.ServiceProvider.GetRequiredService<AppDbContext>().EmailOutbox.SingleAsync();
        Assert.Equal(EmailOutboxStatus.Sent, row.Status);
        Assert.NotNull(row.SentAtUtc);
        Assert.Null(row.LastError);
    }

    [Fact]
    public async Task TransientFailure_RetriesWithBackoff_ThenSucceeds()
    {
        var (conn, provider, sender) = await BuildEnvAsync(failuresBeforeSuccess: 1);
        await using var _ = conn;
        await using var __ = provider;

        var worker = new BackgroundEmailQueue(
            provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<BackgroundEmailQueue>.Instance);

        await worker.EnqueueAsync(new QueuedEmail("retry@example.com", "Xác nhận #202", "<p>Retry</p>"));

        // Attempt 1 fails -> stays Pending with RetryCount=1 and NextRetryAtUtc in future
        Assert.True(await worker.ProcessOnceAsync());
        Assert.Empty(sender.Sent);

        using (var scope = provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var row = await db.EmailOutbox.SingleAsync();
            Assert.Equal(EmailOutboxStatus.Pending, row.Status);
            Assert.Equal(1, row.RetryCount);
            Assert.NotNull(row.NextRetryAtUtc);
            Assert.Contains("Simulated SMTP transient error #1", row.LastError);

            // Fast-forward NextRetryAtUtc so next poll picks it up immediately
            row.NextRetryAtUtc = DateTime.UtcNow.AddSeconds(-1);
            await db.SaveChangesAsync();
        }

        // Attempt 2 succeeds -> transitions to Sent
        Assert.True(await worker.ProcessOnceAsync());
        Assert.Single(sender.Sent);

        using (var scope = provider.CreateScope())
        {
            var row = await scope.ServiceProvider.GetRequiredService<AppDbContext>().EmailOutbox.SingleAsync();
            Assert.Equal(EmailOutboxStatus.Sent, row.Status);
            Assert.NotNull(row.SentAtUtc);
        }
    }

    [Fact]
    public async Task PermanentFailure_TransitionsToDeadLetter_AfterMaxRetries()
    {
        var (conn, provider, sender) = await BuildEnvAsync(failuresBeforeSuccess: 99);
        await using var _ = conn;
        await using var __ = provider;

        var worker = new BackgroundEmailQueue(
            provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<BackgroundEmailQueue>.Instance);

        await worker.EnqueueAsync(new QueuedEmail("dead@example.com", "Xác nhận #303", "<p>Fail</p>"));

        for (var attempt = 1; attempt <= EmailOutboxMessage.MaxRetryCount; attempt++)
        {
            Assert.True(await worker.ProcessOnceAsync());
            using var scope = provider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var row = await db.EmailOutbox.SingleAsync();
            if (attempt < EmailOutboxMessage.MaxRetryCount)
            {
                Assert.Equal(EmailOutboxStatus.Pending, row.Status);
                row.NextRetryAtUtc = DateTime.UtcNow.AddSeconds(-1);
                await db.SaveChangesAsync();
            }
            else
            {
                Assert.Equal(EmailOutboxStatus.DeadLetter, row.Status);
                Assert.Equal(EmailOutboxMessage.MaxRetryCount, row.RetryCount);
            }
        }

        // Subsequent poll must not retry dead-lettered email
        Assert.False(await worker.ProcessOnceAsync());
        Assert.Equal(EmailOutboxMessage.MaxRetryCount, sender.Attempts);
    }

    [Fact]
    public async Task ExpiredProcessingLease_IsReclaimedAndSent()
    {
        var (conn, provider, sender) = await BuildEnvAsync(failuresBeforeSuccess: 0);
        await using var _ = conn;
        await using var __ = provider;

        using (var scope = provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.EmailOutbox.Add(new EmailOutboxMessage
            {
                ToEmail = "reclaim@example.com",
                Subject = "Stuck #404",
                HtmlBody = "<p>Stuck</p>",
                Status = EmailOutboxStatus.Processing,
                LockedUntilUtc = DateTime.UtcNow.AddMinutes(-5),
                CreatedAtUtc = DateTime.UtcNow.AddMinutes(-10)
            });
            await db.SaveChangesAsync();
        }

        var worker = new BackgroundEmailQueue(
            provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<BackgroundEmailQueue>.Instance);

        Assert.True(await worker.ProcessOnceAsync());
        Assert.Single(sender.Sent);
    }
}

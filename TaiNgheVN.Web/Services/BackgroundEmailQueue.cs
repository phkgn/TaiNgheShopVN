using System.Threading.Channels;
using TaiNgheVN.Core.Interfaces;

namespace TaiNgheVN.Web.Services;

public sealed record QueuedEmail(string ToEmail, string Subject, string HtmlBody);

public interface IBackgroundEmailQueue
{
    bool TryEnqueue(QueuedEmail email);
}

public sealed class BackgroundEmailQueue : BackgroundService, IBackgroundEmailQueue
{
    private readonly Channel<QueuedEmail> _channel = Channel.CreateBounded<QueuedEmail>(
        new BoundedChannelOptions(200)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true
        });
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<BackgroundEmailQueue> _logger;

    public BackgroundEmailQueue(IServiceScopeFactory scopeFactory, ILogger<BackgroundEmailQueue> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    public bool TryEnqueue(QueuedEmail email) => _channel.Writer.TryWrite(email);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var item in _channel.Reader.ReadAllAsync(stoppingToken))
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var sender = scope.ServiceProvider.GetRequiredService<IEmailSender>();
                await sender.SendEmailAsync(item.ToEmail, item.Subject, item.HtmlBody);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Background email send failed for subject {Subject}", item.Subject);
            }
        }
    }
}

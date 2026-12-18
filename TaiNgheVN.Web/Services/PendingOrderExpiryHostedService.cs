using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TaiNgheVN.Core.Models;

namespace TaiNgheVN.Web.Services;

/// <summary>
/// ISSUE-PAYMENT-007: background worker chạy định kỳ (không busy loop — chờ PeriodicTimer
/// giữa các lượt, chu kỳ tối thiểu 5 giây) để hủy đơn online Pending quá hạn thanh toán.
/// Mỗi lượt tự tạo DI scope riêng để resolve <see cref="PendingOrderExpiryService"/> và
/// AppDbContext scoped, giới hạn batch theo <see cref="PaymentOptions.CleanupBatchSize"/>.
/// </summary>
public sealed class PendingOrderExpiryHostedService : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly PaymentOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<PendingOrderExpiryHostedService> _logger;

    public PendingOrderExpiryHostedService(
        IServiceScopeFactory scopeFactory,
        IOptions<PaymentOptions>? options = null,
        TimeProvider? timeProvider = null,
        ILogger<PendingOrderExpiryHostedService>? logger = null)
    {
        _scopeFactory = scopeFactory;
        _options = options?.Value ?? new PaymentOptions();
        _timeProvider = timeProvider ?? TimeProvider.System;
        _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<PendingOrderExpiryHostedService>.Instance;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = _options.GetCleanupInterval();
        var batchSize = _options.GetCleanupBatchSize();
        using var timer = new PeriodicTimer(interval, _timeProvider);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = _scopeFactory.CreateAsyncScope();
                var service = scope.ServiceProvider.GetRequiredService<PendingOrderExpiryService>();
                await service.ExpireOverdueOrdersAsync(nowUtc: null, batchSize: batchSize, cancellationToken: stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Pending order expiry sweep failed; will retry next interval.");
            }

            try
            {
                if (!await timer.WaitForNextTickAsync(stoppingToken))
                    break;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }
}

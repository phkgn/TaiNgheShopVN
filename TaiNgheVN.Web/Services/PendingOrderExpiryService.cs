using System.Data;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TaiNgheVN.Core;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Infrastructure.Data;

namespace TaiNgheVN.Web.Services;

/// <summary>
/// ISSUE-PAYMENT-007: đơn online Pending (MoMo/BankTransfer) giữ kho + lượt coupon + giao dịch
/// chờ thanh toán vô thời hạn nếu khách bỏ ngang/lỗi cổng. Service này quét các đơn đã quá
/// <see cref="Order.PaymentExpiresAtUtc"/> và hủy nguyên tử bằng conditional UPDATE
/// (WHERE Status = Pending AND PaymentMethod != COD AND PaymentStatus NOT IN (Paid, Refunded)
/// AND PaymentExpiresAtUtc &lt;= now), nên không bao giờ ghi đè đơn đã Confirmed/Paid/Refunded
/// hoặc race với callback MoMo.
/// Mỗi đơn được xử lý trong transaction riêng: hoàn kho (StockService.ReturnOnCancelAsync),
/// đối soát Coupon.TimesUsed (CouponUsageReconciler), retire PaymentTransactions Pending,
/// ghi OrderLog + AuditLog. Gọi lại nhiều lần là no-op (idempotent).
/// </summary>
public sealed class PendingOrderExpiryService
{
    public const int DefaultBatchSize = 100;
    public const int MaxBatchSize = 500;
    public const string PerformedBy = "Hệ thống (Hết hạn thanh toán)";
    public const string ExpiryLogNote =
        "Hết hạn thanh toán — hệ thống tự động hủy đơn online chưa thanh toán quá hạn, hoàn kho và trả lượt giảm giá.";
    public const string PaymentTransactionExpiryNote =
        "Đơn hàng hết hạn thanh toán; giao dịch chờ thanh toán bị hủy.";

    private readonly AppDbContext _db;
    private readonly StockService _stock;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<PendingOrderExpiryService> _logger;
    private readonly AuditLogger? _audit;

    public PendingOrderExpiryService(
        AppDbContext db,
        StockService stock,
        TimeProvider? timeProvider = null,
        ILogger<PendingOrderExpiryService>? logger = null,
        AuditLogger? audit = null)
    {
        _db = db;
        _stock = stock;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<PendingOrderExpiryService>.Instance;
        _audit = audit;
    }

    /// <summary>
    /// Hủy tối đa <paramref name="batchSize"/> đơn online Pending quá hạn tại mốc
    /// <paramref name="nowUtc"/> (mặc định lấy từ <see cref="TimeProvider"/> để test deterministic).
    /// Trả về số đơn thực sự được chuyển sang Cancelled trong lượt này.
    /// </summary>
    public async Task<int> ExpireOverdueOrdersAsync(
        DateTime? nowUtc = null,
        int batchSize = DefaultBatchSize,
        CancellationToken cancellationToken = default)
    {
        if (batchSize <= 0) return 0;
        var take = Math.Min(batchSize, MaxBatchSize);
        var now = NormalizeUtc(nowUtc ?? _timeProvider.GetUtcNow().UtcDateTime);

        var candidateIds = await _db.Orders.AsNoTracking()
            .Where(o => o.Status == OrderStatus.Pending
                && o.PaymentMethod != PaymentMethod.COD
                && o.PaymentExpiresAtUtc != null
                && o.PaymentExpiresAtUtc <= now
                // Chỉ tự hủy trạng thái chưa thanh toán/chưa có chứng từ (Unpaid/Pending/Failed).
                // PendingConfirmation = khách đã báo chuyển khoản, chờ Admin đối soát thủ công;
                // KHÔNG được tự hủy để tránh mất tiền/oản khi giao dịch ngân hàng đang về.
                && (o.PaymentStatus == PaymentStatus.Unpaid
                    || o.PaymentStatus == PaymentStatus.Pending
                    || o.PaymentStatus == PaymentStatus.Failed))
            .OrderBy(o => o.PaymentExpiresAtUtc)
            .ThenBy(o => o.Id)
            .Select(o => o.Id)
            .Take(take)
            .ToListAsync(cancellationToken);

        var expiredCount = 0;
        foreach (var orderId in candidateIds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (await TryExpireOrderAsync(orderId, now, cancellationToken))
                    expiredCount++;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _db.ChangeTracker.Clear();
                _logger.LogError(ex, "Failed to expire overdue unpaid pending order #{OrderId}", orderId);
            }
        }

        if (expiredCount > 0)
        {
            _logger.LogInformation(
                "Expired {Count} overdue unpaid online pending order(s) past payment deadline at {NowUtc}.",
                expiredCount, now);
        }
        return expiredCount;
    }

    private async Task<bool> TryExpireOrderAsync(int orderId, DateTime nowUtc, CancellationToken cancellationToken)
    {
        var relational = _db.Database.IsRelational();
        await using var tx = relational
            ? await _db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken)
            : null;
        try
        {
            Order? order;
            if (relational)
            {
                // Conditional CAS: chỉ đơn vẫn còn Pending, online, chưa Paid/Refunded và đã quá hạn
                // mới bị hủy. Nếu MoMo confirm/admin vừa thắng race thì updated == 0 và thoát no-op.
                var updated = await _db.Orders
                    .Where(o => o.Id == orderId
                        && o.Status == OrderStatus.Pending
                        && o.PaymentMethod != PaymentMethod.COD
                        && o.PaymentExpiresAtUtc != null
                        && o.PaymentExpiresAtUtc <= nowUtc
                        // Cùng allowlist với candidate query: loại PendingConfirmation/Paid/Refunded.
                        && (o.PaymentStatus == PaymentStatus.Unpaid
                            || o.PaymentStatus == PaymentStatus.Pending
                            || o.PaymentStatus == PaymentStatus.Failed))
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(o => o.Status, OrderStatus.Cancelled)
                        .SetProperty(o => o.PaymentStatus, PaymentStatus.Failed), cancellationToken);
                if (updated == 0)
                {
                    if (tx is not null) await tx.RollbackAsync(cancellationToken);
                    return false;
                }

                order = await _db.Orders.AsNoTracking()
                    .Include(o => o.OrderItems)
                    .FirstOrDefaultAsync(o => o.Id == orderId, cancellationToken);
                if (order is null)
                {
                    if (tx is not null) await tx.RollbackAsync(cancellationToken);
                    return false;
                }
            }
            else
            {
                var tracked = await _db.Orders
                    .Include(o => o.OrderItems)
                    .FirstOrDefaultAsync(o => o.Id == orderId, cancellationToken);
                if (tracked is null
                    || tracked.Status != OrderStatus.Pending
                    || tracked.PaymentMethod == PaymentMethod.COD
                    || tracked.PaymentExpiresAtUtc is not DateTime deadline
                    || NormalizeUtc(deadline) > nowUtc
                    || tracked.PaymentStatus is not (PaymentStatus.Unpaid or PaymentStatus.Pending or PaymentStatus.Failed))
                {
                    return false;
                }

                tracked.Status = OrderStatus.Cancelled;
                tracked.PaymentStatus = PaymentStatus.Failed;
                order = tracked;
            }

            // Hoàn kho (ghi StockLog CancelReturn) trong cùng transaction.
            await _stock.ReturnOnCancelAsync(order, PerformedBy, userId: null);

            // ISSUE-DB-018: TimesUsed dẫn xuất từ các đơn chưa Cancelled; reconcile trong cùng tx
            // để trả lượt coupon nguyên tử và tự sửa counter lệch, idempotent.
            if (!string.IsNullOrWhiteSpace(order.CouponCode))
                await CouponUsageReconciler.ReconcileCouponAsync(_db, order.CouponCode, cancellationToken);

            // Retire mọi giao dịch cổng thanh toán còn Pending của đơn (MoMo QR/phiên chờ).
            if (relational)
            {
                await _db.PaymentTransactions
                    .Where(t => t.OrderId == orderId && t.Status == PaymentTransactionStatus.Pending)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(t => t.Status, PaymentTransactionStatus.Failed)
                        .SetProperty(t => t.CompletedAt, (DateTime?)nowUtc)
                        .SetProperty(t => t.Note, PaymentTransactionExpiryNote), cancellationToken);
            }
            else
            {
                var pendingTxs = await _db.PaymentTransactions
                    .Where(t => t.OrderId == orderId && t.Status == PaymentTransactionStatus.Pending)
                    .ToListAsync(cancellationToken);
                foreach (var pending in pendingTxs)
                {
                    pending.Status = PaymentTransactionStatus.Failed;
                    pending.CompletedAt = nowUtc;
                    pending.Note = PaymentTransactionExpiryNote;
                }
            }

            _db.OrderLogs.Add(new OrderLog
            {
                OrderId = orderId,
                PerformedBy = TextLimit.Truncate(PerformedBy, OrderLog.PerformedByMaxLength),
                UserId = null,
                OldStatus = OrderStatus.Pending,
                NewStatus = OrderStatus.Cancelled,
                Note = TextLimit.Truncate(ExpiryLogNote, OrderLog.NoteMaxLength),
                Timestamp = nowUtc
            });

            if (_audit is not null)
            {
                _audit.AddStatusChange(
                    "Order", orderId.ToString(),
                    nameof(OrderStatus.Pending), nameof(OrderStatus.Cancelled),
                    userId: null, userName: PerformedBy);
            }
            else
            {
                _db.AuditLogs.Add(new AuditLog
                {
                    Action = "StatusChange",
                    EntityName = "Order",
                    EntityId = orderId.ToString(),
                    OldValuesJson = JsonSerializer.Serialize(new { Status = nameof(OrderStatus.Pending) }),
                    NewValuesJson = JsonSerializer.Serialize(new { Status = nameof(OrderStatus.Cancelled) }),
                    UserId = null,
                    UserName = TextLimit.Truncate(PerformedBy, AuditLog.UserNameMaxLength),
                    Timestamp = nowUtc
                });
            }

            await _db.SaveChangesAsync(cancellationToken);
            if (tx is not null) await tx.CommitAsync(cancellationToken);
            return true;
        }
        catch
        {
            if (tx is not null) await tx.RollbackAsync(cancellationToken);
            throw;
        }
    }

    private static DateTime NormalizeUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc)
    };
}

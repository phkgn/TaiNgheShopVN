using System.Data;
using Microsoft.EntityFrameworkCore;
using TaiNgheVN.Core;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Core.Pricing;
using TaiNgheVN.Infrastructure.Data;

namespace TaiNgheVN.Web.Services;

/// <summary>Kết quả một lần biến động điểm (kèm phần đã ghi/trấn công nợ).</summary>
public sealed record PointsMutationResult(
    int RequestedPoints,
    int PointsDelta,
    int DebtDelta,
    int BalanceAfter,
    int DebtAfter,
    bool AlreadyRecorded);

/// <summary>
/// Điểm danh duy nhất cho thay đổi MembershipPoints/PointsDebt: ghi ledger PointTransactions
/// theo reference idempotent và không bỏ mất phần thu hồi vượt số dư.
/// Trên provider quan hệ, biến động được áp bằng conditional UPDATE nguyên tử
/// (so khớp MembershipPoints/PointsDebt cũ) kèm retry, không dựa vào giá trị AppUser
/// caller đã đọc trước đó — tránh lost update khi Delivered/Approve đồng thời.
/// </summary>
public class MembershipPointsService
{
    private const int MaxConcurrencyRetries = 64;
    private readonly AppDbContext _db;

    public MembershipPointsService(AppDbContext db) => _db = db;

    private sealed record PointsState(int MembershipPoints, int PointsDebt);
    private readonly record struct PlannedDelta(int PointsDelta, int DebtDelta);

    /// <summary>
    /// Cộng điểm khi đơn chuyển Delivered: ưu tiên trấn công nợ trước khi cộng vào ví.
    /// Idempotent theo reference Order#{orderId}:Earned.
    /// </summary>
    public async Task<PointsMutationResult?> EarnForDeliveredOrderAsync(AppUser buyer, Order order, string? performedBy)
    {
        ArgumentNullException.ThrowIfNull(buyer);
        ArgumentNullException.ThrowIfNull(order);
        var requested = Math.Max(0, order.PointsEarned);
        if (requested == 0) return null;

        var reference = OrderPointsPresentation.EarnedReference(order.Id);
        return await ApplyMutationAsync(
            buyer,
            order,
            reference,
            requested,
            PointTransactionType.Earned,
            returnRequestId: null,
            performedBy,
            planner: state =>
            {
                var (debtSettled, balanceCredited) = OrderMath.SplitEarnedPoints(requested, state.PointsDebt);
                return new PlannedDelta(balanceCredited, -debtSettled);
            },
            noteFactory: result => result.DebtDelta < 0
                ? $"Tích điểm đơn #{order.Id} (+{result.PointsDelta}), trấn nợ {-result.DebtDelta} điểm"
                : $"Tích điểm đơn #{order.Id} (+{result.PointsDelta})");
    }

    /// <summary>
    /// Thu hồi điểm khi duyệt đổi trả: trừ tối đa số dư, phần thiếu ghi công nợ PointsDebt.
    /// Idempotent theo reference Return#{returnRequestId}:Revoked.
    /// </summary>
    public async Task<PointsMutationResult?> RevokeForReturnAsync(
        AppUser buyer,
        int revoke,
        Order order,
        int returnRequestId,
        string? performedBy)
    {
        ArgumentNullException.ThrowIfNull(buyer);
        ArgumentNullException.ThrowIfNull(order);
        var requested = Math.Max(0, revoke);
        if (requested == 0) return null;

        var reference = $"Return#{returnRequestId}:Revoked";
        return await ApplyMutationAsync(
            buyer,
            order,
            reference,
            requested,
            PointTransactionType.Revoked,
            returnRequestId,
            performedBy,
            planner: state =>
            {
                var (collected, debtAdded) = OrderMath.SplitRevokedPoints(requested, state.MembershipPoints);
                return new PlannedDelta(-collected, debtAdded);
            },
            noteFactory: result => result.DebtDelta > 0
                ? $"Thu hồi điểm đổi trả #{returnRequestId} ({result.PointsDelta}), ghi nợ {result.DebtDelta} điểm"
                : $"Thu hồi điểm đổi trả #{returnRequestId} ({result.PointsDelta})");
    }

    private async Task<PointsMutationResult?> ApplyMutationAsync(
        AppUser buyer,
        Order order,
        string reference,
        int requested,
        PointTransactionType type,
        int? returnRequestId,
        string? performedBy,
        Func<PointsState, PlannedDelta> planner,
        Func<PointsMutationResult, string> noteFactory)
    {
        if (!_db.Database.IsRelational())
            return await ApplyTrackedAsync(buyer, order, reference, requested, type, returnRequestId, performedBy, planner, noteFactory);

        // Nếu caller đã mở transaction (Orders UpdateStatus / Returns Approve) thì tham gia
        // cùng transaction đó; nếu không, tự mở transaction để UPDATE điểm và ledger
        // được commit/rollback như một đơn vị nguyên tử.
        var ownsTransaction = _db.Database.CurrentTransaction is null;
        await using var tx = ownsTransaction
            ? await _db.Database.BeginTransactionAsync(IsolationLevel.Serializable)
            : null;

        // Lỗi giữa chừng: await using tx tự rollback khi dispose (nếu service sở hữu transaction).
        var existing = await _db.PointTransactions.AsNoTracking()
            .FirstOrDefaultAsync(t => t.Reference == reference);
        if (existing is not null)
        {
            if (ownsTransaction) await tx!.CommitAsync();
            return ToResult(existing, alreadyRecorded: true);
        }

        var applied = await TryApplyConditionalUpdateAsync(buyer.Id, planner);
        if (applied is null)
        {
            if (ownsTransaction) await tx!.CommitAsync();
            return null;
        }

        var (before, after) = applied.Value;
        var result = new PointsMutationResult(
            requested,
            after.MembershipPoints - before.MembershipPoints,
            after.PointsDebt - before.PointsDebt,
            after.MembershipPoints,
            after.PointsDebt,
            AlreadyRecorded: false);

        var entry = new PointTransaction
        {
            UserId = buyer.Id,
            OrderId = order.Id,
            ReturnRequestId = returnRequestId,
            Type = type,
            Reference = TextLimit.Truncate(reference, PointTransaction.ReferenceMaxLength),
            RequestedPoints = requested,
            PointsDelta = result.PointsDelta,
            DebtDelta = result.DebtDelta,
            BalanceAfter = result.BalanceAfter,
            DebtAfter = result.DebtAfter,
            CreatedAt = DateTime.UtcNow,
            PerformedBy = performedBy is null ? null : TextLimit.Truncate(performedBy, PointTransaction.PerformedByMaxLength),
            Note = TextLimit.Truncate(noteFactory(result), PointTransaction.NoteMaxLength)
        };
        _db.PointTransactions.Add(entry);

        // Caller có thể đã load AppUser trước khi UPDATE nguyên tử chạy; đồng bộ lại
        // entity tracked để SaveChanges không ghi đè giá trị cũ và caller đọc đúng số dư.
        var trackedBuyer = _db.Entry(buyer);
        if (trackedBuyer.State != EntityState.Detached)
            await trackedBuyer.ReloadAsync();

        if (ownsTransaction)
        {
            await _db.SaveChangesAsync();
            await tx!.CommitAsync();
        }

        return ToResult(entry, alreadyRecorded: false);
    }

    /// <summary>
    /// Conditional UPDATE nguyên tử: đọc snapshot hiện tại trong DB, tính delta từ chính
    /// snapshot đó, rồi UPDATE ... WHERE MembershipPoints = @old AND PointsDebt = @oldDebt.
    /// Nếu một request khác vừa ghi (0 dòng bị ảnh hưởng) thì đọc lại và thử lại.
    /// </summary>
    private async Task<(PointsState Before, PointsState After)?> TryApplyConditionalUpdateAsync(
        string userId,
        Func<PointsState, PlannedDelta> planner)
    {
        for (var attempt = 0; attempt < MaxConcurrencyRetries; attempt++)
        {
            var before = await _db.Users.AsNoTracking()
                .Where(u => u.Id == userId)
                .Select(u => new PointsState(u.MembershipPoints, u.PointsDebt))
                .FirstOrDefaultAsync();
            if (before is null) return null;

            var delta = planner(before);
            var afterBalance = Math.Max(0, before.MembershipPoints + delta.PointsDelta);
            var afterDebt = Math.Max(0, before.PointsDebt + delta.DebtDelta);

            var updated = await _db.Users
                .Where(u => u.Id == userId
                    && u.MembershipPoints == before.MembershipPoints
                    && u.PointsDebt == before.PointsDebt)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(u => u.MembershipPoints, afterBalance)
                    .SetProperty(u => u.PointsDebt, afterDebt));

            if (updated == 1)
                return (before, new PointsState(afterBalance, afterDebt));
        }

        throw new DbUpdateConcurrencyException(
            $"Không thể cập nhật điểm thành viên cho người dùng {userId} sau {MaxConcurrencyRetries} lần thử do tranh chấp đồng thời.");
    }

    /// <summary>Fallback cho provider không phải quan hệ (ví dụ InMemory trong unit test).</summary>
    private async Task<PointsMutationResult?> ApplyTrackedAsync(
        AppUser buyer,
        Order order,
        string reference,
        int requested,
        PointTransactionType type,
        int? returnRequestId,
        string? performedBy,
        Func<PointsState, PlannedDelta> planner,
        Func<PointsMutationResult, string> noteFactory)
    {
        var existing = await _db.PointTransactions.AsNoTracking()
            .FirstOrDefaultAsync(t => t.Reference == reference);
        if (existing is not null)
            return ToResult(existing, alreadyRecorded: true);

        var before = new PointsState(buyer.MembershipPoints, buyer.PointsDebt);
        var delta = planner(before);
        buyer.MembershipPoints = Math.Max(0, before.MembershipPoints + delta.PointsDelta);
        buyer.PointsDebt = Math.Max(0, before.PointsDebt + delta.DebtDelta);

        var result = new PointsMutationResult(
            requested,
            buyer.MembershipPoints - before.MembershipPoints,
            buyer.PointsDebt - before.PointsDebt,
            buyer.MembershipPoints,
            buyer.PointsDebt,
            AlreadyRecorded: false);

        var entry = new PointTransaction
        {
            UserId = buyer.Id,
            OrderId = order.Id,
            ReturnRequestId = returnRequestId,
            Type = type,
            Reference = TextLimit.Truncate(reference, PointTransaction.ReferenceMaxLength),
            RequestedPoints = requested,
            PointsDelta = result.PointsDelta,
            DebtDelta = result.DebtDelta,
            BalanceAfter = result.BalanceAfter,
            DebtAfter = result.DebtAfter,
            CreatedAt = DateTime.UtcNow,
            PerformedBy = performedBy is null ? null : TextLimit.Truncate(performedBy, PointTransaction.PerformedByMaxLength),
            Note = TextLimit.Truncate(noteFactory(result), PointTransaction.NoteMaxLength)
        };
        _db.PointTransactions.Add(entry);
        return ToResult(entry, alreadyRecorded: false);
    }

    private static PointsMutationResult ToResult(PointTransaction entry, bool alreadyRecorded) => new(
        entry.RequestedPoints,
        entry.PointsDelta,
        entry.DebtDelta,
        entry.BalanceAfter,
        entry.DebtAfter,
        alreadyRecorded);
}

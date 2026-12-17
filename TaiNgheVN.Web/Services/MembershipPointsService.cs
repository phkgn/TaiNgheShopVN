using Microsoft.EntityFrameworkCore;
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
/// </summary>
public class MembershipPointsService
{
    private readonly AppDbContext _db;

    public MembershipPointsService(AppDbContext db) => _db = db;

    /// <summary>
    /// Cộng điểm khi đơn chuyển Delivered: ưu tiên trấn công nợ trước khi cộng vào ví.
    /// Idempotent theo reference Order#{orderId}:Earned.
    /// </summary>
    public async Task<PointsMutationResult?> EarnForDeliveredOrderAsync(AppUser buyer, Order order, string? performedBy)
    {
        var requested = Math.Max(0, order.PointsEarned);
        if (requested == 0) return null;

        var reference = $"Order#{order.Id}:Earned";
        var existing = await _db.PointTransactions.AsNoTracking()
            .FirstOrDefaultAsync(t => t.Reference == reference);
        if (existing is not null)
            return ToResult(existing, alreadyRecorded: true);

        var (debtSettled, balanceCredited) = OrderMath.SplitEarnedPoints(requested, buyer.PointsDebt);
        buyer.PointsDebt = Math.Max(0, buyer.PointsDebt - debtSettled);
        buyer.MembershipPoints += balanceCredited;

        var entry = new PointTransaction
        {
            UserId = buyer.Id,
            OrderId = order.Id,
            Type = PointTransactionType.Earned,
            Reference = reference,
            RequestedPoints = requested,
            PointsDelta = balanceCredited,
            DebtDelta = -debtSettled,
            BalanceAfter = buyer.MembershipPoints,
            DebtAfter = buyer.PointsDebt,
            CreatedAt = DateTime.UtcNow,
            PerformedBy = performedBy,
            Note = debtSettled > 0
                ? $"Tích điểm đơn #{order.Id} (+{balanceCredited}), trấn nợ {debtSettled} điểm"
                : $"Tích điểm đơn #{order.Id} (+{balanceCredited})"
        };
        _db.PointTransactions.Add(entry);
        return ToResult(entry, alreadyRecorded: false);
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
        var requested = Math.Max(0, revoke);
        if (requested == 0) return null;

        var reference = $"Return#{returnRequestId}:Revoked";
        var existing = await _db.PointTransactions.AsNoTracking()
            .FirstOrDefaultAsync(t => t.Reference == reference);
        if (existing is not null)
            return ToResult(existing, alreadyRecorded: true);

        var (collected, debtAdded) = OrderMath.SplitRevokedPoints(requested, buyer.MembershipPoints);
        buyer.MembershipPoints = Math.Max(0, buyer.MembershipPoints - collected);
        buyer.PointsDebt = Math.Max(0, buyer.PointsDebt + debtAdded);

        var entry = new PointTransaction
        {
            UserId = buyer.Id,
            OrderId = order.Id,
            ReturnRequestId = returnRequestId,
            Type = PointTransactionType.Revoked,
            Reference = reference,
            RequestedPoints = requested,
            PointsDelta = -collected,
            DebtDelta = debtAdded,
            BalanceAfter = buyer.MembershipPoints,
            DebtAfter = buyer.PointsDebt,
            CreatedAt = DateTime.UtcNow,
            PerformedBy = performedBy,
            Note = debtAdded > 0
                ? $"Thu hồi điểm đổi trả #{returnRequestId} (-{collected}), ghi nợ {debtAdded} điểm"
                : $"Thu hồi điểm đổi trả #{returnRequestId} (-{collected})"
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
using System.Data;
using Microsoft.EntityFrameworkCore;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Infrastructure.Data;

namespace TaiNgheVN.Web.Services;

/// <summary>Một dòng lệch counter được phát hiện/sửa bởi reconciler.</summary>
public sealed record CouponUsageDrift(int CouponId, string Code, int OldTimesUsed, int NewTimesUsed);

/// <summary>
/// ISSUE-DB-018: <c>Coupon.TimesUsed</c> là counter dẫn xuất; nguồn chuẩn duy nhất là
/// các <c>Orders</c> chưa <c>Cancelled</c> có <c>CouponCode</c> chuẩn hoá
/// (<see cref="Coupon.NormalizeCode"/> — trim + upper).
/// Reconciler tính lại counter trong transaction (Serializable khi tự mở) và ghi bằng
/// ExecuteUpdate để không ghi đè increment/decrement nguyên tử của checkout/cancel.
/// </summary>
public static class CouponUsageReconciler
{
    public static async Task<IReadOnlyList<CouponUsageDrift>> ReconcileAsync(
        AppDbContext db,
        CancellationToken ct = default)
        => await ReconcileCoreAsync(db, onlyNormalizedCode: null, ct);

    public static async Task<CouponUsageDrift?> ReconcileCouponAsync(
        AppDbContext db,
        string? code,
        CancellationToken ct = default)
    {
        var normalized = Coupon.NormalizeCode(code);
        if (normalized.Length == 0) return null;
        var changes = await ReconcileCoreAsync(db, normalized, ct);
        return changes.Count == 0 ? null : changes[0];
    }

    private static async Task<IReadOnlyList<CouponUsageDrift>> ReconcileCoreAsync(
        AppDbContext db,
        string? onlyNormalizedCode,
        CancellationToken ct)
    {
        var relational = db.Database.IsRelational();
        var ownsTx = relational && db.Database.CurrentTransaction is null;
        await using var tx = ownsTx
            ? await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct)
            : null;
        try
        {
            // Gom theo CouponCode gốc trên DB rồi chuẩn hoá trong bộ nhớ để tránh khác biệt
            // collation/upper giữa các provider (SQLite/SQL Server/InMemory).
            var rawCounts = await db.Orders.AsNoTracking()
                .Where(o => o.Status != OrderStatus.Cancelled
                    && o.CouponCode != null && o.CouponCode != "")
                .GroupBy(o => o.CouponCode!)
                .Select(g => new { Code = g.Key, Count = g.Count() })
                .ToListAsync(ct);
            var usageByCode = rawCounts
                .GroupBy(x => Coupon.NormalizeCode(x.Code))
                .ToDictionary(g => g.Key, g => g.Sum(x => x.Count));

            var coupons = await db.Coupons.AsNoTracking()
                .Select(c => new { c.Id, c.Code, c.TimesUsed })
                .ToListAsync(ct);

            var changes = new List<CouponUsageDrift>();
            foreach (var coupon in coupons)
            {
                var normalized = Coupon.NormalizeCode(coupon.Code);
                if (normalized.Length == 0) continue;
                if (onlyNormalizedCode is not null && normalized != onlyNormalizedCode) continue;
                var target = usageByCode.GetValueOrDefault(normalized, 0);
                if (coupon.TimesUsed == target) continue;
                changes.Add(new CouponUsageDrift(coupon.Id, coupon.Code, coupon.TimesUsed, target));
            }

            if (changes.Count == 0)
            {
                if (tx is not null) await tx.CommitAsync(ct);
                return changes;
            }

            if (relational)
            {
                foreach (var change in changes)
                {
                    var couponId = change.CouponId;
                    var target = change.NewTimesUsed;
                    await db.Coupons
                        .Where(c => c.Id == couponId)
                        .ExecuteUpdateAsync(s => s.SetProperty(c => c.TimesUsed, target), ct);

                    // Nếu caller đang track coupon này, đồng bộ để SaveChanges sau đó không ghi đè.
                    var tracked = db.ChangeTracker.Entries<Coupon>()
                        .FirstOrDefault(e => e.Entity.Id == couponId);
                    if (tracked is not null)
                        tracked.Entity.TimesUsed = target;
                }
            }
            else
            {
                foreach (var change in changes)
                {
                    var coupon = await db.Coupons.FindAsync(new object[] { change.CouponId }, ct);
                    if (coupon is not null) coupon.TimesUsed = change.NewTimesUsed;
                }
                await db.SaveChangesAsync(ct);
            }

            if (tx is not null) await tx.CommitAsync(ct);
            return changes;
        }
        catch
        {
            if (tx is not null) await tx.RollbackAsync(ct);
            throw;
        }
    }
}

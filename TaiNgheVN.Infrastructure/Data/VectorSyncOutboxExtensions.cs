using System.Globalization;
using TaiNgheVN.Core.Entities;

namespace TaiNgheVN.Infrastructure.Data;

public static class VectorSyncOutboxExtensions
{
    public static VectorSyncOutbox EnqueueVectorSync(
        this AppDbContext db,
        VectorSyncEntityType entityType,
        string entityId,
        VectorSyncAction action,
        DateTime? occurredAtUtc = null)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (string.IsNullOrWhiteSpace(entityId))
            throw new ArgumentException("Entity id must not be empty or whitespace.", nameof(entityId));

        var entry = new VectorSyncOutbox
        {
            EntityType = entityType,
            EntityId = entityId.Trim(),
            Action = action,
            OccurredAtUtc = occurredAtUtc.HasValue ? NormalizeToUtc(occurredAtUtc.Value) : DateTime.UtcNow,
            Status = VectorSyncStatus.Pending
        };
        db.VectorSyncOutbox.Add(entry);
        return entry;
    }

    public static VectorSyncOutbox EnqueueProductSync(
        this AppDbContext db,
        int productId,
        VectorSyncAction action = VectorSyncAction.Upsert)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (productId <= 0)
            throw new ArgumentOutOfRangeException(nameof(productId), productId, "Product id must be greater than zero.");

        return db.EnqueueVectorSync(
            VectorSyncEntityType.Product,
            productId.ToString(CultureInfo.InvariantCulture),
            action);
    }

    public static VectorSyncOutbox EnqueuePolicySync(
        this AppDbContext db,
        string policySlug,
        VectorSyncAction action = VectorSyncAction.Upsert)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (string.IsNullOrWhiteSpace(policySlug))
            throw new ArgumentException("Policy slug must not be empty or whitespace.", nameof(policySlug));

        return db.EnqueueVectorSync(VectorSyncEntityType.Policy, policySlug, action);
    }

    private static DateTime NormalizeToUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc)
    };
}

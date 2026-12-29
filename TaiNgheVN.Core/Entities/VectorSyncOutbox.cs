namespace TaiNgheVN.Core.Entities;

public enum VectorSyncEntityType
{
    Product = 0,
    Policy = 1
}

public enum VectorSyncAction
{
    Upsert = 0,
    Delete = 1
}

public enum VectorSyncStatus
{
    Pending = 0,
    Processing = 1,
    Completed = 2,
    DeadLetter = 3
}

public class VectorSyncOutbox
{
    public const int EntityTypeMaxLength = 20;
    public const int EntityIdMaxLength = 100;
    public const int ActionMaxLength = 20;
    public const int StatusMaxLength = 20;
    public const int HashMaxLength = 64;
    public const int LastErrorMaxLength = 1000;

    public long Id { get; set; }
    public VectorSyncEntityType EntityType { get; set; } = VectorSyncEntityType.Product;
    public string EntityId { get; set; } = string.Empty;
    public VectorSyncAction Action { get; set; } = VectorSyncAction.Upsert;
    public string? ContentHash { get; set; }
    public string? MetadataHash { get; set; }
    public DateTime OccurredAtUtc { get; set; } = DateTime.UtcNow;
    public VectorSyncStatus Status { get; set; } = VectorSyncStatus.Pending;
    public int RetryCount { get; set; }
    public DateTime? LockedUntilUtc { get; set; }
    public DateTime? NextRetryAtUtc { get; set; }
    public string? LastError { get; set; }
}

public class VectorSyncCheckpoint
{
    public const string InitialIndexingName = "initial-indexing";
    public const int NameMaxLength = 100;

    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public DateTime StartedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime? CompletedAtUtc { get; set; }
}

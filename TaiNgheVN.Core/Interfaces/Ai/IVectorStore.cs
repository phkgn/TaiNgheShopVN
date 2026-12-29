namespace TaiNgheVN.Core.Interfaces.Ai;

public sealed record VectorPoint(string Id, float[] Vector, IReadOnlyDictionary<string, object?> Payload);

public sealed class VectorSearchFilter
{
    public string? Visibility { get; init; }
    public string? DocType { get; init; }
    public bool? IsActive { get; init; }
}

public sealed record VectorSearchResult(string Id, double Score, IReadOnlyDictionary<string, object?> Payload);

public interface IVectorStore
{
    Task EnsureCollectionAsync(CancellationToken cancellationToken = default);
    Task UpsertPointsAsync(IReadOnlyList<VectorPoint> points, CancellationToken cancellationToken = default);
    Task DeletePointsAsync(IReadOnlyList<string> pointIds, CancellationToken cancellationToken = default);
    Task DeleteByEntityAsync(string entityType, string entityId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<VectorSearchResult>> SearchAsync(float[] queryVector, VectorSearchFilter? filter, int limit, double? scoreThreshold = null, CancellationToken cancellationToken = default);
    Task<long> CountAsync(CancellationToken cancellationToken = default);
    Task<bool> IsAvailableAsync(CancellationToken cancellationToken = default);
}

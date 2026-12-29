using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Core.Interfaces.Ai;
using TaiNgheVN.Core.Models;
using TaiNgheVN.Infrastructure.Data;

namespace TaiNgheVN.Web.Services.Ai;

/// <summary>
/// Worker nền đồng bộ VectorSyncOutbox lên Qdrant (tuần tự, lease + retry backoff).
/// Tự khởi tạo Initial Indexing một lần duy nhất (resumable qua outbox), tự phục hồi job
/// bị treo, kiểm tra phiên bản trước khi ghi để không ghi đè dữ liệu mới hơn.
/// Không bao giờ làm crash host khi Ollama/Qdrant/SQLite gặp sự cố tạm thời.
/// </summary>
public sealed class VectorSyncBackgroundService : BackgroundService
{
    private const int MaxJobsPerCycle = 20;

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IOptions<AiAssistantOptions> _options;
    private readonly ILogger<VectorSyncBackgroundService> _logger;

    public VectorSyncBackgroundService(
        IServiceScopeFactory scopeFactory,
        IOptions<AiAssistantOptions> options,
        ILogger<VectorSyncBackgroundService> logger)
    {
        _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? NullLogger<VectorSyncBackgroundService>.Instance;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var opts = _options.Value ?? new AiAssistantOptions();
        if (!opts.EnableBackgroundWorker)
        {
            _logger.LogInformation(
                "VectorSyncBackgroundService bị tắt (AiAssistant:EnableBackgroundWorker=false).");
            return;
        }

        try
        {
            await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return;
        }

        var pollInterval = TimeSpan.FromSeconds(Math.Max(1, opts.EffectiveWorkerPollIntervalSeconds));

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ProcessOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Lỗi khi xử lý hàng đợi đồng bộ vector; sẽ thử lại ở chu kỳ sau.");
            }

            try
            {
                await Task.Delay(pollInterval, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    public async Task ProcessOnceAsync(CancellationToken cancellationToken = default)
    {
        var opts = _options.Value ?? new AiAssistantOptions();
        using var scope = _scopeFactory.CreateScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<AppDbContext>();
        var builder = services.GetRequiredService<AiDocumentBuilder>();
        var vectorStore = services.GetRequiredService<IVectorStore>();
        var embedding = services.GetRequiredService<IEmbeddingService>();

        await RecoverExpiredLeasesAsync(db, cancellationToken);

        var checkpoint = await db.VectorSyncCheckpoints.AsNoTracking()
            .FirstOrDefaultAsync(c => c.Name == VectorSyncCheckpoint.InitialIndexingName, cancellationToken);
        if (checkpoint is null)
        {
            await CreateInitialIndexingAsync(db, DateTime.UtcNow, cancellationToken);
        }

        await TryCompleteInitialIndexingAsync(db, DateTime.UtcNow, cancellationToken);

        for (var processed = 0; processed < MaxJobsPerCycle; processed++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var job = await ClaimNextJobAsync(db, DateTime.UtcNow, opts, cancellationToken);
            if (job is null)
                break;

            try
            {
                await ProcessJobAsync(db, job, builder, vectorStore, embedding, cancellationToken);
                DetachJob(db, job);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                await TryReleaseClaimedJobAsync(db, job);
                throw;
            }
            catch (Exception ex)
            {
                job.RetryCount = Math.Max(0, job.RetryCount) + 1;
                job.LockedUntilUtc = null;
                job.LastError = Truncate(ex.Message, VectorSyncOutbox.LastErrorMaxLength);

                var maxRetries = opts.EffectiveMaxRetryCount;
                if (job.RetryCount >= maxRetries)
                {
                    job.Status = VectorSyncStatus.DeadLetter;
                    job.NextRetryAtUtc = null;
                }
                else
                {
                    job.Status = VectorSyncStatus.Pending;
                    var backoffSeconds = ComputeBackoffSeconds(job.RetryCount, opts);
                    job.NextRetryAtUtc = DateTime.UtcNow.AddSeconds(backoffSeconds);
                }

                try
                {
                    if (db.Entry(job).State == EntityState.Detached)
                        db.VectorSyncOutbox.Update(job);
                    await db.SaveChangesAsync(cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    await TryReleaseClaimedJobAsync(db, job);
                    throw;
                }

                if (job.Status == VectorSyncStatus.DeadLetter)
                {
                    _logger.LogError(
                        ex,
                        "Đồng bộ vector thất bại vĩnh viễn cho {EntityType}:{EntityId} sau {RetryCount} lần — chuyển sang DeadLetter.",
                        job.EntityType,
                        job.EntityId,
                        job.RetryCount);
                }
                else
                {
                    _logger.LogWarning(
                        ex,
                        "Đồng bộ vector thất bại cho {EntityType}:{EntityId} (lần thử {RetryCount}/{MaxRetries}); thử lại sau {NextRetryAtUtc:O}.",
                        job.EntityType,
                        job.EntityId,
                        job.RetryCount,
                        maxRetries,
                        job.NextRetryAtUtc);
                }

                DetachJob(db, job);
                break;
            }
        }

        await TryCompleteInitialIndexingAsync(db, DateTime.UtcNow, cancellationToken);
    }

    private static async Task RecoverExpiredLeasesAsync(AppDbContext db, CancellationToken cancellationToken)
    {
        var now = DateTime.UtcNow;
        var expiredJobs = await db.VectorSyncOutbox.AsNoTracking()
            .Where(j => j.Status == VectorSyncStatus.Processing
                        && j.LockedUntilUtc != null
                        && j.LockedUntilUtc < now)
            .ToListAsync(cancellationToken);

        if (expiredJobs.Count == 0)
            return;

        foreach (var job in expiredJobs)
        {
            job.Status = VectorSyncStatus.Pending;
            job.LockedUntilUtc = null;
        }

        db.VectorSyncOutbox.UpdateRange(expiredJobs);
        await db.SaveChangesAsync(cancellationToken);
        db.ChangeTracker.Clear();
    }

    private async Task CreateInitialIndexingAsync(
        AppDbContext db,
        DateTime now,
        CancellationToken cancellationToken)
    {
        IDbContextTransaction? transaction = null;
        if (db.Database.IsRelational())
            transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        try
        {
            db.VectorSyncCheckpoints.Add(new VectorSyncCheckpoint
            {
                Name = VectorSyncCheckpoint.InitialIndexingName,
                StartedAtUtc = now,
                CompletedAtUtc = null
            });

            var productIds = await db.Products.AsNoTracking()
                .Select(p => p.Id)
                .ToListAsync(cancellationToken);
            foreach (var productId in productIds)
            {
                if (productId > 0)
                    db.EnqueueProductSync(productId, VectorSyncAction.Upsert);
            }

            foreach (var slug in AiDocumentBuilder.PolicySlugs)
                db.EnqueuePolicySync(slug, VectorSyncAction.Upsert);

            await db.SaveChangesAsync(cancellationToken);
            if (transaction is not null)
                await transaction.CommitAsync(cancellationToken);

            db.ChangeTracker.Clear();
        }
        catch (DbUpdateException ex)
        {
            await TryRollbackAsync(transaction);
            DetachAddedEntries(db);
            _logger.LogInformation(
                ex,
                "Không tạo được checkpoint initial-indexing (có thể instance khác đã tạo); tiếp tục.");
        }
        catch (OperationCanceledException)
        {
            await TryRollbackAsync(transaction);
            DetachAddedEntries(db);
            throw;
        }
        catch
        {
            await TryRollbackAsync(transaction);
            DetachAddedEntries(db);
            throw;
        }
        finally
        {
            if (transaction is not null)
                await transaction.DisposeAsync();
        }
    }

    private static async Task TryCompleteInitialIndexingAsync(
        AppDbContext db,
        DateTime now,
        CancellationToken cancellationToken)
    {
        var checkpoint = await db.VectorSyncCheckpoints.AsNoTracking()
            .FirstOrDefaultAsync(c => c.Name == VectorSyncCheckpoint.InitialIndexingName, cancellationToken);
        if (checkpoint is null || checkpoint.CompletedAtUtc is not null)
            return;

        var hasIncompleteJobs = await db.VectorSyncOutbox.AsNoTracking()
            .AnyAsync(
                j => (j.Status == VectorSyncStatus.Pending || j.Status == VectorSyncStatus.Processing)
                     && j.OccurredAtUtc <= checkpoint.StartedAtUtc.AddSeconds(5),
                cancellationToken);
        if (hasIncompleteJobs)
            return;

        checkpoint.CompletedAtUtc = now;
        db.VectorSyncCheckpoints.Update(checkpoint);
        await db.SaveChangesAsync(cancellationToken);
        db.Entry(checkpoint).State = EntityState.Detached;
    }

    private static async Task<VectorSyncOutbox?> ClaimNextJobAsync(
        AppDbContext db,
        DateTime now,
        AiAssistantOptions opts,
        CancellationToken cancellationToken)
    {
        var leaseUntil = now.AddSeconds(Math.Max(1, opts.EffectiveWorkerLeaseSeconds));

        // Atomic claim loop: skip entities that already have an active Processing job,
        // and transition Pending -> Processing conditionally so two workers cannot claim the same row.
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var candidate = await db.VectorSyncOutbox.AsNoTracking()
                .Where(j => j.Status == VectorSyncStatus.Pending
                            && (j.NextRetryAtUtc == null || j.NextRetryAtUtc <= now)
                            && !db.VectorSyncOutbox.Any(active =>
                                active.Status == VectorSyncStatus.Processing
                                && active.EntityType == j.EntityType
                                && active.EntityId == j.EntityId))
                .OrderBy(j => j.OccurredAtUtc)
                .ThenBy(j => j.Id)
                .FirstOrDefaultAsync(cancellationToken);

            if (candidate is null)
                return null;

            if (db.Database.IsRelational())
            {
                var updated = await db.VectorSyncOutbox
                    .Where(j => j.Id == candidate.Id && j.Status == VectorSyncStatus.Pending)
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(j => j.Status, VectorSyncStatus.Processing)
                        .SetProperty(j => j.LockedUntilUtc, leaseUntil)
                        .SetProperty(j => j.NextRetryAtUtc, (DateTime?)null),
                        cancellationToken);

                if (updated == 0)
                    continue;

                candidate.Status = VectorSyncStatus.Processing;
                candidate.LockedUntilUtc = leaseUntil;
                candidate.NextRetryAtUtc = null;
                db.VectorSyncOutbox.Attach(candidate);
                return candidate;
            }

            candidate.Status = VectorSyncStatus.Processing;
            candidate.LockedUntilUtc = leaseUntil;
            candidate.NextRetryAtUtc = null;
            db.VectorSyncOutbox.Update(candidate);
            await db.SaveChangesAsync(cancellationToken);
            return candidate;
        }

        return null;
    }

    private static async Task ProcessJobAsync(
        AppDbContext db,
        VectorSyncOutbox job,
        AiDocumentBuilder builder,
        IVectorStore vectorStore,
        IEmbeddingService embedding,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (await HasNewerOutboxRowAsync(db, job, cancellationToken))
        {
            MarkCompleted(job);
            await db.SaveChangesAsync(cancellationToken);
            return;
        }

        switch (job.EntityType)
        {
            case VectorSyncEntityType.Product:
                await ProcessProductJobAsync(db, job, builder, vectorStore, embedding, cancellationToken);
                break;
            case VectorSyncEntityType.Policy:
                await ProcessPolicyJobAsync(db, job, builder, vectorStore, embedding, cancellationToken);
                break;
            default:
                MarkCompletedWithError(job, $"Unsupported entity type: {job.EntityType}");
                await db.SaveChangesAsync(cancellationToken);
                break;
        }
    }

    private static async Task ProcessProductJobAsync(
        AppDbContext db,
        VectorSyncOutbox job,
        AiDocumentBuilder builder,
        IVectorStore vectorStore,
        IEmbeddingService embedding,
        CancellationToken cancellationToken)
    {
        if (!int.TryParse(job.EntityId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var productId)
            || productId <= 0)
        {
            MarkCompletedWithError(job, "Invalid product id");
            await db.SaveChangesAsync(cancellationToken);
            return;
        }

        await vectorStore.EnsureCollectionAsync(cancellationToken);

        if (job.Action == VectorSyncAction.Delete)
        {
            await vectorStore.DeleteByEntityAsync("Product", job.EntityId, cancellationToken);
            MarkCompleted(job);
            await db.SaveChangesAsync(cancellationToken);
            return;
        }

        if (job.Action != VectorSyncAction.Upsert)
        {
            MarkCompletedWithError(job, $"Unsupported action: {job.Action}");
            await db.SaveChangesAsync(cancellationToken);
            return;
        }

        var product = await db.Products.AsNoTracking()
            .Include(p => p.Category)
            .Include(p => p.Variants)
            .FirstOrDefaultAsync(p => p.Id == productId, cancellationToken);

        if (product is null || !product.IsActive)
        {
            await vectorStore.DeleteByEntityAsync("Product", job.EntityId, cancellationToken);
            MarkCompleted(job);
            await db.SaveChangesAsync(cancellationToken);
            return;
        }

        var document = builder.BuildProduct(product);
        job.ContentHash = document.ContentHash;
        job.MetadataHash = document.MetadataHash;

        var vector = await embedding.EmbedAsync(document.Text, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        if (await HasNewerOutboxRowAsync(db, job, cancellationToken))
        {
            MarkCompleted(job);
            await db.SaveChangesAsync(cancellationToken);
            return;
        }

        await vectorStore.UpsertPointsAsync(
            new[] { new VectorPoint(document.PointId, vector, document.Payload) },
            cancellationToken);

        MarkCompleted(job);
        await db.SaveChangesAsync(cancellationToken);
    }

    private static async Task ProcessPolicyJobAsync(
        AppDbContext db,
        VectorSyncOutbox job,
        AiDocumentBuilder builder,
        IVectorStore vectorStore,
        IEmbeddingService embedding,
        CancellationToken cancellationToken)
    {
        var slug = (job.EntityId ?? string.Empty).Trim();
        if (slug.Length == 0)
        {
            MarkCompletedWithError(job, "Invalid policy slug");
            await db.SaveChangesAsync(cancellationToken);
            return;
        }

        await vectorStore.EnsureCollectionAsync(cancellationToken);

        if (job.Action == VectorSyncAction.Delete)
        {
            await vectorStore.DeleteByEntityAsync("Policy", slug, cancellationToken);
            MarkCompleted(job);
            await db.SaveChangesAsync(cancellationToken);
            return;
        }

        if (job.Action != VectorSyncAction.Upsert)
        {
            MarkCompletedWithError(job, $"Unsupported action: {job.Action}");
            await db.SaveChangesAsync(cancellationToken);
            return;
        }

        var policy = builder.BuildPolicy(slug);
        if (policy.Chunks.Count == 0)
        {
            await vectorStore.DeleteByEntityAsync("Policy", slug, cancellationToken);
            MarkCompleted(job);
            await db.SaveChangesAsync(cancellationToken);
            return;
        }

        job.ContentHash = AiDocumentBuilder.ComputePolicyContentHash(policy);
        job.MetadataHash = AiDocumentBuilder.ComputePolicyMetadataHash(policy);

        var chunkTexts = policy.Chunks.Select(c => c.Text).ToList();
        var vectors = await embedding.EmbedBatchAsync(chunkTexts, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        if (vectors is null || vectors.Count != policy.Chunks.Count)
        {
            throw new InvalidOperationException(
                $"Embedding batch trả về {vectors?.Count ?? 0} vector cho {policy.Chunks.Count} chunk chính sách '{policy.Slug}'.");
        }

        if (await HasNewerOutboxRowAsync(db, job, cancellationToken))
        {
            MarkCompleted(job);
            await db.SaveChangesAsync(cancellationToken);
            return;
        }

        await vectorStore.DeleteByEntityAsync("Policy", policy.Slug, cancellationToken);

        var points = new List<VectorPoint>(policy.Chunks.Count);
        for (var i = 0; i < policy.Chunks.Count; i++)
        {
            var chunk = policy.Chunks[i];
            points.Add(new VectorPoint(chunk.PointId, vectors[i], chunk.Payload));
        }

        await vectorStore.UpsertPointsAsync(points, cancellationToken);

        MarkCompleted(job);
        await db.SaveChangesAsync(cancellationToken);
    }

    private static Task<bool> HasNewerOutboxRowAsync(
        AppDbContext db,
        VectorSyncOutbox job,
        CancellationToken cancellationToken)
        => db.VectorSyncOutbox.AsNoTracking().AnyAsync(
            j => j.EntityType == job.EntityType
                 && j.EntityId == job.EntityId
                 && j.Id > job.Id,
            cancellationToken);

    private static void MarkCompleted(VectorSyncOutbox job)
    {
        job.Status = VectorSyncStatus.Completed;
        job.LastError = null;
        job.LockedUntilUtc = null;
        job.NextRetryAtUtc = null;
    }

    private static void MarkCompletedWithError(VectorSyncOutbox job, string error)
    {
        job.Status = VectorSyncStatus.Completed;
        job.LastError = Truncate(error, VectorSyncOutbox.LastErrorMaxLength);
        job.LockedUntilUtc = null;
        job.NextRetryAtUtc = null;
    }

    private static async Task TryReleaseClaimedJobAsync(AppDbContext db, VectorSyncOutbox job)
    {
        try
        {
            job.Status = VectorSyncStatus.Pending;
            job.LockedUntilUtc = null;
            job.NextRetryAtUtc = null;
            if (db.Entry(job).State == EntityState.Detached)
                db.VectorSyncOutbox.Update(job);
            await db.SaveChangesAsync(CancellationToken.None);
        }
        catch
        {
            // Best-effort; lease recovery will pick the job up after LockedUntilUtc expires.
        }
    }

    private static void DetachJob(AppDbContext db, VectorSyncOutbox job)
    {
        var entry = db.Entry(job);
        if (entry.State != EntityState.Detached)
            entry.State = EntityState.Detached;
    }

    private static int ComputeBackoffSeconds(int retryCount, AiAssistantOptions opts)
    {
        // Chuỗi backoff giãn rộng (15s, 30s, 60s, 180s, 300s) để chịu được sự cố Ollama/Qdrant vài phút
        // thay vì đẩy sớm sang DeadLetter chỉ sau 34 giây.
        var schedule = retryCount switch
        {
            <= 1 => 15,
            2 => 30,
            3 => 60,
            4 => 180,
            _ => 300
        };
        var maxBackoff = Math.Max(1, opts.EffectiveMaxRetryBackoffSeconds);
        return Math.Max(1, Math.Min(schedule, maxBackoff));
    }

    private static string Truncate(string? value, int maxLength)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;
        return value.Length <= maxLength ? value : value[..maxLength];
    }

    private static async Task TryRollbackAsync(IDbContextTransaction? transaction)
    {
        if (transaction is null)
            return;
        try
        {
            await transaction.RollbackAsync(CancellationToken.None);
        }
        catch
        {
            // Transaction may already be rolled back/disposed; nothing else to do.
        }
    }

    private static void DetachAddedEntries(AppDbContext db)
    {
        foreach (var entry in db.ChangeTracker.Entries()
                     .Where(e => e.State == EntityState.Added)
                     .ToList())
        {
            entry.State = EntityState.Detached;
        }
    }
}

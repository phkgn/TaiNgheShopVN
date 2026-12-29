using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Infrastructure.Data;

namespace TaiNgheVN.Web.Services.Ai;

/// <summary>
/// Hàng đợi tác vụ re-index toàn bộ sản phẩm/chính sách vào VectorSyncOutbox (dùng cho
/// endpoint Admin Re-index ở giai đoạn sau). Transaction nguyên tử cho toàn bộ batch.
/// </summary>
public sealed class VectorIndexingService
{
    private readonly AppDbContext _db;

    public VectorIndexingService(AppDbContext db)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
    }

    public async Task<int> EnqueueFullReindexAsync(CancellationToken cancellationToken = default)
    {
        IDbContextTransaction? transaction = null;
        if (_db.Database.IsRelational())
            transaction = await _db.Database.BeginTransactionAsync(cancellationToken);

        try
        {
            var jobCount = 0;

            var productIds = await _db.Products.AsNoTracking()
                .Select(p => p.Id)
                .ToListAsync(cancellationToken);
            foreach (var productId in productIds)
            {
                if (productId <= 0) continue;
                _db.EnqueueProductSync(productId, VectorSyncAction.Upsert);
                jobCount++;
            }

            foreach (var slug in AiDocumentBuilder.PolicySlugs)
            {
                _db.EnqueuePolicySync(slug, VectorSyncAction.Upsert);
                jobCount++;
            }

            await _db.SaveChangesAsync(cancellationToken);
            if (transaction is not null)
                await transaction.CommitAsync(cancellationToken);

            return jobCount;
        }
        catch
        {
            if (transaction is not null)
            {
                try
                {
                    await transaction.RollbackAsync(CancellationToken.None);
                }
                catch
                {
                    // Ignore rollback failure; original exception is more actionable.
                }
            }
            throw;
        }
        finally
        {
            if (transaction is not null)
                await transaction.DisposeAsync();
        }
    }

    public async Task<int> EnqueuePolicyReindexAsync(CancellationToken cancellationToken = default)
    {
        IDbContextTransaction? transaction = null;
        if (_db.Database.IsRelational())
            transaction = await _db.Database.BeginTransactionAsync(cancellationToken);

        try
        {
            var jobCount = 0;
            foreach (var slug in AiDocumentBuilder.PolicySlugs)
            {
                _db.EnqueuePolicySync(slug, VectorSyncAction.Upsert);
                jobCount++;
            }

            await _db.SaveChangesAsync(cancellationToken);
            if (transaction is not null)
                await transaction.CommitAsync(cancellationToken);

            return jobCount;
        }
        catch
        {
            if (transaction is not null)
            {
                try
                {
                    await transaction.RollbackAsync(CancellationToken.None);
                }
                catch
                {
                    // Ignore rollback failure; original exception is more actionable.
                }
            }
            throw;
        }
        finally
        {
            if (transaction is not null)
                await transaction.DisposeAsync();
        }
    }
}

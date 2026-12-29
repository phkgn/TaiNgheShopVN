using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Core.Interfaces.Ai;
using TaiNgheVN.Core.Models;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Web.Services.Ai;

namespace TaiNgheVN.Tests;

public class HybridProductRetrievalPushdownTests
{
    private sealed class UnavailableVectorStore : IVectorStore
    {
        public Task<bool> IsAvailableAsync(CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task EnsureCollectionAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task UpsertPointsAsync(IReadOnlyList<VectorPoint> points, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DeletePointsAsync(IReadOnlyList<string> pointIds, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DeleteByEntityAsync(string docType, string entityId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<VectorSearchResult>> SearchAsync(float[] queryVector, VectorSearchFilter? filter = null, int limit = 8, double? minScore = null, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<VectorSearchResult>>(Array.Empty<VectorSearchResult>());
        public Task<long> CountAsync(CancellationToken cancellationToken = default) => Task.FromResult(0L);
    }

    private sealed class DummyEmbeddingService : IEmbeddingService
    {
        public string Model => "dummy";
        public int Dimensions => 1024;
        public Task<bool> IsAvailableAsync(CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task<float[]> EmbedAsync(string text, CancellationToken cancellationToken = default)
            => Task.FromResult(new float[1024]);
        public Task<IReadOnlyList<float[]>> EmbedBatchAsync(IReadOnlyList<string> texts, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<float[]>>(texts.Select(_ => new float[1024]).ToList());
    }

    [Fact]
    public async Task SearchProductsAsync_PushesFiltersBeforeTake60_FindsAffordableItemsBeyondFirst60()
    {
        await using var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();
        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(conn).Options;
        await using var db = new AppDbContext(options);
        await db.Database.MigrateAsync();

        var iemCategory = new Category { Name = "Tai nghe IEM" };
        db.Categories.Add(iemCategory);
        await db.SaveChangesAsync();

        // Seed 65 expensive IEMs first (above 3M budget)
        for (var i = 1; i <= 65; i++)
        {
            db.Products.Add(new Product
            {
                Name = $"Tai nghe IEM Flagship #{i}",
                Brand = "FlagshipBrand",
                CategoryId = iemCategory.Id,
                Price = 6_000_000 + i * 10_000,
                Stock = 10,
                IsActive = true
            });
        }

        // Seed 3 affordable IEMs AFTER index 65 (would have been cut off by Take(60) before SQL pushdown)
        db.Products.AddRange(
            new Product
            {
                Name = "Tai nghe IEM Budget One",
                Brand = "Moondrop",
                CategoryId = iemCategory.Id,
                Price = 1_500_000,
                Stock = 8,
                IsActive = true
            },
            new Product
            {
                Name = "Tai nghe IEM Budget Variant",
                Brand = "Truthear",
                CategoryId = iemCategory.Id,
                Price = 4_000_000,
                Stock = 0,
                IsActive = true,
                Variants = new List<ProductVariant>
                {
                    new() { Color = "Đen", OptionName = "Tiêu chuẩn", PriceType = "fixed", Price = 2_200_000, Stock = 5, SKU = "IEM-B-2", IsActive = true },
                    new() { Color = "Bạc", OptionName = "Pro", PriceType = "fixed", Price = 5_000_000, Stock = 0, SKU = "IEM-B-2P", IsActive = true }
                }
            },
            new Product
            {
                Name = "Tai nghe IEM Split Trap",
                Brand = "TrapBrand",
                CategoryId = iemCategory.Id,
                Price = 4_000_000,
                Stock = 0,
                IsActive = true,
                Variants = new List<ProductVariant>
                {
                    // Cheap variant out of stock, expensive variant in stock => MUST be excluded!
                    new() { Color = "Đen", OptionName = "Rẻ", PriceType = "fixed", Price = 1_000_000, Stock = 0, SKU = "TRAP-1", IsActive = true },
                    new() { Color = "Trắng", OptionName = "Đắt", PriceType = "fixed", Price = 5_000_000, Stock = 10, SKU = "TRAP-2", IsActive = true }
                }
            });
        await db.SaveChangesAsync();

        var service = new HybridProductRetrievalService(
            db,
            new DummyEmbeddingService(),
            new UnavailableVectorStore(),
            Options.Create(new AiAssistantOptions()));

        var results = await service.SearchProductsAsync(
            query: "Tai nghe IEM",
            maxResults: 8,
            maxBudget: 3_000_000,
            categoryId: iemCategory.Id,
            inStockOnly: true);

        Assert.Equal(2, results.Count);
        Assert.Contains(results, p => p.Name == "Tai nghe IEM Budget One");
        Assert.Contains(results, p => p.Name == "Tai nghe IEM Budget Variant");
        Assert.DoesNotContain(results, p => p.Name == "Tai nghe IEM Split Trap");
    }
}

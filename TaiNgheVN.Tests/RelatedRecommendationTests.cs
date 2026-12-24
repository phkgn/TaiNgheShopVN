using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Web.Services;

namespace TaiNgheVN.Tests;

public class RelatedRecommendationTests
{
    private static (SqliteConnection Conn, AppDbContext Db) CreateDb()
    {
        var conn = new SqliteConnection("DataSource=:memory:");
        conn.Open();
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(conn)
            .Options;
        var db = new AppDbContext(options);
        db.Database.Migrate();
        db.Products.RemoveRange(db.Products);
        db.SaveChanges();
        return (conn, db);
    }

    [Fact]
    public async Task RecommendRelatedAsync_RanksSimilarProductsHigherByTfIdfCosine()
    {
        var (conn, db) = CreateDb();
        using (conn)
        using (db)
        {
            var overEar = new Category { Name = "Over-ear" };
            var gaming = new Category { Name = "Gaming" };
            db.Categories.AddRange(overEar, gaming);
            await db.SaveChangesAsync();

            var target = new Product
            {
                Name = "Sony WH-1000XM5",
                Brand = "Sony",
                CategoryId = overEar.Id,
                Price = 7_990_000,
                Stock = 10,
                Description = "Tai nghe chong on chu dong ANC bluetooth LDAC cao cap",
                TechSpecsJson = "{\"Driver\":\"30mm\",\"Bluetooth\":\"5.2\",\"ANC\":\"Co\"}"
            };
            var verySimilar = new Product
            {
                Name = "Sony WH-1000XM6",
                Brand = "Sony",
                CategoryId = overEar.Id,
                Price = 8_990_000,
                Stock = 8,
                Description = "Tai nghe chong on chu dong ANC bluetooth LDAC the he moi",
                TechSpecsJson = "{\"Driver\":\"30mm\",\"Bluetooth\":\"5.3\",\"ANC\":\"Co\"}"
            };
            var similarPeer = new Product
            {
                Name = "Bose QuietComfort Ultra",
                Brand = "Bose",
                CategoryId = overEar.Id,
                Price = 8_490_000,
                Stock = 5,
                Description = "Tai nghe chong on chu dong ANC bluetooth",
                TechSpecsJson = "{\"Bluetooth\":\"5.3\",\"ANC\":\"Co\"}"
            };
            var unrelated = new Product
            {
                Name = "Razer BlackShark V2",
                Brand = "Razer",
                CategoryId = gaming.Id,
                Price = 2_490_000,
                Stock = 12,
                Description = "Tai nghe gaming co micro 7.1 surround",
                TechSpecsJson = "{\"Driver\":\"50mm\",\"Mic\":\"Detachable\"}"
            };
            var outOfStockSimilar = new Product
            {
                Name = "Sony WH-1000XM4",
                Brand = "Sony",
                CategoryId = overEar.Id,
                Price = 5_490_000,
                Stock = 0,
                Description = "Tai nghe chong on chu dong ANC bluetooth",
                TechSpecsJson = "{\"Bluetooth\":\"5.0\",\"ANC\":\"Co\"}"
            };

            db.Products.AddRange(target, verySimilar, similarPeer, unrelated, outOfStockSimilar);
            await db.SaveChangesAsync();

            var cache = new MemoryCache(new MemoryCacheOptions());
            var service = new ProductSuggestionService(db, cache);

            var recs = await service.RecommendRelatedAsync(target.Id, 4);

            Assert.DoesNotContain(recs, p => p.Id == target.Id);
            Assert.DoesNotContain(recs, p => p.Id == outOfStockSimilar.Id);
            Assert.True(recs.Count >= 2);
            Assert.Equal(verySimilar.Id, recs[0].Id);
            Assert.Equal(similarPeer.Id, recs[1].Id);
        }
    }

    [Fact]
    public async Task RecommendRelatedAsync_NormalizesByCosineLength()
    {
        var (conn, db) = CreateDb();
        using (conn)
        using (db)
        {
            var iem = new Category { Name = "IEM" };
            db.Categories.Add(iem);
            await db.SaveChangesAsync();

            var target = new Product
            {
                Name = "Moondrop Chu 2",
                Brand = "Moondrop",
                CategoryId = iem.Id,
                Price = 550_000,
                Stock = 10,
                Description = "IEM dynamic driver harman"
            };
            var conciseMatch = new Product
            {
                Name = "Moondrop Aria 2",
                Brand = "Moondrop",
                CategoryId = iem.Id,
                Price = 1_990_000,
                Stock = 5,
                Description = "IEM dynamic driver harman"
            };
            var bloatedOffTopic = new Product
            {
                Name = "Generic Cable Stand",
                Brand = "Other",
                CategoryId = iem.Id,
                Price = 200_000,
                Stock = 20,
                Description = "day cap hop dung eartip gia treo bao ve ve sinh phu kien " +
                              "chuot ban phim man hinh loa bluetooth usb type c " +
                              "dynamic driver"
            };

            db.Products.AddRange(target, conciseMatch, bloatedOffTopic);
            await db.SaveChangesAsync();

            var cache = new MemoryCache(new MemoryCacheOptions());
            var service = new ProductSuggestionService(db, cache);

            var recs = await service.RecommendRelatedAsync(target.Id, 2);

            Assert.NotEmpty(recs);
            Assert.Equal(conciseMatch.Id, recs[0].Id);
        }
    }
}

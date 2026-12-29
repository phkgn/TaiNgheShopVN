using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Core.Models;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Infrastructure.Repositories;
using TaiNgheVN.Web.Services;
using TaiNgheVN.Web.Services.Checkout;

namespace TaiNgheVN.Tests;

public class CheckoutServicesTests
{
    private static async Task<(SqliteConnection Conn, AppDbContext Db)> CreateDbAsync()
    {
        var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();
        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(conn).Options;
        var db = new AppDbContext(options);
        await db.Database.MigrateAsync();
        return (conn, db);
    }

    [Fact]
    public async Task CheckoutPricingService_PricesFromDatabase_AndRejectsMissingVariant()
    {
        var (conn, db) = await CreateDbAsync();
        await using var _ = conn;
        await using var __ = db;

        var product = new Product
        {
            Name = "Sony WH-1000XM5",
            Brand = "Sony",
            Price = 7_500_000,
            Stock = 0,
            IsActive = true,
            Variants = new List<ProductVariant>
            {
                new() { Color = "Đen", OptionName = "Tiêu chuẩn", PriceType = "fixed", Price = 7_200_000, Stock = 5, SKU = "XM5-BLK", IsActive = true }
            }
        };
        db.Products.Add(product);
        await db.SaveChangesAsync();

        var service = new CheckoutPricingService(db);

        // Missing variant for a product that has variants -> rejected
        var invalid = await service.PriceCartAsync(new List<CartItem>
        {
            new() { ProductId = product.Id, VariantId = 0, Quantity = 1, ProductName = product.Name, UnitPrice = 1 }
        });
        Assert.Null(invalid.lines);
        Assert.NotNull(invalid.error);

        // Valid variant -> ignores tampered client UnitPrice=1 and uses DB 7_200_000
        var variantId = product.Variants.Single().Id;
        var valid = await service.PriceCartAsync(new List<CartItem>
        {
            new() { ProductId = product.Id, VariantId = variantId, Quantity = 2, ProductName = product.Name, UnitPrice = 1 }
        });
        Assert.Null(valid.error);
        Assert.NotNull(valid.lines);
        Assert.Equal(14_400_000L, valid.subtotal);

        // Quote signature is deterministic regardless of line ordering
        var sig1 = CheckoutPricingService.ComputeQuoteSignature(
            new[] { (1, 10, 1, 100L), (2, 20, 2, 200L) }, 500, 3, "SAVE10", 50, 20, 470);
        var sig2 = CheckoutPricingService.ComputeQuoteSignature(
            new[] { (2, 20, 2, 200L), (1, 10, 1, 100L) }, 500, 3, "SAVE10", 50, 20, 470);
        Assert.Equal(sig1, sig2);
    }

    [Fact]
    public async Task CheckoutOrderPlacementService_CreatesOrderAtomically_DeductsStock_AndReplaysIdempotencyKey()
    {
        var (conn, db) = await CreateDbAsync();
        await using var _ = conn;
        await using var __ = db;

        var user = new AppUser { Id = "u-place-1", UserName = "place@example.com", Email = "place@example.com", FullName = "Nguyen A" };
        var product = new Product { Name = "Truthear Pure", Brand = "Truthear", Price = 1_790_000, Stock = 10, IsActive = true };
        db.Users.Add(user);
        db.Products.Add(product);
        await db.SaveChangesAsync();

        var placement = new CheckoutOrderPlacementService(
            db,
            new OrderRepository(db),
            new StockService(db),
            new PaymentOptions(),
            TimeProvider.System,
            NullLogger.Instance);

        var lines = new List<CheckoutPricedLine>
        {
            new(product, 0, null, 2, 1_790_000)
        };

        var afterCommitCalled = false;
        var first = await placement.CreateOrderAsync(
            user, lines, 3_580_000, 0, 0, null, 0, 20_000,
            "Nguyen A", "31 Trinh Dinh Thao", "0901234567",
            PaymentMethod.COD, "idem-key-001",
            onAfterCommit: () => afterCommitCalled = true);

        Assert.Null(first.error);
        Assert.False(first.isReplay);
        Assert.NotNull(first.order);
        Assert.True(afterCommitCalled);
        Assert.Equal(8, (await db.Products.FindAsync(product.Id))!.Stock);
        Assert.Single(await db.OrderLogs.Where(l => l.OrderId == first.order!.Id).ToListAsync());

        // Replay with same idempotency key returns existing order and does NOT deduct stock again
        var replay = await placement.CreateOrderAsync(
            user, lines, 3_580_000, 0, 0, null, 0, 20_000,
            "Nguyen A", "31 Trinh Dinh Thao", "0901234567",
            PaymentMethod.COD, "idem-key-001");

        Assert.Null(replay.error);
        Assert.True(replay.isReplay);
        Assert.Equal(first.order!.Id, replay.order!.Id);
        Assert.Equal(8, (await db.Products.FindAsync(product.Id))!.Stock);
    }

    [Fact]
    public void CheckoutNotificationService_BuildOrderConfirmationEmailHtml_EncodesHtmlInCustomerFields()
    {
        var product = new Product { Id = 1, Name = "IEM <script>alert(1)</script>" };
        var order = new Order
        {
            Id = 99,
            ShippingName = "<b>Hacker</b>",
            ShippingAddress = "<img src=x onerror=alert(1)>",
            ShippingPhone = "0901234567",
            Total = 1_000_000,
            DiscountedTotal = 1_000_000,
            ShippingFee = 0,
            PaymentMethod = PaymentMethod.COD,
            OrderItems = new List<OrderItem>
            {
                new() { ProductId = 1, Quantity = 1, UnitPrice = 1_000_000, VariantInfo = "<svg/onload=1>" }
            }
        };

        var html = CheckoutNotificationService.BuildOrderConfirmationEmailHtml(
            order,
            new[] { new CheckoutPricedLine(product, 0, "<svg/onload=1>", 1, 1_000_000) });

        Assert.DoesNotContain("<script>", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<img ", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<svg/", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("&lt;b&gt;Hacker&lt;/b&gt;", html);
    }
}

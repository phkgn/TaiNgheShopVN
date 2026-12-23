using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Infrastructure.Repositories;
using TaiNgheVN.Web.Controllers;
using TaiNgheVN.Web.Services;

namespace TaiNgheVN.Tests;

/// <summary>
/// Regression tests for ISSUE-CATALOG-007: when a variant is selected on the
/// product Details page, price, sale badge and struck-through original price must
/// follow that variant's effective sale state (base/extra honour Product sale,
/// fixed never does), not the product-level badge. The /Products/Variants API
/// must expose the sale fields the Details script needs to update the DOM.
/// </summary>
public class AuditFix_ISSUE_CATALOG_007_Tests
{
    private sealed class FakeFileStorage : TaiNgheVN.Core.Interfaces.IFileStorageService
    {
        public Task<string> SaveFileAsync(TaiNgheVN.Core.Models.FileUploadData file, string folderName)
            => Task.FromResult($"/user-uploads/{folderName}/test.jpg");

        public Task DeleteFileAsync(string filePath) => Task.CompletedTask;
    }

    private sealed class Env : IAsyncDisposable
    {
        public required SqliteConnection Connection { get; init; }
        public required ServiceProvider Services { get; init; }
        public required AppDbContext Db { get; init; }
        public required ProductsController Controller { get; init; }

        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
            Services.Dispose();
            await Connection.DisposeAsync();
        }
    }

    private static async Task<Env> CreateEnvAsync()
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<AppDbContext>(o => o.UseSqlite(connection));
        services.AddIdentity<AppUser, IdentityRole>()
            .AddEntityFrameworkStores<AppDbContext>()
            .AddDefaultTokenProviders();
        services.AddHttpContextAccessor();

        var sp = services.BuildServiceProvider();
        var db = sp.GetRequiredService<AppDbContext>();
        await db.Database.MigrateAsync();

        var http = new DefaultHttpContext { RequestServices = sp };
        var accessor = new HttpContextAccessor { HttpContext = http };
        var controller = new ProductsController(
            new ProductRepository(db),
            new FakeFileStorage(),
            db,
            sp.GetRequiredService<UserManager<AppUser>>(),
            new AuditLogger(db, accessor));
        controller.ControllerContext = new ControllerContext { HttpContext = http };

        return new Env { Connection = connection, Services = sp, Db = db, Controller = controller };
    }

    private static async Task<Product> SeedProductAsync(
        AppDbContext db,
        string name,
        long price,
        long? salePrice,
        DateTime? saleEndDate,
        params ProductVariant[] variants)
    {
        var product = new Product
        {
            Name = name,
            Price = price,
            SalePrice = salePrice,
            SaleEndDate = saleEndDate,
            CategoryId = null
        };
        foreach (var variant in variants)
        {
            variant.Product = product;
            product.Variants.Add(variant);
        }
        product.SyncStockFromVariants();
        db.Products.Add(product);
        await db.SaveChangesAsync();
        return product;
    }

    private static async Task<Dictionary<string, JsonElement>> GetVariantsPayloadAsync(
        ProductsController controller, int productId)
    {
        var result = Assert.IsType<JsonResult>(await controller.Variants(productId));
        var json = JsonSerializer.Serialize(result.Value);
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.EnumerateArray()
            .ToDictionary(e => e.GetProperty("sku").GetString()!, e => e.Clone());
    }

    private static long? NullableLong(JsonElement element, string property)
    {
        Assert.True(element.TryGetProperty(property, out var value),
            $"Variants API payload is missing '{property}'.");
        return value.ValueKind == JsonValueKind.Null ? null : value.GetInt64();
    }

    private static bool BoolProperty(JsonElement element, string property)
    {
        Assert.True(element.TryGetProperty(property, out var value),
            $"Variants API payload is missing '{property}'.");
        return value.GetBoolean();
    }

    private static int IntProperty(JsonElement element, string property)
    {
        Assert.True(element.TryGetProperty(property, out var value),
            $"Variants API payload is missing '{property}'.");
        return value.GetInt32();
    }

    [Fact]
    public async Task VariantsApi_ReturnsPerVariantSaleFields_ForBaseExtraAndFixed()
    {
        await using var env = await CreateEnvAsync();
        var product = await SeedProductAsync(
            env.Db,
            "AF-CATALOG-007 Mixed",
            1_000_000,
            900_000,
            DateTime.UtcNow.AddDays(7),
            new ProductVariant { Color = "Đen", OptionName = "Có Mic", PriceType = "base", Stock = 5, SKU = "C7-BASE" },
            new ProductVariant { Color = "Đen", OptionName = "Không Mic", PriceType = "extra", ExtraPrice = 200_000, Stock = 4, SKU = "C7-EXTRA" },
            new ProductVariant { Color = "Bạc", OptionName = "Có Mic", PriceType = "fixed", Price = 1_200_000, Stock = 3, SKU = "C7-FIX" },
            new ProductVariant { Color = "Bạc", OptionName = "Không Mic", PriceType = "fixed", Price = 800_000, Stock = 2, SKU = "C7-FIX-CHEAP" });

        var payload = await GetVariantsPayloadAsync(env.Controller, product.Id);

        // base: 900.000 so 1.000.000 -> -10%
        var baseVariant = payload["C7-BASE"];
        Assert.Equal(900_000, baseVariant.GetProperty("price").GetInt64());
        Assert.Equal(1_000_000, NullableLong(baseVariant, "originalPrice"));
        Assert.True(BoolProperty(baseVariant, "isOnSale"));
        Assert.Equal(10, IntProperty(baseVariant, "discountPercentage"));

        // extra: (900.000 + 200.000) so (1.000.000 + 200.000) = 1.100.000 / 1.200.000 -> 8%
        var extraVariant = payload["C7-EXTRA"];
        Assert.Equal(1_100_000, extraVariant.GetProperty("price").GetInt64());
        Assert.Equal(1_200_000, NullableLong(extraVariant, "originalPrice"));
        Assert.True(BoolProperty(extraVariant, "isOnSale"));
        Assert.Equal(8, IntProperty(extraVariant, "discountPercentage"));

        // fixed: never inherits the product sale, even when cheaper than the sale price
        foreach (var sku in new[] { "C7-FIX", "C7-FIX-CHEAP" })
        {
            var fixedVariant = payload[sku];
            Assert.Null(NullableLong(fixedVariant, "originalPrice"));
            Assert.False(BoolProperty(fixedVariant, "isOnSale"));
            Assert.Equal(0, IntProperty(fixedVariant, "discountPercentage"));
        }
        Assert.Equal(1_200_000, payload["C7-FIX"].GetProperty("price").GetInt64());
        Assert.Equal(800_000, payload["C7-FIX-CHEAP"].GetProperty("price").GetInt64());
    }

    [Fact]
    public async Task VariantsApi_FixedOnlyProductAndExpiredSale_AdvertiseNoDiscount()
    {
        await using var env = await CreateEnvAsync();
        var fixedOnly = await SeedProductAsync(
            env.Db,
            "AF-CATALOG-007 FixedOnly",
            500_000,
            400_000,
            DateTime.UtcNow.AddDays(7),
            new ProductVariant { Color = "Đen", OptionName = "Mặc định", PriceType = "fixed", Price = 500_000, Stock = 5, SKU = "C7-FIXONLY" });
        var expired = await SeedProductAsync(
            env.Db,
            "AF-CATALOG-007 Expired",
            1_000_000,
            900_000,
            DateTime.UtcNow.AddMinutes(-1),
            new ProductVariant { Color = "Đen", OptionName = "Base", PriceType = "base", Stock = 5, SKU = "C7-EXP-BASE" },
            new ProductVariant { Color = "Đen", OptionName = "Extra", PriceType = "extra", ExtraPrice = 200_000, Stock = 5, SKU = "C7-EXP-EXTRA" });

        Assert.False(fixedOnly.DisplayIsOnSale);
        Assert.False(expired.IsOnSale);

        var fixedPayload = await GetVariantsPayloadAsync(env.Controller, fixedOnly.Id);
        Assert.Null(NullableLong(fixedPayload["C7-FIXONLY"], "originalPrice"));
        Assert.False(BoolProperty(fixedPayload["C7-FIXONLY"], "isOnSale"));
        Assert.Equal(0, IntProperty(fixedPayload["C7-FIXONLY"], "discountPercentage"));

        var expiredPayload = await GetVariantsPayloadAsync(env.Controller, expired.Id);
        var expiredBase = expiredPayload["C7-EXP-BASE"];
        Assert.Equal(1_000_000, expiredBase.GetProperty("price").GetInt64());
        Assert.Null(NullableLong(expiredBase, "originalPrice"));
        Assert.False(BoolProperty(expiredBase, "isOnSale"));
        Assert.Equal(0, IntProperty(expiredBase, "discountPercentage"));

        var expiredExtra = expiredPayload["C7-EXP-EXTRA"];
        Assert.Equal(1_200_000, expiredExtra.GetProperty("price").GetInt64());
        Assert.Null(NullableLong(expiredExtra, "originalPrice"));
        Assert.False(BoolProperty(expiredExtra, "isOnSale"));
        Assert.Equal(0, IntProperty(expiredExtra, "discountPercentage"));
    }

    [Fact]
    public void DetailsView_VariantPriceBlock_RendersVariantAwareSaleContainers()
    {
        var content = File.ReadAllText(ResolveRepoFile("TaiNgheVN.Web", "Views", "Products", "Details.cshtml"));

        Assert.Contains("id=\"displayOriginalPrice\"", content);
        Assert.Contains("id=\"displayDiscountBadge\"", content);
        Assert.Contains("product.IsVariantOnSale(defaultVariant)", content);
        Assert.Contains("product.GetVariantOriginalPrice(defaultVariant)", content);
        Assert.Contains("product.GetVariantDiscountPercentage(defaultVariant)", content);
    }

    [Fact]
    public void DetailsVariantScript_UpdatesBadgeAndOriginalPriceOnVariantSwitch()
    {
        var content = File.ReadAllText(ResolveRepoFile("TaiNgheVN.Web", "Views", "Products", "Details.cshtml"));
        var scriptStart = content.IndexOf("function applyVariantState(state)", StringComparison.Ordinal);
        Assert.True(scriptStart >= 0, "Details view must contain applyVariantState(state).");
        var scriptEnd = content.IndexOf("// ===== Gallery =====", scriptStart, StringComparison.Ordinal);
        Assert.True(scriptEnd > scriptStart, "Could not isolate variant selection script block.");
        var variantScript = content[scriptStart..scriptEnd];

        Assert.Contains("match.originalPrice", variantScript);
        Assert.Contains("match.isOnSale", variantScript);
        Assert.Contains("match.discountPercentage", variantScript);
        Assert.Contains("displayOriginalPrice", variantScript);
        Assert.Contains("displayDiscountBadge", variantScript);
        Assert.Contains("d-none", variantScript);
    }

    private static string ResolveRepoFile(params string[] relativePath)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(new[] { dir.FullName }.Concat(relativePath).ToArray());
            if (File.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        throw new FileNotFoundException("Repo file not found for test: " + string.Join('/', relativePath));
    }
}

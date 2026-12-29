using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Infrastructure.Repositories;
using TaiNgheVN.Web.Controllers;
using TaiNgheVN.Web.Services;

namespace TaiNgheVN.Tests;

/// <summary>
/// Regression tests for systemic variant selection, live in-place cart variant price updates,
/// and consistent variant badge + product thumbnail display across checkout and order views.
/// </summary>
public class VariantSelectionAndDisplayTests
{
    private sealed class DummyTempDataProvider : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }

    private sealed class FakeSession : ISession
    {
        private readonly Dictionary<string, byte[]> _store = new();
        public bool IsAvailable => true;
        public string Id => "variant-ux-session";
        public IEnumerable<string> Keys => _store.Keys;
        public void Clear() => _store.Clear();
        public Task CommitAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task LoadAsync(CancellationToken ct = default) => Task.CompletedTask;
        public void Remove(string key) => _store.Remove(key);
        public void Set(string key, byte[] value) => _store[key] = value;
        public bool TryGetValue(string key, out byte[] value) => _store.TryGetValue(key, out value!);
    }

    private static (SqliteConnection Conn, AppDbContext Db, CartController Controller) CreateCartHarness()
    {
        var conn = new SqliteConnection("DataSource=:memory:");
        conn.Open();
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(conn)
            .Options;
        var db = new AppDbContext(options);
        db.Database.Migrate();

        var http = new DefaultHttpContext { Session = new FakeSession() };
        var accessor = new HttpContextAccessor { HttpContext = http };
        var cartService = new SessionCartService(accessor);
        var productRepo = new ProductRepository(db);
        var controller = new CartController(cartService, productRepo, db)
        {
            ControllerContext = new ControllerContext { HttpContext = http },
            TempData = new TempDataDictionary(http, new DummyTempDataProvider())
        };
        return (conn, db, controller);
    }

    private static string ResolveRepoFile(params string[] segments)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "TaiNgheVN.sln")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        return Path.Combine(new[] { dir!.FullName }.Concat(segments).ToArray());
    }

    [Fact]
    public async Task ChangeVariantJson_ReturnsUpdatedPriceThresholdAndMergedFalse()
    {
        var (conn, db, controller) = CreateCartHarness();
        using (conn)
        using (db)
        {
            var cat = new Category { Name = "IEM" };
            db.Categories.Add(cat);
            await db.SaveChangesAsync();

            var product = new Product { Name = "KZ ZAX", Price = 800_000, Stock = 0, CategoryId = cat.Id };
            db.Products.Add(product);
            await db.SaveChangesAsync();

            var v1 = new ProductVariant { ProductId = product.Id, Color = "Đen", OptionName = "Không Mic", PriceType = "base", Stock = 10, SKU = "ZAX-BLK" };
            var v2 = new ProductVariant { ProductId = product.Id, Color = "Bạc", OptionName = "Có Mic", PriceType = "extra", ExtraPrice = 50_000, Stock = 10, SKU = "ZAX-SLV" };
            db.ProductVariants.AddRange(v1, v2);
            await db.SaveChangesAsync();

            await controller.AddJson(product.Id, v1.Id, 2);

            var res = await controller.ChangeVariantJson(product.Id, v1.Id, v2.Id);
            var json = Assert.IsType<JsonResult>(res);
            using var doc = JsonDocument.Parse(JsonSerializer.Serialize(json.Value));
            var root = doc.RootElement;

            Assert.True(root.GetProperty("success").GetBoolean());
            Assert.False(root.GetProperty("merged").GetBoolean());
            Assert.Equal(v2.Id, root.GetProperty("activeVariantId").GetInt32());

            var cart = root.GetProperty("cart");
            Assert.Equal(MembershipHelper.BronzeFreeShippingThreshold, cart.GetProperty("freeShippingThreshold").GetInt64());
            Assert.Equal(1_700_000L, cart.GetProperty("subtotal").GetInt64());

            var item = cart.GetProperty("items")[0];
            Assert.Equal(v2.Id, item.GetProperty("variantId").GetInt32());
            Assert.Equal(850_000L, item.GetProperty("unitPrice").GetInt64());
            Assert.Equal("Bạc - Có Mic", item.GetProperty("variantInfo").GetString());
        }
    }

    [Fact]
    public async Task ChangeVariantJson_WhenTargetVariantAlreadyInCart_ReturnsMergedTrue()
    {
        var (conn, db, controller) = CreateCartHarness();
        using (conn)
        using (db)
        {
            var cat = new Category { Name = "IEM" };
            db.Categories.Add(cat);
            await db.SaveChangesAsync();

            var product = new Product { Name = "Moondrop Aria", Price = 1_500_000, Stock = 0, CategoryId = cat.Id };
            db.Products.Add(product);
            await db.SaveChangesAsync();

            var v1 = new ProductVariant { ProductId = product.Id, Color = "Đen", OptionName = "3.5mm", PriceType = "base", Stock = 10, SKU = "ARIA-35" };
            var v2 = new ProductVariant { ProductId = product.Id, Color = "Trắng", OptionName = "4.4mm", PriceType = "extra", ExtraPrice = 100_000, Stock = 10, SKU = "ARIA-44" };
            db.ProductVariants.AddRange(v1, v2);
            await db.SaveChangesAsync();

            await controller.AddJson(product.Id, v1.Id, 1);
            await controller.AddJson(product.Id, v2.Id, 2);

            var res = await controller.ChangeVariantJson(product.Id, v1.Id, v2.Id);
            var json = Assert.IsType<JsonResult>(res);
            using var doc = JsonDocument.Parse(JsonSerializer.Serialize(json.Value));
            var root = doc.RootElement;

            Assert.True(root.GetProperty("success").GetBoolean());
            Assert.True(root.GetProperty("merged").GetBoolean());
            Assert.Equal(v2.Id, root.GetProperty("activeVariantId").GetInt32());

            var items = root.GetProperty("cart").GetProperty("items");
            Assert.Equal(1, items.GetArrayLength());
            Assert.Equal(3, items[0].GetProperty("quantity").GetInt32());
            Assert.Equal(4_800_000L, items[0].GetProperty("subtotal").GetInt64());
        }
    }

    [Fact]
    public void ProductCardAndCompare_DoNotPreselectDefaultVariantOnQuickActions()
    {
        var cardView = File.ReadAllText(ResolveRepoFile("TaiNgheVN.Web", "Views", "Shared", "_ProductCard.cshtml"));
        Assert.DoesNotContain("defaultVariant", cardView);
        Assert.Contains("data-has-variants=", cardView);

        var compareView = File.ReadAllText(ResolveRepoFile("TaiNgheVN.Web", "Components", "Compare", "CompareBoard.razor"));
        Assert.DoesNotContain("defaultVariant", compareView);
        Assert.Contains("data-has-variants=", compareView);
    }

    [Fact]
    public void CartView_UpdatesVariantOnChangeWithoutManualRefreshButton()
    {
        var cartView = File.ReadAllText(ResolveRepoFile("TaiNgheVN.Web", "Views", "Cart", "Index.cshtml"));
        Assert.DoesNotContain("bi-arrow-repeat", cartView);
        Assert.Contains("js-variant-select", cartView);
        Assert.Contains("/Cart/ChangeVariantJson", cartView);
        Assert.Contains("_VariantBadge", cartView);
    }

    [Fact]
    public void OrderAndCheckoutViews_RenderVariantBadgeAndProductImages()
    {
        var viewsWithVariantBadge = new[]
        {
            ResolveRepoFile("TaiNgheVN.Web", "Views", "Checkout", "Index.cshtml"),
            ResolveRepoFile("TaiNgheVN.Web", "Views", "Checkout", "Success.cshtml"),
            ResolveRepoFile("TaiNgheVN.Web", "Views", "Checkout", "Confirmation.cshtml"),
            ResolveRepoFile("TaiNgheVN.Web", "Views", "Account", "MyOrders.cshtml"),
            ResolveRepoFile("TaiNgheVN.Web", "Views", "Account", "OrderDetails.cshtml"),
            ResolveRepoFile("TaiNgheVN.Web", "Areas", "Admin", "Views", "Orders", "Details.cshtml"),
            ResolveRepoFile("TaiNgheVN.Web", "Views", "Returns", "Create.cshtml")
        };

        foreach (var path in viewsWithVariantBadge)
        {
            var content = File.ReadAllText(path);
            Assert.Contains("_VariantBadge", content);
        }

        var successView = File.ReadAllText(ResolveRepoFile("TaiNgheVN.Web", "Views", "Checkout", "Success.cshtml"));
        Assert.Contains("item.Product?.ImageUrl", successView);

        var confirmationView = File.ReadAllText(ResolveRepoFile("TaiNgheVN.Web", "Views", "Checkout", "Confirmation.cshtml"));
        Assert.Contains("item.Product?.ImageUrl", confirmationView);
    }

    [Fact]
    public void StorefrontDetailsAndQuickView_UseSharedTwoWayVariantPicker()
    {
        var siteJs = File.ReadAllText(ResolveRepoFile("TaiNgheVN.Web", "wwwroot", "js", "site.js"));
        Assert.Contains("window.TaiNgheVariantPicker", siteJs);
        Assert.Contains("TaiNgheVariantPicker.init", siteJs);
        Assert.Contains("is-alt-combo", siteJs);

        var detailsView = File.ReadAllText(ResolveRepoFile("TaiNgheVN.Web", "Views", "Products", "Details.cshtml"));
        Assert.Contains("window.TaiNgheVariantPicker.init", detailsView);
        Assert.DoesNotContain("Không có sẵn", detailsView);
    }

    [Fact]
    public void AdminProductEdit_IncludesSparseMatrixWarningAndGenerator()
    {
        var editView = File.ReadAllText(ResolveRepoFile("TaiNgheVN.Web", "Views", "Products", "Edit.cshtml"));
        Assert.Contains("variantMatrixWarning", editView);
        Assert.Contains("btnFillMissingVariants", editView);
        Assert.Contains("variantMatrixGenerator", editView);
        Assert.Contains("btnGenerateMatrix", editView);
        Assert.Contains("variant-edit-row", editView);
    }
}

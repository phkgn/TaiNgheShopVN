using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Core.Interfaces;
using TaiNgheVN.Core.Models;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Infrastructure.Repositories;
using TaiNgheVN.Web.Controllers;
using TaiNgheVN.Web.Services;

namespace TaiNgheVN.Tests;

public class Batch1_CartQuantityValidation_Tests
{
    private sealed class DummyTempDataProvider : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }

    private sealed class FakeCartService : ICartService
    {
        public List<CartItem> Items { get; } = new();

        public List<CartItem> GetCart() => Items;

        public void AddItem(int productId, string productName, long unitPrice, string? imageUrl, int quantity = 1, int variantId = 0, string? variantInfo = null)
        {
            Items.Add(new CartItem
            {
                ProductId = productId,
                ProductName = productName,
                UnitPrice = unitPrice,
                ImageUrl = imageUrl,
                Quantity = quantity,
                VariantId = variantId,
                VariantInfo = variantInfo
            });
        }

        public void RemoveItem(int productId, int variantId = 0)
            => Items.RemoveAll(i => i.ProductId == productId && i.VariantId == variantId);

        public void UpdateQuantity(int productId, int quantity, int variantId = 0)
        {
            var item = Items.FirstOrDefault(i => i.ProductId == productId && i.VariantId == variantId);
            if (item is not null) item.Quantity = quantity;
        }

        public void ClearCart() => Items.Clear();
        public int GetItemCount() => Items.Sum(i => i.Quantity);
        public long GetTotal() => Items.Sum(i => i.Subtotal);
    }

    private sealed class Env : IDisposable
    {
        public required SqliteConnection Connection { get; init; }
        public required AppDbContext Db { get; init; }
        public required FakeCartService Cart { get; init; }
        public required Product Product { get; init; }
        public void Dispose()
        {
            Db.Dispose();
            Connection.Dispose();
        }
    }

    private static async Task<Env> CreateEnvAsync()
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(connection)
            .Options;
        var db = new AppDbContext(options);
        await db.Database.MigrateAsync();

        var product = new Product
        {
            Name = "Batch1 Quantity Product",
            Price = 1_000_000,
            Stock = 10
        };
        db.Products.Add(product);
        await db.SaveChangesAsync();

        return new Env
        {
            Connection = connection,
            Db = db,
            Cart = new FakeCartService(),
            Product = product
        };
    }

    private static CartController BuildController(Env env)
    {
        var http = new DefaultHttpContext();
        var controller = new CartController(env.Cart, new ProductRepository(env.Db), env.Db);
        controller.ControllerContext = new ControllerContext { HttpContext = http };
        controller.TempData = new TempDataDictionary(http, new DummyTempDataProvider());
        return controller;
    }

    private static JsonElement ReadBadRequestJson(IActionResult result)
    {
        var bad = Assert.IsType<BadRequestObjectResult>(result);
        Assert.Equal(400, bad.StatusCode);
        Assert.NotNull(bad.Value);
        return JsonDocument.Parse(JsonSerializer.Serialize(bad.Value)).RootElement.Clone();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public async Task AddJson_NonPositiveQuantity_Returns400AndDoesNotAddToCart(int quantity)
    {
        using var env = await CreateEnvAsync();
        var controller = BuildController(env);

        var root = ReadBadRequestJson(await controller.AddJson(env.Product.Id, 0, quantity));

        Assert.False(root.GetProperty("success").GetBoolean());
        Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("message").GetString()));
        Assert.Empty(env.Cart.Items);
    }

    [Fact]
    public async Task AddJson_InvalidNonNumericQuantityModelState_Returns400AndDoesNotAddToCart()
    {
        using var env = await CreateEnvAsync();
        var controller = BuildController(env);
        controller.ModelState.AddModelError("quantity", "The value 'abc' is not valid.");

        var root = ReadBadRequestJson(await controller.AddJson(env.Product.Id, 0, 1));

        Assert.False(root.GetProperty("success").GetBoolean());
        Assert.Empty(env.Cart.Items);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public async Task Add_NonPositiveQuantity_RedirectsWithErrorAndDoesNotAddToCart(int quantity)
    {
        using var env = await CreateEnvAsync();
        var controller = BuildController(env);

        var result = await controller.Add(env.Product.Id, 0, quantity);

        Assert.IsType<RedirectToActionResult>(result);
        Assert.False(string.IsNullOrWhiteSpace(controller.TempData["Error"] as string));
        Assert.Empty(env.Cart.Items);
    }

    [Fact]
    public async Task Add_InvalidNonNumericQuantityModelState_RedirectsWithErrorAndDoesNotAddToCart()
    {
        using var env = await CreateEnvAsync();
        var controller = BuildController(env);
        controller.ModelState.AddModelError("quantity", "The value 'abc' is not valid.");

        var result = await controller.Add(env.Product.Id, 0, 1);

        Assert.IsType<RedirectToActionResult>(result);
        Assert.False(string.IsNullOrWhiteSpace(controller.TempData["Error"] as string));
        Assert.Empty(env.Cart.Items);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public async Task BuyNow_NonPositiveQuantity_RedirectsWithErrorAndDoesNotAddToCart(int quantity)
    {
        using var env = await CreateEnvAsync();
        var controller = BuildController(env);

        var result = await controller.BuyNow(env.Product.Id, 0, quantity);

        Assert.IsType<RedirectToActionResult>(result);
        Assert.False(string.IsNullOrWhiteSpace(controller.TempData["Error"] as string));
        Assert.Empty(env.Cart.Items);
    }
}

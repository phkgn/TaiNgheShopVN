using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Core.Interfaces;
using TaiNgheVN.Web.Controllers;

namespace TaiNgheVN.Tests;

public class CompareControllerTests
{
    private sealed class StubProductRepository : IProductRepository
    {
        private readonly Dictionary<int, Product> _products;

        public StubProductRepository(params Product[] products)
        {
            _products = products.ToDictionary(p => p.Id);
        }

        public Task<Product?> GetByIdAsync(int id)
            => Task.FromResult(_products.TryGetValue(id, out var p) ? p : null);

        public Task<IEnumerable<Product>> GetAllAsync()
            => Task.FromResult<IEnumerable<Product>>(_products.Values.ToList());

        public Task AddAsync(Product entity) => Task.CompletedTask;
        public void Update(Product entity) { }
        public void Delete(Product entity) { }
        public Task<int> SaveChangesAsync() => Task.FromResult(0);
        public Task<IEnumerable<Product>> GetInStockAsync() => Task.FromResult<IEnumerable<Product>>(_products.Values.Where(p => p.Stock > 0).ToList());
        public Task<IEnumerable<Product>> GetInStockAsync(int take) => Task.FromResult<IEnumerable<Product>>(_products.Values.Where(p => p.Stock > 0).OrderBy(p => p.Id).Take(take).ToList());
        public Task<bool> HasOrdersAsync(int productId) => Task.FromResult(false);
        public Task<bool> HasReferencesAsync(int productId) => Task.FromResult(false);
        public Task<IEnumerable<Product>> SearchAsync(string? keyword, int? categoryId, long? minPrice, long? maxPrice, string? brand, string? sort, int page, int pageSize)
            => Task.FromResult<IEnumerable<Product>>(Array.Empty<Product>());
        public Task<int> CountAsync(string? keyword, int? categoryId, long? minPrice, long? maxPrice, string? brand, string? sort = null)
            => Task.FromResult(0);
        public Task<IEnumerable<Product>> GetRelatedAsync(int productId, int? categoryId, int count = 4)
            => Task.FromResult<IEnumerable<Product>>(Array.Empty<Product>());
        public Task<IEnumerable<Product>> GetOnSaleAsync(int count = 8)
            => Task.FromResult<IEnumerable<Product>>(Array.Empty<Product>());
        public Task<IEnumerable<string>> GetBrandsAsync()
            => Task.FromResult<IEnumerable<string>>(Array.Empty<string>());
    }

    private sealed class NoOpTempDataProvider : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }

    private sealed class StubUrlHelper : IUrlHelper
    {
        public ActionContext ActionContext { get; } = new ActionContext();
        public string? Action(UrlActionContext actionContext) => $"/{actionContext.Controller}/{actionContext.Action}";
        public string? Content(string? contentPath) => contentPath;
        public bool IsLocalUrl(string? url) => !string.IsNullOrEmpty(url) && url.StartsWith('/') && !url.StartsWith("//");
        public string? Link(string? routeName, object? values) => "/";
        public string? RouteUrl(UrlRouteContext routeContext) => "/";
    }

    private static CompareController CreateController(StubProductRepository repo, string? compareCookieJson = null)
    {
        var httpContext = new DefaultHttpContext();
        if (compareCookieJson is not null)
        {
            httpContext.Request.Headers.Cookie = $"CompareProducts={Uri.EscapeDataString(compareCookieJson)}";
        }

        var controller = new CompareController(repo)
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext },
            TempData = new TempDataDictionary(httpContext, new NoOpTempDataProvider()),
            Url = new StubUrlHelper()
        };
        return controller;
    }

    private static JsonDocument ReadJson(object? value)
    {
        var json = JsonSerializer.Serialize(value);
        return JsonDocument.Parse(json);
    }

    [Fact]
    public async Task ToggleJson_AddsValidProduct_AndSetsCookie()
    {
        var repo = new StubProductRepository(new Product { Id = 10, Name = "Sony WH-1000XM5", Price = 7990000 });
        var controller = CreateController(repo);

        var result = Assert.IsType<JsonResult>(await controller.ToggleJson(10));
        using var doc = ReadJson(result.Value);
        var root = doc.RootElement;

        Assert.True(root.GetProperty("success").GetBoolean());
        Assert.True(root.GetProperty("added").GetBoolean());
        Assert.Equal(1, root.GetProperty("count").GetInt32());

        var setCookie = controller.Response.Headers.SetCookie.ToString();
        Assert.Contains("CompareProducts=", setCookie);
        Assert.Contains("10", Uri.UnescapeDataString(setCookie));
    }

    [Fact]
    public async Task ToggleJson_RemovesExistingProduct_AndDeletesEmptyCookie()
    {
        var repo = new StubProductRepository(new Product { Id = 10, Name = "Sony WH-1000XM5", Price = 7990000 });
        var controller = CreateController(repo, "[10]");

        var result = Assert.IsType<JsonResult>(await controller.ToggleJson(10));
        using var doc = ReadJson(result.Value);
        var root = doc.RootElement;

        Assert.True(root.GetProperty("success").GetBoolean());
        Assert.False(root.GetProperty("added").GetBoolean());
        Assert.Equal(0, root.GetProperty("count").GetInt32());

        var setCookie = controller.Response.Headers.SetCookie.ToString();
        Assert.Contains("CompareProducts=;", setCookie);
    }

    [Fact]
    public async Task ToggleJson_EnforcesMaxThreeItemsLimit()
    {
        var repo = new StubProductRepository(
            new Product { Id = 1, Name = "P1", Price = 100 },
            new Product { Id = 2, Name = "P2", Price = 100 },
            new Product { Id = 3, Name = "P3", Price = 100 },
            new Product { Id = 4, Name = "P4", Price = 100 });
        var controller = CreateController(repo, "[1,2,3]");

        var result = Assert.IsType<JsonResult>(await controller.ToggleJson(4));
        using var doc = ReadJson(result.Value);
        var root = doc.RootElement;

        Assert.False(root.GetProperty("success").GetBoolean());
        Assert.True(root.GetProperty("limitReached").GetBoolean());
        Assert.Equal(3, root.GetProperty("count").GetInt32());
    }

    [Fact]
    public async Task ToggleJson_ReturnsNotFound_WhenProductDoesNotExist()
    {
        var repo = new StubProductRepository();
        var controller = CreateController(repo);

        var result = Assert.IsType<NotFoundObjectResult>(await controller.ToggleJson(999));
        using var doc = ReadJson(result.Value);
        var root = doc.RootElement;

        Assert.False(root.GetProperty("success").GetBoolean());
        Assert.Equal(0, root.GetProperty("count").GetInt32());
    }

    [Fact]
    public void ClearJson_DeletesCookie_WithoutSettingTempData()
    {
        var repo = new StubProductRepository();
        var controller = CreateController(repo, "[1,2]");

        var result = Assert.IsType<JsonResult>(controller.ClearJson());
        using var doc = ReadJson(result.Value);
        var root = doc.RootElement;

        Assert.True(root.GetProperty("success").GetBoolean());
        Assert.Equal(0, root.GetProperty("count").GetInt32());
        Assert.False(controller.TempData.ContainsKey("Success"));
        Assert.Contains("CompareProducts=;", controller.Response.Headers.SetCookie.ToString());
    }

    [Fact]
    public async Task Add_RejectsNonExistentProduct_WithTempDataError()
    {
        var repo = new StubProductRepository();
        var controller = CreateController(repo);

        var result = await controller.Add(999);

        Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal("Không tìm thấy sản phẩm.", controller.TempData["Error"]);
    }
}

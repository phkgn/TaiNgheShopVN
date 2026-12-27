using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Core.Interfaces;
using TaiNgheVN.Core.Models;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Infrastructure.Repositories;
using TaiNgheVN.Web.Controllers;
using TaiNgheVN.Web.Hubs;
using TaiNgheVN.Web.Models;
using TaiNgheVN.Web.Services;

namespace TaiNgheVN.Tests;

/// <summary>
/// Regression tests for Wave 1 checkout backend fixes:
/// A1 quote snapshot verification, C1 atomic cart clearing inside the order transaction,
/// and F3 HasShippingQuote distinguishing "not quoted" from a 0₫ quote.
/// </summary>
public class AuditFix_Wave1_CheckoutBackend_Tests
{
    private const string ValidName = "Wave1 Buyer";
    private const string ValidProvince = "Thành phố Hồ Chí Minh";
    private const string ValidDistrict = "Quận Tân Phú";
    private const string ValidWard = "Phường Tân Sơn Nhì";
    private const string ValidDetail = "123 Wave1 Street";
    private const string ValidAddress = "123 Wave1 Street, Phường Tân Sơn Nhì, Quận Tân Phú, Thành phố Hồ Chí Minh";
    private const string ValidPhone = "0901234567";
    private const string QuoteChangedMessage = "Giỏ hàng hoặc tổng tiền vừa thay đổi. Vui lòng kiểm tra lại trước khi đặt hàng.";

    private sealed class FakeWebHostEnvironment : IWebHostEnvironment
    {
        public FakeWebHostEnvironment(string environmentName) => EnvironmentName = environmentName;
        public string ApplicationName { get; set; } = "TaiNgheVN.Tests";
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = "";
        public string EnvironmentName { get; set; }
        public string ContentRootPath { get; set; } = "";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class DummyTempDataProvider : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }

    private sealed class FakeSession : ISession
    {
        private readonly Dictionary<string, byte[]> _store = new();
        public bool IsAvailable => true;
        public string Id => "wave1-session";
        public IEnumerable<string> Keys => _store.Keys;
        public void Clear() => _store.Clear();
        public Task CommitAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task LoadAsync(CancellationToken ct = default) => Task.CompletedTask;
        public void Remove(string key) => _store.Remove(key);
        public void Set(string key, byte[] value) => _store[key] = value;
        public bool TryGetValue(string key, out byte[] value) => _store.TryGetValue(key, out value!);
    }

    private sealed class TestUrlHelper : IUrlHelper
    {
        public ActionContext ActionContext { get; }
        public TestUrlHelper(ActionContext ctx) => ActionContext = ctx;

        public string? Action(UrlActionContext actionContext)
        {
            var qs = actionContext.Values is null
                ? ""
                : "?" + string.Join("&", actionContext.Values.GetType().GetProperties()
                    .Select(p => $"{p.Name}={Uri.EscapeDataString(p.GetValue(actionContext.Values)?.ToString() ?? "")}"));
            return $"/{actionContext.Controller ?? "Checkout"}/{actionContext.Action}{qs}";
        }

        public string? Content(string? contentPath) => contentPath ?? "";
        public bool IsLocalUrl(string? url) => !string.IsNullOrEmpty(url) && url.StartsWith('/');
        public string? Link(string? routeName, object? values) => "/";
        public string? RouteUrl(UrlRouteContext routeContext) => "/";
    }

    private sealed class FakeCartService : ICartService
    {
        public List<CartItem> Items { get; set; } = new();
        public List<CartItem> GetCart() => Items;
        public void AddItem(int productId, string productName, long unitPrice, string? imageUrl, int quantity = 1, int variantId = 0, string? variantInfo = null)
            => Items.Add(new CartItem { ProductId = productId, ProductName = productName, UnitPrice = unitPrice, ImageUrl = imageUrl, Quantity = quantity, VariantId = variantId, VariantInfo = variantInfo });
        public void RemoveItem(int productId, int variantId = 0) => Items.RemoveAll(i => i.ProductId == productId && i.VariantId == variantId);
        public void UpdateQuantity(int productId, int quantity, int variantId = 0)
        {
            var item = Items.FirstOrDefault(i => i.ProductId == productId && i.VariantId == variantId);
            if (item is not null) item.Quantity = quantity;
        }
        public void ClearCart() => Items.Clear();
        public int GetItemCount() => Items.Sum(i => i.Quantity);
        public long GetTotal() => Items.Sum(i => i.Subtotal);
    }

    private sealed class CountingEmailSender : IEmailSender
    {
        public int SendCount { get; private set; }
        public Task SendEmailAsync(string toEmail, string subject, string htmlBody)
        {
            SendCount++;
            return Task.CompletedTask;
        }
    }

    private sealed class NoopClientProxy : IClientProxy
    {
        public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class NoopHubClients : IHubClients
    {
        private static readonly NoopClientProxy Proxy = new();
        public IClientProxy All => Proxy;
        public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => Proxy;
        public IClientProxy Client(string connectionId) => Proxy;
        public IClientProxy Clients(IReadOnlyList<string> connectionIds) => Proxy;
        public IClientProxy Group(string groupName) => Proxy;
        public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => Proxy;
        public IClientProxy Groups(IReadOnlyList<string> groupNames) => Proxy;
        public IClientProxy User(string userId) => Proxy;
        public IClientProxy Users(IReadOnlyList<string> userIds) => Proxy;
    }

    private sealed class NoopGroupManager : IGroupManager
    {
        public Task AddToGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RemoveFromGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class NoopHubContext<THub> : IHubContext<THub> where THub : Hub
    {
        public IHubClients Clients { get; } = new NoopHubClients();
        public IGroupManager Groups { get; } = new NoopGroupManager();
    }

    private sealed class TestEnv : IDisposable
    {
        public required SqliteConnection Connection { get; init; }
        public required ServiceProvider RootServices { get; init; }
        public required IServiceScope Scope { get; init; }
        public required AppDbContext Db { get; init; }
        public required FakeCartService Cart { get; init; }
        public required CountingEmailSender Email { get; init; }
        public required IHttpContextAccessor Accessor { get; init; }
        public IServiceProvider Sp => Scope.ServiceProvider;

        public void Dispose()
        {
            Scope.Dispose();
            RootServices.Dispose();
            Connection.Dispose();
        }
    }

    private static async Task<TestEnv> CreateEnvAsync()
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();

        var cart = new FakeCartService();
        var email = new CountingEmailSender();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<AppDbContext>(o => o.UseSqlite(connection));
        services.AddIdentity<AppUser, IdentityRole>(o =>
        {
            o.Password.RequireDigit = true;
            o.Password.RequireLowercase = true;
            o.Password.RequireUppercase = true;
            o.Password.RequireNonAlphanumeric = true;
            o.Password.RequiredLength = 6;
            o.User.RequireUniqueEmail = true;
        })
        .AddEntityFrameworkStores<AppDbContext>()
        .AddDefaultTokenProviders();
        services.AddControllersWithViews();
        services.AddHttpContextAccessor();
        services.AddSingleton<IWebHostEnvironment>(new FakeWebHostEnvironment("Development"));
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<ICartService>(cart);

        var root = services.BuildServiceProvider();
        var scope = root.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        // DB-011 guard: build the SQLite schema through real EF migrations.
        await db.Database.MigrateAsync();

        return new TestEnv
        {
            Connection = connection,
            RootServices = root,
            Scope = scope,
            Db = db,
            Cart = cart,
            Email = email,
            Accessor = scope.ServiceProvider.GetRequiredService<IHttpContextAccessor>()
        };
    }

    private static DefaultHttpContext CreateHttp(AppUser user)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, user.Id),
            new(ClaimTypes.Name, user.UserName ?? user.Email ?? "user"),
            new(ClaimTypes.Email, user.Email ?? "")
        };
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(claims, "TestAuth")),
            Session = new FakeSession()
        };
        http.RequestAborted = CancellationToken.None;
        http.Request.Scheme = "https";
        http.Request.Host = new HostString("localhost");
        return http;
    }

    private static async Task<AppUser> CreateUserAsync(TestEnv env, string email)
    {
        var userManager = env.Sp.GetRequiredService<UserManager<AppUser>>();
        var user = new AppUser
        {
            UserName = email,
            Email = email,
            FullName = ValidName,
            PhoneNumber = ValidPhone,
            EmailConfirmed = true
        };
        var result = await userManager.CreateAsync(user, "Test@123");
        Assert.True(result.Succeeded, string.Join("; ", result.Errors.Select(e => e.Description)));
        return user;
    }

    private static async Task<Product> SeedProductAsync(TestEnv env, string name, long price = 100_000, int stock = 10)
    {
        var product = new Product { Name = name, Price = price, Stock = stock };
        env.Db.Products.Add(product);
        await env.Db.SaveChangesAsync();
        env.Db.ChangeTracker.Clear();
        return product;
    }

    private static async Task SeedDefaultAddressAsync(TestEnv env, AppUser user)
    {
        env.Db.UserAddresses.Add(new UserAddress
        {
            UserId = user.Id,
            ReceiverName = ValidName,
            Phone = ValidPhone,
            Province = ValidProvince,
            District = ValidDistrict,
            Ward = ValidWard,
            Detail = ValidDetail,
            IsDefault = true
        });
        await env.Db.SaveChangesAsync();
        env.Db.ChangeTracker.Clear();
    }

    private static void AddProductToCart(TestEnv env, Product product, int quantity = 1, int variantId = 0, long? unitPrice = null)
    {
        env.Cart.Items.Add(new CartItem
        {
            ProductId = product.Id,
            ProductName = product.Name,
            UnitPrice = unitPrice ?? product.Price,
            Quantity = quantity,
            VariantId = variantId
        });
    }

    private static CheckoutController BuildCheckoutController(
        TestEnv env, DefaultHttpContext http, ICartService? cart = null)
    {
        env.Accessor.HttpContext = http;
        var sp = env.Sp;
        var controller = new CheckoutController(
            new ProductRepository(env.Db),
            new OrderRepository(env.Db),
            cart ?? env.Cart,
            env.Db,
            sp.GetRequiredService<UserManager<AppUser>>(),
            env.Email,
            new NoopHubContext<AdminHub>(),
            new StockService(env.Db),
            NullLogger<CheckoutController>.Instance,
            new FakeWebHostEnvironment("Development"),
            Options.Create(new VietQrOptions()));
        controller.ControllerContext = new ControllerContext { HttpContext = http };
        controller.TempData = new TempDataDictionary(http, new DummyTempDataProvider());
        controller.Url = new TestUrlHelper(new ActionContext { HttpContext = http, RouteData = new RouteData() });
        return controller;
    }

    private static CheckoutViewModel NewVm() => new()
    {
        ShippingName = ValidName,
        ShippingProvince = ValidProvince,
        ShippingDistrict = ValidDistrict,
        ShippingWard = ValidWard,
        ShippingDetail = ValidDetail,
        ShippingAddress = ValidAddress,
        ShippingPhone = ValidPhone,
        PaymentMethod = PaymentMethod.COD,
        SaveAddress = false
    };

    private static CheckoutController.PlaceOrderJsonDto NewDto() => new()
    {
        ShippingName = ValidName,
        ShippingProvince = ValidProvince,
        ShippingDistrict = ValidDistrict,
        ShippingWard = ValidWard,
        ShippingDetail = ValidDetail,
        ShippingAddress = ValidAddress,
        ShippingPhone = ValidPhone,
        PaymentMethod = "COD",
        SaveAddress = false
    };

    private static JsonElement ReadJson(IActionResult result)
    {
        var json = Assert.IsType<JsonResult>(result);
        Assert.NotNull(json.Value);
        return JsonSerializer.SerializeToElement(json.Value);
    }

    private static List<string> ModelStateErrors(Controller controller)
        => controller.ModelState.Values.SelectMany(v => v.Errors).Select(e => e.ErrorMessage).ToList();

    // =========================================================================
    // A1: stale QuoteSignature blocks ordering and refreshes the view
    // =========================================================================

    [Fact]
    public async Task PlaceOrder_StaleQuoteSignature_BlocksOrderAndRefreshesViewModel()
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, $"wave1-stale-form-{Guid.NewGuid():N}@test.vn");
        var product = await SeedProductAsync(env, "Wave1 Stale Headphone", price: 100_000, stock: 5);
        await SeedDefaultAddressAsync(env, user);
        AddProductToCart(env, product, quantity: 1);

        var indexController = BuildCheckoutController(env, CreateHttp(user));
        var indexView = Assert.IsType<ViewResult>(await indexController.Index());
        var initialVm = Assert.IsType<CheckoutViewModel>(indexView.Model);
        Assert.True(initialVm.HasShippingQuote);
        Assert.False(string.IsNullOrWhiteSpace(initialVm.QuoteSignature));
        Assert.Equal(100_000, initialVm.Subtotal);
        var oldSignature = initialVm.QuoteSignature;
        var oldGrandTotal = initialVm.GrandTotal;

        env.Db.ChangeTracker.Clear();
        var tracked = await env.Db.Products.SingleAsync(p => p.Id == product.Id);
        tracked.Price = 200_000;
        await env.Db.SaveChangesAsync();
        env.Db.ChangeTracker.Clear();

        var postController = BuildCheckoutController(env, CreateHttp(user));
        var result = await postController.PlaceOrder(initialVm);

        var view = Assert.IsType<ViewResult>(result);
        Assert.Equal(nameof(CheckoutController.Index), view.ViewName);
        var refreshed = Assert.IsType<CheckoutViewModel>(view.Model);
        Assert.Equal(200_000, refreshed.Subtotal);
        Assert.Equal(200_000, Assert.Single(refreshed.Items).UnitPrice);
        Assert.NotEqual(oldGrandTotal, refreshed.GrandTotal);
        Assert.False(string.IsNullOrWhiteSpace(refreshed.QuoteSignature));
        Assert.NotEqual(oldSignature, refreshed.QuoteSignature);
        Assert.True(refreshed.HasShippingQuote);
        Assert.Contains(QuoteChangedMessage, ModelStateErrors(postController));

        env.Db.ChangeTracker.Clear();
        Assert.Equal(0, await env.Db.Orders.AsNoTracking().CountAsync());
        Assert.Equal(0, await env.Db.OrderItems.AsNoTracking().CountAsync());
        Assert.Equal(0, await env.Db.StockLogs.AsNoTracking().CountAsync());
        Assert.Equal(5, (await env.Db.Products.AsNoTracking().SingleAsync(p => p.Id == product.Id)).Stock);
    }

    [Fact]
    public async Task PlaceOrderJson_StaleQuoteSignature_ReturnsQuoteChangedWithoutSideEffects()
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, $"wave1-stale-json-{Guid.NewGuid():N}@test.vn");
        var product = await SeedProductAsync(env, "Wave1 Stale Json Headphone", price: 100_000, stock: 5);
        await SeedDefaultAddressAsync(env, user);
        AddProductToCart(env, product, quantity: 1);

        var indexController = BuildCheckoutController(env, CreateHttp(user));
        var indexView = Assert.IsType<ViewResult>(await indexController.Index());
        var indexVm = Assert.IsType<CheckoutViewModel>(indexView.Model);
        Assert.False(string.IsNullOrWhiteSpace(indexVm.QuoteSignature));

        env.Db.ChangeTracker.Clear();
        var tracked = await env.Db.Products.SingleAsync(p => p.Id == product.Id);
        tracked.Price = 200_000;
        await env.Db.SaveChangesAsync();
        env.Db.ChangeTracker.Clear();

        var dto = NewDto();
        dto.QuoteSignature = indexVm.QuoteSignature;
        var postController = BuildCheckoutController(env, CreateHttp(user));
        var root = ReadJson(await postController.PlaceOrderJson(dto));

        Assert.False(root.GetProperty("success").GetBoolean(), root.ToString());
        Assert.True(root.GetProperty("quoteChanged").GetBoolean(), root.ToString());
        Assert.Equal(QuoteChangedMessage, root.GetProperty("message").GetString());

        env.Db.ChangeTracker.Clear();
        Assert.Equal(0, await env.Db.Orders.AsNoTracking().CountAsync());
        Assert.Equal(5, (await env.Db.Products.AsNoTracking().SingleAsync(p => p.Id == product.Id)).Stock);
    }

    // =========================================================================
    // C1: atomic removal of only the ordered cart lines inside CreateOrderAsync
    // =========================================================================

    [Fact]
    public async Task PlaceOrder_RemovesOnlyOrderedCartQuantities_AndLeavesConcurrentItemsUntouched()
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, $"wave1-cart-{Guid.NewGuid():N}@test.vn");
        var productA = await SeedProductAsync(env, "Wave1 Cart A", price: 100_000, stock: 10);
        var productC = await SeedProductAsync(env, "Wave1 Cart C", price: 100_000, stock: 10);
        var productConcurrent = await SeedProductAsync(env, "Wave1 Cart Concurrent", price: 100_000, stock: 10);

        var variantProduct = new Product { Name = "Wave1 Cart Variant", Price = 150_000, Stock = 0 };
        var variantOrdered = new ProductVariant
        {
            Color = "Đen", OptionName = "A", PriceType = "fixed", Price = 150_000, Stock = 10,
            SKU = $"W1A-{Guid.NewGuid():N}"[..12]
        };
        var variantConcurrent = new ProductVariant
        {
            Color = "Trắng", OptionName = "B", PriceType = "fixed", Price = 150_000, Stock = 10,
            SKU = $"W1B-{Guid.NewGuid():N}"[..12]
        };
        variantProduct.Variants.Add(variantOrdered);
        variantProduct.Variants.Add(variantConcurrent);
        variantProduct.SyncStockFromVariants();
        env.Db.Products.Add(variantProduct);
        await env.Db.SaveChangesAsync();

        env.Db.UserCarts.Add(new UserCart
        {
            UserId = user.Id,
            Items = new List<UserCartItem>
            {
                new() { ProductId = productA.Id, VariantId = null, Quantity = 2 },
                new() { ProductId = productC.Id, VariantId = null, Quantity = 5 },
                new() { ProductId = productConcurrent.Id, VariantId = null, Quantity = 2 },
                new() { ProductId = variantProduct.Id, VariantId = variantOrdered.Id, Quantity = 3 },
                new() { ProductId = variantProduct.Id, VariantId = variantConcurrent.Id, Quantity = 2 }
            }
        });
        await env.Db.SaveChangesAsync();
        env.Db.ChangeTracker.Clear();

        // Snapshot shown to the customer: A qty2, C qty2, ordered variant qty1.
        // Concurrent items (B, variant2) and excess quantities remain in the DB cart.
        AddProductToCart(env, productA, quantity: 2);
        AddProductToCart(env, productC, quantity: 2);
        AddProductToCart(env, variantProduct, quantity: 1, variantId: variantOrdered.Id, unitPrice: 150_000);

        var controller = BuildCheckoutController(env, CreateHttp(user));
        var result = await controller.PlaceOrder(NewVm());

        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal(nameof(CheckoutController.Success), redirect.ActionName);
        Assert.Empty(env.Cart.Items);

        env.Db.ChangeTracker.Clear();
        var remaining = await env.Db.UserCartItems.AsNoTracking().ToListAsync();

        Assert.DoesNotContain(remaining, i => i.ProductId == productA.Id && i.VariantId == null);

        var remainingC = Assert.Single(remaining, i => i.ProductId == productC.Id && i.VariantId == null);
        Assert.Equal(3, remainingC.Quantity);

        var remainingConcurrent = Assert.Single(remaining, i => i.ProductId == productConcurrent.Id && i.VariantId == null);
        Assert.Equal(2, remainingConcurrent.Quantity);

        var remainingVariantOrdered = Assert.Single(remaining, i => i.ProductId == variantProduct.Id && i.VariantId == variantOrdered.Id);
        Assert.Equal(2, remainingVariantOrdered.Quantity);

        var remainingVariantConcurrent = Assert.Single(remaining, i => i.ProductId == variantProduct.Id && i.VariantId == variantConcurrent.Id);
        Assert.Equal(2, remainingVariantConcurrent.Quantity);

        var order = await env.Db.Orders.AsNoTracking().Include(o => o.OrderItems).SingleAsync();
        Assert.Equal(3, order.OrderItems.Count);
        Assert.Contains(order.OrderItems, oi => oi.ProductId == productA.Id && oi.Quantity == 2);
        Assert.Contains(order.OrderItems, oi => oi.ProductId == productC.Id && oi.Quantity == 2);
        Assert.Contains(order.OrderItems, oi => oi.ProductId == variantProduct.Id && oi.VariantId == variantOrdered.Id && oi.Quantity == 1);
    }

    [Fact]
    public async Task PlaceOrder_WithDbCartService_ClearsOrderedCartRows()
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, $"wave1-dbcart-{Guid.NewGuid():N}@test.vn");
        var productA = await SeedProductAsync(env, "Wave1 DbCart A", price: 100_000, stock: 10);
        var productB = await SeedProductAsync(env, "Wave1 DbCart B", price: 120_000, stock: 10);

        var http = CreateHttp(user);
        env.Accessor.HttpContext = http;
        var cart = new DbCartService(env.Accessor, env.Db);
        cart.AddItem(productA.Id, productA.Name, productA.Price, null, 2);
        cart.AddItem(productB.Id, productB.Name, productB.Price, null, 1);

        var controller = BuildCheckoutController(env, http, cart);
        var result = await controller.PlaceOrder(NewVm());

        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal(nameof(CheckoutController.Success), redirect.ActionName);

        env.Db.ChangeTracker.Clear();
        Assert.Equal(0, await env.Db.UserCartItems.AsNoTracking().CountAsync());
        Assert.Empty(cart.GetCart());
    }

    // =========================================================================
    // F3: HasShippingQuote distinguishes missing location from a 0₫ quote
    // =========================================================================

    [Fact]
    public async Task HasShippingQuote_IsFalseWhenProvinceOrDistrictMissing_OnIndexAndPlaceOrderReload()
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, $"wave1-noquote-{Guid.NewGuid():N}@test.vn");
        var product = await SeedProductAsync(env, "Wave1 NoQuote Headphone", price: 100_000, stock: 5);
        AddProductToCart(env, product, quantity: 1);

        var indexController = BuildCheckoutController(env, CreateHttp(user));
        var indexView = Assert.IsType<ViewResult>(await indexController.Index());
        var indexVm = Assert.IsType<CheckoutViewModel>(indexView.Model);
        Assert.False(indexVm.HasShippingQuote);
        Assert.Equal(0, indexVm.ShippingFee);

        var missingLocationVm = NewVm();
        missingLocationVm.ShippingProvince = null;
        missingLocationVm.ShippingDistrict = null;
        missingLocationVm.ShippingAddress = ValidDetail;
        missingLocationVm.ShippingDetail = ValidDetail;
        var postController = BuildCheckoutController(env, CreateHttp(user));
        var result = await postController.PlaceOrder(missingLocationVm);

        var view = Assert.IsType<ViewResult>(result);
        Assert.Equal(nameof(CheckoutController.Index), view.ViewName);
        var reloaded = Assert.IsType<CheckoutViewModel>(view.Model);
        Assert.False(reloaded.HasShippingQuote);
        Assert.Equal(0, reloaded.ShippingFee);

        env.Db.ChangeTracker.Clear();
        Assert.Equal(0, await env.Db.Orders.AsNoTracking().CountAsync());
    }

    [Fact]
    public async Task Index_HasShippingQuoteIsTrueWhenLocationValid()
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, $"wave1-quoted-{Guid.NewGuid():N}@test.vn");
        var product = await SeedProductAsync(env, "Wave1 Quoted Headphone", price: 100_000, stock: 5);
        await SeedDefaultAddressAsync(env, user);
        AddProductToCart(env, product, quantity: 1);

        var indexController = BuildCheckoutController(env, CreateHttp(user));
        var indexView = Assert.IsType<ViewResult>(await indexController.Index());
        var vm = Assert.IsType<CheckoutViewModel>(indexView.Model);

        Assert.True(vm.HasShippingQuote);
        Assert.False(string.IsNullOrWhiteSpace(vm.QuoteSignature));
    }
}

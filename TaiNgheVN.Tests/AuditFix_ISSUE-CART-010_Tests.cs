using System.ComponentModel.DataAnnotations;
using System.Reflection;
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
using TaiNgheVN.Infrastructure.Services;
using TaiNgheVN.Web.Controllers;
using TaiNgheVN.Web.Hubs;
using TaiNgheVN.Web.Models;
using TaiNgheVN.Web.Services;

namespace TaiNgheVN.Tests;

/// <summary>
/// Regression tests for ISSUE-CART-010: PlaceOrderJson (the JSON checkout entrypoint) duplicated
/// validation with the form PlaceOrder path and drifted from CheckoutViewModel/UserAddress bounds.
/// ShippingDetail (<=200), Province/District/Ward (<=100) and trimmed length limits must be
/// enforced identically by both entrypoints before any order/stock/address mutation, SaveAddress
/// must never persist UserAddress fields beyond the DB-016 constants, and exact boundaries must
/// still be accepted. Harness uses real EF migrations (MigrateAsync) per DB-011 guard.
/// </summary>
public class AuditFix_ISSUE_CART_010_Tests
{
    private const string ValidName = "Cart 010 User";
    private const string ValidProvince = "Thành phố Hồ Chí Minh";
    private const string ValidDistrict = "Quận Tân Phú";
    private const string ValidWard = "Phường Tân Sơn Nhì";
    private const string ValidAddress = "123 Cart 010 Street";
    private const string ValidPhone = "0901234567";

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
        public string Id => "cart010-session";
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
            => Items.Add(new CartItem { ProductId = productId, ProductName = productName, UnitPrice = unitPrice, Quantity = quantity, VariantId = variantId, VariantInfo = variantInfo, ImageUrl = imageUrl });
        public void RemoveItem(int productId, int variantId = 0) => Items.RemoveAll(i => i.ProductId == productId && i.VariantId == variantId);
        public void UpdateQuantity(int productId, int quantity, int variantId = 0) { }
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

    private sealed class NullPaymentGateway : IPaymentGateway
    {
        public Task<PaymentResult> ProcessPayment(Order order)
            => Task.FromResult(PaymentResult.Success($"MOCK-{order.Id}", "Mock approved."));
    }

    private sealed class UnusedMoMoService : IMoMoPaymentService
    {
        public Task<MoMoCreatePaymentResult> CreatePaymentAsync(
            Order order, string redirectUrl, string ipnUrl, CancellationToken cancellationToken = default)
            => Task.FromResult(MoMoCreatePaymentResult.Failure("Not used in CART-010 tests."));
        public Task<MoMoQueryPaymentResult> QueryPaymentAsync(string momoOrderId, CancellationToken cancellationToken = default)
            => Task.FromResult(MoMoQueryPaymentResult.Failure("Not used in CART-010 tests."));
        public bool VerifyCallbackSignature(MoMoCallbackPayload payload) => false;
        public bool TryParseOrderId(string? momoOrderId, out int orderId) { orderId = 0; return false; }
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
        public required IServiceProvider Services { get; init; }
        public required CountingEmailSender Email { get; init; }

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
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<AppDbContext>();
        // DB-011 guard: build the SQLite schema through real EF migrations (MigrateAsync).
        await db.Database.MigrateAsync();

        return new TestEnv
        {
            Connection = connection,
            RootServices = root,
            Scope = scope,
            Db = db,
            Cart = cart,
            Services = sp,
            Email = email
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
        var userManager = env.Services.GetRequiredService<UserManager<AppUser>>();
        var user = new AppUser
        {
            UserName = email,
            Email = email,
            FullName = "Cart 010 User",
            EmailConfirmed = true
        };
        var result = await userManager.CreateAsync(user, "Test@123");
        Assert.True(result.Succeeded, string.Join("; ", result.Errors.Select(e => e.Description)));
        return user;
    }

    private static async Task<Product> SeedProductAsync(TestEnv env, int stock = 5, long price = 100_000)
    {
        var product = new Product { Name = "Cart010 Headphone", Price = price, Stock = stock };
        env.Db.Products.Add(product);
        await env.Db.SaveChangesAsync();
        env.Db.ChangeTracker.Clear();
        return product;
    }

    private static void AddProductToCart(TestEnv env, Product product, int quantity = 1)
    {
        env.Cart.Items.Add(new CartItem
        {
            ProductId = product.Id,
            ProductName = product.Name,
            UnitPrice = product.Price,
            Quantity = quantity,
            VariantId = 0
        });
    }

    private static CheckoutController BuildCheckoutController(TestEnv env, DefaultHttpContext http)
    {
        env.Services.GetRequiredService<IHttpContextAccessor>().HttpContext = http;
        var sp = env.Services;
        var controller = new CheckoutController(
            new ProductRepository(env.Db),
            new OrderRepository(env.Db),
            env.Cart,
            env.Db,
            sp.GetRequiredService<UserManager<AppUser>>(),
            env.Email,
            new NoopHubContext<AdminHub>(),
            new NullPaymentGateway(),
            new UnusedMoMoService(),
            Options.Create(new MoMoOptions()),
            new StockService(env.Db),
            new ConfigurationBuilder().Build(),
            NullLogger<CheckoutController>.Instance,
            new FakeWebHostEnvironment("Development"),
            Options.Create(new VietQrOptions()));
        controller.ControllerContext = new ControllerContext { HttpContext = http };
        controller.TempData = new TempDataDictionary(http, new DummyTempDataProvider());
        controller.Url = new TestUrlHelper(new ActionContext { HttpContext = http, RouteData = new RouteData() });
        return controller;
    }

    private static CheckoutController.PlaceOrderJsonDto NewDto(bool saveAddress = true) => new()
    {
        ShippingName = ValidName,
        ShippingProvince = ValidProvince,
        ShippingDistrict = ValidDistrict,
        ShippingAddress = ValidAddress,
        ShippingPhone = ValidPhone,
        PaymentMethod = "COD",
        SaveAddress = saveAddress
    };

    private static CheckoutViewModel NewVm(bool saveAddress = true) => new()
    {
        ShippingName = ValidName,
        ShippingProvince = ValidProvince,
        ShippingDistrict = ValidDistrict,
        ShippingAddress = ValidAddress,
        ShippingPhone = ValidPhone,
        PaymentMethod = PaymentMethod.COD,
        SaveAddress = saveAddress
    };

    private static JsonElement ReadJson(IActionResult result)
    {
        var json = Assert.IsType<JsonResult>(result);
        Assert.NotNull(json.Value);
        return JsonSerializer.SerializeToElement(json.Value);
    }

    private static List<string> ErrorsForKey(Controller controller, string key)
        => controller.ModelState
            .Where(kv => string.Equals(kv.Key, key, StringComparison.Ordinal)
                || kv.Key.EndsWith("." + key, StringComparison.Ordinal))
            .SelectMany(kv => kv.Value?.Errors.Select(e => e.ErrorMessage) ?? Enumerable.Empty<string>())
            .ToList();

    /// <summary>
    /// Appends trailing punctuation that ShippingFeeCalculator.NormalizeKey ignores, so the raw
    /// value is still recognized as the canonical catalog name while exceeding the 100-char limit.
    /// </summary>
    private static string OverlongCatalogName(string canonicalName, int maxLength)
        => canonicalName + new string('!', maxLength + 1 - canonicalName.Length);

    private static async Task AssertNoSideEffectsAsync(TestEnv env, int productId)
    {
        env.Db.ChangeTracker.Clear();
        Assert.Equal(0, await env.Db.Orders.AsNoTracking().CountAsync());
        Assert.Equal(0, await env.Db.OrderItems.AsNoTracking().CountAsync());
        Assert.Equal(0, await env.Db.StockLogs.AsNoTracking().CountAsync());
        Assert.Equal(0, await env.Db.UserAddresses.AsNoTracking().CountAsync());
        Assert.Equal(5, (await env.Db.Products.AsNoTracking().SingleAsync(p => p.Id == productId)).Stock);
        Assert.Equal(1, env.Cart.GetItemCount());
        Assert.Equal(0, env.Email.SendCount);
    }

    private static void AssertStringLengthAttribute(Type type, string propertyName, int expectedMaxLength)
    {
        var prop = type.GetProperty(propertyName, BindingFlags.Public | BindingFlags.Instance);
        Assert.NotNull(prop);
        var attr = prop!.GetCustomAttribute<StringLengthAttribute>();
        Assert.NotNull(attr);
        Assert.Equal(expectedMaxLength, attr!.MaximumLength);
    }

    // =========================================================================
    // 1. Shared contract + DTO annotations
    // =========================================================================

    [Fact]
    public void PlaceOrderJsonDto_AndViewModel_ShareLengthBoundsWithUserAddress()
    {
        var dtoType = typeof(CheckoutController.PlaceOrderJsonDto);
        AssertStringLengthAttribute(dtoType, nameof(CheckoutController.PlaceOrderJsonDto.ShippingName), UserAddress.ReceiverNameMaxLength);
        AssertStringLengthAttribute(dtoType, nameof(CheckoutController.PlaceOrderJsonDto.ShippingProvince), UserAddress.AddressPartMaxLength);
        AssertStringLengthAttribute(dtoType, nameof(CheckoutController.PlaceOrderJsonDto.ShippingDistrict), UserAddress.AddressPartMaxLength);
        AssertStringLengthAttribute(dtoType, nameof(CheckoutController.PlaceOrderJsonDto.ShippingWard), UserAddress.AddressPartMaxLength);
        AssertStringLengthAttribute(dtoType, nameof(CheckoutController.PlaceOrderJsonDto.ShippingDetail), 200);
        AssertStringLengthAttribute(dtoType, nameof(CheckoutController.PlaceOrderJsonDto.ShippingAddress), UserAddress.DetailMaxLength);
        AssertStringLengthAttribute(dtoType, nameof(CheckoutController.PlaceOrderJsonDto.ShippingPhone), UserAddress.PhoneMaxLength);

        Assert.Equal(UserAddress.ReceiverNameMaxLength, ReadPublicIntConst(typeof(CheckoutViewModel), "ShippingNameMaxLength"));
        Assert.Equal(UserAddress.AddressPartMaxLength, ReadPublicIntConst(typeof(CheckoutViewModel), "ShippingProvinceMaxLength"));
        Assert.Equal(UserAddress.AddressPartMaxLength, ReadPublicIntConst(typeof(CheckoutViewModel), "ShippingDistrictMaxLength"));
        Assert.Equal(UserAddress.AddressPartMaxLength, ReadPublicIntConst(typeof(CheckoutViewModel), "ShippingWardMaxLength"));
        Assert.Equal(200, ReadPublicIntConst(typeof(CheckoutViewModel), "ShippingDetailMaxLength"));
        Assert.Equal(UserAddress.DetailMaxLength, ReadPublicIntConst(typeof(CheckoutViewModel), "ShippingAddressMaxLength"));
        Assert.Equal(UserAddress.PhoneMaxLength, ReadPublicIntConst(typeof(CheckoutViewModel), "ShippingPhoneMaxLength"));
    }

    private static int? ReadPublicIntConst(Type type, string name)
    {
        var field = type.GetField(name, BindingFlags.Public | BindingFlags.Static);
        if (field is null || !field.IsLiteral) return null;
        return Convert.ToInt32(field.GetRawConstantValue());
    }

    // =========================================================================
    // 2. Overlong ShippingDetail: JSON + form reject before mutations
    // =========================================================================

    [Theory]
    [InlineData(201)]
    [InlineData(301)]
    [InlineData(1000)]
    public async Task PlaceOrderJson_OverlongShippingDetail_RejectedBeforeOrderStockAddressMutations(int detailLength)
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, $"cart010-json-detail-{detailLength}-{Guid.NewGuid():N}@test.vn");
        var product = await SeedProductAsync(env, stock: 5);
        AddProductToCart(env, product);
        var controller = BuildCheckoutController(env, CreateHttp(user));
        var dto = NewDto(saveAddress: true);
        dto.ShippingDetail = new string('d', detailLength);

        var root = ReadJson(await controller.PlaceOrderJson(dto));

        Assert.False(root.GetProperty("success").GetBoolean(), root.ToString());
        Assert.Contains("tối đa 200", root.GetProperty("message").GetString() ?? "", StringComparison.OrdinalIgnoreCase);
        await AssertNoSideEffectsAsync(env, product.Id);
    }

    [Theory]
    [InlineData(201)]
    [InlineData(301)]
    [InlineData(1000)]
    public async Task PlaceOrder_FormOverlongShippingDetail_RejectedBeforeOrderStockAddressMutations(int detailLength)
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, $"cart010-form-detail-{detailLength}-{Guid.NewGuid():N}@test.vn");
        var product = await SeedProductAsync(env, stock: 5);
        AddProductToCart(env, product);
        var controller = BuildCheckoutController(env, CreateHttp(user));
        var vm = NewVm(saveAddress: true);
        vm.ShippingDetail = new string('d', detailLength);

        var result = await controller.PlaceOrder(vm);

        var view = Assert.IsType<ViewResult>(result);
        Assert.Equal("Index", view.ViewName);
        Assert.False(controller.ModelState.IsValid);
        Assert.Contains(ErrorsForKey(controller, nameof(CheckoutViewModel.ShippingDetail)),
            e => e.Contains("tối đa 200", StringComparison.OrdinalIgnoreCase));
        await AssertNoSideEffectsAsync(env, product.Id);
    }

    [Fact]
    public async Task PlaceOrderJson_PaddedOverlongDetail_TrimmedThenRejected_NoSideEffects()
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, $"cart010-json-detail-pad-{Guid.NewGuid():N}@test.vn");
        var product = await SeedProductAsync(env, stock: 5);
        AddProductToCart(env, product);
        var controller = BuildCheckoutController(env, CreateHttp(user));
        var dto = NewDto(saveAddress: true);
        dto.ShippingDetail = "  " + new string('d', 201) + "  ";

        var root = ReadJson(await controller.PlaceOrderJson(dto));

        Assert.False(root.GetProperty("success").GetBoolean(), root.ToString());
        Assert.Contains("tối đa 200", root.GetProperty("message").GetString() ?? "", StringComparison.OrdinalIgnoreCase);
        await AssertNoSideEffectsAsync(env, product.Id);
    }

    // =========================================================================
    // 3. Overlong ShippingName/ShippingAddress + SaveAddress cannot exceed UserAddress
    // =========================================================================

    [Theory]
    [InlineData(301)]
    [InlineData(1000)]
    public async Task PlaceOrderJson_OverlongShippingAddress_RejectedWithSharedMaxLengthMessage(int addressLength)
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, $"cart010-json-address-{addressLength}-{Guid.NewGuid():N}@test.vn");
        var product = await SeedProductAsync(env, stock: 5);
        AddProductToCart(env, product);
        var controller = BuildCheckoutController(env, CreateHttp(user));
        var dto = NewDto(saveAddress: true);
        dto.ShippingDetail = null;
        dto.ShippingAddress = new string('a', addressLength);

        var root = ReadJson(await controller.PlaceOrderJson(dto));

        Assert.False(root.GetProperty("success").GetBoolean(), root.ToString());
        Assert.Contains("tối đa 300", root.GetProperty("message").GetString() ?? "", StringComparison.OrdinalIgnoreCase);
        await AssertNoSideEffectsAsync(env, product.Id);
    }

    [Theory]
    [InlineData(301)]
    [InlineData(1000)]
    public async Task PlaceOrder_FormOverlongShippingAddress_RejectedBeforeSavingUserAddress(int addressLength)
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, $"cart010-form-address-{addressLength}-{Guid.NewGuid():N}@test.vn");
        var product = await SeedProductAsync(env, stock: 5);
        AddProductToCart(env, product);
        var controller = BuildCheckoutController(env, CreateHttp(user));
        var vm = NewVm(saveAddress: true);
        vm.ShippingDetail = null;
        vm.ShippingAddress = new string('a', addressLength);

        var result = await controller.PlaceOrder(vm);

        var view = Assert.IsType<ViewResult>(result);
        Assert.Equal("Index", view.ViewName);
        Assert.False(controller.ModelState.IsValid);
        Assert.Contains(ErrorsForKey(controller, nameof(CheckoutViewModel.ShippingAddress)),
            e => e.Contains("tối đa 300", StringComparison.OrdinalIgnoreCase));
        await AssertNoSideEffectsAsync(env, product.Id);
    }

    [Theory]
    [InlineData(101)]
    [InlineData(500)]
    public async Task PlaceOrder_FormOverlongShippingName_RejectedNoSideEffects(int nameLength)
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, $"cart010-form-name-{nameLength}-{Guid.NewGuid():N}@test.vn");
        var product = await SeedProductAsync(env, stock: 5);
        AddProductToCart(env, product);
        var controller = BuildCheckoutController(env, CreateHttp(user));
        var vm = NewVm(saveAddress: true);
        vm.ShippingName = new string('n', nameLength);

        var result = await controller.PlaceOrder(vm);

        var view = Assert.IsType<ViewResult>(result);
        Assert.Equal("Index", view.ViewName);
        Assert.False(controller.ModelState.IsValid);
        Assert.Contains(ErrorsForKey(controller, nameof(CheckoutViewModel.ShippingName)),
            e => e.Contains("tối đa 100", StringComparison.OrdinalIgnoreCase));
        await AssertNoSideEffectsAsync(env, product.Id);
    }

    // =========================================================================
    // 4. Overlong Province/District/Ward: both entrypoints enforce <=100 after trim
    // =========================================================================

    [Theory]
    [InlineData("province")]
    [InlineData("district")]
    [InlineData("ward")]
    public async Task PlaceOrderJson_OverlongLocationField_RejectedNoSideEffects(string field)
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, $"cart010-json-loc-{field}-{Guid.NewGuid():N}@test.vn");
        var product = await SeedProductAsync(env, stock: 5);
        AddProductToCart(env, product);
        var controller = BuildCheckoutController(env, CreateHttp(user));
        var dto = NewDto(saveAddress: true);
        var overlong = field switch
        {
            "province" => OverlongCatalogName(ValidProvince, UserAddress.AddressPartMaxLength),
            "district" => OverlongCatalogName(ValidDistrict, UserAddress.AddressPartMaxLength),
            _ => OverlongCatalogName(ValidWard, UserAddress.AddressPartMaxLength)
        };
        Assert.True(overlong.Length > UserAddress.AddressPartMaxLength);
        if (field == "province") dto.ShippingProvince = overlong;
        else if (field == "district") dto.ShippingDistrict = overlong;
        else dto.ShippingWard = overlong;

        var root = ReadJson(await controller.PlaceOrderJson(dto));

        Assert.False(root.GetProperty("success").GetBoolean(), root.ToString());
        Assert.Contains("tối đa 100", root.GetProperty("message").GetString() ?? "", StringComparison.OrdinalIgnoreCase);
        await AssertNoSideEffectsAsync(env, product.Id);
    }

    [Theory]
    [InlineData("province", nameof(CheckoutViewModel.ShippingProvince))]
    [InlineData("district", nameof(CheckoutViewModel.ShippingDistrict))]
    [InlineData("ward", nameof(CheckoutViewModel.ShippingWard))]
    public async Task PlaceOrder_FormOverlongLocationField_RejectedNoSideEffects(string field, string modelKey)
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, $"cart010-form-loc-{field}-{Guid.NewGuid():N}@test.vn");
        var product = await SeedProductAsync(env, stock: 5);
        AddProductToCart(env, product);
        var controller = BuildCheckoutController(env, CreateHttp(user));
        var vm = NewVm(saveAddress: true);
        var overlong = field switch
        {
            "province" => OverlongCatalogName(ValidProvince, UserAddress.AddressPartMaxLength),
            "district" => OverlongCatalogName(ValidDistrict, UserAddress.AddressPartMaxLength),
            _ => OverlongCatalogName(ValidWard, UserAddress.AddressPartMaxLength)
        };
        Assert.True(overlong.Length > UserAddress.AddressPartMaxLength);
        if (field == "province") vm.ShippingProvince = overlong;
        else if (field == "district") vm.ShippingDistrict = overlong;
        else vm.ShippingWard = overlong;

        var result = await controller.PlaceOrder(vm);

        var view = Assert.IsType<ViewResult>(result);
        Assert.Equal("Index", view.ViewName);
        Assert.False(controller.ModelState.IsValid);
        Assert.Contains(ErrorsForKey(controller, modelKey),
            e => e.Contains("tối đa 100", StringComparison.OrdinalIgnoreCase));
        await AssertNoSideEffectsAsync(env, product.Id);
    }

    // =========================================================================
    // 5. Boundary exact accepted (trimmed before length) + saved address bounds
    // =========================================================================

    [Fact]
    public async Task PlaceOrderJson_PaddedExactBoundaries_TrimmedBeforeLength_AcceptedAndSavedWithinLimits()
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, $"cart010-json-boundary-{Guid.NewGuid():N}@test.vn");
        var product = await SeedProductAsync(env, stock: 5);
        AddProductToCart(env, product);
        var controller = BuildCheckoutController(env, CreateHttp(user));
        var dto = NewDto(saveAddress: true);
        dto.ShippingName = "  " + new string('n', UserAddress.ReceiverNameMaxLength) + "  ";
        dto.ShippingDetail = "  " + new string('d', 200) + "  ";
        dto.ShippingAddress = "  " + new string('a', UserAddress.DetailMaxLength) + "  ";
        dto.ShippingWard = new string(' ', 60) + ValidWard + new string(' ', 60);

        var root = ReadJson(await controller.PlaceOrderJson(dto));

        Assert.True(root.GetProperty("success").GetBoolean(), root.ToString());
        env.Db.ChangeTracker.Clear();
        var order = await env.Db.Orders.AsNoTracking().SingleAsync(o => o.UserId == user.Id);
        Assert.Equal(UserAddress.ReceiverNameMaxLength, order.ShippingName.Length);
        Assert.Equal(UserAddress.DetailMaxLength, order.ShippingAddress.Length);
        Assert.Equal(ValidWard, await env.Db.UserAddresses.AsNoTracking()
            .Where(a => a.UserId == user.Id).Select(a => a.Ward).SingleAsync());
        var saved = await env.Db.UserAddresses.AsNoTracking().SingleAsync(a => a.UserId == user.Id);
        Assert.Equal(UserAddress.ReceiverNameMaxLength, saved.ReceiverName.Length);
        Assert.Equal(200, saved.Detail.Length);
        Assert.True(saved.Province!.Length <= UserAddress.AddressPartMaxLength);
        Assert.True(saved.District!.Length <= UserAddress.AddressPartMaxLength);
        Assert.True(saved.Ward!.Length <= UserAddress.AddressPartMaxLength);
    }

    [Fact]
    public async Task PlaceOrder_FormPaddedExactBoundaries_TrimsBeforeLengthEvenWithRawBindingErrors_Accepted()
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, $"cart010-form-boundary-{Guid.NewGuid():N}@test.vn");
        var product = await SeedProductAsync(env, stock: 5);
        AddProductToCart(env, product);
        var controller = BuildCheckoutController(env, CreateHttp(user));
        var vm = NewVm(saveAddress: true);
        vm.ShippingName = "  " + new string('n', UserAddress.ReceiverNameMaxLength) + "  ";
        vm.ShippingDetail = "  " + new string('d', 200) + "  ";
        vm.ShippingAddress = "  " + new string('a', UserAddress.DetailMaxLength) + "  ";
        vm.ShippingWard = new string(' ', 60) + ValidWard + new string(' ', 60);
        // Simulate MVC model binding measuring the raw padded strings before action execution.
        controller.ModelState.AddModelError(nameof(CheckoutViewModel.ShippingName), "Họ tên tối đa 100 ký tự.");
        controller.ModelState.AddModelError(nameof(CheckoutViewModel.ShippingDetail), "Địa chỉ chi tiết tối đa 200 ký tự.");
        controller.ModelState.AddModelError(nameof(CheckoutViewModel.ShippingAddress), "Địa chỉ tối đa 300 ký tự.");
        controller.ModelState.AddModelError(nameof(CheckoutViewModel.ShippingWard), "Phường/Xã tối đa 100 ký tự.");

        var result = await controller.PlaceOrder(vm);

        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal(nameof(CheckoutController.Success), redirect.ActionName);
        env.Db.ChangeTracker.Clear();
        var order = await env.Db.Orders.AsNoTracking().SingleAsync(o => o.UserId == user.Id);
        Assert.Equal(UserAddress.ReceiverNameMaxLength, order.ShippingName.Length);
        Assert.Equal(UserAddress.DetailMaxLength, order.ShippingAddress.Length);
        var saved = await env.Db.UserAddresses.AsNoTracking().SingleAsync(a => a.UserId == user.Id);
        Assert.Equal(UserAddress.ReceiverNameMaxLength, saved.ReceiverName.Length);
        Assert.Equal(200, saved.Detail.Length);
        Assert.Equal(ValidWard, saved.Ward);
    }

    [Fact]
    public async Task PlaceOrderJson_ShippingAddressExactUserAddressDetailLimit_SavedAsDetailAccepted()
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, $"cart010-json-address300-{Guid.NewGuid():N}@test.vn");
        var product = await SeedProductAsync(env, stock: 5);
        AddProductToCart(env, product);
        var controller = BuildCheckoutController(env, CreateHttp(user));
        var dto = NewDto(saveAddress: true);
        dto.ShippingDetail = null;
        dto.ShippingAddress = new string('a', UserAddress.DetailMaxLength);

        var root = ReadJson(await controller.PlaceOrderJson(dto));

        Assert.True(root.GetProperty("success").GetBoolean(), root.ToString());
        env.Db.ChangeTracker.Clear();
        var saved = await env.Db.UserAddresses.AsNoTracking().SingleAsync(a => a.UserId == user.Id);
        Assert.Equal(UserAddress.DetailMaxLength, saved.Detail.Length);
        var order = await env.Db.Orders.AsNoTracking().SingleAsync(o => o.UserId == user.Id);
        Assert.Equal(UserAddress.DetailMaxLength, order.ShippingAddress.Length);
    }

    [Fact]
    public async Task PlaceOrder_FormShippingAddressExactUserAddressDetailLimit_SavedAsDetailAccepted()
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, $"cart010-form-address300-{Guid.NewGuid():N}@test.vn");
        var product = await SeedProductAsync(env, stock: 5);
        AddProductToCart(env, product);
        var controller = BuildCheckoutController(env, CreateHttp(user));
        var vm = NewVm(saveAddress: true);
        vm.ShippingDetail = null;
        vm.ShippingAddress = new string('a', UserAddress.DetailMaxLength);

        var result = await controller.PlaceOrder(vm);

        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal(nameof(CheckoutController.Success), redirect.ActionName);
        env.Db.ChangeTracker.Clear();
        var saved = await env.Db.UserAddresses.AsNoTracking().SingleAsync(a => a.UserId == user.Id);
        Assert.Equal(UserAddress.DetailMaxLength, saved.Detail.Length);
    }

    // =========================================================================
    // 6. Invalid location / ward JSON parity + no side effects
    // =========================================================================

    [Theory]
    [InlineData("Tỉnh Atlantis", "Quận 1", "Tỉnh")]
    [InlineData("Thành phố Hồ Chí Minh", "Quận Ba Đình", "Quận")]
    public async Task PlaceOrderJson_InvalidLocation_RejectedSuccessFalse_NoSideEffects(
        string province, string district, string expectedMessagePart)
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, $"cart010-json-invalid-loc-{Guid.NewGuid():N}@test.vn");
        var product = await SeedProductAsync(env, stock: 5);
        AddProductToCart(env, product);
        var controller = BuildCheckoutController(env, CreateHttp(user));
        var dto = NewDto(saveAddress: true);
        dto.ShippingProvince = province;
        dto.ShippingDistrict = district;

        var root = ReadJson(await controller.PlaceOrderJson(dto));

        Assert.False(root.GetProperty("success").GetBoolean(), root.ToString());
        Assert.Contains(expectedMessagePart, root.GetProperty("message").GetString() ?? "", StringComparison.OrdinalIgnoreCase);
        await AssertNoSideEffectsAsync(env, product.Id);
    }

    [Fact]
    public async Task PlaceOrderJson_InvalidWard_RejectedSuccessFalse_NoSideEffects()
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, $"cart010-json-invalid-ward-{Guid.NewGuid():N}@test.vn");
        var product = await SeedProductAsync(env, stock: 5);
        AddProductToCart(env, product);
        var controller = BuildCheckoutController(env, CreateHttp(user));
        var dto = NewDto(saveAddress: true);
        dto.ShippingWard = "Phường Không Tồn Tại";

        var root = ReadJson(await controller.PlaceOrderJson(dto));

        Assert.False(root.GetProperty("success").GetBoolean(), root.ToString());
        Assert.Contains("Phường / Xã không thuộc", root.GetProperty("message").GetString() ?? "", StringComparison.OrdinalIgnoreCase);
        await AssertNoSideEffectsAsync(env, product.Id);
    }
}

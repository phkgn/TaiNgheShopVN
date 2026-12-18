using System.ComponentModel.DataAnnotations;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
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
using TaiNgheVN.Core.Pricing;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Infrastructure.Repositories;
using TaiNgheVN.Infrastructure.Services;
using TaiNgheVN.Web.Controllers;
using TaiNgheVN.Web.Controllers.Api;
using TaiNgheVN.Web.Data;
using TaiNgheVN.Web.Hubs;
using TaiNgheVN.Web.Models;
using TaiNgheVN.Web.Services;

namespace TaiNgheVN.Tests;

/// <summary>
/// Regression tests for ISSUE-PRICING-001:
/// - Checkout must validate (ShippingProvince, ShippingDistrict) against the VnLocations catalog and
///   district-in-province relationship before quoting/creating any order; free-text client zone cannot
///   select a cheaper shipping tier than the delivery address.
/// - Order persists a shipping location snapshot (province/district/zone/ETA) and Admin/API expose it.
/// - Legacy AppUser.Address / UserAddress rows missing structured location are migrated/canonicalized so
///   the HCM seed address quotes the correct 20k inner-city fee instead of the 30k fallback.
/// </summary>
public class AuditFix_ISSUE_PRICING_001_Tests
{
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
        public string Id => "test-session";
        public IEnumerable<string> Keys => _store.Keys;
        public void Clear() => _store.Clear();
        public Task CommitAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task LoadAsync(CancellationToken ct = default) => Task.CompletedTask;
        public void Remove(string key) => _store.Remove(key);
        public void Set(string key, byte[] value) => _store[key] = value;
        public bool TryGetValue(string key, out byte[] value) => _store.TryGetValue(key, out value!);
    }

    private sealed class SimpleUrlHelper : IUrlHelper
    {
        public ActionContext ActionContext { get; }
        public SimpleUrlHelper(ActionContext ctx) => ActionContext = ctx;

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
            => Task.FromResult(MoMoCreatePaymentResult.Failure("Not used in PRICING-001 tests."));
        public Task<MoMoQueryPaymentResult> QueryPaymentAsync(string momoOrderId, CancellationToken cancellationToken = default)
            => Task.FromResult(MoMoQueryPaymentResult.Failure("Not used in PRICING-001 tests."));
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

    private sealed class FakeCartService : ICartService
    {
        public List<CartItem> Items { get; } = new();
        public List<CartItem> GetCart() => Items;
        public void AddItem(int productId, string productName, long unitPrice, string? imageUrl, int quantity = 1, int variantId = 0, string? variantInfo = null)
            => Items.Add(new CartItem { ProductId = productId, ProductName = productName, UnitPrice = unitPrice, ImageUrl = imageUrl, Quantity = quantity, VariantId = variantId, VariantInfo = variantInfo });
        public void RemoveItem(int productId, int variantId = 0)
            => Items.RemoveAll(i => i.ProductId == productId && i.VariantId == variantId);
        public void UpdateQuantity(int productId, int quantity, int variantId = 0)
        {
            var item = Items.FirstOrDefault(i => i.ProductId == productId && i.VariantId == variantId);
            if (item is not null) item.Quantity = quantity;
        }
        public void ClearCart() => Items.Clear();
        public int GetItemCount() => Items.Sum(i => i.Quantity);
        public long GetTotal() => Items.Sum(i => i.UnitPrice * i.Quantity);
    }

    private sealed class TestEnv : IDisposable
    {
        public required SqliteConnection Connection { get; init; }
        public required ServiceProvider Services { get; init; }
        public required IServiceScope Scope { get; init; }
        public required AppDbContext Db { get; init; }
        public required FakeCartService Cart { get; init; }
        public required FakeSession Session { get; init; }

        public void Dispose()
        {
            Db.Dispose();
            Scope.Dispose();
            Services.Dispose();
            Connection.Dispose();
        }
    }

    private static async Task<TestEnv> CreateEnvAsync()
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();

        var cart = new FakeCartService();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMemoryCache();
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
        services.AddHttpContextAccessor();
        services.AddSingleton<IWebHostEnvironment>(new FakeWebHostEnvironment("Development"));
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());

        var root = services.BuildServiceProvider();
        var scope = root.CreateScope();
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<AppDbContext>();
        // DB-011 guard: build the SQLite schema through the real EF migrations, never EnsureCreated.
        await db.Database.MigrateAsync();

        return new TestEnv
        {
            Connection = connection,
            Services = root,
            Scope = scope,
            Db = db,
            Cart = cart,
            Session = new FakeSession()
        };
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

    private static VnLocationsService NewLocations()
        => new(ResolveRepoFile("TaiNgheVN.Web", "Data", "vn-locations.json"));

    private static ClaimsPrincipal MakePrincipal(AppUser user)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, user.Id),
            new(ClaimTypes.Name, user.UserName ?? user.Email ?? "user"),
            new(ClaimTypes.Email, user.Email ?? "")
        };
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "TestAuth"));
    }

    private static DefaultHttpContext CreateHttp(TestEnv env, AppUser user)
    {
        var http = new DefaultHttpContext
        {
            User = MakePrincipal(user),
            Session = env.Session,
            RequestServices = env.Services
        };
        http.RequestAborted = CancellationToken.None;
        http.Request.Scheme = "https";
        http.Request.Host = new HostString("localhost");
        return http;
    }

    private static async Task<AppUser> CreateUserAsync(TestEnv env, string email, string? address = null)
    {
        var userManager = env.Services.GetRequiredService<UserManager<AppUser>>();
        var user = new AppUser
        {
            UserName = email,
            Email = email,
            FullName = "Pricing 001 User",
            PhoneNumber = "0901234567",
            Address = address,
            EmailConfirmed = true,
            MembershipPoints = 0
        };
        var created = await userManager.CreateAsync(user, "Test@123");
        Assert.True(created.Succeeded, string.Join("; ", created.Errors.Select(e => e.Description)));
        return user;
    }

    private static async Task<Product> SeedProductAsync(TestEnv env, long price = 200_000, int stock = 5)
    {
        var product = new Product
        {
            Name = "PRICING001 Headphone",
            Price = price,
            Stock = stock
        };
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

    private static CheckoutController BuildCheckoutController(TestEnv env, AppUser user)
    {
        var http = CreateHttp(env, user);
        var controller = new CheckoutController(
            new ProductRepository(env.Db),
            new OrderRepository(env.Db),
            env.Cart,
            env.Db,
            env.Services.GetRequiredService<UserManager<AppUser>>(),
            new CountingEmailSender(),
            new NoopHubContext<AdminHub>(),
            new NullPaymentGateway(),
            new UnusedMoMoService(),
            Options.Create(new MoMoOptions()),
            new StockService(env.Db),
            new ConfigurationBuilder().Build(),
            NullLogger<CheckoutController>.Instance,
            new FakeWebHostEnvironment("Development"),
            Options.Create(new VietQrOptions()));
        var ctx = new ControllerContext { HttpContext = http };
        controller.ControllerContext = ctx;
        controller.TempData = new TempDataDictionary(http, new DummyTempDataProvider());
        controller.Url = new SimpleUrlHelper(ctx);
        return controller;
    }

    private static JsonElement ReadJson(IActionResult result)
    {
        var json = Assert.IsType<JsonResult>(result);
        Assert.NotNull(json.Value);
        return JsonSerializer.SerializeToElement(json.Value);
    }

    private static string? ReadOrderSnapshot(Order order, string propertyName)
    {
        var prop = typeof(Order).GetProperty(propertyName, BindingFlags.Public | BindingFlags.Instance);
        Assert.NotNull(prop);
        return prop!.GetValue(order) as string;
    }

    private static CheckoutController.PlaceOrderJsonDto ValidDto(
        string? province = "Thành phố Hồ Chí Minh",
        string? district = "Quận Tân Phú") => new()
        {
            ShippingName = "Pricing 001 User",
            ShippingProvince = province,
            ShippingDistrict = district,
            ShippingDetail = "123 Test Street",
            ShippingAddress = "123 Test Street, Quận Tân Phú, Thành phố Hồ Chí Minh",
            ShippingPhone = "0901234567",
            PaymentMethod = "COD",
            SaveAddress = false
        };

    private static CheckoutViewModel ValidVm(
        string? province = "Thành phố Hồ Chí Minh",
        string? district = "Quận Tân Phú") => new()
        {
            ShippingName = "Pricing 001 User",
            ShippingProvince = province,
            ShippingDistrict = district,
            ShippingDetail = "123 Test Street",
            ShippingAddress = "123 Test Street, Quận Tân Phú, Thành phố Hồ Chí Minh",
            ShippingPhone = "0901234567",
            PaymentMethod = PaymentMethod.COD,
            SaveAddress = false
        };

    // =========================================================================
    // 1. Valid catalog locations: fee + zone/ETA snapshot persisted
    // =========================================================================

    [Theory]
    [InlineData("TP.HCM", "Quận Tân Phú", "Thành phố Hồ Chí Minh", "Quận Tân Phú", 15_000, "Lân cận kho Tân Phú (TP.HCM)", "2–4 giờ")]
    [InlineData("TP.HCM", "Quận 1", "Thành phố Hồ Chí Minh", "Quận 1", 20_000, "Nội thành TP.HCM", "1 ngày")]
    [InlineData("Hà Nội", "Quận Ba Đình", "Thành phố Hà Nội", "Quận Ba Đình", 20_000, "Nội thành Hà Nội", "1–2 ngày")]
    [InlineData("Tỉnh Hà Giang", "Huyện Đồng Văn", "Tỉnh Hà Giang", "Huyện Đồng Văn", 35_000, "Vùng xa / Miền núi / Hải đảo", "4–5 ngày")]
    public async Task PlaceOrderJson_ValidLocation_ComputesFeeAndPersistsCanonicalSnapshot(
        string province, string district, string expectedProvince, string expectedDistrict,
        long expectedFee, string expectedZone, string expectedEta)
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, $"pricing001-valid-{Guid.NewGuid():N}@test.vn");
        var product = await SeedProductAsync(env, price: 200_000, stock: 5);
        AddProductToCart(env, product);
        var controller = BuildCheckoutController(env, user);
        var dto = ValidDto(province, district);
        dto.ShippingAddress = $"123 Test Street, {district}, {province}";

        var result = await controller.PlaceOrderJson(dto);

        var root = ReadJson(result);
        Assert.True(root.GetProperty("success").GetBoolean(), root.ToString());
        var orderId = root.GetProperty("orderId").GetInt32();
        env.Db.ChangeTracker.Clear();
        var order = await env.Db.Orders.AsNoTracking().SingleAsync(o => o.Id == orderId);
        Assert.Equal(expectedFee, order.ShippingFee);
        Assert.Equal(200_000 + expectedFee, order.DiscountedTotal);
        Assert.Equal($"123 Test Street, {district}, {province}", order.ShippingAddress);
        Assert.Equal(expectedProvince, ReadOrderSnapshot(order, "ShippingProvince"));
        Assert.Equal(expectedDistrict, ReadOrderSnapshot(order, "ShippingDistrict"));
        Assert.Equal(expectedZone, ReadOrderSnapshot(order, "ShippingZone"));
        Assert.Equal(expectedEta, ReadOrderSnapshot(order, "ShippingEstimatedDays"));
        Assert.Equal(4, (await env.Db.Products.AsNoTracking().SingleAsync(p => p.Id == product.Id)).Stock);
        Assert.Empty(env.Cart.GetCart());
    }

    [Fact]
    public async Task PlaceOrder_FormValidHcm_PersistsSnapshotAndCanonicalSavedAddress()
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, "pricing001-form@test.vn");
        var product = await SeedProductAsync(env, price: 200_000, stock: 5);
        AddProductToCart(env, product);
        var controller = BuildCheckoutController(env, user);
        var vm = ValidVm("TP.HCM", "Quận Tân Phú");
        vm.ShippingDetail = "123 Form Street";
        vm.ShippingAddress = "123 Form Street, Quận Tân Phú, TP.HCM";
        vm.SaveAddress = true;

        var result = await controller.PlaceOrder(vm);

        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal(nameof(CheckoutController.Success), redirect.ActionName);
        env.Db.ChangeTracker.Clear();
        var order = await env.Db.Orders.AsNoTracking().SingleAsync(o => o.UserId == user.Id);
        Assert.Equal(15_000, order.ShippingFee);
        Assert.Equal("Thành phố Hồ Chí Minh", ReadOrderSnapshot(order, "ShippingProvince"));
        Assert.Equal("Quận Tân Phú", ReadOrderSnapshot(order, "ShippingDistrict"));
        Assert.Equal("Lân cận kho Tân Phú (TP.HCM)", ReadOrderSnapshot(order, "ShippingZone"));
        Assert.Equal("2–4 giờ", ReadOrderSnapshot(order, "ShippingEstimatedDays"));
        var saved = await env.Db.UserAddresses.AsNoTracking().SingleAsync(a => a.UserId == user.Id);
        Assert.Equal("Thành phố Hồ Chí Minh", saved.Province);
        Assert.Equal("Quận Tân Phú", saved.District);
        Assert.Equal("123 Form Street", saved.Detail);
    }

    // =========================================================================
    // 2. Missing / unknown province, missing / out-of-province district
    // =========================================================================

    [Theory]
    [InlineData(null, "Quận 1", "Tỉnh")]
    [InlineData("", "Quận 1", "Tỉnh")]
    [InlineData("Thành phố Hồ Chí Minh", null, "Quận")]
    [InlineData("Thành phố Hồ Chí Minh", "", "Quận")]
    [InlineData("Tỉnh Atlantis", "Quận 1", "Tỉnh")]
    [InlineData("Thành phố Hồ Chí Minh", "Quận Ba Đình", "Quận")]
    public async Task PlaceOrderJson_InvalidLocation_RejectedWithoutSideEffects(
        string? province, string? district, string expectedMessagePart)
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, $"pricing001-invalid-json-{Guid.NewGuid():N}@test.vn");
        var product = await SeedProductAsync(env, price: 200_000, stock: 5);
        AddProductToCart(env, product);
        var controller = BuildCheckoutController(env, user);
        var dto = ValidDto(province, district);
        dto.ShippingAddress = "123 Test Street";

        var root = ReadJson(await controller.PlaceOrderJson(dto));

        Assert.False(root.GetProperty("success").GetBoolean(), root.ToString());
        var message = root.GetProperty("message").GetString() ?? "";
        Assert.Contains(expectedMessagePart, message, StringComparison.OrdinalIgnoreCase);
        env.Db.ChangeTracker.Clear();
        Assert.Equal(0, await env.Db.Orders.AsNoTracking().CountAsync());
        Assert.Equal(0, await env.Db.StockLogs.AsNoTracking().CountAsync());
        Assert.Equal(5, (await env.Db.Products.AsNoTracking().SingleAsync(p => p.Id == product.Id)).Stock);
        Assert.Equal(1, env.Cart.GetItemCount());
    }

    [Theory]
    [InlineData(null, "Quận 1", "Tỉnh")]
    [InlineData("", "Quận 1", "Tỉnh")]
    [InlineData("Thành phố Hồ Chí Minh", null, "Quận")]
    [InlineData("Thành phố Hồ Chí Minh", "", "Quận")]
    [InlineData("Tỉnh Atlantis", "Quận 1", "Tỉnh")]
    [InlineData("Thành phố Hồ Chí Minh", "Quận Ba Đình", "Quận")]
    public async Task PlaceOrder_FormInvalidLocation_RejectedWithoutSideEffects(
        string? province, string? district, string expectedMessagePart)
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, $"pricing001-invalid-form-{Guid.NewGuid():N}@test.vn");
        var product = await SeedProductAsync(env, price: 200_000, stock: 5);
        AddProductToCart(env, product);
        var controller = BuildCheckoutController(env, user);
        var vm = ValidVm(province, district);
        vm.ShippingAddress = "123 Test Street";

        var result = await controller.PlaceOrder(vm);

        var view = Assert.IsType<ViewResult>(result);
        Assert.Equal("Index", view.ViewName);
        Assert.False(controller.ModelState.IsValid);
        var messages = controller.ModelState.Values.SelectMany(v => v.Errors).Select(e => e.ErrorMessage).ToList();
        Assert.Contains(messages, m => m.Contains(expectedMessagePart, StringComparison.OrdinalIgnoreCase));
        env.Db.ChangeTracker.Clear();
        Assert.Equal(0, await env.Db.Orders.AsNoTracking().CountAsync());
        Assert.Equal(0, await env.Db.StockLogs.AsNoTracking().CountAsync());
        Assert.Equal(5, (await env.Db.Products.AsNoTracking().SingleAsync(p => p.Id == product.Id)).Stock);
        Assert.Equal(1, env.Cart.GetItemCount());
    }

    // =========================================================================
    // 3. Client sends cheap zone while address points elsewhere
    // =========================================================================

    [Theory]
    [InlineData("Thành phố Hồ Chí Minh", "Quận Tân Phú", "123 đường", "123 đường, Tỉnh Hà Giang")]
    [InlineData("Thành phố Hồ Chí Minh", "Quận Tân Phú", "123 đường", "123 đường, Quận 1, Thành phố Hồ Chí Minh")]
    [InlineData("Thành phố Hồ Chí Minh", "Quận Tân Phú", "123 đường, Tỉnh Hà Giang", "123 đường")]
    public async Task PlaceOrderJson_CheapZoneWithConflictingAddress_Rejected(
        string province, string district, string detail, string address)
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, $"pricing001-tamper-json-{Guid.NewGuid():N}@test.vn");
        var product = await SeedProductAsync(env, price: 200_000, stock: 5);
        AddProductToCart(env, product);
        var controller = BuildCheckoutController(env, user);
        var dto = ValidDto(province, district);
        dto.ShippingDetail = detail;
        dto.ShippingAddress = address;

        var root = ReadJson(await controller.PlaceOrderJson(dto));

        Assert.False(root.GetProperty("success").GetBoolean(), root.ToString());
        var message = root.GetProperty("message").GetString() ?? "";
        Assert.Contains("không khớp", message, StringComparison.OrdinalIgnoreCase);
        env.Db.ChangeTracker.Clear();
        Assert.Equal(0, await env.Db.Orders.AsNoTracking().CountAsync());
        Assert.Equal(0, await env.Db.StockLogs.AsNoTracking().CountAsync());
        Assert.Equal(5, (await env.Db.Products.AsNoTracking().SingleAsync(p => p.Id == product.Id)).Stock);
        Assert.Equal(1, env.Cart.GetItemCount());
    }

    [Fact]
    public async Task PlaceOrder_FormCheapZoneWithExpensiveAddress_Rejected()
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, "pricing001-tamper-form@test.vn");
        var product = await SeedProductAsync(env, price: 200_000, stock: 5);
        AddProductToCart(env, product);
        var controller = BuildCheckoutController(env, user);
        var vm = ValidVm("Thành phố Hồ Chí Minh", "Quận Tân Phú");
        vm.ShippingDetail = "123 đường";
        vm.ShippingAddress = "123 đường, Tỉnh Hà Giang";

        var result = await controller.PlaceOrder(vm);

        var view = Assert.IsType<ViewResult>(result);
        Assert.Equal("Index", view.ViewName);
        Assert.False(controller.ModelState.IsValid);
        var messages = controller.ModelState.Values.SelectMany(v => v.Errors).Select(e => e.ErrorMessage).ToList();
        Assert.Contains(messages, m => m.Contains("không khớp", StringComparison.OrdinalIgnoreCase));
        env.Db.ChangeTracker.Clear();
        Assert.Equal(0, await env.Db.Orders.AsNoTracking().CountAsync());
        Assert.Equal(5, (await env.Db.Products.AsNoTracking().SingleAsync(p => p.Id == product.Id)).Stock);
        Assert.Equal(1, env.Cart.GetItemCount());
    }

    // =========================================================================
    // 4. SummaryJson + Index + Locations API validation
    // =========================================================================

    [Theory]
    [InlineData(null, "Quận 1")]
    [InlineData("Thành phố Hồ Chí Minh", null)]
    [InlineData("Tỉnh Atlantis", "Quận 1")]
    [InlineData("Thành phố Hồ Chí Minh", "Quận Ba Đình")]
    public async Task SummaryJson_InvalidLocation_ReturnsBadRequest(string? province, string? district)
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, $"pricing001-summary-bad-{Guid.NewGuid():N}@test.vn");
        var product = await SeedProductAsync(env, price: 200_000, stock: 5);
        AddProductToCart(env, product);
        var controller = BuildCheckoutController(env, user);

        var result = await controller.SummaryJson(province, district);

        var bad = Assert.IsType<BadRequestObjectResult>(result);
        Assert.NotNull(bad.Value);
        var json = JsonSerializer.Serialize(bad.Value);
        Assert.Contains("message", json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SummaryJson_ValidLocation_UsesValidatedCatalogZone()
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, "pricing001-summary-ok@test.vn");
        var product = await SeedProductAsync(env, price: 200_000, stock: 5);
        AddProductToCart(env, product);
        var controller = BuildCheckoutController(env, user);

        var result = await controller.SummaryJson("TP.HCM", "Quận Tân Phú");

        var root = ReadJson(result);
        Assert.Equal(15_000, root.GetProperty("shipFee").GetInt64());
        Assert.Equal("Lân cận kho Tân Phú (TP.HCM)", root.GetProperty("shipZone").GetString());
        Assert.Equal("2–4 giờ", root.GetProperty("estimatedDays").GetString());
        Assert.Equal(215_000, root.GetProperty("grandWithShip").GetInt64());
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("Thành phố Hồ Chí Minh", "Quận Ba Đình")]
    public async Task CheckoutIndex_InvalidOrMissingAddress_DoesNotQuoteUnvalidatedFee(
        string? province, string? district)
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, $"pricing001-index-bad-{Guid.NewGuid():N}@test.vn");
        var product = await SeedProductAsync(env, price: 200_000, stock: 5);
        AddProductToCart(env, product);
        env.Db.UserAddresses.Add(new UserAddress
        {
            UserId = user.Id,
            ReceiverName = "Pricing 001 User",
            Phone = "0901234567",
            Province = province,
            District = district,
            Detail = "123 Unknown Street",
            IsDefault = true
        });
        await env.Db.SaveChangesAsync();
        env.Db.ChangeTracker.Clear();
        var controller = BuildCheckoutController(env, user);

        var result = await controller.Index();

        var view = Assert.IsType<ViewResult>(result);
        var vm = Assert.IsType<CheckoutViewModel>(view.Model);
        Assert.False(controller.ModelState.IsValid);
        Assert.Equal(200_000, vm.Subtotal);
        Assert.Equal(0, vm.ShippingFee);
        Assert.True(string.IsNullOrEmpty(vm.ShippingZone));
    }

    [Fact]
    public async Task CheckoutIndex_LegacyAddressMissingStructuredFields_DerivesHcmZoneAndFee()
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, "pricing001-index-legacy@test.vn");
        var product = await SeedProductAsync(env, price: 200_000, stock: 5);
        AddProductToCart(env, product);
        env.Db.UserAddresses.Add(new UserAddress
        {
            UserId = user.Id,
            ReceiverName = "Pricing 001 User",
            Phone = "0901234567",
            Province = null,
            District = null,
            Ward = null,
            Detail = "45 Lê Lợi, Q.3, TP.HCM",
            IsDefault = true
        });
        await env.Db.SaveChangesAsync();
        env.Db.ChangeTracker.Clear();
        var controller = BuildCheckoutController(env, user);

        var result = await controller.Index();

        var view = Assert.IsType<ViewResult>(result);
        var vm = Assert.IsType<CheckoutViewModel>(view.Model);
        Assert.True(controller.ModelState.IsValid,
            string.Join("; ", controller.ModelState.Values.SelectMany(v => v.Errors).Select(e => e.ErrorMessage)));
        Assert.Equal("Thành phố Hồ Chí Minh", vm.ShippingProvince);
        Assert.Equal("Quận 3", vm.ShippingDistrict);
        Assert.Equal(20_000, vm.ShippingFee);
        Assert.Equal("Nội thành TP.HCM", vm.ShippingZone);
        Assert.Equal("1 ngày", vm.ShippingEstimatedDays);
    }

    [Theory]
    [InlineData(null, "Quận 1")]
    [InlineData("Thành phố Hồ Chí Minh", null)]
    [InlineData("Tỉnh Atlantis", "Quận 1")]
    [InlineData("Thành phố Hồ Chí Minh", "Quận Ba Đình")]
    public void LocationsApi_ShippingFee_InvalidLocation_ReturnsBadRequest(string? province, string? district)
    {
        var api = new LocationsApiController(NewLocations());

        var result = api.ShippingFee(province, district, 200_000);

        Assert.IsType<BadRequestObjectResult>(result);
    }

    [Fact]
    public void LocationsApi_ShippingFee_ValidLocation_ReturnsValidatedZone()
    {
        var api = new LocationsApiController(NewLocations());

        var result = api.ShippingFee("TP.HCM", "Quận Tân Phú", 200_000);

        var ok = Assert.IsType<OkObjectResult>(result);
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(ok.Value));
        Assert.Equal(15_000, doc.RootElement.GetProperty("fee").GetInt64());
        Assert.Equal("Lân cận kho Tân Phú (TP.HCM)", doc.RootElement.GetProperty("zone").GetString());
    }

    // =========================================================================
    // 5. Legacy AppUser.Address migration -> valid structured address + correct quote
    // =========================================================================

    [Fact]
    public async Task LegacyAddressMigrator_ParsesSeedAddressesToStructuredHcmLocation_Idempotent()
    {
        using var env = await CreateEnvAsync();
        var oldSeedUser = await CreateUserAsync(env, "legacy-old-seed@test.vn", "45 Lê Lợi, Q.3, TP.HCM");
        var newSeedUser = await CreateUserAsync(env, "legacy-new-seed@test.vn", "45 Lê Lợi, Phường Võ Thị Sáu, Quận 3, TP.HCM");

        var migratorType = typeof(CheckoutController).Assembly.GetType("TaiNgheVN.Web.Services.LegacyAddressMigrator");
        Assert.NotNull(migratorType);
        var migrate = migratorType!.GetMethod("MigrateAsync", BindingFlags.Public | BindingFlags.Static);
        Assert.NotNull(migrate);

        async Task<int> RunMigrateAsync()
        {
            var task = migrate!.Invoke(null, new object[] { env.Db, NewLocations() }) as Task<int>;
            Assert.NotNull(task);
            return await task!;
        }

        var changed = await RunMigrateAsync();

        Assert.True(changed >= 2, $"Expected at least 2 migrated addresses, got {changed}.");
        env.Db.ChangeTracker.Clear();
        var oldAddress = await env.Db.UserAddresses.AsNoTracking().SingleAsync(a => a.UserId == oldSeedUser.Id);
        Assert.Equal("Thành phố Hồ Chí Minh", oldAddress.Province);
        Assert.Equal("Quận 3", oldAddress.District);
        Assert.Equal("45 Lê Lợi", oldAddress.Detail);
        var quote = ShippingFeeCalculator.Calculate(oldAddress.Province, oldAddress.District, 200_000);
        Assert.Equal(20_000, quote.Fee);
        Assert.Equal("Nội thành TP.HCM", quote.Zone);

        var newAddress = await env.Db.UserAddresses.AsNoTracking().SingleAsync(a => a.UserId == newSeedUser.Id);
        Assert.Equal("Thành phố Hồ Chí Minh", newAddress.Province);
        Assert.Equal("Quận 3", newAddress.District);
        Assert.Equal("Phường Võ Thị Sáu", newAddress.Ward);
        Assert.Equal("45 Lê Lợi", newAddress.Detail);

        var secondChanged = await RunMigrateAsync();

        Assert.Equal(0, secondChanged);
        Assert.Equal(2, await env.Db.UserAddresses.AsNoTracking().CountAsync());
    }

    // =========================================================================
    // 6. ViewModel/Views contract, schema migration, Admin/API exposure
    // =========================================================================

    [Fact]
    public void CheckoutViewModel_RequiresProvinceAndDistrict_AndViewExposesValidation()
    {
        var vm = new CheckoutViewModel
        {
            ShippingName = "A",
            ShippingAddress = "123 Test Street",
            ShippingPhone = "0901234567"
        };
        var results = new List<ValidationResult>();
        var isValid = Validator.TryValidateObject(vm, new ValidationContext(vm), results, validateAllProperties: true);

        Assert.False(isValid);
        var members = results.SelectMany(r => r.MemberNames).ToList();
        Assert.Contains(nameof(CheckoutViewModel.ShippingProvince), members);
        Assert.Contains(nameof(CheckoutViewModel.ShippingDistrict), members);

        var view = File.ReadAllText(ResolveRepoFile("TaiNgheVN.Web", "Views", "Checkout", "Index.cshtml"));
        Assert.Contains("asp-validation-for=\"ShippingProvince\"", view);
        Assert.Contains("asp-validation-for=\"ShippingDistrict\"", view);
    }

    [Fact]
    public async Task Migration_AddsNullableOrderShippingSnapshotColumns()
    {
        using var env = await CreateEnvAsync();

        var columns = new List<string>();
        using (var cmd = env.Connection.CreateCommand())
        {
            cmd.CommandText = "PRAGMA table_info('Orders');";
            using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                columns.Add(reader.GetString(1));
        }

        Assert.Contains("ShippingProvince", columns);
        Assert.Contains("ShippingDistrict", columns);
        Assert.Contains("ShippingZone", columns);
        Assert.Contains("ShippingEstimatedDays", columns);
    }

    [Fact]
    public async Task OrdersApi_AndAdminViews_ExposePersistedShippingSnapshot()
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, "pricing001-api@test.vn");
        var product = await SeedProductAsync(env, price: 200_000, stock: 5);
        AddProductToCart(env, product);
        var controller = BuildCheckoutController(env, user);
        var root = ReadJson(await controller.PlaceOrderJson(ValidDto("TP.HCM", "Quận Tân Phú")));
        Assert.True(root.GetProperty("success").GetBoolean(), root.ToString());
        var orderId = root.GetProperty("orderId").GetInt32();

        env.Db.ChangeTracker.Clear();
        var apiHttp = new DefaultHttpContext
        {
            User = MakePrincipal(user),
            RequestServices = env.Services
        };
        var api = new OrdersApiController(new OrderRepository(env.Db), env.Db)
        {
            ControllerContext = new ControllerContext { HttpContext = apiHttp }
        };
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);

        var details = Assert.IsType<OkObjectResult>(await api.Details(orderId));
        using (var detailsDoc = JsonDocument.Parse(JsonSerializer.Serialize(details.Value, options)))
        {
            var rootEl = detailsDoc.RootElement;
            Assert.Equal("Thành phố Hồ Chí Minh", rootEl.GetProperty("shippingProvince").GetString());
            Assert.Equal("Quận Tân Phú", rootEl.GetProperty("shippingDistrict").GetString());
            Assert.Equal("Lân cận kho Tân Phú (TP.HCM)", rootEl.GetProperty("shippingZone").GetString());
            Assert.Equal("2–4 giờ", rootEl.GetProperty("shippingEstimatedDays").GetString());
        }

        var mine = Assert.IsType<OkObjectResult>(await api.Mine());
        using (var mineDoc = JsonDocument.Parse(JsonSerializer.Serialize(mine.Value, options)))
        {
            var row = mineDoc.RootElement.EnumerateArray().Single();
            Assert.Equal("Lân cận kho Tân Phú (TP.HCM)", row.GetProperty("shippingZone").GetString());
            Assert.Equal("2–4 giờ", row.GetProperty("shippingEstimatedDays").GetString());
        }

        var adminDetails = File.ReadAllText(ResolveRepoFile("TaiNgheVN.Web", "Areas", "Admin", "Views", "Orders", "Details.cshtml"));
        Assert.Contains("Model.ShippingZone", adminDetails);
        Assert.Contains("Model.ShippingProvince", adminDetails);
        var invoice = File.ReadAllText(ResolveRepoFile("TaiNgheVN.Web", "Areas", "Admin", "Views", "Orders", "PrintInvoice.cshtml"));
        Assert.Contains("Model.ShippingZone", invoice);
        Assert.Contains("Model.ShippingProvince", invoice);
    }

    // =========================================================================
    // 7. Rework: province-named streets/wards are valid; only conflicting components reject
    // =========================================================================

    [Theory]
    [InlineData("Thành phố Hồ Chí Minh", "Quận Tân Phú", null, "123 Điện Biên Phủ", 15_000, "Lân cận kho Tân Phú (TP.HCM)")]
    [InlineData("Thành phố Hà Nội", "Quận Ba Đình", "Phường Điện Biên", "Số 1", 20_000, "Nội thành Hà Nội")]
    [InlineData("Thành phố Hồ Chí Minh", "Quận Tân Phú", null, "123 Đường Hà Giang", 15_000, "Lân cận kho Tân Phú (TP.HCM)")]
    public async Task CheckoutIndex_ValidAddressWhoseStreetOrWardContainsAnotherProvinceName_QuotesNormally(
        string province, string district, string? ward, string detail, long expectedFee, string expectedZone)
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, $"pricing001-rework-index-{Guid.NewGuid():N}@test.vn");
        var product = await SeedProductAsync(env, price: 200_000, stock: 5);
        AddProductToCart(env, product);
        env.Db.UserAddresses.Add(new UserAddress
        {
            UserId = user.Id,
            ReceiverName = "Pricing 001 User",
            Phone = "0901234567",
            Province = province,
            District = district,
            Ward = ward,
            Detail = detail,
            IsDefault = true
        });
        await env.Db.SaveChangesAsync();
        env.Db.ChangeTracker.Clear();
        var controller = BuildCheckoutController(env, user);

        var result = await controller.Index();

        var view = Assert.IsType<ViewResult>(result);
        var vm = Assert.IsType<CheckoutViewModel>(view.Model);
        Assert.True(controller.ModelState.IsValid,
            string.Join("; ", controller.ModelState.Values.SelectMany(v => v.Errors).Select(e => e.ErrorMessage)));
        Assert.Equal(expectedFee, vm.ShippingFee);
        Assert.Equal(expectedZone, vm.ShippingZone);
    }

    [Fact]
    public async Task PlaceOrderJson_ValidAddressWithProvinceNamedStreet_AcceptsAndPersistsSnapshot()
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, "pricing001-rework-json@test.vn");
        var product = await SeedProductAsync(env, price: 200_000, stock: 5);
        AddProductToCart(env, product);
        var controller = BuildCheckoutController(env, user);
        var dto = ValidDto("Thành phố Hồ Chí Minh", "Quận Tân Phú");
        dto.ShippingDetail = "123 Điện Biên Phủ";
        dto.ShippingAddress = "123 Điện Biên Phủ, Quận Tân Phú, TP.HCM";

        var root = ReadJson(await controller.PlaceOrderJson(dto));

        Assert.True(root.GetProperty("success").GetBoolean(), root.ToString());
        var orderId = root.GetProperty("orderId").GetInt32();
        env.Db.ChangeTracker.Clear();
        var order = await env.Db.Orders.AsNoTracking().SingleAsync(o => o.Id == orderId);
        Assert.Equal(15_000, order.ShippingFee);
        Assert.Equal("Lân cận kho Tân Phú (TP.HCM)", ReadOrderSnapshot(order, "ShippingZone"));
        Assert.Equal(4, (await env.Db.Products.AsNoTracking().SingleAsync(p => p.Id == product.Id)).Stock);
    }

    [Fact]
    public async Task PlaceOrder_FormValidAddressWithProvinceNamedStreet_AcceptsAndPersistsSnapshot()
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, "pricing001-rework-form@test.vn");
        var product = await SeedProductAsync(env, price: 200_000, stock: 5);
        AddProductToCart(env, product);
        var controller = BuildCheckoutController(env, user);
        var vm = ValidVm("Thành phố Hồ Chí Minh", "Quận Tân Phú");
        vm.ShippingDetail = "123 Đường Hà Giang";
        vm.ShippingAddress = "123 Đường Hà Giang, Quận Tân Phú, TP.HCM";

        var result = await controller.PlaceOrder(vm);

        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal(nameof(CheckoutController.Success), redirect.ActionName);
        env.Db.ChangeTracker.Clear();
        var order = await env.Db.Orders.AsNoTracking().SingleAsync(o => o.UserId == user.Id);
        Assert.Equal(15_000, order.ShippingFee);
        Assert.Equal("Lân cận kho Tân Phú (TP.HCM)", ReadOrderSnapshot(order, "ShippingZone"));
    }

    [Fact]
    public async Task PlaceOrderJson_StreetWithProvinceNameButConflictingProvinceComponent_StillRejected()
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, "pricing001-rework-conflict@test.vn");
        var product = await SeedProductAsync(env, price: 200_000, stock: 5);
        AddProductToCart(env, product);
        var controller = BuildCheckoutController(env, user);
        var dto = ValidDto("Thành phố Hồ Chí Minh", "Quận Tân Phú");
        dto.ShippingDetail = "123 Đường Hà Giang";
        dto.ShippingAddress = "123 Đường Hà Giang, Tỉnh Hà Giang";

        var root = ReadJson(await controller.PlaceOrderJson(dto));

        Assert.False(root.GetProperty("success").GetBoolean(), root.ToString());
        Assert.Contains("không khớp", root.GetProperty("message").GetString() ?? "", StringComparison.OrdinalIgnoreCase);
        env.Db.ChangeTracker.Clear();
        Assert.Equal(0, await env.Db.Orders.AsNoTracking().CountAsync());
        Assert.Equal(5, (await env.Db.Products.AsNoTracking().SingleAsync(p => p.Id == product.Id)).Stock);
        Assert.Equal(1, env.Cart.GetItemCount());
    }

    [Fact]
    public async Task LegacyAddressMigrator_UnfixablePartialAddress_SecondRunReportsNoChanges()
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, "pricing001-rework-partial@test.vn");
        env.Db.UserAddresses.Add(new UserAddress
        {
            UserId = user.Id,
            ReceiverName = "Pricing 001 User",
            Phone = "0901234567",
            Province = null,
            District = null,
            Ward = null,
            Detail = "123 Đường Lạ, Tỉnh Hà Giang",
            IsDefault = true
        });
        await env.Db.SaveChangesAsync();
        env.Db.ChangeTracker.Clear();

        var migratorType = typeof(CheckoutController).Assembly.GetType("TaiNgheVN.Web.Services.LegacyAddressMigrator");
        Assert.NotNull(migratorType);
        var migrate = migratorType!.GetMethod("MigrateAsync", BindingFlags.Public | BindingFlags.Static);
        Assert.NotNull(migrate);
        async Task<int> RunAsync()
        {
            var task = migrate!.Invoke(null, new object[] { env.Db, NewLocations() }) as Task<int>;
            Assert.NotNull(task);
            return await task!;
        }

        var first = await RunAsync();
        env.Db.ChangeTracker.Clear();
        var second = await RunAsync();

        Assert.Equal(1, first);
        Assert.Equal(0, second);
        env.Db.ChangeTracker.Clear();
        var row = await env.Db.UserAddresses.AsNoTracking().SingleAsync(a => a.UserId == user.Id);
        Assert.Equal("Tỉnh Hà Giang", row.Province);
        Assert.Null(row.District);
        Assert.Equal("123 Đường Lạ", row.Detail);
    }

    [Theory]
    [InlineData("123, Tỉnh\tHà Giang")]
    [InlineData("123, Thành   phố Hà Giang")]
    [InlineData("123, Thành\u00a0phố Hà Nội")]
    [InlineData("123, Q1, TP.HCM")]
    [InlineData("123, Q 1, TP.HCM")]
    [InlineData("123, Bà Rịa Vũng Tàu")]
    [InlineData("123,Tỉnh Hà Giang")]
    public async Task PlaceOrderJson_WhitespaceOrShorthandConflictingAddress_VariantsRejected(string address)
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, $"pricing001-rework-variant-json-{Guid.NewGuid():N}@test.vn");
        var product = await SeedProductAsync(env, price: 200_000, stock: 5);
        AddProductToCart(env, product);
        var controller = BuildCheckoutController(env, user);
        var dto = ValidDto("Thành phố Hồ Chí Minh", "Quận Tân Phú");
        dto.ShippingDetail = "123";
        dto.ShippingAddress = address;

        var root = ReadJson(await controller.PlaceOrderJson(dto));

        Assert.False(root.GetProperty("success").GetBoolean(), root.ToString());
        var message = root.GetProperty("message").GetString() ?? "";
        Assert.Contains("không khớp", message, StringComparison.OrdinalIgnoreCase);
        env.Db.ChangeTracker.Clear();
        Assert.Equal(0, await env.Db.Orders.AsNoTracking().CountAsync());
        Assert.Equal(0, await env.Db.StockLogs.AsNoTracking().CountAsync());
        Assert.Equal(5, (await env.Db.Products.AsNoTracking().SingleAsync(p => p.Id == product.Id)).Stock);
        Assert.Equal(1, env.Cart.GetItemCount());
    }

    [Fact]
    public async Task PlaceOrder_FormTabProvinceConflict_StillRejected()
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, "pricing001-rework-variant-form@test.vn");
        var product = await SeedProductAsync(env, price: 200_000, stock: 5);
        AddProductToCart(env, product);
        var controller = BuildCheckoutController(env, user);
        var vm = ValidVm("Thành phố Hồ Chí Minh", "Quận Tân Phú");
        vm.ShippingDetail = "123, Tỉnh\tHà Giang";
        vm.ShippingAddress = "123, Tỉnh\tHà Giang";

        var result = await controller.PlaceOrder(vm);

        var view = Assert.IsType<ViewResult>(result);
        Assert.Equal("Index", view.ViewName);
        Assert.False(controller.ModelState.IsValid);
        var messages = controller.ModelState.Values.SelectMany(v => v.Errors).Select(e => e.ErrorMessage).ToList();
        Assert.Contains(messages, m => m.Contains("không khớp", StringComparison.OrdinalIgnoreCase));
        env.Db.ChangeTracker.Clear();
        Assert.Equal(0, await env.Db.Orders.AsNoTracking().CountAsync());
        Assert.Equal(5, (await env.Db.Products.AsNoTracking().SingleAsync(p => p.Id == product.Id)).Stock);
        Assert.Equal(1, env.Cart.GetItemCount());
    }

    [Fact]
    public async Task CheckoutIndex_TabWhitespaceConflictInAddress_Rejected()
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, "pricing001-rework-variant-index@test.vn");
        var product = await SeedProductAsync(env, price: 200_000, stock: 5);
        AddProductToCart(env, product);
        env.Db.UserAddresses.Add(new UserAddress
        {
            UserId = user.Id,
            ReceiverName = "Pricing 001 User",
            Phone = "0901234567",
            Province = "Thành phố Hồ Chí Minh",
            District = "Quận Tân Phú",
            Detail = "123, Tỉnh\tHà Giang",
            IsDefault = true
        });
        await env.Db.SaveChangesAsync();
        env.Db.ChangeTracker.Clear();
        var controller = BuildCheckoutController(env, user);

        var result = await controller.Index();

        var view = Assert.IsType<ViewResult>(result);
        var vm = Assert.IsType<CheckoutViewModel>(view.Model);
        Assert.False(controller.ModelState.IsValid);
        Assert.Equal(0, vm.ShippingFee);
        Assert.True(string.IsNullOrEmpty(vm.ShippingZone));
    }

    // =========================================================================
    // 8. Rework3: ShippingWard is validated against selected district; composed
    //    address consistency is enforced AFTER composition before any order
    // =========================================================================

    [Theory]
    [InlineData("Tỉnh Hà Giang")]
    [InlineData("Quận 1")]
    public async Task PlaceOrder_FormBlankShippingAddressWithConflictingWard_RejectedNoFreeShippingOrder(string ward)
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, $"pricing001-rework3-ward-{Guid.NewGuid():N}@test.vn");
        var product = await SeedProductAsync(env, price: 200_000, stock: 5);
        AddProductToCart(env, product);
        var controller = BuildCheckoutController(env, user);
        var vm = ValidVm("Thành phố Hồ Chí Minh", "Quận Tân Phú");
        vm.ShippingAddress = "";
        vm.ShippingDetail = "123 Đường A";
        vm.ShippingWard = ward;
        vm.SaveAddress = true;

        var result = await controller.PlaceOrder(vm);

        var view = Assert.IsType<ViewResult>(result);
        Assert.Equal("Index", view.ViewName);
        Assert.False(controller.ModelState.IsValid);
        var messages = controller.ModelState.Values.SelectMany(v => v.Errors).Select(e => e.ErrorMessage).ToList();
        Assert.Contains(messages, m => m.Contains("không khớp", StringComparison.OrdinalIgnoreCase));
        env.Db.ChangeTracker.Clear();
        Assert.Equal(0, await env.Db.Orders.AsNoTracking().CountAsync());
        Assert.Equal(0, await env.Db.OrderItems.AsNoTracking().CountAsync());
        Assert.Equal(0, await env.Db.StockLogs.AsNoTracking().CountAsync());
        Assert.Equal(0, await env.Db.UserAddresses.AsNoTracking().CountAsync(a => a.UserId == user.Id));
        Assert.Equal(5, (await env.Db.Products.AsNoTracking().SingleAsync(p => p.Id == product.Id)).Stock);
        Assert.Equal(1, env.Cart.GetItemCount());
    }

    [Fact]
    public async Task PlaceOrder_FormBlankAddressWithValidWard_ComposesAddressAndCreatesCorrectFeeSnapshot()
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, "pricing001-rework3-valid-ward@test.vn");
        var product = await SeedProductAsync(env, price: 200_000, stock: 5);
        AddProductToCart(env, product);
        var controller = BuildCheckoutController(env, user);
        var vm = ValidVm("Thành phố Hồ Chí Minh", "Quận Tân Phú");
        vm.ShippingAddress = "";
        vm.ShippingDetail = "123 Đường A";
        vm.ShippingWard = "Phường Tân Sơn Nhì";
        vm.SaveAddress = true;

        var result = await controller.PlaceOrder(vm);

        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal(nameof(CheckoutController.Success), redirect.ActionName);
        env.Db.ChangeTracker.Clear();
        var order = await env.Db.Orders.AsNoTracking().SingleAsync(o => o.UserId == user.Id);
        Assert.Equal(15_000, order.ShippingFee);
        Assert.Equal("123 Đường A, Phường Tân Sơn Nhì, Quận Tân Phú, Thành phố Hồ Chí Minh", order.ShippingAddress);
        Assert.Equal("Thành phố Hồ Chí Minh", ReadOrderSnapshot(order, "ShippingProvince"));
        Assert.Equal("Quận Tân Phú", ReadOrderSnapshot(order, "ShippingDistrict"));
        Assert.Equal("Lân cận kho Tân Phú (TP.HCM)", ReadOrderSnapshot(order, "ShippingZone"));
        Assert.Equal("2–4 giờ", ReadOrderSnapshot(order, "ShippingEstimatedDays"));
        var saved = await env.Db.UserAddresses.AsNoTracking().SingleAsync(a => a.UserId == user.Id);
        Assert.Equal("Phường Tân Sơn Nhì", saved.Ward);
    }

    [Fact]
    public async Task PlaceOrderJson_ExplicitCleanAddressWithConflictingWard_Rejected()
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, "pricing001-rework3-json-ward@test.vn");
        var product = await SeedProductAsync(env, price: 200_000, stock: 5);
        AddProductToCart(env, product);
        var controller = BuildCheckoutController(env, user);
        var dto = ValidDto("Thành phố Hồ Chí Minh", "Quận Tân Phú");
        dto.ShippingAddress = "123 Đường A, Quận Tân Phú, TP.HCM";
        dto.ShippingDetail = "123 Đường A";
        dto.ShippingWard = "Tỉnh Hà Giang";
        dto.SaveAddress = true;

        var root = ReadJson(await controller.PlaceOrderJson(dto));

        Assert.False(root.GetProperty("success").GetBoolean(), root.ToString());
        Assert.Contains("không khớp", root.GetProperty("message").GetString() ?? "", StringComparison.OrdinalIgnoreCase);
        env.Db.ChangeTracker.Clear();
        Assert.Equal(0, await env.Db.Orders.AsNoTracking().CountAsync());
        Assert.Equal(0, await env.Db.StockLogs.AsNoTracking().CountAsync());
        Assert.Equal(0, await env.Db.UserAddresses.AsNoTracking().CountAsync(a => a.UserId == user.Id));
        Assert.Equal(5, (await env.Db.Products.AsNoTracking().SingleAsync(p => p.Id == product.Id)).Stock);
        Assert.Equal(1, env.Cart.GetItemCount());
    }

    [Fact]
    public async Task DemoSeeder_UserAddresses_HaveValidCatalogProvinceDistrictWardTriples()
    {
        using var env = await CreateEnvAsync();
        var roleManager = env.Services.GetRequiredService<RoleManager<IdentityRole>>();
        foreach (var role in new[] { "Admin", "Customer" })
        {
            if (!await roleManager.RoleExistsAsync(role))
                await roleManager.CreateAsync(new IdentityRole(role));
        }
        var userManager = env.Services.GetRequiredService<UserManager<AppUser>>();
        if (await userManager.FindByEmailAsync("admin@tainghe.vn") is null)
        {
            var admin = new AppUser
            {
                UserName = "admin@tainghe.vn",
                Email = "admin@tainghe.vn",
                FullName = "Quản Trị Viên",
                EmailConfirmed = true,
                MembershipPoints = 10_000
            };
            var createdAdmin = await userManager.CreateAsync(admin, "Admin@123");
            Assert.True(createdAdmin.Succeeded, string.Join("; ", createdAdmin.Errors.Select(e => e.Description)));
            await userManager.AddToRoleAsync(admin, "Admin");
        }
        await DemoDataSeeder.SeedAsync(env.Services);
        env.Db.ChangeTracker.Clear();

        var addresses = await env.Db.UserAddresses.AsNoTracking().ToListAsync();
        Assert.NotEmpty(addresses);
        var locations = NewLocations();
        foreach (var address in addresses)
        {
            var location = locations.ResolveProvinceDistrict(address.Province, address.District);
            Assert.True(location.IsValid,
                $"Demo address #{address.Id} has invalid province/district: '{address.Province}' / '{address.District}'.");
            Assert.False(string.IsNullOrWhiteSpace(address.Ward),
                $"Demo address #{address.Id} must include a ward.");
            Assert.NotNull(locations.MatchWard(location.District!, address.Ward));
        }
    }
}

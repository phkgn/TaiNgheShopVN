using System.ComponentModel.DataAnnotations;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using System.Text.RegularExpressions;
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
using Microsoft.Extensions.Logging;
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
/// Regression tests for ISSUE-CART-012: the checkout shipping phone input must not carry a
/// native HTML pattern that rejects separator-formatted phones accepted by VnPhone/JS/server,
/// and the JSON checkout validation message must describe the real VnPhone rule instead of
/// the obsolete "09xx/03xx 10 digits" copy.
/// </summary>
public class AuditFix_ISSUE_CART_012_Tests
{
    // ---------------------------------------------------------------------
    // Test infrastructure (real EF migrations, no mocks replacing EF logic)
    // ---------------------------------------------------------------------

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
            => Task.FromResult(MoMoCreatePaymentResult.Failure("Not used in CART-012 tests."));
        public Task<MoMoQueryPaymentResult> QueryPaymentAsync(string momoOrderId, CancellationToken cancellationToken = default)
            => Task.FromResult(MoMoQueryPaymentResult.Failure("Not used in CART-012 tests."));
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
            Services = sp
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
            FullName = "Cart 012 User",
            EmailConfirmed = true
        };
        var result = await userManager.CreateAsync(user, "Test@123");
        Assert.True(result.Succeeded, string.Join("; ", result.Errors.Select(e => e.Description)));
        return user;
    }

    private static async Task<Product> SeedProductAsync(TestEnv env, int stock = 5, long price = 100_000)
    {
        var product = new Product { Name = "Cart012 Headphone", Price = price, Stock = stock };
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
        controller.ControllerContext = new ControllerContext { HttpContext = http };
        controller.TempData = new TempDataDictionary(http, new DummyTempDataProvider());
        controller.Url = new TestUrlHelper(new ActionContext { HttpContext = http, RouteData = new RouteData() });
        return controller;
    }

    private static CheckoutController.PlaceOrderJsonDto NewDto(string phone) => new()
    {
        ShippingName = "Cart 012 User",
        ShippingProvince = "Thành phố Hồ Chí Minh",
        ShippingDistrict = "Quận Tân Phú",
        ShippingAddress = "123 Cart 012 Street",
        ShippingPhone = phone,
        PaymentMethod = "COD",
        SaveAddress = false
    };

    private static CheckoutViewModel ValidCheckoutVm() => new()
    {
        ShippingName = "Cart 012 User",
        ShippingProvince = "Thành phố Hồ Chí Minh",
        ShippingDistrict = "Quận Tân Phú",
        ShippingAddress = "123 Cart 012 Street",
        ShippingPhone = "0901234567",
        PaymentMethod = PaymentMethod.COD,
        SaveAddress = false
    };

    private static JsonElement ReadJson(IActionResult result)
    {
        var json = Assert.IsType<JsonResult>(result);
        Assert.NotNull(json.Value);
        return JsonSerializer.SerializeToElement(json.Value);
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

    private static string ReadCheckoutIndexView()
        => File.ReadAllText(ResolveRepoFile("TaiNgheVN.Web", "Views", "Checkout", "Index.cshtml"))
            .Replace("\r\n", "\n");

    private static void AssertMessageDescribesVnPhoneRule(string? message)
    {
        Assert.False(string.IsNullOrWhiteSpace(message));
        Assert.DoesNotContain("09xx", message!, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("03xx", message!, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("10", message!);
        Assert.Contains("11", message!);
        Assert.Contains("chữ số", message!, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("bắt đầu bằng 0", message!, StringComparison.OrdinalIgnoreCase);
    }

    // ---------------------------------------------------------------------
    // 1. FE/HTML contract: no native pattern blocking formatted phones
    // ---------------------------------------------------------------------

    [Fact]
    public void CheckoutIndex_ShippingPhoneInput_DoesNotUseConflictingNativePattern()
    {
        var view = ReadCheckoutIndexView();
        var match = Regex.Match(
            view,
            @"<input\b[^>]*\basp-for=""ShippingPhone""[^>]*>",
            RegexOptions.Singleline | RegexOptions.IgnoreCase);
        Assert.True(match.Success, "ShippingPhone input must exist in Checkout/Index.cshtml.");

        var inputTag = match.Value;
        Assert.DoesNotContain("pattern", inputTag, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("inputmode=\"tel\"", inputTag, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void CheckoutIndex_KeepsVnPhoneClientAdapter_ForUnifiedValidation()
    {
        var view = ReadCheckoutIndexView();
        Assert.Contains("addMethod('vnphone'", view);
        Assert.Contains("data-val-vnphone", view);
        Assert.Contains(@"replace(/\D/g, '')", view);
    }

    // ---------------------------------------------------------------------
    // 2. Model validation contract: VnPhone is the single rule + accurate copy
    // ---------------------------------------------------------------------

    [Fact]
    public void CheckoutViewModel_ShippingPhone_UsesVnPhoneAttributeAndAccurateMessage()
    {
        var prop = typeof(CheckoutViewModel).GetProperty(nameof(CheckoutViewModel.ShippingPhone));
        Assert.NotNull(prop);
        Assert.NotNull(prop!.GetCustomAttribute<VnPhoneAttribute>());
        Assert.Null(prop.GetCustomAttribute<RegularExpressionAttribute>());
        Assert.Null(prop.GetCustomAttribute<PhoneAttribute>());

        foreach (var formatted in new[] { "0901 234 567", "090-123-4567", "090.123.4567", "09012345678" })
        {
            var vm = ValidCheckoutVm();
            vm.ShippingPhone = formatted;
            var results = new List<ValidationResult>();
            var valid = Validator.TryValidateObject(vm, new ValidationContext(vm), results, validateAllProperties: true);
            Assert.True(valid, $"Formatted phone '{formatted}' must satisfy checkout validation: {string.Join("; ", results.Select(r => r.ErrorMessage))}");
        }

        var invalidVm = ValidCheckoutVm();
        invalidVm.ShippingPhone = "123";
        var invalidResults = new List<ValidationResult>();
        Assert.False(Validator.TryValidateObject(invalidVm, new ValidationContext(invalidVm), invalidResults, validateAllProperties: true));
        var phoneError = Assert.Single(
            invalidResults,
            r => r.MemberNames.Contains(nameof(CheckoutViewModel.ShippingPhone))).ErrorMessage;
        AssertMessageDescribesVnPhoneRule(phoneError);
    }

    // ---------------------------------------------------------------------
    // 3. Real controller behavior against migrated SQLite
    // ---------------------------------------------------------------------

    [Theory]
    [InlineData("0901234567")]
    [InlineData("0901 234 567")]
    [InlineData("090-123-4567")]
    [InlineData("090 123 45678")]
    public async Task PlaceOrderJson_FormattedPhone_IsAcceptedAndCreatesOrder(string phone)
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, $"cart012-ok-{Guid.NewGuid():N}@test.vn");
        var product = await SeedProductAsync(env, stock: 5);
        AddProductToCart(env, product);
        var controller = BuildCheckoutController(env, CreateHttp(user));

        var result = await controller.PlaceOrderJson(NewDto(phone));

        var root = ReadJson(result);
        Assert.True(root.GetProperty("success").GetBoolean(), root.ToString());

        env.Db.ChangeTracker.Clear();
        var order = await env.Db.Orders.AsNoTracking().SingleAsync();
        Assert.Equal(phone.Trim(), order.ShippingPhone);
        Assert.Equal(4, (await env.Db.Products.AsNoTracking().SingleAsync(p => p.Id == product.Id)).Stock);
        Assert.Equal(0, env.Cart.GetItemCount());
    }

    [Fact]
    public async Task PlaceOrderJson_InvalidPhone_RejectsWithRuleAccurateMessageAndNoSideEffects()
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, "cart012-invalid@test.vn");
        var product = await SeedProductAsync(env, stock: 5);
        AddProductToCart(env, product);
        var controller = BuildCheckoutController(env, CreateHttp(user));

        var result = await controller.PlaceOrderJson(NewDto("123"));

        var root = ReadJson(result);
        Assert.False(root.GetProperty("success").GetBoolean());
        var message = root.GetProperty("message").GetString();
        AssertMessageDescribesVnPhoneRule(message);
        Assert.Equal(new VnPhoneAttribute().FormatErrorMessage(nameof(CheckoutViewModel.ShippingPhone)), message);

        env.Db.ChangeTracker.Clear();
        Assert.Equal(0, await env.Db.Orders.AsNoTracking().CountAsync());
        Assert.Equal(5, (await env.Db.Products.AsNoTracking().SingleAsync(p => p.Id == product.Id)).Stock);
        Assert.Equal(1, env.Cart.GetItemCount());
    }
}

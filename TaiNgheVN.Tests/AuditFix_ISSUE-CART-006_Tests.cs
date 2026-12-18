using System.ComponentModel.DataAnnotations;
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
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Core.Interfaces;
using TaiNgheVN.Core.Models;
using TaiNgheVN.Core.Validation;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Infrastructure.Repositories;
using TaiNgheVN.Infrastructure.Services;
using TaiNgheVN.Web.Controllers;
using TaiNgheVN.Web.Hubs;
using TaiNgheVN.Web.Models;
using TaiNgheVN.Web.Services;

namespace TaiNgheVN.Tests;

/// <summary>
/// Regression tests for ISSUE-CART-006: the shared VnPhone rule (10-11 digits, starts with 0)
/// must apply to UserAddress (Address Book Create/Edit) and must never be bypassed when
/// Checkout injects a stored address or auto-saves a new one. Harness builds the schema through
/// real EF migrations (MigrateAsync) per DB-011 guard.
/// </summary>
public class AuditFix_ISSUE_CART_006_Tests
{
    private static readonly string LocationsPath =
        Path.Combine(Path.GetTempPath(), "tainghevn-cart006-missing-locations.json");

    private sealed class DummyTempDataProvider : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }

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

    private sealed class FakeSession : ISession
    {
        private readonly Dictionary<string, byte[]> _store = new();
        public bool IsAvailable => true;
        public string Id => "cart006-session";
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
            => Items.Add(new CartItem
            {
                ProductId = productId,
                ProductName = productName,
                UnitPrice = unitPrice,
                Quantity = quantity,
                VariantId = variantId,
                VariantInfo = variantInfo,
                ImageUrl = imageUrl
            });
        public void RemoveItem(int productId, int variantId = 0)
            => Items.RemoveAll(i => i.ProductId == productId && i.VariantId == variantId);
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
            => Task.FromResult(MoMoCreatePaymentResult.Failure("Not used in CART-006 tests."));
        public Task<MoMoQueryPaymentResult> QueryPaymentAsync(string momoOrderId, CancellationToken cancellationToken = default)
            => Task.FromResult(MoMoQueryPaymentResult.Failure("Not used in CART-006 tests."));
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

    /// <summary>Exposes ControllerBase.TryValidateModel so direct action tests use the real MVC validation pipeline.</summary>
    private sealed class ValidatingAddressesController : AddressesController
    {
        public ValidatingAddressesController(AppDbContext db, UserManager<AppUser> userManager, VnLocationsService locations)
            : base(db, userManager, locations) { }
        public bool ValidateModel(object model) => TryValidateModel(model);
    }

    private sealed class TestEnv : IDisposable
    {
        public required SqliteConnection Connection { get; init; }
        public required ServiceProvider RootServices { get; init; }
        public required IServiceScope Scope { get; init; }
        public required IServiceProvider Services { get; init; }
        public required AppDbContext Db { get; init; }
        public required FakeCartService Cart { get; init; }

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
        services.AddControllersWithViews();
        services.AddHttpContextAccessor();
        services.AddSingleton<IWebHostEnvironment>(new FakeWebHostEnvironment("Production"));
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
            Services = sp,
            Db = db,
            Cart = cart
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
            FullName = "Cart 006 User",
            PhoneNumber = "0901234567",
            EmailConfirmed = true
        };
        var result = await userManager.CreateAsync(user, "Test@123");
        Assert.True(result.Succeeded, string.Join("; ", result.Errors.Select(e => e.Description)));
        return user;
    }

    private static async Task<Product> SeedProductAsync(TestEnv env, int stock = 5, long price = 100_000)
    {
        var product = new Product { Name = "Cart006 Headphone", Price = price, Stock = stock };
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

    private static UserAddress NewAddress(string phone, bool isDefault = false) => new()
    {
        UserId = "seed-user-id",
        ReceiverName = "  Receiver Name  ",
        Phone = phone,
        Province = "TP. Hồ Chí Minh",
        District = "Quận 1",
        Ward = "Phường Bến Nghé",
        Detail = "  123 Test Street  ",
        IsDefault = isDefault
    };

    private static ValidatingAddressesController BuildAddressesController(TestEnv env, AppUser user)
    {
        var http = CreateHttp(user);
        http.RequestServices = env.Services;
        env.Services.GetRequiredService<IHttpContextAccessor>().HttpContext = http;
        return new ValidatingAddressesController(
            env.Db,
            env.Services.GetRequiredService<UserManager<AppUser>>(),
            new VnLocationsService(LocationsPath))
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = http,
                RouteData = new RouteData()
            },
            TempData = new TempDataDictionary(http, new DummyTempDataProvider())
        };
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
            new FakeWebHostEnvironment("Production"),
            Options.Create(new VietQrOptions()));
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = http,
            RouteData = new RouteData()
        };
        controller.TempData = new TempDataDictionary(http, new DummyTempDataProvider());
        controller.Url = new TestUrlHelper(new ActionContext
        {
            HttpContext = http,
            RouteData = new RouteData()
        });
        return controller;
    }

    private static async Task SeedLegacyAddressAsync(TestEnv env, AppUser user, string phone, bool isDefault = true)
    {
        env.Db.UserAddresses.Add(new UserAddress
        {
            UserId = user.Id,
            ReceiverName = "Legacy Receiver",
            Phone = phone,
            Province = "TP. Hồ Chí Minh",
            District = "Quận 1",
            Ward = "Phường Bến Nghé",
            Detail = "1 Legacy Street",
            IsDefault = isDefault,
            CreatedAt = DateTime.UtcNow
        });
        await env.Db.SaveChangesAsync();
        env.Db.ChangeTracker.Clear();
    }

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

    private static string ReadWebFile(params string[] relativePath)
        => File.ReadAllText(ResolveRepoFile(new[] { "TaiNgheVN.Web" }.Concat(relativePath).ToArray()))
            .Replace("\r\n", "\n");

    private static List<string> ErrorsForKey(Controller controller, string key)
        => controller.ModelState
            .Where(kv => string.Equals(kv.Key, key, StringComparison.Ordinal)
                || kv.Key.EndsWith("." + key, StringComparison.Ordinal))
            .SelectMany(kv => kv.Value?.Errors.Select(e => e.ErrorMessage) ?? Enumerable.Empty<string>())
            .ToList();

    // =========================================================================
    // 1. Shared VnPhone rule on UserAddress (Address Book entity contract)
    // =========================================================================

    [Theory]
    [InlineData("0901234567")]
    [InlineData("09012345678")]
    [InlineData("0901 234 567")]
    [InlineData("090-123-4567")]
    [InlineData("090.123.4567")]
    public void UserAddress_Phone_AcceptsValidVnPhoneFormats(string phone)
    {
        var addr = NewAddress(phone);
        var results = new List<ValidationResult>();
        var valid = Validator.TryValidateObject(addr, new ValidationContext(addr), results, validateAllProperties: true);
        Assert.True(valid, $"Valid VN phone '{phone}' must satisfy UserAddress validation: {string.Join("; ", results.Select(r => r.ErrorMessage))}");
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("123")]
    [InlineData("000")]
    [InlineData("1234567890")]
    [InlineData("090123456")]
    [InlineData("090123456789")]
    public void UserAddress_Phone_RejectsInvalidPhones_WithSharedVnPhoneMessage(string phone)
    {
        var addr = NewAddress(phone);
        var results = new List<ValidationResult>();
        var valid = Validator.TryValidateObject(addr, new ValidationContext(addr), results, validateAllProperties: true);
        Assert.False(valid, $"Invalid VN phone '{phone}' must be rejected by UserAddress validation.");
        var phoneErrors = results
            .Where(r => r.MemberNames.Contains(nameof(UserAddress.Phone)))
            .Select(r => r.ErrorMessage)
            .ToList();
        Assert.Contains(VnPhone.ValidationMessage, phoneErrors);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void UserAddress_Phone_EmptyOrWhitespace_RejectedAsRequired(string phone)
    {
        var addr = NewAddress(phone);
        var results = new List<ValidationResult>();
        var valid = Validator.TryValidateObject(addr, new ValidationContext(addr), results, validateAllProperties: true);
        Assert.False(valid, "Empty/whitespace phone must be rejected.");
        var phoneErrors = results
            .Where(r => r.MemberNames.Contains(nameof(UserAddress.Phone)))
            .Select(r => r.ErrorMessage)
            .ToList();
        Assert.Contains("Số điện thoại là bắt buộc.", phoneErrors);
    }

    // =========================================================================
    // 2. Address Book Create/Edit controller behavior
    // =========================================================================

    [Theory]
    [InlineData("abc")]
    [InlineData("123")]
    [InlineData("000")]
    [InlineData("1234567890")]
    [InlineData("090123456")]
    public async Task AddressesController_Create_InvalidPhone_Rejected_NoAddressSaved(string invalidPhone)
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, $"cart006-create-invalid-{Guid.NewGuid():N}@test.vn");
        var controller = BuildAddressesController(env, user);
        var addr = NewAddress(invalidPhone);

        controller.ValidateModel(addr);
        var result = await controller.Create(addr);

        Assert.IsType<ViewResult>(result);
        Assert.False(controller.ModelState.IsValid);
        Assert.Contains(VnPhone.ValidationMessage, ErrorsForKey(controller, nameof(UserAddress.Phone)));
        Assert.Equal(0, await env.Db.UserAddresses.AsNoTracking().CountAsync(a => a.UserId == user.Id));
    }

    [Theory]
    [InlineData("0901234567", "0901234567")]
    [InlineData(" 0901 234 567 ", "0901 234 567")]
    [InlineData("090-123-4567", "090-123-4567")]
    [InlineData("09012345678", "09012345678")]
    public async Task AddressesController_Create_ValidFormattedPhone_AcceptedAndTrimmed(string inputPhone, string expectedPhone)
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, $"cart006-create-valid-{Guid.NewGuid():N}@test.vn");
        var controller = BuildAddressesController(env, user);
        var addr = NewAddress(inputPhone);

        Assert.True(controller.ValidateModel(addr), string.Join("; ", controller.ModelState.Values.SelectMany(v => v.Errors).Select(e => e.ErrorMessage)));
        var result = await controller.Create(addr);

        Assert.IsType<RedirectToActionResult>(result);
        var saved = await env.Db.UserAddresses.AsNoTracking().SingleAsync(a => a.UserId == user.Id);
        Assert.Equal(expectedPhone, saved.Phone);
        Assert.Equal("Receiver Name", saved.ReceiverName);
        Assert.Equal("123 Test Street", saved.Detail);
        Assert.True(saved.IsDefault, "First saved address must still become the default (DB-015 invariant).");
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("123")]
    [InlineData("1234567890")]
    public async Task AddressesController_Edit_InvalidPhone_Rejected_ExistingAddressUnchanged(string invalidPhone)
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, $"cart006-edit-invalid-{Guid.NewGuid():N}@test.vn");
        await SeedLegacyAddressAsync(env, user, "0901234567");
        var existing = await env.Db.UserAddresses.AsNoTracking().SingleAsync(a => a.UserId == user.Id);
        var controller = BuildAddressesController(env, user);
        var edit = new UserAddress
        {
            Id = existing.Id,
            ReceiverName = "Edited Receiver",
            Phone = invalidPhone,
            Province = "TP. Hồ Chí Minh",
            District = "Quận 1",
            Ward = "Phường Bến Nghé",
            Detail = "Edited Street",
            IsDefault = true
        };

        controller.ValidateModel(edit);
        var result = await controller.Edit(existing.Id, edit);

        Assert.IsType<ViewResult>(result);
        Assert.False(controller.ModelState.IsValid);
        Assert.Contains(VnPhone.ValidationMessage, ErrorsForKey(controller, nameof(UserAddress.Phone)));
        var row = await env.Db.UserAddresses.AsNoTracking().SingleAsync(a => a.Id == existing.Id);
        Assert.Equal("0901234567", row.Phone);
        Assert.Equal("Legacy Receiver", row.ReceiverName);
        Assert.Equal("1 Legacy Street", row.Detail);
        Assert.True(row.IsDefault);
    }

    [Fact]
    public async Task AddressesController_Edit_ValidFormattedPhone_AcceptedTrimmed_DefaultPreserved()
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, $"cart006-edit-valid-{Guid.NewGuid():N}@test.vn");
        await SeedLegacyAddressAsync(env, user, "0901234567");
        var existing = await env.Db.UserAddresses.AsNoTracking().SingleAsync(a => a.UserId == user.Id);
        var controller = BuildAddressesController(env, user);
        var edit = new UserAddress
        {
            Id = existing.Id,
            ReceiverName = "  Edited Receiver  ",
            Phone = " 0912 345 678 ",
            Province = "TP. Hồ Chí Minh",
            District = "Quận 1",
            Ward = "Phường Bến Nghé",
            Detail = "  Edited Street  ",
            IsDefault = true
        };

        // MVC validation runs before the action; the action then removes server-owned fields (UserId/Id/CreatedAt).
        controller.ValidateModel(edit);
        var result = await controller.Edit(existing.Id, edit);

        Assert.IsType<RedirectToActionResult>(result);
        var row = await env.Db.UserAddresses.AsNoTracking().SingleAsync(a => a.Id == existing.Id);
        Assert.Equal("0912 345 678", row.Phone);
        Assert.Equal("Edited Receiver", row.ReceiverName);
        Assert.Equal("Edited Street", row.Detail);
        Assert.True(row.IsDefault);
    }

    // =========================================================================
    // 3. Checkout PlaceOrder: reinjection and SaveAddress must not bypass VnPhone
    // =========================================================================

    [Fact]
    public async Task PlaceOrder_StoredInvalidAddressPhone_InjectedIntoBlankPhone_Rejected_NoOrderSaved()
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, $"cart006-placeorder-inject-{Guid.NewGuid():N}@test.vn");
        var product = await SeedProductAsync(env, stock: 5);
        AddProductToCart(env, product);
        await SeedLegacyAddressAsync(env, user, "abc");
        var legacy = await env.Db.UserAddresses.AsNoTracking().SingleAsync(a => a.UserId == user.Id);
        var controller = BuildCheckoutController(env, CreateHttp(user));
        var vm = new CheckoutViewModel
        {
            AddressId = legacy.Id,
            ShippingName = "",
            ShippingAddress = "",
            ShippingPhone = "",
            PaymentMethod = PaymentMethod.COD,
            SaveAddress = false
        };

        var result = await controller.PlaceOrder(vm);

        var view = Assert.IsType<ViewResult>(result);
        Assert.Equal("Index", view.ViewName);
        Assert.False(controller.ModelState.IsValid);
        Assert.Contains(VnPhone.ValidationMessage, ErrorsForKey(controller, nameof(CheckoutViewModel.ShippingPhone)));
        env.Db.ChangeTracker.Clear();
        Assert.Equal(0, await env.Db.Orders.AsNoTracking().CountAsync());
        Assert.Equal(5, (await env.Db.Products.AsNoTracking().SingleAsync(p => p.Id == product.Id)).Stock);
        Assert.Equal(1, env.Cart.GetItemCount());
        Assert.Equal(1, await env.Db.UserAddresses.AsNoTracking().CountAsync(a => a.UserId == user.Id));
    }

    [Fact]
    public async Task PlaceOrder_TypedInvalidPhone_WithSaveAddress_Rejected_NoOrderOrAddressSaved()
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, $"cart006-placeorder-typed-{Guid.NewGuid():N}@test.vn");
        var product = await SeedProductAsync(env, stock: 5);
        AddProductToCart(env, product);
        var controller = BuildCheckoutController(env, CreateHttp(user));
        var vm = new CheckoutViewModel
        {
            ShippingName = "Typed Bad",
            ShippingProvince = "Thành phố Hồ Chí Minh",
            ShippingDistrict = "Quận Tân Phú",
            ShippingAddress = "123 Bad Street",
            ShippingPhone = "abc",
            PaymentMethod = PaymentMethod.COD,
            SaveAddress = true
        };

        var result = await controller.PlaceOrder(vm);

        var view = Assert.IsType<ViewResult>(result);
        Assert.Equal("Index", view.ViewName);
        Assert.False(controller.ModelState.IsValid);
        Assert.Contains(VnPhone.ValidationMessage, ErrorsForKey(controller, nameof(CheckoutViewModel.ShippingPhone)));
        env.Db.ChangeTracker.Clear();
        Assert.Equal(0, await env.Db.Orders.AsNoTracking().CountAsync());
        Assert.Equal(0, await env.Db.UserAddresses.AsNoTracking().CountAsync(a => a.UserId == user.Id));
        Assert.Equal(5, (await env.Db.Products.AsNoTracking().SingleAsync(p => p.Id == product.Id)).Stock);
        Assert.Equal(1, env.Cart.GetItemCount());
    }

    [Fact]
    public async Task PlaceOrder_TypedValidFormattedPhone_WithSaveAddress_TrimsAndSavesOrderAndAddress()
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, $"cart006-placeorder-save-{Guid.NewGuid():N}@test.vn");
        var product = await SeedProductAsync(env, stock: 5);
        AddProductToCart(env, product);
        var controller = BuildCheckoutController(env, CreateHttp(user));
        var vm = new CheckoutViewModel
        {
            ShippingName = "  Valid Receiver  ",
            ShippingProvince = "Thành phố Hồ Chí Minh",
            ShippingDistrict = "Quận Tân Phú",
            ShippingAddress = "  123 Valid Street  ",
            ShippingPhone = " 0912 345 678 ",
            PaymentMethod = PaymentMethod.COD,
            SaveAddress = true
        };

        var result = await controller.PlaceOrder(vm);

        Assert.IsType<RedirectToActionResult>(result);
        env.Db.ChangeTracker.Clear();
        var order = await env.Db.Orders.AsNoTracking().SingleAsync(o => o.UserId == user.Id);
        Assert.Equal("Valid Receiver", order.ShippingName);
        Assert.Equal("123 Valid Street", order.ShippingAddress);
        Assert.Equal("0912 345 678", order.ShippingPhone);
        var saved = await env.Db.UserAddresses.AsNoTracking().SingleAsync(a => a.UserId == user.Id);
        Assert.Equal("0912 345 678", saved.Phone);
        Assert.Equal("Valid Receiver", saved.ReceiverName);
        Assert.True(saved.IsDefault);
        Assert.Equal(4, (await env.Db.Products.AsNoTracking().SingleAsync(p => p.Id == product.Id)).Stock);
        Assert.Equal(0, env.Cart.GetItemCount());
    }

    [Fact]
    public async Task PlaceOrder_StoredValidFormattedAddressPhone_InjectedIntoBlankPhone_TrimsAndCreatesOrder()
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, $"cart006-placeorder-inject-valid-{Guid.NewGuid():N}@test.vn");
        var product = await SeedProductAsync(env, stock: 5);
        AddProductToCart(env, product);
        await SeedLegacyAddressAsync(env, user, " 0901 234 567 ");
        var legacy = await env.Db.UserAddresses.AsNoTracking().SingleAsync(a => a.UserId == user.Id);
        var controller = BuildCheckoutController(env, CreateHttp(user));
        var vm = new CheckoutViewModel
        {
            AddressId = legacy.Id,
            ShippingName = "",
            ShippingAddress = "",
            ShippingPhone = "",
            PaymentMethod = PaymentMethod.COD,
            SaveAddress = false
        };

        var result = await controller.PlaceOrder(vm);

        Assert.IsType<RedirectToActionResult>(result);
        env.Db.ChangeTracker.Clear();
        var order = await env.Db.Orders.AsNoTracking().SingleAsync(o => o.UserId == user.Id);
        Assert.Equal("0901 234 567", order.ShippingPhone);
        Assert.Equal("Legacy Receiver", order.ShippingName);
        Assert.Equal(4, (await env.Db.Products.AsNoTracking().SingleAsync(p => p.Id == product.Id)).Stock);
        Assert.Equal(0, env.Cart.GetItemCount());
    }

    // =========================================================================
    // 4. Checkout PlaceOrderJson parity: invalid address phone never saves order/address
    // =========================================================================

    [Fact]
    public async Task PlaceOrderJson_StoredInvalidAddressPhone_RejectedWithSharedMessage_NoOrderOrAddressSaved()
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, $"cart006-json-inject-{Guid.NewGuid():N}@test.vn");
        var product = await SeedProductAsync(env, stock: 5);
        AddProductToCart(env, product);
        await SeedLegacyAddressAsync(env, user, "abc");
        var legacy = await env.Db.UserAddresses.AsNoTracking().SingleAsync(a => a.UserId == user.Id);
        var controller = BuildCheckoutController(env, CreateHttp(user));
        var dto = new CheckoutController.PlaceOrderJsonDto
        {
            AddressId = legacy.Id,
            ShippingName = "",
            ShippingAddress = "",
            ShippingPhone = "",
            PaymentMethod = "COD",
            SaveAddress = true
        };

        var result = await controller.PlaceOrderJson(dto);

        var root = ReadJson(result);
        Assert.False(root.GetProperty("success").GetBoolean());
        Assert.Equal(VnPhone.ValidationMessage, root.GetProperty("message").GetString());
        env.Db.ChangeTracker.Clear();
        Assert.Equal(0, await env.Db.Orders.AsNoTracking().CountAsync());
        Assert.Equal(1, await env.Db.UserAddresses.AsNoTracking().CountAsync(a => a.UserId == user.Id));
        Assert.Equal(5, (await env.Db.Products.AsNoTracking().SingleAsync(p => p.Id == product.Id)).Stock);
    }

    [Fact]
    public async Task PlaceOrderJson_TypedInvalidPhone_WithSaveAddress_RejectedWithSharedMessage_NoOrderOrAddressSaved()
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, $"cart006-json-typed-{Guid.NewGuid():N}@test.vn");
        var product = await SeedProductAsync(env, stock: 5);
        AddProductToCart(env, product);
        var controller = BuildCheckoutController(env, CreateHttp(user));
        var dto = new CheckoutController.PlaceOrderJsonDto
        {
            ShippingName = "Json Bad",
            ShippingProvince = "Thành phố Hồ Chí Minh",
            ShippingDistrict = "Quận Tân Phú",
            ShippingAddress = "123 Json Street",
            ShippingPhone = "abc",
            PaymentMethod = "COD",
            SaveAddress = true
        };

        var result = await controller.PlaceOrderJson(dto);

        var root = ReadJson(result);
        Assert.False(root.GetProperty("success").GetBoolean());
        Assert.Equal(VnPhone.ValidationMessage, root.GetProperty("message").GetString());
        env.Db.ChangeTracker.Clear();
        Assert.Equal(0, await env.Db.Orders.AsNoTracking().CountAsync());
        Assert.Equal(0, await env.Db.UserAddresses.AsNoTracking().CountAsync(a => a.UserId == user.Id));
        Assert.Equal(5, (await env.Db.Products.AsNoTracking().SingleAsync(p => p.Id == product.Id)).Stock);
    }

    [Fact]
    public async Task PlaceOrderJson_ValidFormattedPhone_WithSaveAddress_SavesTrimmedOrderAndAddress()
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, $"cart006-json-valid-{Guid.NewGuid():N}@test.vn");
        var product = await SeedProductAsync(env, stock: 5);
        AddProductToCart(env, product);
        var controller = BuildCheckoutController(env, CreateHttp(user));
        var dto = new CheckoutController.PlaceOrderJsonDto
        {
            ShippingName = "  Json Valid  ",
            ShippingProvince = "Thành phố Hồ Chí Minh",
            ShippingDistrict = "Quận Tân Phú",
            ShippingAddress = "  123 Json Street  ",
            ShippingPhone = " 0912 345 678 ",
            PaymentMethod = "COD",
            SaveAddress = true
        };

        var result = await controller.PlaceOrderJson(dto);

        var root = ReadJson(result);
        Assert.True(root.GetProperty("success").GetBoolean(), root.ToString());
        env.Db.ChangeTracker.Clear();
        var order = await env.Db.Orders.AsNoTracking().SingleAsync(o => o.UserId == user.Id);
        Assert.Equal("0912 345 678", order.ShippingPhone);
        var saved = await env.Db.UserAddresses.AsNoTracking().SingleAsync(a => a.UserId == user.Id);
        Assert.Equal("0912 345 678", saved.Phone);
        Assert.Equal("Json Valid", saved.ReceiverName);
    }

    // =========================================================================
    // 5. Address Book views: FE validation stays aligned with shared VnPhone rule
    // =========================================================================

    [Fact]
    public void AddressesViews_PhoneInput_UsesSharedVnPhoneClientValidation()
    {
        foreach (var viewName in new[] { "Create.cshtml", "Edit.cshtml" })
        {
            var view = ReadWebFile("Views", "Addresses", viewName);
            var match = Regex.Match(
                view,
                @"<input\b[^>]*\basp-for=""Phone""[^>]*>",
                RegexOptions.Singleline | RegexOptions.IgnoreCase);
            Assert.True(match.Success, $"Phone input must exist in Addresses/{viewName}.");
            var inputTag = match.Value;
            Assert.DoesNotContain("pattern=", inputTag, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("data-val-vnphone", inputTag, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(@"/js/vn-phone-validation.js", view);
        }

        var adapter = ReadWebFile("wwwroot", "js", "vn-phone-validation.js");
        Assert.Contains("addMethod('vnphone'", adapter);
        Assert.Contains(@"replace(/\D/g, '')", adapter);
        Assert.Contains("digits.length === 10 || digits.length === 11", adapter);
        Assert.Contains("digits.charAt(0) === '0'", adapter);
    }
}

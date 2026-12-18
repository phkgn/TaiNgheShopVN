using System.Reflection;
using System.Security.Claims;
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
/// Regression tests for ISSUE-ORDER-003: checkout idempotency must stay reachable after a
/// successful order (even when the cart is now empty), replay the existing order across
/// endpoints/sessions/restarts, persist the key per user in the database with a unique
/// index, reject over-long keys, and keep ownership isolated between users.
/// </summary>
public class AuditFix_ISSUE_ORDER_003_Tests
{
    private const string InvalidKeyMessage = "Mã biểu mẫu không hợp lệ";

    // ---------------------------------------------------------------------
    // Test infrastructure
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

    private sealed class NullEmailSender : IEmailSender
    {
        public Task SendEmailAsync(string toEmail, string subject, string htmlBody) => Task.CompletedTask;
    }

    private sealed class UnusedMoMoService : IMoMoPaymentService
    {
        public Task<MoMoCreatePaymentResult> CreatePaymentAsync(Order order, string redirectUrl, string ipnUrl, CancellationToken cancellationToken = default)
            => Task.FromResult(MoMoCreatePaymentResult.Failure("Not used in ORDER-003 tests."));
        public Task<MoMoQueryPaymentResult> QueryPaymentAsync(string momoOrderId, CancellationToken cancellationToken = default)
            => Task.FromResult(MoMoQueryPaymentResult.Failure("Not used in ORDER-003 tests."));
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

    private sealed class TestWorker : IDisposable
    {
        public required IServiceScope Scope { get; init; }
        public required AppDbContext Db { get; init; }
        public required FakeCartService Cart { get; init; }
        public required DefaultHttpContext Http { get; init; }
        public required CheckoutController Controller { get; init; }
        public void Dispose() => Scope.Dispose();
    }

    private static string NewDbPath()
        => Path.Combine(Path.GetTempPath(), $"tainghevn-order003-{Guid.NewGuid():N}.db");

    private static string BuildConnectionString(string dbPath)
        => $"Data Source={dbPath};Default Timeout=30";

    private static void CleanupDb(string dbPath)
    {
        SqliteConnection.ClearAllPools();
        try
        {
            if (File.Exists(dbPath)) File.Delete(dbPath);
        }
        catch
        {
            // Best-effort temp cleanup only; never mask test assertions.
        }
    }

    private static ServiceProvider BuildRoot(string dbPath)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<AppDbContext>(o => o.UseSqlite(BuildConnectionString(dbPath)));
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
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<IWebHostEnvironment>(new FakeWebHostEnvironment("Development"));
        return services.BuildServiceProvider();
    }

    private static async Task MigrateAsync(ServiceProvider root)
    {
        using var scope = root.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.Database.MigrateAsync();
    }

    private static DefaultHttpContext CreateHttp(AppUser user)
    {
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.NameIdentifier, user.Id),
                new Claim(ClaimTypes.Name, user.UserName ?? user.Email ?? "user"),
                new Claim(ClaimTypes.Email, user.Email ?? "")
            }, "TestAuth")),
            Session = new FakeSession()
        };
        http.RequestAborted = CancellationToken.None;
        http.Request.Scheme = "https";
        http.Request.Host = new HostString("localhost");
        return http;
    }

    private static async Task<AppUser> CreateUserAsync(IServiceProvider services, string email)
    {
        var userManager = services.GetRequiredService<UserManager<AppUser>>();
        var user = new AppUser
        {
            UserName = email,
            Email = email,
            FullName = "Order 003 User",
            EmailConfirmed = true
        };
        var result = await userManager.CreateAsync(user, "Test@123");
        Assert.True(result.Succeeded, string.Join("; ", result.Errors.Select(e => e.Description)));
        return user;
    }

    private static async Task<Product> SeedProductAsync(ServiceProvider root, int stock = 5, long price = 100_000)
    {
        using var scope = root.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var product = new Product { Name = "Order003 Headphone", Price = price, Stock = stock };
        db.Products.Add(product);
        await db.SaveChangesAsync();
        return product;
    }

    private static CheckoutController BuildCheckoutController(
        IServiceProvider services,
        AppDbContext db,
        FakeCartService cart,
        DefaultHttpContext http)
    {
        var controller = new CheckoutController(
            new ProductRepository(db),
            new OrderRepository(db),
            cart,
            db,
            services.GetRequiredService<UserManager<AppUser>>(),
            new NullEmailSender(),
            new NoopHubContext<AdminHub>(),
            new MockPaymentService(),
            new UnusedMoMoService(),
            Options.Create(new MoMoOptions()),
            new StockService(db),
            new ConfigurationBuilder().Build(),
            NullLogger<CheckoutController>.Instance,
            new FakeWebHostEnvironment("Development"),
            Options.Create(new VietQrOptions()));
        controller.ControllerContext = new ControllerContext { HttpContext = http };
        controller.TempData = new TempDataDictionary(http, new DummyTempDataProvider());
        controller.Url = new TestUrlHelper(new ActionContext { HttpContext = http, RouteData = new RouteData() });
        return controller;
    }

    private static TestWorker CreateWorker(ServiceProvider root, AppUser user, FakeCartService? cart = null)
    {
        var scope = root.CreateScope();
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<AppDbContext>();
        var fakeCart = cart ?? new FakeCartService();
        var http = CreateHttp(user);
        return new TestWorker
        {
            Scope = scope,
            Db = db,
            Cart = fakeCart,
            Http = http,
            Controller = BuildCheckoutController(sp, db, fakeCart, http)
        };
    }

    private static void AddProductToCart(FakeCartService cart, Product product, int quantity = 1)
    {
        cart.Items.Add(new CartItem
        {
            ProductId = product.Id,
            ProductName = product.Name,
            UnitPrice = product.Price,
            Quantity = quantity,
            VariantId = 0
        });
    }

    private static CheckoutViewModel NewVm(PaymentMethod method = PaymentMethod.COD) => new()
    {
        ShippingName = "Order 003 User",
        ShippingProvince = "Thành phố Hồ Chí Minh",
        ShippingDistrict = "Quận Tân Phú",
        ShippingAddress = "123 Order 003 Street",
        ShippingPhone = "0901234567",
        PaymentMethod = method,
        SaveAddress = false
    };

    private static CheckoutController.PlaceOrderJsonDto NewDto(PaymentMethod method = PaymentMethod.COD) => new()
    {
        ShippingName = "Order 003 User",
        ShippingProvince = "Thành phố Hồ Chí Minh",
        ShippingDistrict = "Quận Tân Phú",
        ShippingAddress = "123 Order 003 Street",
        ShippingPhone = "0901234567",
        PaymentMethod = method.ToString(),
        SaveAddress = false
    };

    private static RedirectToActionResult AssertRedirectToSuccess(IActionResult result)
    {
        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal(nameof(CheckoutController.Success), redirect.ActionName);
        Assert.NotNull(redirect.RouteValues);
        Assert.True(redirect.RouteValues!.ContainsKey("orderId"), "Redirect to Success must include orderId.");
        return redirect;
    }

    private static int RedirectOrderId(RedirectToActionResult redirect)
        => Convert.ToInt32(redirect.RouteValues!["orderId"]);

    private static T? GetJsonProp<T>(IActionResult result, string name)
    {
        var json = Assert.IsType<JsonResult>(result);
        Assert.NotNull(json.Value);
        var prop = json.Value!.GetType().GetProperty(name);
        Assert.NotNull(prop);
        var value = prop!.GetValue(json.Value);
        return value is null ? default : (T)Convert.ChangeType(value, typeof(T));
    }

    private static PropertyInfo RequireIdempotencyKeyProperty()
    {
        var prop = typeof(Order).GetProperty("IdempotencyKey", BindingFlags.Instance | BindingFlags.Public);
        Assert.True(prop is not null,
            "Order.IdempotencyKey is missing; checkout idempotency must be persisted on the order row (ISSUE-ORDER-003).");
        return prop!;
    }

    private static Order NewOrderRow(AppUser user, string? idempotencyKey)
    {
        var order = new Order
        {
            UserId = user.Id,
            Status = OrderStatus.Pending,
            PaymentMethod = PaymentMethod.COD,
            Total = 100_000,
            DiscountedTotal = 100_000,
            ShippingName = "Order 003 User",
            ShippingAddress = "123 Order 003 Street",
            ShippingPhone = "0901234567",
            OrderDate = DateTime.UtcNow
        };
        RequireIdempotencyKeyProperty().SetValue(order, idempotencyKey);
        return order;
    }

    private static async Task<(int OrderCount, int Stock, int StockLogCount)> ReadOrderStateAsync(ServiceProvider root, int productId)
    {
        using var scope = root.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return (
            await db.Orders.AsNoTracking().CountAsync(),
            (await db.Products.AsNoTracking().SingleAsync(p => p.Id == productId)).Stock,
            await db.StockLogs.AsNoTracking().CountAsync(l => l.ReferenceId == "Order(pending)"
                || (l.ReferenceId != null && l.ReferenceId.StartsWith("Order#"))));
    }

    private static string ResolveRepoFile(params string[] parts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(new[] { dir.FullName }.Concat(parts).ToArray());
            if (File.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        throw new FileNotFoundException($"Could not locate repository file: {string.Join('/', parts)}");
    }

    // ---------------------------------------------------------------------
    // 1. The original issue: replay must be reachable after success with cleared cart
    // ---------------------------------------------------------------------

    [Fact]
    public async Task PlaceOrder_AfterSuccessWithSameSessionAndEmptyCart_RedirectsToExistingOrder()
    {
        var dbPath = NewDbPath();
        try
        {
            using var root = BuildRoot(dbPath);
            await MigrateAsync(root);
            AppUser user;
            using (var seed = root.CreateScope())
                user = await CreateUserAsync(seed.ServiceProvider, "order003-replay-same-session@test.vn");
            var product = await SeedProductAsync(root, stock: 5);

            using var worker = CreateWorker(root, user);
            AddProductToCart(worker.Cart, product);
            const string key = "order003-same-session-key";

            var first = await worker.Controller.PlaceOrder(NewVm(), key);
            var firstRedirect = AssertRedirectToSuccess(first);
            var orderId = RedirectOrderId(firstRedirect);
            Assert.True(orderId > 0);
            Assert.Empty(worker.Cart.Items);

            // Resubmit the exact same request (old page/back button) after the cart was cleared.
            var second = await worker.Controller.PlaceOrder(NewVm(), key);
            var secondRedirect = AssertRedirectToSuccess(second);
            Assert.Equal(orderId, RedirectOrderId(secondRedirect));

            var state = await ReadOrderStateAsync(root, product.Id);
            Assert.Equal(1, state.OrderCount);
            Assert.Equal(4, state.Stock);
            Assert.Equal(1, state.StockLogCount);
        }
        finally
        {
            CleanupDb(dbPath);
        }
    }

    [Fact]
    public async Task PlaceOrder_ReplayWithFreshSessionAndEmptyCart_ReturnsExistingOrderFromDatabase()
    {
        var dbPath = NewDbPath();
        try
        {
            using var root = BuildRoot(dbPath);
            await MigrateAsync(root);
            AppUser user;
            using (var seed = root.CreateScope())
                user = await CreateUserAsync(seed.ServiceProvider, "order003-fresh-session@test.vn");
            var product = await SeedProductAsync(root, stock: 5);
            const string key = "order003-fresh-session-key";

            int orderId;
            using (var firstWorker = CreateWorker(root, user))
            {
                AddProductToCart(firstWorker.Cart, product);
                var first = await firstWorker.Controller.PlaceOrder(NewVm(), key);
                orderId = RedirectOrderId(AssertRedirectToSuccess(first));
            }

            // Brand-new session (no Session["Idem_*"]) and an empty cart: DB must still replay.
            using (var secondWorker = CreateWorker(root, user))
            {
                var replay = await secondWorker.Controller.PlaceOrder(NewVm(), key);
                Assert.Equal(orderId, RedirectOrderId(AssertRedirectToSuccess(replay)));
            }

            var state = await ReadOrderStateAsync(root, product.Id);
            Assert.Equal(1, state.OrderCount);
            Assert.Equal(4, state.Stock);
        }
        finally
        {
            CleanupDb(dbPath);
        }
    }

    [Fact]
    public async Task PlaceOrder_ReplayAfterProcessRestart_StillReturnsExistingOrder()
    {
        var dbPath = NewDbPath();
        try
        {
            AppUser user;
            Product product;
            int orderId;
            const string key = "order003-restart-key";

            using (var root1 = BuildRoot(dbPath))
            {
                await MigrateAsync(root1);
                using (var seed = root1.CreateScope())
                    user = await CreateUserAsync(seed.ServiceProvider, "order003-restart@test.vn");
                product = await SeedProductAsync(root1, stock: 5);
                using var worker = CreateWorker(root1, user);
                AddProductToCart(worker.Cart, product);
                var first = await worker.Controller.PlaceOrder(NewVm(), key);
                orderId = RedirectOrderId(AssertRedirectToSuccess(first));
            }

            // New service provider simulates an application restart: no session and no static state.
            using (var root2 = BuildRoot(dbPath))
            {
                using var worker = CreateWorker(root2, user);
                var replay = await worker.Controller.PlaceOrder(NewVm(), key);
                Assert.Equal(orderId, RedirectOrderId(AssertRedirectToSuccess(replay)));

                var state = await ReadOrderStateAsync(root2, product.Id);
                Assert.Equal(1, state.OrderCount);
                Assert.Equal(4, state.Stock);
            }
        }
        finally
        {
            CleanupDb(dbPath);
        }
    }

    [Fact]
    public async Task PlaceOrder_ReplayWithNonEmptyCart_ReturnsExistingOrderWithoutSecondDeduction()
    {
        var dbPath = NewDbPath();
        try
        {
            using var root = BuildRoot(dbPath);
            await MigrateAsync(root);
            AppUser user;
            using (var seed = root.CreateScope())
                user = await CreateUserAsync(seed.ServiceProvider, "order003-nonempty-replay@test.vn");
            var product = await SeedProductAsync(root, stock: 5);
            const string key = "order003-nonempty-cart-key";

            int orderId;
            using (var firstWorker = CreateWorker(root, user))
            {
                AddProductToCart(firstWorker.Cart, product);
                orderId = RedirectOrderId(AssertRedirectToSuccess(
                    await firstWorker.Controller.PlaceOrder(NewVm(), key)));
            }

            using (var secondWorker = CreateWorker(root, user))
            {
                AddProductToCart(secondWorker.Cart, product);

                var replay = await secondWorker.Controller.PlaceOrder(NewVm(), key);
                Assert.Equal(orderId, RedirectOrderId(AssertRedirectToSuccess(replay)));
            }

            var state = await ReadOrderStateAsync(root, product.Id);
            Assert.Equal(1, state.OrderCount);
            Assert.Equal(4, state.Stock);
            Assert.Equal(1, state.StockLogCount);
        }
        finally
        {
            CleanupDb(dbPath);
        }
    }

    // ---------------------------------------------------------------------
    // 2. Cross-endpoint alignment: PlaceOrder <-> PlaceOrderJson
    // ---------------------------------------------------------------------

    [Fact]
    public async Task PlaceOrderJson_AfterSuccessWithSameKeyAndEmptyCart_ReturnsExistingOrderAcrossSessions()
    {
        var dbPath = NewDbPath();
        try
        {
            using var root = BuildRoot(dbPath);
            await MigrateAsync(root);
            AppUser user;
            using (var seed = root.CreateScope())
                user = await CreateUserAsync(seed.ServiceProvider, "order003-json-replay@test.vn");
            var product = await SeedProductAsync(root, stock: 5);
            const string key = "order003-json-key";

            int orderId;
            using (var firstWorker = CreateWorker(root, user))
            {
                AddProductToCart(firstWorker.Cart, product);
                firstWorker.Http.Request.Headers["X-Idempotency-Key"] = key;
                var first = await firstWorker.Controller.PlaceOrderJson(NewDto());
                Assert.True(GetJsonProp<bool>(first, "success"));
                orderId = GetJsonProp<int>(first, "orderId");
                Assert.True(orderId > 0);
                Assert.Empty(firstWorker.Cart.Items);
            }

            using (var secondWorker = CreateWorker(root, user))
            {
                secondWorker.Http.Request.Headers["X-Idempotency-Key"] = key;
                var replay = await secondWorker.Controller.PlaceOrderJson(NewDto());
                Assert.True(GetJsonProp<bool>(replay, "success"));
                Assert.Equal(orderId, GetJsonProp<int>(replay, "orderId"));
                var redirectUrl = GetJsonProp<string>(replay, "redirectUrl") ?? "";
                Assert.Contains(orderId.ToString(), redirectUrl);
            }

            var state = await ReadOrderStateAsync(root, product.Id);
            Assert.Equal(1, state.OrderCount);
            Assert.Equal(4, state.Stock);
        }
        finally
        {
            CleanupDb(dbPath);
        }
    }

    [Fact]
    public async Task PlaceOrder_ThenPlaceOrderJsonReplaysSameOrder_AndReverseDirectionToo()
    {
        var dbPath = NewDbPath();
        try
        {
            using var root = BuildRoot(dbPath);
            await MigrateAsync(root);
            AppUser user;
            using (var seed = root.CreateScope())
                user = await CreateUserAsync(seed.ServiceProvider, "order003-cross-endpoint@test.vn");
            var product = await SeedProductAsync(root, stock: 10);

            // PlaceOrder creates -> PlaceOrderJson replays with a fresh session.
            const string formKey = "order003-from-form";
            int formOrderId;
            using (var formWorker = CreateWorker(root, user))
            {
                AddProductToCart(formWorker.Cart, product);
                formOrderId = RedirectOrderId(AssertRedirectToSuccess(
                    await formWorker.Controller.PlaceOrder(NewVm(), formKey)));
            }
            using (var jsonReplayWorker = CreateWorker(root, user))
            {
                jsonReplayWorker.Http.Request.Headers["X-Idempotency-Key"] = formKey;
                var replay = await jsonReplayWorker.Controller.PlaceOrderJson(NewDto());
                Assert.True(GetJsonProp<bool>(replay, "success"));
                Assert.Equal(formOrderId, GetJsonProp<int>(replay, "orderId"));
            }

            // PlaceOrderJson creates -> PlaceOrder replays with a fresh session and empty cart.
            const string jsonKey = "order003-from-json";
            int jsonOrderId;
            using (var jsonWorker = CreateWorker(root, user))
            {
                AddProductToCart(jsonWorker.Cart, product);
                jsonWorker.Http.Request.Headers["X-Idempotency-Key"] = jsonKey;
                var created = await jsonWorker.Controller.PlaceOrderJson(NewDto());
                Assert.True(GetJsonProp<bool>(created, "success"));
                jsonOrderId = GetJsonProp<int>(created, "orderId");
            }
            using (var formReplayWorker = CreateWorker(root, user))
            {
                var replay = await formReplayWorker.Controller.PlaceOrder(NewVm(), jsonKey);
                Assert.Equal(jsonOrderId, RedirectOrderId(AssertRedirectToSuccess(replay)));
            }

            var state = await ReadOrderStateAsync(root, product.Id);
            Assert.Equal(2, state.OrderCount);
            Assert.Equal(8, state.Stock);
        }
        finally
        {
            CleanupDb(dbPath);
        }
    }

    [Fact]
    public async Task PlaceOrder_EmptyCartWithUnknownKey_StillRedirectsToCart()
    {
        var dbPath = NewDbPath();
        try
        {
            using var root = BuildRoot(dbPath);
            await MigrateAsync(root);
            AppUser user;
            using (var seed = root.CreateScope())
                user = await CreateUserAsync(seed.ServiceProvider, "order003-empty-unknown@test.vn");

            using var worker = CreateWorker(root, user);
            var result = await worker.Controller.PlaceOrder(NewVm(), "order003-never-seen-key");

            var redirect = Assert.IsType<RedirectToActionResult>(result);
            Assert.Equal("Index", redirect.ActionName);
            Assert.Equal("Cart", redirect.ControllerName);
            Assert.False(string.IsNullOrWhiteSpace(worker.Controller.TempData["Error"] as string));
            using var check = root.CreateScope();
            var db = check.ServiceProvider.GetRequiredService<AppDbContext>();
            Assert.Equal(0, await db.Orders.AsNoTracking().CountAsync());
        }
        finally
        {
            CleanupDb(dbPath);
        }
    }

    // ---------------------------------------------------------------------
    // 3. Persistence, unique index, validation, ownership
    // ---------------------------------------------------------------------

    [Fact]
    public async Task PlaceOrder_PersistsTrimmedIdempotencyKeyOnOrder()
    {
        var dbPath = NewDbPath();
        try
        {
            using var root = BuildRoot(dbPath);
            await MigrateAsync(root);
            AppUser user;
            using (var seed = root.CreateScope())
                user = await CreateUserAsync(seed.ServiceProvider, "order003-persist-key@test.vn");
            var product = await SeedProductAsync(root, stock: 5);

            int orderId;
            using (var worker = CreateWorker(root, user))
            {
                AddProductToCart(worker.Cart, product);
                orderId = RedirectOrderId(AssertRedirectToSuccess(
                    await worker.Controller.PlaceOrder(NewVm(), "  order003-persisted-key  ")));
            }

            using var check = root.CreateScope();
            var db = check.ServiceProvider.GetRequiredService<AppDbContext>();
            var order = await db.Orders.AsNoTracking().SingleAsync(o => o.Id == orderId);
            var key = RequireIdempotencyKeyProperty().GetValue(order) as string;
            Assert.Equal("order003-persisted-key", key);
        }
        finally
        {
            CleanupDb(dbPath);
        }
    }

    [Fact]
    public async Task Order_IdempotencyKey_UniqueIndexIsPerUser_AndAllowsMultipleNullKeys()
    {
        var dbPath = NewDbPath();
        try
        {
            using var root = BuildRoot(dbPath);
            await MigrateAsync(root);
            AppUser userA;
            AppUser userB;
            using (var seed = root.CreateScope())
            {
                userA = await CreateUserAsync(seed.ServiceProvider, "order003-unique-a@test.vn");
                userB = await CreateUserAsync(seed.ServiceProvider, "order003-unique-b@test.vn");
            }

            using var scope = root.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

            db.Orders.Add(NewOrderRow(userA, "shared-idem-key"));
            await db.SaveChangesAsync();

            // Duplicate (UserId, IdempotencyKey) must be rejected by the database.
            db.Orders.Add(NewOrderRow(userA, "shared-idem-key"));
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
            db.ChangeTracker.Clear();

            // Same key for a different user is allowed (per-user scoping).
            db.Orders.Add(NewOrderRow(userB, "shared-idem-key"));
            await db.SaveChangesAsync();

            // Multiple orders without an idempotency key (null) are allowed.
            db.Orders.Add(NewOrderRow(userA, null));
            db.Orders.Add(NewOrderRow(userA, null));
            await db.SaveChangesAsync();

            Assert.Equal(4, await db.Orders.AsNoTracking().CountAsync());
        }
        finally
        {
            CleanupDb(dbPath);
        }
    }

    [Fact]
    public async Task PlaceOrder_LongIdempotencyKey_IsRejectedWithoutCreatingOrderOrDeductingStock()
    {
        var dbPath = NewDbPath();
        try
        {
            using var root = BuildRoot(dbPath);
            await MigrateAsync(root);
            AppUser user;
            using (var seed = root.CreateScope())
                user = await CreateUserAsync(seed.ServiceProvider, "order003-long-form@test.vn");
            var product = await SeedProductAsync(root, stock: 5);

            using var worker = CreateWorker(root, user);
            AddProductToCart(worker.Cart, product);
            var result = await worker.Controller.PlaceOrder(NewVm(), new string('k', 65));

            var redirect = Assert.IsType<RedirectToActionResult>(result);
            Assert.Equal("Index", redirect.ActionName);
            Assert.Contains(InvalidKeyMessage, worker.Controller.TempData["Error"] as string ?? "");
            Assert.Single(worker.Cart.Items);

            var state = await ReadOrderStateAsync(root, product.Id);
            Assert.Equal(0, state.OrderCount);
            Assert.Equal(5, state.Stock);
            Assert.Equal(0, state.StockLogCount);
        }
        finally
        {
            CleanupDb(dbPath);
        }
    }

    [Fact]
    public async Task PlaceOrderJson_LongIdempotencyKey_IsRejectedWithoutCreatingOrderOrDeductingStock()
    {
        var dbPath = NewDbPath();
        try
        {
            using var root = BuildRoot(dbPath);
            await MigrateAsync(root);
            AppUser user;
            using (var seed = root.CreateScope())
                user = await CreateUserAsync(seed.ServiceProvider, "order003-long-json@test.vn");
            var product = await SeedProductAsync(root, stock: 5);

            using var worker = CreateWorker(root, user);
            AddProductToCart(worker.Cart, product);
            worker.Http.Request.Headers["X-Idempotency-Key"] = new string('j', 65);
            var result = await worker.Controller.PlaceOrderJson(NewDto());

            Assert.False(GetJsonProp<bool>(result, "success"));
            Assert.Contains(InvalidKeyMessage, GetJsonProp<string>(result, "message") ?? "");
            Assert.Single(worker.Cart.Items);

            var state = await ReadOrderStateAsync(root, product.Id);
            Assert.Equal(0, state.OrderCount);
            Assert.Equal(5, state.Stock);
        }
        finally
        {
            CleanupDb(dbPath);
        }
    }

    [Fact]
    public async Task PlaceOrder_SameKeyDifferentUser_DoesNotLeakOrReplayOtherUsersOrder()
    {
        var dbPath = NewDbPath();
        try
        {
            using var root = BuildRoot(dbPath);
            await MigrateAsync(root);
            AppUser userA;
            AppUser userB;
            using (var seed = root.CreateScope())
            {
                userA = await CreateUserAsync(seed.ServiceProvider, "order003-owner-a@test.vn");
                userB = await CreateUserAsync(seed.ServiceProvider, "order003-owner-b@test.vn");
            }
            var product = await SeedProductAsync(root, stock: 5);
            const string key = "order003-shared-between-users";

            int orderAId;
            using (var workerA = CreateWorker(root, userA))
            {
                AddProductToCart(workerA.Cart, product);
                orderAId = RedirectOrderId(AssertRedirectToSuccess(
                    await workerA.Controller.PlaceOrder(NewVm(), key)));
            }

            int orderBId;
            using (var workerB = CreateWorker(root, userB))
            {
                AddProductToCart(workerB.Cart, product);
                orderBId = RedirectOrderId(AssertRedirectToSuccess(
                    await workerB.Controller.PlaceOrder(NewVm(), key)));
            }

            Assert.NotEqual(orderAId, orderBId);
            using var check = root.CreateScope();
            var db = check.ServiceProvider.GetRequiredService<AppDbContext>();
            var orders = await db.Orders.AsNoTracking().ToListAsync();
            Assert.Equal(2, orders.Count);
            Assert.Contains(orders, o => o.Id == orderAId && o.UserId == userA.Id);
            Assert.Contains(orders, o => o.Id == orderBId && o.UserId == userB.Id);
            Assert.Equal(3, (await db.Products.AsNoTracking().SingleAsync(p => p.Id == product.Id)).Stock);
        }
        finally
        {
            CleanupDb(dbPath);
        }
    }

    [Fact]
    public async Task PlaceOrder_ConcurrentSameKey_SerializesToSingleOrder_AndBothReplaySameOrderId()
    {
        var dbPath = NewDbPath();
        try
        {
            using var root = BuildRoot(dbPath);
            await MigrateAsync(root);
            AppUser user;
            using (var seed = root.CreateScope())
                user = await CreateUserAsync(seed.ServiceProvider, "order003-concurrent@test.vn");
            var product = await SeedProductAsync(root, stock: 5);
            const string key = "order003-concurrent-key";

            using var worker1 = CreateWorker(root, user);
            using var worker2 = CreateWorker(root, user);
            AddProductToCart(worker1.Cart, product);
            AddProductToCart(worker2.Cart, product);

            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var t1 = Task.Run(async () =>
            {
                await start.Task;
                return await worker1.Controller.PlaceOrder(NewVm(), key);
            });
            var t2 = Task.Run(async () =>
            {
                await start.Task;
                return await worker2.Controller.PlaceOrder(NewVm(), key);
            });
            start.SetResult();

            var results = await Task.WhenAll(t1, t2).WaitAsync(TimeSpan.FromSeconds(30));
            var id1 = RedirectOrderId(AssertRedirectToSuccess(results[0]));
            var id2 = RedirectOrderId(AssertRedirectToSuccess(results[1]));
            Assert.True(id1 > 0);
            Assert.Equal(id1, id2);

            var state = await ReadOrderStateAsync(root, product.Id);
            Assert.Equal(1, state.OrderCount);
            Assert.Equal(4, state.Stock);
            Assert.Equal(1, state.StockLogCount);
        }
        finally
        {
            CleanupDb(dbPath);
        }
    }

    // ---------------------------------------------------------------------
    // 4. View token contract (server-issued, fresh per render)
    // ---------------------------------------------------------------------

    [Fact]
    public async Task Index_IssuesFreshServerIdempotencyTokenPerRender()
    {
        var dbPath = NewDbPath();
        try
        {
            using var root = BuildRoot(dbPath);
            await MigrateAsync(root);
            AppUser user;
            using (var seed = root.CreateScope())
                user = await CreateUserAsync(seed.ServiceProvider, "order003-index-token@test.vn");
            var product = await SeedProductAsync(root, stock: 5);

            using var worker = CreateWorker(root, user);
            AddProductToCart(worker.Cart, product);

            var first = await worker.Controller.Index();
            Assert.IsType<ViewResult>(first);
            var token1 = worker.Controller.ViewData["IdempotencyKey"] as string;
            Assert.False(string.IsNullOrWhiteSpace(token1), "Checkout GET must issue a non-empty idempotency token.");
            Assert.True(token1!.Length <= 64);

            var second = await worker.Controller.Index();
            Assert.IsType<ViewResult>(second);
            var token2 = worker.Controller.ViewData["IdempotencyKey"] as string;
            Assert.False(string.IsNullOrWhiteSpace(token2));
            Assert.NotEqual(token1, token2);
        }
        finally
        {
            CleanupDb(dbPath);
        }
    }

    [Fact]
    public void CheckoutView_RendersServerIdempotencyTokenAndPreservesItInScript()
    {
        var view = File.ReadAllText(ResolveRepoFile("TaiNgheVN.Web", "Views", "Checkout", "Index.cshtml"));
        Assert.Contains("value=\"@ViewBag.IdempotencyKey\"", view);
        Assert.Contains("idempotencyKey", view);
        Assert.Contains("idemInput.value", view);
    }
}

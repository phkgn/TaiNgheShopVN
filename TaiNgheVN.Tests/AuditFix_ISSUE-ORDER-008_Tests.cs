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
using TaiNgheVN.Web.Data;
using TaiNgheVN.Web.Hubs;
using TaiNgheVN.Web.Models;
using TaiNgheVN.Web.Services;
using AdminOrdersController = TaiNgheVN.Web.Areas.Admin.Controllers.OrdersController;

namespace TaiNgheVN.Tests;

/// <summary>
/// Regression tests for ISSUE-ORDER-008: every runtime order created by Checkout
/// (form PlaceOrder and JSON PlaceOrderJson) must persist exactly one initial OrderLog
/// (OldStatus=null -> NewStatus=Pending, "Đơn hàng được tạo.") in the same transaction,
/// matching the demo seed contract; legacy orders are not backfilled; later transitions
/// append their own logs without duplicating the initial one; rollback leaves no orphan log.
/// Uses real SQLite migrations (MigrateAsync), never EnsureCreated.
/// </summary>
public class AuditFix_ISSUE_ORDER_008_Tests
{
    private static readonly DateTime FixedUtc = new(2026, 12, 19, 8, 30, 0, DateTimeKind.Utc);
    private const string InitialNote = "Đơn hàng được tạo.";

    // ---------------------------------------------------------------------
    // Test infrastructure (mirrors AuditFix_ISSUE_ORDER_003_Tests harness)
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
        public string Id => "test-session-008";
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
            => Task.FromResult(MoMoCreatePaymentResult.Failure("Not used in ORDER-008 tests."));
        public Task<MoMoQueryPaymentResult> QueryPaymentAsync(string momoOrderId, CancellationToken cancellationToken = default)
            => Task.FromResult(MoMoQueryPaymentResult.Failure("Not used in ORDER-008 tests."));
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

    private sealed class FixedTimeProvider : TimeProvider
    {
        private readonly DateTimeOffset _now;
        public FixedTimeProvider(DateTime utcNow)
            => _now = new DateTimeOffset(DateTime.SpecifyKind(utcNow, DateTimeKind.Utc));
        public override DateTimeOffset GetUtcNow() => _now;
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
        => Path.Combine(Path.GetTempPath(), $"tainghevn-order008-{Guid.NewGuid():N}.db");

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

    private static DefaultHttpContext CreateHttp(AppUser user, bool adminRole = false)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, user.Id),
            new(ClaimTypes.Name, user.UserName ?? user.Email ?? "user"),
            new(ClaimTypes.Email, user.Email ?? "")
        };
        if (adminRole) claims.Add(new Claim(ClaimTypes.Role, "Admin"));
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

    private static async Task<AppUser> CreateUserAsync(
        IServiceProvider services, string email, string fullName = "Order 008 Customer")
    {
        var userManager = services.GetRequiredService<UserManager<AppUser>>();
        var user = new AppUser
        {
            UserName = email,
            Email = email,
            FullName = fullName,
            EmailConfirmed = true
        };
        var result = await userManager.CreateAsync(user, "Test@123");
        Assert.True(result.Succeeded, string.Join("; ", result.Errors.Select(e => e.Description)));
        return user;
    }

    private static async Task EnsureRoleAsync(IServiceProvider services, string roleName)
    {
        var roleManager = services.GetRequiredService<RoleManager<IdentityRole>>();
        if (!await roleManager.RoleExistsAsync(roleName))
        {
            var result = await roleManager.CreateAsync(new IdentityRole(roleName));
            Assert.True(result.Succeeded, string.Join("; ", result.Errors.Select(e => e.Description)));
        }
    }

    private static async Task<Product> SeedProductAsync(ServiceProvider root, int stock = 5, long price = 100_000)
    {
        using var scope = root.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var product = new Product { Name = "Order008 Headphone", Price = price, Stock = stock };
        db.Products.Add(product);
        await db.SaveChangesAsync();
        return product;
    }

    private static CheckoutController BuildCheckoutController(
        IServiceProvider services,
        AppDbContext db,
        FakeCartService cart,
        DefaultHttpContext http,
        DateTime? nowUtc = null)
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
            Options.Create(new VietQrOptions()),
            Options.Create(new PaymentOptions()),
            new FixedTimeProvider(nowUtc ?? FixedUtc));
        controller.ControllerContext = new ControllerContext { HttpContext = http };
        controller.TempData = new TempDataDictionary(http, new DummyTempDataProvider());
        controller.Url = new TestUrlHelper(new ActionContext { HttpContext = http, RouteData = new RouteData() });
        return controller;
    }

    private static AdminOrdersController BuildAdminOrdersController(AppDbContext db, DefaultHttpContext http)
    {
        var accessor = new HttpContextAccessor { HttpContext = http };
        var controller = new AdminOrdersController(
            db,
            new NoopHubContext<AdminHub>(),
            new StockService(db),
            new AuditLogger(db, accessor));
        controller.ControllerContext = new ControllerContext { HttpContext = http };
        controller.TempData = new TempDataDictionary(http, new DummyTempDataProvider());
        return controller;
    }

    private static TestWorker CreateWorker(
        ServiceProvider root, AppUser user, FakeCartService? cart = null, DateTime? nowUtc = null)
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
            Controller = BuildCheckoutController(sp, db, fakeCart, http, nowUtc)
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
        ShippingName = "Order 008 Customer",
        ShippingProvince = "Thành phố Hồ Chí Minh",
        ShippingDistrict = "Quận Tân Phú",
        ShippingAddress = "123 Order008 Street",
        ShippingPhone = "0901234567",
        PaymentMethod = method,
        SaveAddress = false
    };

    private static CheckoutController.PlaceOrderJsonDto NewDto(PaymentMethod method = PaymentMethod.COD) => new()
    {
        ShippingName = "Order 008 Customer",
        ShippingProvince = "Thành phố Hồ Chí Minh",
        ShippingDistrict = "Quận Tân Phú",
        ShippingAddress = "123 Order008 Street",
        ShippingPhone = "0901234567",
        PaymentMethod = method.ToString(),
        SaveAddress = false
    };

    private static int RedirectOrderId(IActionResult result)
    {
        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal(nameof(CheckoutController.Success), redirect.ActionName);
        Assert.NotNull(redirect.RouteValues);
        return Convert.ToInt32(redirect.RouteValues!["orderId"]);
    }

    private static async Task<Order> ReadOrderAsync(ServiceProvider root, int orderId)
    {
        using var scope = root.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.Orders.AsNoTracking().SingleAsync(o => o.Id == orderId);
    }

    private static async Task<List<OrderLog>> ReadLogsAsync(ServiceProvider root, int orderId)
    {
        using var scope = root.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.OrderLogs.AsNoTracking()
            .Where(l => l.OrderId == orderId)
            .OrderBy(l => l.Id)
            .ToListAsync();
    }

    private static void AssertInitialLog(
        OrderLog log, Order order, string expectedPerformer, string? expectedUserId, DateTime expectedUtc)
    {
        Assert.Equal(order.Id, log.OrderId);
        Assert.Null(log.OldStatus);
        Assert.Equal(OrderStatus.Pending, log.NewStatus);
        Assert.Equal(InitialNote, log.Note);
        Assert.Equal(expectedPerformer, log.PerformedBy);
        Assert.Equal(expectedUserId, log.UserId);
        Assert.Equal(expectedUtc, log.Timestamp);
        Assert.Equal(order.OrderDate, log.Timestamp);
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
    // 1. Runtime creation: form and JSON endpoints each persist exactly one
    //    initial Pending OrderLog matching the seed contract.
    // ---------------------------------------------------------------------

    [Fact]
    public async Task PlaceOrder_Form_CreatesExactlyOneInitialPendingLog_MatchingSeedContract()
    {
        var dbPath = NewDbPath();
        try
        {
            using var root = BuildRoot(dbPath);
            await MigrateAsync(root);
            AppUser user;
            using (var seed = root.CreateScope())
                user = await CreateUserAsync(seed.ServiceProvider, "order008-form@test.vn", "Order 008 Form User");
            var product = await SeedProductAsync(root, stock: 5);

            const string key = "order008-form-key";
            int orderId;
            using (var worker = CreateWorker(root, user))
            {
                AddProductToCart(worker.Cart, product);
                orderId = RedirectOrderId(await worker.Controller.PlaceOrder(NewVm(), key));

                // Replay with the same key after cart clear: still exactly one initial log.
                var replay = RedirectOrderId(await worker.Controller.PlaceOrder(NewVm(), key));
                Assert.Equal(orderId, replay);
            }

            var order = await ReadOrderAsync(root, orderId);
            Assert.Equal(OrderStatus.Pending, order.Status);
            Assert.Equal(PaymentMethod.COD, order.PaymentMethod);
            Assert.Equal(FixedUtc, order.OrderDate);
            Assert.Null(order.PaymentExpiresAtUtc); // PAYMENT-007 COD has no expiry deadline.

            var logs = await ReadLogsAsync(root, orderId);
            var log = Assert.Single(logs);
            AssertInitialLog(log, order, "Order 008 Form User", user.Id, FixedUtc);
        }
        finally
        {
            CleanupDb(dbPath);
        }
    }

    [Fact]
    public async Task PlaceOrderJson_CreatesExactlyOneInitialPendingLog_MatchingSeedContract()
    {
        var dbPath = NewDbPath();
        try
        {
            using var root = BuildRoot(dbPath);
            await MigrateAsync(root);
            AppUser user;
            using (var seed = root.CreateScope())
                user = await CreateUserAsync(seed.ServiceProvider, "order008-json@test.vn", "Order 008 Json User");
            var product = await SeedProductAsync(root, stock: 5);

            const string key = "order008-json-key";
            int orderId;
            using (var worker = CreateWorker(root, user))
            {
                AddProductToCart(worker.Cart, product);
                worker.Http.Request.Headers["X-Idempotency-Key"] = key;
                var first = await worker.Controller.PlaceOrderJson(NewDto());
                var json = Assert.IsType<JsonResult>(first);
                var value = json.Value!;
                Assert.True((bool)value.GetType().GetProperty("success")!.GetValue(value)!);
                orderId = (int)value.GetType().GetProperty("orderId")!.GetValue(value)!;
                Assert.True(orderId > 0);

                // Replay with the same key after cart clear: still exactly one initial log.
                var replay = await worker.Controller.PlaceOrderJson(NewDto());
                var replayJson = Assert.IsType<JsonResult>(replay).Value!;
                Assert.True((bool)replayJson.GetType().GetProperty("success")!.GetValue(replayJson)!);
                Assert.Equal(orderId, (int)replayJson.GetType().GetProperty("orderId")!.GetValue(replayJson)!);
            }

            var order = await ReadOrderAsync(root, orderId);
            Assert.Equal(OrderStatus.Pending, order.Status);
            Assert.Equal(FixedUtc, order.OrderDate);

            var logs = await ReadLogsAsync(root, orderId);
            var log = Assert.Single(logs);
            AssertInitialLog(log, order, "Order 008 Json User", user.Id, FixedUtc);
        }
        finally
        {
            CleanupDb(dbPath);
        }
    }

    [Fact]
    public async Task PlaceOrder_BlankFullName_FallsBackToEmail_AndLongNameIsTruncated()
    {
        var dbPath = NewDbPath();
        try
        {
            using var root = BuildRoot(dbPath);
            await MigrateAsync(root);
            AppUser blankNameUser;
            AppUser longNameUser;
            using (var seed = root.CreateScope())
            {
                blankNameUser = await CreateUserAsync(seed.ServiceProvider, "order008-emailfallback@test.vn", "   ");
                longNameUser = await CreateUserAsync(seed.ServiceProvider, "order008-longname@test.vn", new string('A', 150));
            }
            var product = await SeedProductAsync(root, stock: 5);

            int blankOrderId;
            using (var worker = CreateWorker(root, blankNameUser))
            {
                AddProductToCart(worker.Cart, product);
                blankOrderId = RedirectOrderId(await worker.Controller.PlaceOrder(NewVm()));
            }
            int longOrderId;
            using (var worker = CreateWorker(root, longNameUser))
            {
                AddProductToCart(worker.Cart, product);
                longOrderId = RedirectOrderId(await worker.Controller.PlaceOrder(NewVm()));
            }

            var blankOrder = await ReadOrderAsync(root, blankOrderId);
            var blankLog = Assert.Single(await ReadLogsAsync(root, blankOrderId));
            AssertInitialLog(blankLog, blankOrder, "order008-emailfallback@test.vn", blankNameUser.Id, FixedUtc);

            var longOrder = await ReadOrderAsync(root, longOrderId);
            var longLog = Assert.Single(await ReadLogsAsync(root, longOrderId));
            Assert.Equal(OrderLog.PerformedByMaxLength, longLog.PerformedBy.Length);
            Assert.Equal(new string('A', OrderLog.PerformedByMaxLength), longLog.PerformedBy);
            Assert.Null(longLog.OldStatus);
            Assert.Equal(OrderStatus.Pending, longLog.NewStatus);
            Assert.Equal(InitialNote, longLog.Note);
            Assert.Equal(longNameUser.Id, longLog.UserId);
            Assert.Equal(longOrder.OrderDate, longLog.Timestamp);
        }
        finally
        {
            CleanupDb(dbPath);
        }
    }

    // ---------------------------------------------------------------------
    // 2. Later transitions append their own log without duplicating initial row
    // ---------------------------------------------------------------------

    [Fact]
    public async Task PlaceOrder_ThenAdminConfirm_KeepsSingleInitialLogAndAppendsOnlyConfirmLog()
    {
        var dbPath = NewDbPath();
        try
        {
            using var root = BuildRoot(dbPath);
            await MigrateAsync(root);
            AppUser customer;
            AppUser admin;
            using (var seed = root.CreateScope())
            {
                customer = await CreateUserAsync(seed.ServiceProvider, "order008-confirm-customer@test.vn", "Order 008 Confirm Customer");
                admin = await CreateUserAsync(seed.ServiceProvider, "order008-confirm-admin@test.vn", "Admin Order008");
            }
            var product = await SeedProductAsync(root, stock: 5);

            int orderId;
            using (var worker = CreateWorker(root, customer))
            {
                AddProductToCart(worker.Cart, product);
                orderId = RedirectOrderId(await worker.Controller.PlaceOrder(NewVm()));
            }

            using (var adminScope = root.CreateScope())
            {
                var db = adminScope.ServiceProvider.GetRequiredService<AppDbContext>();
                var http = CreateHttp(admin, adminRole: true);
                var adminController = BuildAdminOrdersController(db, http);
                var result = await adminController.UpdateStatus(orderId, OrderStatus.Confirmed);
                Assert.IsType<RedirectToActionResult>(result);
                Assert.Null(adminController.TempData["Error"]);
            }

            var order = await ReadOrderAsync(root, orderId);
            Assert.Equal(OrderStatus.Confirmed, order.Status);
            var logs = await ReadLogsAsync(root, orderId);
            Assert.Equal(2, logs.Count);
            var initial = Assert.Single(logs, l => l.OldStatus is null && l.NewStatus == OrderStatus.Pending);
            AssertInitialLog(initial, order, "Order 008 Confirm Customer", customer.Id, FixedUtc);
            var confirm = Assert.Single(logs, l => l.NewStatus == OrderStatus.Confirmed);
            Assert.Equal(OrderStatus.Pending, confirm.OldStatus);
            Assert.Equal("Admin Order008", confirm.PerformedBy);
            Assert.Equal(admin.Id, confirm.UserId);
            Assert.NotEqual(initial.Id, confirm.Id);
        }
        finally
        {
            CleanupDb(dbPath);
        }
    }

    [Fact]
    public async Task PlaceOrder_ThenAdminCancel_KeepsSingleInitialLogAndAppendsOnlyCancelLog()
    {
        var dbPath = NewDbPath();
        try
        {
            using var root = BuildRoot(dbPath);
            await MigrateAsync(root);
            AppUser customer;
            AppUser admin;
            using (var seed = root.CreateScope())
            {
                customer = await CreateUserAsync(seed.ServiceProvider, "order008-cancel-customer@test.vn", "Order 008 Cancel Customer");
                admin = await CreateUserAsync(seed.ServiceProvider, "order008-cancel-admin@test.vn", "Admin Cancel Order008");
            }
            var product = await SeedProductAsync(root, stock: 5);

            int orderId;
            using (var worker = CreateWorker(root, customer))
            {
                AddProductToCart(worker.Cart, product);
                orderId = RedirectOrderId(await worker.Controller.PlaceOrder(NewVm()));
            }

            using (var adminScope = root.CreateScope())
            {
                var db = adminScope.ServiceProvider.GetRequiredService<AppDbContext>();
                var adminController = BuildAdminOrdersController(db, CreateHttp(admin, adminRole: true));
                var result = await adminController.UpdateStatus(orderId, OrderStatus.Cancelled);
                Assert.IsType<RedirectToActionResult>(result);
                Assert.Null(adminController.TempData["Error"]);
            }

            var order = await ReadOrderAsync(root, orderId);
            Assert.Equal(OrderStatus.Cancelled, order.Status);
            var logs = await ReadLogsAsync(root, orderId);
            Assert.Equal(2, logs.Count);
            var initial = Assert.Single(logs, l => l.OldStatus is null && l.NewStatus == OrderStatus.Pending);
            AssertInitialLog(initial, order, "Order 008 Cancel Customer", customer.Id, FixedUtc);
            var cancel = Assert.Single(logs, l => l.NewStatus == OrderStatus.Cancelled);
            Assert.Equal(OrderStatus.Pending, cancel.OldStatus);
            Assert.Equal("Admin Cancel Order008", cancel.PerformedBy);
            Assert.Equal(admin.Id, cancel.UserId);
            Assert.NotEqual(initial.Id, cancel.Id);

            using var verify = root.CreateScope();
            var verifyDb = verify.ServiceProvider.GetRequiredService<AppDbContext>();
            Assert.Equal(5, (await verifyDb.Products.AsNoTracking().SingleAsync(p => p.Id == product.Id)).Stock);
        }
        finally
        {
            CleanupDb(dbPath);
        }
    }

    // ---------------------------------------------------------------------
    // 3. Transaction rollback leaves no order, initial log or stock log
    // ---------------------------------------------------------------------

    [Fact]
    public async Task PlaceOrder_WhenPersistFailsAfterStaging_RollsBackOrderInitialLogAndStock()
    {
        var dbPath = NewDbPath();
        try
        {
            using var root = BuildRoot(dbPath);
            await MigrateAsync(root);
            AppUser user;
            using (var seed = root.CreateScope())
                user = await CreateUserAsync(seed.ServiceProvider, "order008-rollback@test.vn", "Order 008 Rollback User");
            var product = await SeedProductAsync(root, stock: 5);

            using (var triggerScope = root.CreateScope())
            {
                var db = triggerScope.ServiceProvider.GetRequiredService<AppDbContext>();
                await db.Database.ExecuteSqlRawAsync(
                    "CREATE TRIGGER fail_order_item_insert BEFORE INSERT ON OrderItems " +
                    "BEGIN SELECT RAISE(ABORT, 'forced order item failure'); END;");
            }

            using (var worker = CreateWorker(root, user))
            {
                AddProductToCart(worker.Cart, product);
                var result = await worker.Controller.PlaceOrder(NewVm());
                Assert.IsType<ViewResult>(result);
                Assert.False(string.IsNullOrWhiteSpace(worker.Controller.TempData["Error"] as string));
                Assert.Single(worker.Cart.Items); // order did not succeed, cart is not cleared
            }

            using var verify = root.CreateScope();
            var verifyDb = verify.ServiceProvider.GetRequiredService<AppDbContext>();
            Assert.Equal(0, await verifyDb.Orders.AsNoTracking().CountAsync());
            Assert.Equal(0, await verifyDb.OrderLogs.AsNoTracking().CountAsync());
            Assert.Equal(0, await verifyDb.StockLogs.AsNoTracking().CountAsync());
            Assert.Equal(5, (await verifyDb.Products.AsNoTracking().SingleAsync(p => p.Id == product.Id)).Stock);
        }
        finally
        {
            CleanupDb(dbPath);
        }
    }

    // ---------------------------------------------------------------------
    // 4. Admin Details history + legacy non-backfill + seed contract unchanged
    // ---------------------------------------------------------------------

    [Fact]
    public async Task PlaceOrder_AdminDetails_LoadsInitialPendingLogForHistorySection()
    {
        var dbPath = NewDbPath();
        try
        {
            using var root = BuildRoot(dbPath);
            await MigrateAsync(root);
            AppUser customer;
            AppUser admin;
            using (var seed = root.CreateScope())
            {
                customer = await CreateUserAsync(seed.ServiceProvider, "order008-details-customer@test.vn", "Order 008 Details Customer");
                admin = await CreateUserAsync(seed.ServiceProvider, "order008-details-admin@test.vn", "Admin Details Order008");
            }
            var product = await SeedProductAsync(root, stock: 5);

            int orderId;
            using (var worker = CreateWorker(root, customer))
            {
                AddProductToCart(worker.Cart, product);
                orderId = RedirectOrderId(await worker.Controller.PlaceOrder(NewVm()));
            }

            using (var adminScope = root.CreateScope())
            {
                var db = adminScope.ServiceProvider.GetRequiredService<AppDbContext>();
                var adminController = BuildAdminOrdersController(db, CreateHttp(admin, adminRole: true));
                var result = await adminController.Details(orderId);
                var view = Assert.IsType<ViewResult>(result);
                var model = Assert.IsType<Order>(view.Model);
                var log = Assert.Single(model.OrderLogs);
                Assert.Null(log.OldStatus);
                Assert.Equal(OrderStatus.Pending, log.NewStatus);
                Assert.Equal(InitialNote, log.Note);
                Assert.Equal("Order 008 Details Customer", log.PerformedBy);
            }

            var detailsView = File.ReadAllText(ResolveRepoFile(
                "TaiNgheVN.Web", "Areas", "Admin", "Views", "Orders", "Details.cshtml"));
            Assert.Contains("Model.OrderLogs.Any()", detailsView);
            Assert.Contains("foreach (var log in Model.OrderLogs", detailsView);
            Assert.Contains("log.PerformedBy", detailsView);
            Assert.Contains("log.Note", detailsView);
        }
        finally
        {
            CleanupDb(dbPath);
        }
    }

    [Fact]
    public async Task NewCheckoutOrder_DoesNotBackfillLegacyOrderWithoutLogs()
    {
        var dbPath = NewDbPath();
        try
        {
            using var root = BuildRoot(dbPath);
            await MigrateAsync(root);
            AppUser user;
            using (var seed = root.CreateScope())
                user = await CreateUserAsync(seed.ServiceProvider, "order008-legacy@test.vn", "Order 008 Legacy Customer");
            var product = await SeedProductAsync(root, stock: 5);

            int legacyOrderId;
            using (var seedScope = root.CreateScope())
            {
                var db = seedScope.ServiceProvider.GetRequiredService<AppDbContext>();
                var legacy = new Order
                {
                    UserId = user.Id,
                    Status = OrderStatus.Pending,
                    PaymentMethod = PaymentMethod.COD,
                    PaymentStatus = PaymentStatus.Unpaid,
                    Total = 100_000,
                    DiscountedTotal = 100_000,
                    ShippingName = "Legacy Order",
                    ShippingAddress = "Old Address",
                    ShippingPhone = "0901234567",
                    OrderDate = FixedUtc.AddDays(-10)
                };
                db.Orders.Add(legacy);
                await db.SaveChangesAsync();
                legacyOrderId = legacy.Id;
            }

            int newOrderId;
            using (var worker = CreateWorker(root, user))
            {
                AddProductToCart(worker.Cart, product);
                newOrderId = RedirectOrderId(await worker.Controller.PlaceOrder(NewVm()));
            }

            Assert.NotEqual(legacyOrderId, newOrderId);
            Assert.Empty(await ReadLogsAsync(root, legacyOrderId));
            var newOrder = await ReadOrderAsync(root, newOrderId);
            var log = Assert.Single(await ReadLogsAsync(root, newOrderId));
            AssertInitialLog(log, newOrder, "Order 008 Legacy Customer", user.Id, FixedUtc);
        }
        finally
        {
            CleanupDb(dbPath);
        }
    }

    [Fact]
    public async Task DemoSeeder_Orders_KeepSingleInitialPendingLogContract_AndSeedIsIdempotent()
    {
        var dbPath = NewDbPath();
        try
        {
            using var root = BuildRoot(dbPath);
            await MigrateAsync(root);

            int firstSeedLogCount;
            using (var scope = root.CreateScope())
            {
                var sp = scope.ServiceProvider;
                foreach (var role in new[] { "Admin", "Manager", "Customer" })
                    await EnsureRoleAsync(sp, role);
                var userManager = sp.GetRequiredService<UserManager<AppUser>>();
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
                    var created = await userManager.CreateAsync(admin, "Admin@123");
                    Assert.True(created.Succeeded, string.Join("; ", created.Errors.Select(e => e.Description)));
                    var roleResult = await userManager.AddToRoleAsync(admin, "Admin");
                    Assert.True(roleResult.Succeeded, string.Join("; ", roleResult.Errors.Select(e => e.Description)));
                }
                await DemoDataSeeder.SeedAsync(sp);
            }

            using (var verify = root.CreateScope())
            {
                var db = verify.ServiceProvider.GetRequiredService<AppDbContext>();
                var orders = await db.Orders.AsNoTracking().Include(o => o.OrderLogs).ToListAsync();
                Assert.NotEmpty(orders);
                foreach (var order in orders)
                {
                    var initial = Assert.Single(order.OrderLogs,
                        l => l.OldStatus is null && l.NewStatus == OrderStatus.Pending);
                    Assert.Equal("Hệ thống", initial.PerformedBy);
                    Assert.Null(initial.UserId);
                    Assert.Equal(InitialNote, initial.Note);
                    Assert.Equal(order.OrderDate, initial.Timestamp);
                    if (order.Status != OrderStatus.Pending)
                    {
                        Assert.Contains(order.OrderLogs, l => l.NewStatus == order.Status);
                    }
                }
                firstSeedLogCount = await db.OrderLogs.AsNoTracking().CountAsync();
            }

            // Running seed again must not duplicate the initial log or any seed log.
            using (var scope = root.CreateScope())
            {
                var sp = scope.ServiceProvider;
                await DemoDataSeeder.SeedAsync(sp);
            }

            using (var verify = root.CreateScope())
            {
                var db = verify.ServiceProvider.GetRequiredService<AppDbContext>();
                Assert.Equal(firstSeedLogCount, await db.OrderLogs.AsNoTracking().CountAsync());
                var orders = await db.Orders.AsNoTracking().Include(o => o.OrderLogs).ToListAsync();
                Assert.All(orders, o => Assert.Single(o.OrderLogs,
                    l => l.OldStatus is null && l.NewStatus == OrderStatus.Pending));
            }
        }
        finally
        {
            CleanupDb(dbPath);
        }
    }
}

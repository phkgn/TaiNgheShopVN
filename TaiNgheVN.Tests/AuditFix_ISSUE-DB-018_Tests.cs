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
using TaiNgheVN.Core;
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
/// Regression tests for ISSUE-DB-018 (Coupon.TimesUsed counter drift):
/// - Demo seed must derive TimesUsed from the non-cancelled orders it actually creates
///   instead of hardcoded plan values, and remain idempotent on re-run.
/// - Checkout increments atomically; customer/admin cancel releases the usage for real
///   non-cancelled orders (including repairing drifted counters).
/// - Concurrent checkouts on the last remaining use (MaxUsage) must allow exactly one
///   order and never overrun TimesUsed.
/// - Reconcile repairs legacy drifted counters from Orders using normalized coupon codes
///   (trim + upper, excluding Cancelled).
/// Every harness builds SQLite through real EF migrations (MigrateAsync).
/// </summary>
public class AuditFix_ISSUE_DB_018_Tests
{
    // =========================================================================
    // Shared test infrastructure
    // =========================================================================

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

    private sealed class FakeMoMoPaymentService : IMoMoPaymentService
    {
        public Task<MoMoCreatePaymentResult> CreatePaymentAsync(Order order, string redirectUrl, string ipnUrl, CancellationToken cancellationToken = default)
            => Task.FromResult(MoMoCreatePaymentResult.Failure("MoMo không được cấu hình trong test DB-018."));
        public Task<MoMoQueryPaymentResult> QueryPaymentAsync(string momoOrderId, CancellationToken cancellationToken = default)
            => Task.FromResult(MoMoQueryPaymentResult.Failure("Not used in DB-018 tests."));
        public bool VerifyCallbackSignature(MoMoCallbackPayload payload) => false;
        public bool TryParseOrderId(string? momoOrderId, out int orderId)
        {
            orderId = 0;
            return false;
        }
    }

    private sealed class NullPaymentGateway : IPaymentGateway
    {
        public Task<PaymentResult> ProcessPayment(Order order)
            => Task.FromResult(PaymentResult.Failure("Not used in DB-018 tests."));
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

    private sealed class NoopHubContext : IHubContext<AdminHub>
    {
        public IHubClients Clients { get; } = new NoopHubClients();
        public IGroupManager Groups { get; } = new NoopGroupManager();
    }

    private sealed class TestEnv : IAsyncDisposable
    {
        private readonly ServiceProvider _provider;
        private TestEnv(string dbPath, ServiceProvider provider)
        {
            DbPath = dbPath;
            _provider = provider;
        }

        public string DbPath { get; }

        public static async Task<TestEnv> CreateAsync()
        {
            var dbPath = Path.Combine(Path.GetTempPath(), $"tainghevn-db018-{Guid.NewGuid():N}.db");
            var provider = BuildProvider(dbPath);
            await using (var scope = provider.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                await db.Database.MigrateAsync();
            }
            return new TestEnv(dbPath, provider);
        }

        public IServiceProvider RootServices => _provider;

        public AsyncServiceScope CreateScope() => _provider.CreateAsyncScope();

        public static ServiceProvider BuildProvider(string dbPath)
        {
            var connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = dbPath,
                DefaultTimeout = 30
            }.ToString();
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddDbContext<AppDbContext>(o => o.UseSqlite(connectionString));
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
            services.AddSingleton<IHubContext<AdminHub>, NoopHubContext>();
            return services.BuildServiceProvider();
        }

        public async Task SeedDemoAsync(Func<AppDbContext, Task>? beforeSeed = null)
        {
            await using var scope = _provider.CreateAsyncScope();
            var sp = scope.ServiceProvider;
            var db = sp.GetRequiredService<AppDbContext>();
            await db.Database.MigrateAsync();

            var roleManager = sp.GetRequiredService<RoleManager<IdentityRole>>();
            foreach (var role in new[] { "Admin", "Manager", "Customer" })
            {
                if (!await roleManager.RoleExistsAsync(role))
                {
                    var created = await roleManager.CreateAsync(new IdentityRole(role));
                    Assert.True(created.Succeeded, string.Join("; ", created.Errors.Select(e => e.Description)));
                }
            }

            var userManager = sp.GetRequiredService<UserManager<AppUser>>();
            const string adminEmail = "admin@tainghe.vn";
            if (await userManager.FindByEmailAsync(adminEmail) is null)
            {
                var admin = new AppUser
                {
                    UserName = adminEmail,
                    Email = adminEmail,
                    FullName = "Quản Trị Viên",
                    EmailConfirmed = true,
                    MembershipPoints = 10_000
                };
                var createAdmin = await userManager.CreateAsync(admin, "Admin@123");
                Assert.True(createAdmin.Succeeded, string.Join("; ", createAdmin.Errors.Select(e => e.Description)));
                var addRole = await userManager.AddToRoleAsync(admin, "Admin");
                Assert.True(addRole.Succeeded, string.Join("; ", addRole.Errors.Select(e => e.Description)));
            }

            if (beforeSeed is not null) await beforeSeed(db);
            await DemoDataSeeder.SeedAsync(sp);
        }

        public async ValueTask DisposeAsync()
        {
            await _provider.DisposeAsync();
            SqliteConnection.ClearAllPools();
            foreach (var suffix in new[] { "", "-journal", "-shm", "-wal" })
            {
                var file = DbPath + suffix;
                if (File.Exists(file)) File.Delete(file);
            }
        }
    }

    /// <summary>
    /// Approximates Program.SeedExtendedCatalogAsync so Development demo orders have broad stock.
    /// </summary>
    private static async Task SeedExtendedCatalogAsync(AppDbContext db)
    {
        foreach (var cat in ExtendedCatalogSeed.ExtraCategories)
        {
            if (!await db.Categories.AnyAsync(c => c.Id == cat.Id))
            {
                db.Categories.Add(new Category
                {
                    Id = cat.Id,
                    Name = cat.Name,
                    Description = cat.Description,
                    SortOrder = cat.SortOrder
                });
            }
        }
        await db.SaveChangesAsync();

        var catalog = ExtendedCatalogSeed.Catalog;
        foreach (var item in catalog)
        {
            if (await db.Products.AnyAsync(p => p.Name == item.Product.Name)) continue;
            item.Product.CategoryId = item.Product.CategoryId is >= 1 and <= 8 ? item.Product.CategoryId : 1;
            db.Products.Add(item.Product);
        }
        await db.SaveChangesAsync();

        var usedSkus = (await db.ProductVariants.Select(v => v.SKU).ToListAsync())
            .ToHashSet(StringComparer.Ordinal);
        foreach (var item in catalog)
        {
            var product = item.Product;
            if (product.Id == 0) continue;
            foreach (var seedVariant in item.Variants)
            {
                var sku = seedVariant.Sku;
                if (!usedSkus.Add(sku))
                {
                    sku = $"{sku}-{product.Id}";
                    while (!usedSkus.Add(sku)) sku += "X";
                }
                var variant = ExtendedCatalogSeed.CreateVariant(product, seedVariant, sku);
                variant.ProductId = product.Id;
                db.ProductVariants.Add(variant);
            }
            product.Stock = item.Variants.Sum(v => v.Stock);
        }
        await db.SaveChangesAsync();
    }

    private static string NormalizeCouponCode(string? code)
        => string.IsNullOrWhiteSpace(code) ? string.Empty : code.Trim().ToUpperInvariant();

    private static DefaultHttpContext CreateHttp(AppUser user, string role = "Customer")
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, user.Id),
            new(ClaimTypes.Name, user.UserName ?? user.Email ?? "user"),
            new(ClaimTypes.Email, user.Email ?? ""),
            new(ClaimTypes.Role, role)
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

    private static async Task<AppUser> CreateUserAsync(TestEnv env, IServiceProvider sp, string email, string fullName)
    {
        var userManager = sp.GetRequiredService<UserManager<AppUser>>();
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

    private static CheckoutController BuildCheckoutController(
        IServiceProvider sp,
        AppDbContext db,
        ICartService cart,
        DefaultHttpContext http)
    {
        var controller = new CheckoutController(
            new ProductRepository(db),
            new OrderRepository(db),
            cart,
            db,
            sp.GetRequiredService<UserManager<AppUser>>(),
            new NullEmailSender(),
            new NoopHubContext(),
            new NullPaymentGateway(),
            new FakeMoMoPaymentService(),
            Options.Create(new MoMoOptions()),
            new StockService(db),
            new ConfigurationBuilder().Build(),
            NullLogger<CheckoutController>.Instance,
            new FakeWebHostEnvironment("Production"),
            Options.Create(new VietQrOptions()));
        controller.ControllerContext = new ControllerContext { HttpContext = http };
        controller.TempData = new TempDataDictionary(http, new DummyTempDataProvider());
        controller.Url = new TestUrlHelper(new ActionContext { HttpContext = http, RouteData = new RouteData() });
        return controller;
    }

    private static AccountController BuildAccountController(IServiceProvider sp, AppDbContext db, DefaultHttpContext http)
    {
        var controller = new AccountController(
            sp.GetRequiredService<UserManager<AppUser>>(),
            sp.GetRequiredService<SignInManager<AppUser>>(),
            db,
            new DbCartService(new HttpContextAccessor { HttpContext = http }, db),
            new StockService(db),
            new NullEmailSender(),
            new ConfigurationBuilder().Build(),
            NullLogger<AccountController>.Instance);
        controller.ControllerContext = new ControllerContext { HttpContext = http };
        controller.TempData = new TempDataDictionary(http, new DummyTempDataProvider());
        controller.Url = new TestUrlHelper(new ActionContext { HttpContext = http, RouteData = new RouteData() });
        return controller;
    }

    private static AdminOrdersController BuildAdminOrdersController(AppDbContext db, AppUser admin, DefaultHttpContext http)
    {
        var controller = new AdminOrdersController(
            db,
            null!,
            new StockService(db),
            new AuditLogger(db, new HttpContextAccessor { HttpContext = http }));
        controller.ControllerContext = new ControllerContext { HttpContext = http };
        controller.TempData = new TempDataDictionary(http, new DummyTempDataProvider());
        controller.Url = new TestUrlHelper(new ActionContext { HttpContext = http, RouteData = new RouteData() });
        return controller;
    }

    private static CheckoutViewModel NewCheckoutVm() => new()
    {
        ShippingName = "DB018 Buyer",
        ShippingProvince = "Thành phố Hồ Chí Minh",
        ShippingDistrict = "Quận Tân Phú",
        ShippingAddress = "123 DB018 Street",
        ShippingPhone = "0901234567",
        PaymentMethod = PaymentMethod.COD,
        SaveAddress = false
    };

    private static CheckoutController.PlaceOrderJsonDto NewPlaceOrderDto() => new()
    {
        ShippingName = "DB018 Buyer",
        ShippingProvince = "Thành phố Hồ Chí Minh",
        ShippingDistrict = "Quận Tân Phú",
        ShippingAddress = "123 DB018 Street",
        ShippingPhone = "0901234567",
        PaymentMethod = "COD",
        SaveAddress = false
    };

    private static void AddProductToCart(FakeCartService cart, Product product)
    {
        cart.Items.Add(new CartItem
        {
            ProductId = product.Id,
            ProductName = product.Name,
            UnitPrice = product.Price,
            Quantity = 1,
            VariantId = 0
        });
    }

    private static void AttachCouponSession(DefaultHttpContext http, Coupon coupon)
    {
        http.Session.SetString("CouponCode", coupon.Code);
        http.Session.SetInt32("CouponDiscount", coupon.DiscountPercent);
        http.Session.SetString("CouponMaxDiscount", coupon.MaxDiscountAmount.ToString());
    }

    private static Order NewOrder(OrderStatus status, string couponCode) => new()
    {
        Status = status,
        CouponCode = couponCode,
        PaymentMethod = PaymentMethod.COD,
        Total = 200_000,
        DiscountedTotal = 200_000,
        ShippingName = "DB018 Buyer",
        ShippingAddress = "123 DB018 Street",
        ShippingPhone = "0901234567",
        OrderDate = DateTime.UtcNow
    };

    // =========================================================================
    // 1. Demo seed TimesUsed matches non-cancelled demo orders (no hardcoding)
    // =========================================================================

    [Fact]
    public async Task SeedAsync_DemoCouponTimesUsed_MatchesNonCancelledOrdersQuery_AndRerunIsIdempotent()
    {
        await using var env = await TestEnv.CreateAsync();
        await env.SeedDemoAsync(async db => await SeedExtendedCatalogAsync(db));

        async Task AssertMatchesOrdersAsync()
        {
            await using var scope = env.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var coupons = await db.Coupons.AsNoTracking().ToListAsync();
            var orders = await db.Orders.AsNoTracking()
                .Select(o => new { o.Status, o.CouponCode })
                .ToListAsync();

            Assert.NotEmpty(coupons);
            Assert.Contains(orders, o => !string.IsNullOrWhiteSpace(o.CouponCode));

            foreach (var coupon in coupons)
            {
                var expected = orders.Count(o =>
                    o.Status != OrderStatus.Cancelled &&
                    !string.IsNullOrWhiteSpace(o.CouponCode) &&
                    NormalizeCouponCode(o.CouponCode) == NormalizeCouponCode(coupon.Code));
                Assert.True(
                    expected == coupon.TimesUsed,
                    $"Coupon {coupon.Code}: TimesUsed={coupon.TimesUsed} but non-cancelled orders count={expected}.");
            }
        }

        await AssertMatchesOrdersAsync();

        // Re-running the Development seeder must not duplicate coupons/orders or drift TimesUsed.
        await env.SeedDemoAsync();
        await AssertMatchesOrdersAsync();
    }

    // =========================================================================
    // 2. Checkout + cancel roundtrip (Account and Admin) reflects real orders
    // =========================================================================

    [Fact]
    public async Task CheckoutThenAccountCancel_RoundTripReleasesCouponUsage_AndRepairsDriftedCounter()
    {
        await using var env = await TestEnv.CreateAsync();
        await using var scope = env.CreateScope();
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<AppDbContext>();

        var user = await CreateUserAsync(env, sp, "roundtrip-account@db018.test", "Roundtrip Account");
        var product = new Product { Name = "DB018 Roundtrip Account Headphone", Price = 200_000, Stock = 10 };
        var coupon = new Coupon
        {
            Code = "RTACC10",
            DiscountPercent = 10,
            MaxDiscountAmount = 0,
            MinOrderAmount = 0,
            MaxUsage = 5,
            TimesUsed = 0,
            IsActive = true
        };
        db.Products.Add(product);
        db.Coupons.Add(coupon);
        await db.SaveChangesAsync();

        var cart = new FakeCartService();
        AddProductToCart(cart, product);
        var http = CreateHttp(user);
        AttachCouponSession(http, coupon);
        var checkout = BuildCheckoutController(sp, db, cart, http);

        var placeResult = await checkout.PlaceOrder(NewCheckoutVm());
        Assert.IsType<RedirectToActionResult>(placeResult);
        Assert.Empty(cart.Items);

        db.ChangeTracker.Clear();
        var placedOrder = await db.Orders.AsNoTracking().SingleAsync();
        Assert.Equal(OrderStatus.Pending, placedOrder.Status);
        Assert.Equal("RTACC10", placedOrder.CouponCode);
        Assert.Equal(1, (await db.Coupons.AsNoTracking().SingleAsync(c => c.Id == coupon.Id)).TimesUsed);

        // Simulate legacy drift before cancel: counter higher than real non-cancelled orders.
        await db.Coupons.Where(c => c.Id == coupon.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.TimesUsed, 9));
        db.ChangeTracker.Clear();

        var account = BuildAccountController(sp, db, CreateHttp(user));
        var cancelResult = await account.CancelOrder(placedOrder.Id);
        Assert.IsType<RedirectToActionResult>(cancelResult);
        Assert.Null(account.TempData["Error"]);

        db.ChangeTracker.Clear();
        var cancelled = await db.Orders.AsNoTracking().SingleAsync(o => o.Id == placedOrder.Id);
        Assert.Equal(OrderStatus.Cancelled, cancelled.Status);
        Assert.Equal(0, (await db.Coupons.AsNoTracking().SingleAsync(c => c.Id == coupon.Id)).TimesUsed);

        // Idempotent repeat cancel must not underflow/change usage.
        var repeatResult = await account.CancelOrder(placedOrder.Id);
        Assert.IsType<RedirectToActionResult>(repeatResult);
        db.ChangeTracker.Clear();
        Assert.Equal(0, (await db.Coupons.AsNoTracking().SingleAsync(c => c.Id == coupon.Id)).TimesUsed);
    }

    [Fact]
    public async Task CheckoutThenAdminCancel_RoundTripReleasesCouponUsage_AndRepairsDriftedCounter()
    {
        await using var env = await TestEnv.CreateAsync();
        await using var scope = env.CreateScope();
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<AppDbContext>();

        var admin = await CreateUserAsync(env, sp, "admin-roundtrip@db018.test", "Admin Roundtrip");
        var user = await CreateUserAsync(env, sp, "roundtrip-admin@db018.test", "Roundtrip Admin");
        var product = new Product { Name = "DB018 Roundtrip Admin Headphone", Price = 200_000, Stock = 10 };
        var coupon = new Coupon
        {
            Code = "RTADM10",
            DiscountPercent = 10,
            MaxDiscountAmount = 0,
            MinOrderAmount = 0,
            MaxUsage = 5,
            TimesUsed = 0,
            IsActive = true
        };
        db.Products.Add(product);
        db.Coupons.Add(coupon);
        await db.SaveChangesAsync();

        var cart = new FakeCartService();
        AddProductToCart(cart, product);
        var http = CreateHttp(user);
        AttachCouponSession(http, coupon);
        var checkout = BuildCheckoutController(sp, db, cart, http);

        var placeResult = await checkout.PlaceOrder(NewCheckoutVm());
        Assert.IsType<RedirectToActionResult>(placeResult);

        db.ChangeTracker.Clear();
        var placedOrder = await db.Orders.AsNoTracking().SingleAsync();
        Assert.Equal("RTADM10", placedOrder.CouponCode);
        Assert.Equal(1, (await db.Coupons.AsNoTracking().SingleAsync(c => c.Id == coupon.Id)).TimesUsed);

        await db.Coupons.Where(c => c.Id == coupon.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.TimesUsed, 7));
        db.ChangeTracker.Clear();

        var adminHttp = CreateHttp(admin, "Admin");
        var adminController = BuildAdminOrdersController(db, admin, adminHttp);
        var cancelResult = await adminController.UpdateStatus(placedOrder.Id, OrderStatus.Cancelled);
        Assert.IsType<RedirectToActionResult>(cancelResult);
        Assert.Null(adminController.TempData["Error"]);

        db.ChangeTracker.Clear();
        Assert.Equal(OrderStatus.Cancelled, (await db.Orders.AsNoTracking().SingleAsync(o => o.Id == placedOrder.Id)).Status);
        Assert.Equal(0, (await db.Coupons.AsNoTracking().SingleAsync(c => c.Id == coupon.Id)).TimesUsed);
    }

    // =========================================================================
    // 3. Concurrent last-use checkout: only one succeeds, no counter overrun
    // =========================================================================

    [Fact]
    public async Task ConcurrentLastUseCheckout_OnlyOneSucceeds_AndTimesUsedDoesNotExceedMaxUsage()
    {
        await using var env = await TestEnv.CreateAsync();

        AppUser user;
        Product product;
        Coupon coupon;
        await using (var seedScope = env.CreateScope())
        {
            var sp = seedScope.ServiceProvider;
            var db = sp.GetRequiredService<AppDbContext>();
            user = await CreateUserAsync(env, sp, "lastuse@db018.test", "Last Use Buyer");
            product = new Product { Name = "DB018 LastUse Headphone", Price = 200_000, Stock = 10 };
            coupon = new Coupon
            {
                Code = "LAST1",
                DiscountPercent = 10,
                MaxDiscountAmount = 0,
                MinOrderAmount = 0,
                MaxUsage = 1,
                TimesUsed = 0,
                IsActive = true
            };
            db.Products.Add(product);
            db.Coupons.Add(coupon);
            await db.SaveChangesAsync();
        }

        await using var scope1 = env.CreateScope();
        await using var scope2 = env.CreateScope();
        var db1 = scope1.ServiceProvider.GetRequiredService<AppDbContext>();
        var db2 = scope2.ServiceProvider.GetRequiredService<AppDbContext>();

        var cart1 = new FakeCartService();
        AddProductToCart(cart1, product);
        var cart2 = new FakeCartService();
        AddProductToCart(cart2, product);

        var http1 = CreateHttp(user);
        AttachCouponSession(http1, coupon);
        var http2 = CreateHttp(user);
        AttachCouponSession(http2, coupon);

        var controller1 = BuildCheckoutController(scope1.ServiceProvider, db1, cart1, http1);
        var controller2 = BuildCheckoutController(scope2.ServiceProvider, db2, cart2, http2);

        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var task1 = Task.Run(async () =>
        {
            await gate.Task;
            return await controller1.PlaceOrderJson(NewPlaceOrderDto());
        });
        var task2 = Task.Run(async () =>
        {
            await gate.Task;
            return await controller2.PlaceOrderJson(NewPlaceOrderDto());
        });

        gate.SetResult(true);
        var results = await Task.WhenAll(task1, task2);

        var successes = 0;
        foreach (var result in results)
        {
            var json = Assert.IsType<JsonResult>(result);
            var element = JsonSerializer.SerializeToElement(json.Value);
            if (element.GetProperty("success").GetBoolean()) successes++;
        }

        Assert.Equal(1, successes);

        await using var verifyScope = env.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        var storedCoupon = await verifyDb.Coupons.AsNoTracking().SingleAsync(c => c.Id == coupon.Id);
        Assert.Equal(1, storedCoupon.TimesUsed);
        Assert.True(storedCoupon.TimesUsed <= storedCoupon.MaxUsage);

        var orders = await verifyDb.Orders.AsNoTracking().ToListAsync();
        Assert.Single(orders);
        Assert.Equal(OrderStatus.Pending, orders[0].Status);
        Assert.Equal("LAST1", orders[0].CouponCode);
        Assert.Equal(
            orders.Count(o => o.Status != OrderStatus.Cancelled && NormalizeCouponCode(o.CouponCode) == NormalizeCouponCode(coupon.Code)),
            storedCoupon.TimesUsed);
    }

    // =========================================================================
    // 4. Reconcile repairs legacy drifted counters from Orders
    // =========================================================================

    [Fact]
    public async Task Reconcile_RepairsDriftedTimesUsed_FromNonCancelledOrdersWithNormalizedCode()
    {
        await using var env = await TestEnv.CreateAsync();
        await using var scope = env.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var driftCoupon = new Coupon
        {
            Code = "DRIFT10",
            DiscountPercent = 10,
            MaxUsage = 100,
            TimesUsed = 99,
            IsActive = true
        };
        var legacyCoupon = new Coupon
        {
            Code = "legacy10",
            DiscountPercent = 10,
            MaxUsage = 100,
            TimesUsed = 7,
            IsActive = true
        };
        var zeroCoupon = new Coupon
        {
            Code = "ZERO10",
            DiscountPercent = 10,
            MaxUsage = 100,
            TimesUsed = 13,
            IsActive = true
        };
        db.Coupons.AddRange(driftCoupon, legacyCoupon, zeroCoupon);
        db.Orders.AddRange(
            NewOrder(OrderStatus.Confirmed, "DRIFT10"),
            NewOrder(OrderStatus.Pending, "  drift10  "),
            NewOrder(OrderStatus.Delivered, "DRIFT10"),
            NewOrder(OrderStatus.Cancelled, "DRIFT10"),
            NewOrder(OrderStatus.Shipped, "LEGACY10"));
        await db.SaveChangesAsync();

        await CouponUsageReconciler.ReconcileAsync(db);

        db.ChangeTracker.Clear();
        var coupons = await db.Coupons.AsNoTracking().ToListAsync();
        Assert.Equal(3, coupons.Single(c => c.Id == driftCoupon.Id).TimesUsed);
        Assert.Equal(1, coupons.Single(c => c.Id == legacyCoupon.Id).TimesUsed);
        Assert.Equal(0, coupons.Single(c => c.Id == zeroCoupon.Id).TimesUsed);

        // Reconcile is idempotent: a second pass keeps the same authoritative counts.
        await CouponUsageReconciler.ReconcileAsync(db);
        db.ChangeTracker.Clear();
        var afterSecond = await db.Coupons.AsNoTracking().ToListAsync();
        Assert.Equal(3, afterSecond.Single(c => c.Id == driftCoupon.Id).TimesUsed);
        Assert.Equal(1, afterSecond.Single(c => c.Id == legacyCoupon.Id).TimesUsed);
        Assert.Equal(0, afterSecond.Single(c => c.Id == zeroCoupon.Id).TimesUsed);
    }

    [Fact]
    public async Task AdminCouponsReconcile_RepairsDrift_AndWritesAuditLog()
    {
        await using var env = await TestEnv.CreateAsync();
        await using var scope = env.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var coupon = new Coupon
        {
            Code = "ADMINDRIFT",
            DiscountPercent = 10,
            MaxUsage = 10,
            TimesUsed = 9,
            IsActive = true
        };
        db.Coupons.Add(coupon);
        db.Orders.AddRange(
            NewOrder(OrderStatus.Pending, "ADMINDRIFT"),
            NewOrder(OrderStatus.Confirmed, "  admindrift "),
            NewOrder(OrderStatus.Cancelled, "ADMINDRIFT"));
        await db.SaveChangesAsync();

        var http = CreateHttp(new AppUser
        {
            Id = "admin-db018",
            UserName = "admin@db018.test",
            Email = "admin@db018.test",
            FullName = "Admin DB018"
        }, "Admin");
        var controller = new TaiNgheVN.Web.Areas.Admin.Controllers.CouponsController(
            db,
            new AuditLogger(db, new HttpContextAccessor { HttpContext = http }))
        {
            ControllerContext = new ControllerContext { HttpContext = http },
            TempData = new TempDataDictionary(http, new DummyTempDataProvider())
        };

        var result = await controller.Reconcile();

        Assert.IsType<RedirectToActionResult>(result);
        db.ChangeTracker.Clear();
        Assert.Equal(2, (await db.Coupons.AsNoTracking().SingleAsync(c => c.Id == coupon.Id)).TimesUsed);
        var audit = await db.AuditLogs.AsNoTracking().SingleAsync(a => a.EntityName == "Coupon");
        Assert.Contains("\"TimesUsed\":2", audit.NewValuesJson);
        Assert.Contains("\"TimesUsed\":9", audit.OldValuesJson);
    }
}

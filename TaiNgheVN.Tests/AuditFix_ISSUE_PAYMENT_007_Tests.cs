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
using Microsoft.Extensions.Hosting;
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
/// Regression tests for ISSUE-PAYMENT-007:
/// Online Pending orders (MoMo/BankTransfer) must carry a configurable payment deadline
/// (Order.PaymentExpiresAtUtc) set at creation, and an idempotent cleanup service/hosted worker
/// must atomically cancel only overdue unpaid online Pending orders, restore stock, release
/// coupon usage, retire pending MoMo PaymentTransactions, append the expiry OrderLog/audit,
/// and never touch COD, future-deadline, Confirmed, Paid or Refunded orders.
/// Every harness builds SQLite through the real EF migration pipeline (MigrateAsync).
/// </summary>
public class AuditFix_ISSUE_PAYMENT_007_Tests
{
    private static readonly DateTime FixedNow =
        new(2026, 12, 18, 9, 0, 0, DateTimeKind.Utc);

    // ---------------------------------------------------------------------
    // Test infrastructure
    // ---------------------------------------------------------------------

    private sealed class FixedTimeProvider : TimeProvider
    {
        private DateTime _utcNow;

        public FixedTimeProvider(DateTime utcNow) => _utcNow = DateTime.SpecifyKind(utcNow, DateTimeKind.Utc);

        public void SetUtcNow(DateTime utcNow) => _utcNow = DateTime.SpecifyKind(utcNow, DateTimeKind.Utc);

        public override DateTimeOffset GetUtcNow()
            => new(DateTime.SpecifyKind(_utcNow, DateTimeKind.Utc), TimeSpan.Zero);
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

    private sealed class FakeMoMoPaymentService : IMoMoPaymentService
    {
        public Task<MoMoCreatePaymentResult> CreatePaymentAsync(Order order, string redirectUrl, string ipnUrl, CancellationToken cancellationToken = default)
            => Task.FromResult(MoMoCreatePaymentResult.Success(
                $"https://pay.momo.test/{order.Id}",
                $"TNV_{order.Id}_700001",
                $"REQ-{order.Id}"));

        public Task<MoMoQueryPaymentResult> QueryPaymentAsync(string momoOrderId, CancellationToken cancellationToken = default)
            => Task.FromResult(MoMoQueryPaymentResult.Failure("No pending gateway result in payment-expiry tests."));

        public bool VerifyCallbackSignature(MoMoCallbackPayload payload) => true;

        public bool TryParseOrderId(string? momoOrderId, out int orderId)
        {
            orderId = 0;
            if (string.IsNullOrWhiteSpace(momoOrderId) || !momoOrderId.StartsWith("TNV_", StringComparison.Ordinal))
                return false;
            var parts = momoOrderId.Split('_');
            return parts.Length >= 3 && int.TryParse(parts[1], out orderId) && orderId > 0;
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

    private sealed class SqliteEnv : IDisposable
    {
        private readonly ServiceProvider _root;

        private SqliteEnv(string dbPath, ServiceProvider root)
        {
            DbPath = dbPath;
            _root = root;
        }

        public string DbPath { get; }
        public IServiceProvider RootServices => _root;

        public static async Task<SqliteEnv> CreateAsync()
        {
            var dbPath = Path.Combine(Path.GetTempPath(), $"tainghevn-pay007-{Guid.NewGuid():N}.db");
            var root = BuildRoot(dbPath);
            using (var scope = root.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                // DB-011 guard: always build SQLite through real EF migrations.
                await db.Database.MigrateAsync();
            }
            return new SqliteEnv(dbPath, root);
        }

        public IServiceScope CreateScope() => _root.CreateScope();

        public void Dispose()
        {
            _root.Dispose();
            SqliteConnection.ClearAllPools();
            foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" })
            {
                try
                {
                    var file = DbPath + suffix;
                    if (File.Exists(file)) File.Delete(file);
                }
                catch
                {
                    // Best-effort temp cleanup; never mask test results.
                }
            }
        }
    }

    private static string ConnectionString(string dbPath)
        => new SqliteConnectionStringBuilder { DataSource = dbPath, DefaultTimeout = 30 }.ToString();

    private static ServiceProvider BuildRoot(string dbPath)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<AppDbContext>(o => o.UseSqlite(ConnectionString(dbPath)));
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
        services.AddSingleton<IHubContext<AdminHub>, NoopHubContext<AdminHub>>();
        services.AddScoped<StockService>();
        services.AddScoped<AuditLogger>();
        services.AddScoped<PendingOrderExpiryService>();
        return services.BuildServiceProvider();
    }

    private static DefaultHttpContext CreateHttp(AppUser user)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, user.Id),
            new(ClaimTypes.Name, user.UserName ?? user.Email ?? "user"),
            new(ClaimTypes.Email, user.Email ?? ""),
            new(ClaimTypes.Role, "Customer")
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

    private static async Task<AppUser> CreateUserAsync(IServiceProvider sp, string email)
    {
        var userManager = sp.GetRequiredService<UserManager<AppUser>>();
        var user = new AppUser
        {
            UserName = email,
            Email = email,
            FullName = "Payment Expiry User",
            EmailConfirmed = true
        };
        var result = await userManager.CreateAsync(user, "Test@123");
        Assert.True(result.Succeeded, string.Join("; ", result.Errors.Select(e => e.Description)));
        return user;
    }

    private static void AddProductToCart(FakeCartService cart, Product product, int quantity = 1)
        => cart.Items.Add(new CartItem
        {
            ProductId = product.Id,
            ProductName = product.Name,
            UnitPrice = product.Price,
            Quantity = quantity,
            VariantId = 0
        });

    private static void AttachCouponSession(DefaultHttpContext http, Coupon coupon)
    {
        http.Session.SetString("CouponCode", coupon.Code);
        http.Session.SetInt32("CouponDiscount", coupon.DiscountPercent);
        http.Session.SetString("CouponMaxDiscount", coupon.MaxDiscountAmount.ToString());
    }

    private static CheckoutViewModel NewCheckoutVm(PaymentMethod method) => new()
    {
        ShippingName = "Payment Expiry User",
        ShippingProvince = "Thành phố Hồ Chí Minh",
        ShippingDistrict = "Quận Tân Phú",
        ShippingAddress = "123 Expiry Street",
        ShippingPhone = "0901234567",
        PaymentMethod = method,
        SaveAddress = false
    };

    private static CheckoutController BuildCheckoutController(
        IServiceProvider sp,
        AppDbContext db,
        ICartService cart,
        AppUser user,
        DefaultHttpContext http,
        IMoMoPaymentService momo,
        PaymentOptions? paymentOptions = null,
        TimeProvider? timeProvider = null)
    {
        http.RequestServices = sp;
        var controller = new CheckoutController(
            new ProductRepository(db),
            new OrderRepository(db),
            cart,
            db,
            sp.GetRequiredService<UserManager<AppUser>>(),
            new NullEmailSender(),
            new NoopHubContext<AdminHub>(),
            new MockPaymentService(),
            momo,
            Options.Create(new MoMoOptions
            {
                PartnerCode = "MOMOTEST",
                AccessKey = "test-access-key",
                SecretKey = "test-secret-key",
                Endpoint = "https://test-payment.momo.vn/v2/gateway/api/create"
            }),
            new StockService(db),
            new ConfigurationBuilder().Build(),
            NullLogger<CheckoutController>.Instance,
            new FakeWebHostEnvironment("Development"),
            Options.Create(new VietQrOptions()),
            paymentOptions is null ? null : Options.Create(paymentOptions),
            timeProvider);
        controller.ControllerContext = new ControllerContext { HttpContext = http };
        controller.TempData = new TempDataDictionary(http, new DummyTempDataProvider());
        controller.Url = new TestUrlHelper(new ActionContext { HttpContext = http, RouteData = new RouteData() });
        return controller;
    }

    private static async Task<Order> SeedPendingOnlineOrderAsync(
        AppDbContext db,
        AppUser? user,
        Product product,
        PaymentMethod method,
        DateTime? paymentExpiresAtUtc,
        OrderStatus status = OrderStatus.Pending,
        PaymentStatus paymentStatus = PaymentStatus.Pending,
        string? couponCode = null,
        long total = 200_000)
    {
        var order = new Order
        {
            UserId = user?.Id,
            Status = status,
            PaymentMethod = method,
            PaymentStatus = paymentStatus,
            PaymentExpiresAtUtc = paymentExpiresAtUtc,
            CouponCode = couponCode,
            Total = total,
            DiscountedTotal = total,
            ShippingName = "Payment Expiry User",
            ShippingAddress = "123 Expiry Street",
            ShippingPhone = "0901234567",
            OrderDate = FixedNow.AddHours(-1),
            OrderItems = new List<OrderItem>
            {
                new() { ProductId = product.Id, Quantity = 1, UnitPrice = total }
            }
        };
        db.Orders.Add(order);
        await db.SaveChangesAsync();
        return order;
    }

    private static PaymentTransaction AddPendingMoMoTransaction(AppDbContext db, Order order, string suffix)
    {
        var tx = new PaymentTransaction
        {
            OrderId = order.Id,
            Provider = "MoMo",
            ProviderOrderId = $"TNV_{order.Id}_{suffix}",
            RequestId = $"REQ-{order.Id}-{suffix}",
            Amount = order.DiscountedTotal,
            Status = PaymentTransactionStatus.Pending,
            PayUrl = $"https://pay.momo.test/{order.Id}/{suffix}",
            CreatedAt = FixedNow.AddMinutes(-5)
        };
        db.PaymentTransactions.Add(tx);
        return tx;
    }

    private static PendingOrderExpiryService NewExpiryService(
        AppDbContext db,
        DateTime nowUtc,
        TimeProvider? timeProvider = null)
        => new(
            db,
            new StockService(db),
            timeProvider ?? new FixedTimeProvider(nowUtc),
            NullLogger<PendingOrderExpiryService>.Instance);

    // ---------------------------------------------------------------------
    // 1. Online order creation sets the configured deadline; deadline expiry
    //    cancels, restores stock/coupon, retires Tx, logs + audit; repeat is no-op.
    // ---------------------------------------------------------------------

    [Fact]
    public async Task OnlinePendingOrder_SetsExpiry_AndExpiryCleanupRestoresEverythingIdempotently()
    {
        using var env = await SqliteEnv.CreateAsync();
        var now = FixedNow;
        AppUser user;
        Product product;
        Coupon coupon;
        Order placed;

        using (var scope = env.CreateScope())
        {
            var sp = scope.ServiceProvider;
            var db = sp.GetRequiredService<AppDbContext>();
            user = await CreateUserAsync(sp, "pay007-online@test.vn");
            product = new Product { Name = "Pay007 Online Headphone", Price = 300_000, Stock = 5 };
            coupon = new Coupon
            {
                Code = "EXP15",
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
            var controller = BuildCheckoutController(
                sp, db, cart, user, http, new FakeMoMoPaymentService(),
                new PaymentOptions { PendingExpiryMinutes = 15 },
                new FixedTimeProvider(now));

            var result = await controller.PlaceOrder(NewCheckoutVm(PaymentMethod.MoMo), idempotencyKey: "pay007-idem-1");
            Assert.IsType<RedirectToActionResult>(result);

            db.ChangeTracker.Clear();
            placed = await db.Orders.AsNoTracking().Include(o => o.OrderItems).SingleAsync();

            Assert.Equal(OrderStatus.Pending, placed.Status);
            Assert.Equal(PaymentStatus.Pending, placed.PaymentStatus);
            Assert.Equal(now, placed.OrderDate);
            Assert.Equal(now.AddMinutes(15), placed.PaymentExpiresAtUtc);
            Assert.Equal("pay007-idem-1", placed.IdempotencyKey);
            Assert.Equal("EXP15", placed.CouponCode);
            Assert.Equal(300_000, placed.Total);
            Assert.Equal(30_000, placed.CouponDiscountAmount);
            Assert.Equal("Payment Expiry User", placed.ShippingName);
            Assert.Equal("123 Expiry Street", placed.ShippingAddress);
            Assert.Equal("0901234567", placed.ShippingPhone);
            Assert.Equal(PaymentMethod.MoMo, placed.PaymentMethod);
            var item = Assert.Single(placed.OrderItems);
            Assert.Equal(1, item.Quantity);
            Assert.Equal(300_000, item.UnitPrice);
            Assert.Equal(4, (await db.Products.AsNoTracking().SingleAsync(p => p.Id == product.Id)).Stock);
            Assert.Equal(1, (await db.Coupons.AsNoTracking().SingleAsync(c => c.Id == coupon.Id)).TimesUsed);
            var tx = await db.PaymentTransactions.AsNoTracking().SingleAsync(t => t.OrderId == placed.Id);
            Assert.Equal(PaymentTransactionStatus.Pending, tx.Status);
        }

        // Before deadline (now + 14m): nothing happens.
        using (var scope = env.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var service = NewExpiryService(db, now.AddMinutes(14));
            Assert.Equal(0, await service.ExpireOverdueOrdersAsync());
            db.ChangeTracker.Clear();
            Assert.Equal(OrderStatus.Pending, (await db.Orders.AsNoTracking().SingleAsync(o => o.Id == placed.Id)).Status);
            Assert.Equal(4, (await db.Products.AsNoTracking().SingleAsync(p => p.Id == product.Id)).Stock);
            Assert.Equal(1, (await db.Coupons.AsNoTracking().SingleAsync(c => c.Id == coupon.Id)).TimesUsed);
            var beforeDeadlineLogs = await db.OrderLogs.AsNoTracking().Where(l => l.OrderId == placed.Id).ToListAsync();
            var initialBeforeDeadline = Assert.Single(beforeDeadlineLogs);
            Assert.Null(initialBeforeDeadline.OldStatus);
            Assert.Equal(OrderStatus.Pending, initialBeforeDeadline.NewStatus);
            Assert.Equal("Đơn hàng được tạo.", initialBeforeDeadline.Note);
            Assert.Equal(placed.OrderDate, initialBeforeDeadline.Timestamp);
            Assert.DoesNotContain(beforeDeadlineLogs, l => l.NewStatus == OrderStatus.Cancelled);
        }

        // Exactly at the deadline: cleanup atomically cancels + restores everything.
        using (var scope = env.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var service = NewExpiryService(db, now.AddMinutes(15));
            Assert.Equal(1, await service.ExpireOverdueOrdersAsync());

            db.ChangeTracker.Clear();
            var reloaded = await db.Orders.AsNoTracking().SingleAsync(o => o.Id == placed.Id);
            Assert.Equal(OrderStatus.Cancelled, reloaded.Status);
            Assert.Equal(PaymentStatus.Failed, reloaded.PaymentStatus);
            Assert.Equal(0L, reloaded.RefundedAmount);
            Assert.Equal(now.AddMinutes(15), reloaded.PaymentExpiresAtUtc);

            Assert.Equal(5, (await db.Products.AsNoTracking().SingleAsync(p => p.Id == product.Id)).Stock);
            Assert.Equal(0, (await db.Coupons.AsNoTracking().SingleAsync(c => c.Id == coupon.Id)).TimesUsed);

            var stockLog = await db.StockLogs.AsNoTracking()
                .SingleAsync(l => l.ReferenceId == $"Order#{placed.Id}" && l.Type == StockChangeType.CancelReturn);
            Assert.Equal(StockChangeType.CancelReturn, stockLog.Type);
            Assert.Equal(1, stockLog.ChangeQty);
            Assert.Equal(4, stockLog.OldStock);
            Assert.Equal(5, stockLog.NewStock);

            var logsAfterExpiry = await db.OrderLogs.AsNoTracking()
                .Where(l => l.OrderId == placed.Id)
                .OrderBy(l => l.Id)
                .ToListAsync();
            Assert.Equal(2, logsAfterExpiry.Count);
            var initialLog = Assert.Single(logsAfterExpiry, l => l.OldStatus is null && l.NewStatus == OrderStatus.Pending);
            Assert.Equal("Đơn hàng được tạo.", initialLog.Note);
            Assert.Equal(placed.OrderDate, initialLog.Timestamp);
            var orderLog = Assert.Single(logsAfterExpiry, l => l.NewStatus == OrderStatus.Cancelled);
            Assert.Equal(OrderStatus.Pending, orderLog.OldStatus);
            Assert.Equal(OrderStatus.Cancelled, orderLog.NewStatus);
            Assert.Contains("Hết hạn thanh toán", orderLog.PerformedBy);
            Assert.Contains("Hết hạn thanh toán", orderLog.Note ?? "");
            Assert.Equal(now.AddMinutes(15), orderLog.Timestamp);

            var audit = await db.AuditLogs.AsNoTracking().SingleAsync(a => a.EntityName == "Order" && a.EntityId == placed.Id.ToString());
            Assert.Equal("StatusChange", audit.Action);
            Assert.Contains("Pending", audit.OldValuesJson ?? "");
            Assert.Contains("Cancelled", audit.NewValuesJson ?? "");

            var tx = await db.PaymentTransactions.AsNoTracking().SingleAsync(t => t.OrderId == placed.Id);
            Assert.Equal(PaymentTransactionStatus.Failed, tx.Status);
            Assert.Equal(now.AddMinutes(15), tx.CompletedAt);
            Assert.Contains("hết hạn", tx.Note ?? "", StringComparison.OrdinalIgnoreCase);

            var userRow = await db.Users.AsNoTracking().SingleAsync(u => u.Id == user.Id);
            Assert.Equal(0, userRow.MembershipPoints);
            Assert.Equal(0, userRow.PointsDebt);
        }

        // Repeat cleanup is a strict no-op (no double restock/coupon/log/audit).
        using (var scope = env.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var service = NewExpiryService(db, now.AddHours(5));
            Assert.Equal(0, await service.ExpireOverdueOrdersAsync());
            db.ChangeTracker.Clear();
            Assert.Equal(5, (await db.Products.AsNoTracking().SingleAsync(p => p.Id == product.Id)).Stock);
            Assert.Equal(0, (await db.Coupons.AsNoTracking().SingleAsync(c => c.Id == coupon.Id)).TimesUsed);
            var logsAfterRepeat = await db.OrderLogs.AsNoTracking().Where(l => l.OrderId == placed.Id).ToListAsync();
            Assert.Equal(2, logsAfterRepeat.Count);
            Assert.Single(logsAfterRepeat, l => l.OldStatus is null && l.NewStatus == OrderStatus.Pending);
            Assert.Single(logsAfterRepeat, l => l.OldStatus == OrderStatus.Pending && l.NewStatus == OrderStatus.Cancelled);
            Assert.Single(await db.StockLogs.AsNoTracking()
                .Where(l => l.ReferenceId == $"Order#{placed.Id}" && l.Type == StockChangeType.CancelReturn)
                .ToListAsync());
            Assert.Single(await db.AuditLogs.AsNoTracking().Where(a => a.EntityName == "Order" && a.EntityId == placed.Id.ToString()).ToListAsync());
        }
    }

    // ---------------------------------------------------------------------
    // 2. COD never gets a deadline and is never expired by cleanup.
    // ---------------------------------------------------------------------

    [Fact]
    public async Task CodPendingOrder_HasNoExpiry_AndIsNeverCancelledByCleanup()
    {
        using var env = await SqliteEnv.CreateAsync();
        var now = FixedNow;

        using var scope = env.CreateScope();
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<AppDbContext>();
        var user = await CreateUserAsync(sp, "pay007-cod@test.vn");
        var product = new Product { Name = "Pay007 COD Headphone", Price = 250_000, Stock = 5 };
        var coupon = new Coupon
        {
            Code = "COD10",
            DiscountPercent = 10,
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
        var controller = BuildCheckoutController(
            sp, db, cart, user, http, new FakeMoMoPaymentService(),
            new PaymentOptions { PendingExpiryMinutes = 15 },
            new FixedTimeProvider(now));
        var result = await controller.PlaceOrder(NewCheckoutVm(PaymentMethod.COD));
        Assert.IsType<RedirectToActionResult>(result);

        db.ChangeTracker.Clear();
        var order = await db.Orders.AsNoTracking().SingleAsync();
        Assert.Equal(OrderStatus.Pending, order.Status);
        Assert.Equal(PaymentStatus.Unpaid, order.PaymentStatus);
        Assert.Null(order.PaymentExpiresAtUtc);
        Assert.Equal(4, (await db.Products.AsNoTracking().SingleAsync(p => p.Id == product.Id)).Stock);
        Assert.Equal(1, (await db.Coupons.AsNoTracking().SingleAsync(c => c.Id == coupon.Id)).TimesUsed);

        var service = NewExpiryService(db, now.AddDays(30));
        Assert.Equal(0, await service.ExpireOverdueOrdersAsync(now.AddDays(30)));

        db.ChangeTracker.Clear();
        var stillPending = await db.Orders.AsNoTracking().SingleAsync(o => o.Id == order.Id);
        Assert.Equal(OrderStatus.Pending, stillPending.Status);
        Assert.Equal(PaymentStatus.Unpaid, stillPending.PaymentStatus);
        Assert.Equal(4, (await db.Products.AsNoTracking().SingleAsync(p => p.Id == product.Id)).Stock);
        Assert.Equal(1, (await db.Coupons.AsNoTracking().SingleAsync(c => c.Id == coupon.Id)).TimesUsed);
        var logs = await db.OrderLogs.AsNoTracking().Where(l => l.OrderId == order.Id).ToListAsync();
        var initialLog = Assert.Single(logs);
        Assert.Null(initialLog.OldStatus);
        Assert.Equal(OrderStatus.Pending, initialLog.NewStatus);
        Assert.Equal("Đơn hàng được tạo.", initialLog.Note);
        Assert.Equal(order.OrderDate, initialLog.Timestamp);
        Assert.DoesNotContain(logs, l => l.NewStatus == OrderStatus.Cancelled);
        Assert.Empty(await db.PaymentTransactions.AsNoTracking().ToListAsync());
    }

    // ---------------------------------------------------------------------
    // 3. Conditional guard never overrides Confirmed/Paid/Refunded or future/COD.
    // ---------------------------------------------------------------------

    [Fact]
    public async Task Cleanup_OnlyExpiresOverdueUnpaidOnlinePending_AndSkipsProtectedStates()
    {
        using var env = await SqliteEnv.CreateAsync();
        var now = FixedNow;
        int expirableId;
        int confirmedId;
        int pendingPaidId;
        int refundedId;
        int futureId;
        int codId;
        var products = new Dictionary<string, int>();

        using (var scope = env.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var user = await CreateUserAsync(scope.ServiceProvider, "pay007-guard@test.vn");

            async Task<(Product Product, Order Order)> Seed(string key, PaymentMethod method, OrderStatus status,
                PaymentStatus paymentStatus, DateTime? deadline, int stock)
            {
                var p = new Product { Name = $"Pay007 Guard {key}", Price = 100_000, Stock = stock };
                db.Products.Add(p);
                await db.SaveChangesAsync();
                var o = await SeedPendingOnlineOrderAsync(db, user, p, method, deadline, status, paymentStatus);
                products[key] = p.Id;
                return (p, o);
            }

            var expirable = await Seed("expirable", PaymentMethod.MoMo, OrderStatus.Pending, PaymentStatus.Pending, now.AddMinutes(-1), 9);
            expirableId = expirable.Order.Id;
            AddPendingMoMoTransaction(db, expirable.Order, "101");

            var confirmed = await Seed("confirmed", PaymentMethod.MoMo, OrderStatus.Confirmed, PaymentStatus.Paid, now.AddMinutes(-10), 5);
            confirmedId = confirmed.Order.Id;
            var pendingPaid = await Seed("pendingpaid", PaymentMethod.BankTransfer, OrderStatus.Pending, PaymentStatus.Paid, now.AddMinutes(-10), 6);
            pendingPaidId = pendingPaid.Order.Id;
            var refunded = await Seed("refunded", PaymentMethod.BankTransfer, OrderStatus.Pending, PaymentStatus.Refunded, now.AddMinutes(-10), 7);
            refundedId = refunded.Order.Id;
            var future = await Seed("future", PaymentMethod.MoMo, OrderStatus.Pending, PaymentStatus.Pending, now.AddMinutes(5), 8);
            futureId = future.Order.Id;
            var cod = await Seed("cod", PaymentMethod.COD, OrderStatus.Pending, PaymentStatus.Unpaid, null, 4);
            codId = cod.Order.Id;
            await db.SaveChangesAsync();
        }

        using (var scope = env.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var service = NewExpiryService(db, now);
            Assert.Equal(1, await service.ExpireOverdueOrdersAsync(now));

            db.ChangeTracker.Clear();
            // Only the overdue unpaid online Pending order transitions.
            Assert.Equal(OrderStatus.Cancelled, (await db.Orders.AsNoTracking().SingleAsync(o => o.Id == expirableId)).Status);
            Assert.Equal(10, (await db.Products.AsNoTracking().SingleAsync(p => p.Id == products["expirable"])).Stock);
            Assert.Equal(PaymentTransactionStatus.Failed, (await db.PaymentTransactions.AsNoTracking().SingleAsync(t => t.ProviderOrderId == $"TNV_{expirableId}_101")).Status);

            var confirmed = await db.Orders.AsNoTracking().SingleAsync(o => o.Id == confirmedId);
            Assert.Equal(OrderStatus.Confirmed, confirmed.Status);
            Assert.Equal(PaymentStatus.Paid, confirmed.PaymentStatus);
            Assert.Equal(5, (await db.Products.AsNoTracking().SingleAsync(p => p.Id == products["confirmed"])).Stock);

            var pendingPaid = await db.Orders.AsNoTracking().SingleAsync(o => o.Id == pendingPaidId);
            Assert.Equal(OrderStatus.Pending, pendingPaid.Status);
            Assert.Equal(PaymentStatus.Paid, pendingPaid.PaymentStatus);
            Assert.Equal(6, (await db.Products.AsNoTracking().SingleAsync(p => p.Id == products["pendingpaid"])).Stock);

            var refunded = await db.Orders.AsNoTracking().SingleAsync(o => o.Id == refundedId);
            Assert.Equal(OrderStatus.Pending, refunded.Status);
            Assert.Equal(PaymentStatus.Refunded, refunded.PaymentStatus);
            Assert.Equal(7, (await db.Products.AsNoTracking().SingleAsync(p => p.Id == products["refunded"])).Stock);

            var future = await db.Orders.AsNoTracking().SingleAsync(o => o.Id == futureId);
            Assert.Equal(OrderStatus.Pending, future.Status);
            Assert.Equal(PaymentStatus.Pending, future.PaymentStatus);
            Assert.Equal(8, (await db.Products.AsNoTracking().SingleAsync(p => p.Id == products["future"])).Stock);

            var cod = await db.Orders.AsNoTracking().SingleAsync(o => o.Id == codId);
            Assert.Equal(OrderStatus.Pending, cod.Status);
            Assert.Equal(PaymentStatus.Unpaid, cod.PaymentStatus);
            Assert.Equal(4, (await db.Products.AsNoTracking().SingleAsync(p => p.Id == products["cod"])).Stock);

            Assert.Equal(1, await db.OrderLogs.AsNoTracking().CountAsync(l => l.OrderId == expirableId));
            Assert.Equal(0, await db.OrderLogs.AsNoTracking().CountAsync(l => l.OrderId != expirableId));
        }
    }

    // ---------------------------------------------------------------------
    // 3b. PendingConfirmation (customer reported bank transfer) is never auto-expired;
    //     admin reconciliation owns that state.
    // ---------------------------------------------------------------------

    [Fact]
    public async Task Cleanup_DoesNotExpirePendingConfirmation_BankTransferAwaitingReconciliation()
    {
        using var env = await SqliteEnv.CreateAsync();
        var now = FixedNow;
        int orderId;
        int productId;
        int couponId;
        int txId;

        using (var scope = env.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var user = await CreateUserAsync(scope.ServiceProvider, "pay007-pending-confirm@test.vn");
            var product = new Product { Name = "Pay007 PendingConfirmation Headphone", Price = 200_000, Stock = 4 };
            var coupon = new Coupon
            {
                Code = "CONF10",
                DiscountPercent = 10,
                MaxUsage = 5,
                TimesUsed = 1,
                IsActive = true
            };
            db.Products.Add(product);
            db.Coupons.Add(coupon);
            await db.SaveChangesAsync();
            productId = product.Id;
            couponId = coupon.Id;

            var order = await SeedPendingOnlineOrderAsync(
                db, user, product, PaymentMethod.BankTransfer, now.AddMinutes(-5),
                OrderStatus.Pending, PaymentStatus.PendingConfirmation, couponCode: "CONF10");
            orderId = order.Id;
            var tx = AddPendingMoMoTransaction(db, order, "301");
            await db.SaveChangesAsync();
            txId = tx.Id;
        }

        using (var scope = env.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var service = NewExpiryService(db, now);
            Assert.Equal(0, await service.ExpireOverdueOrdersAsync(now));
            Assert.Equal(0, await service.ExpireOverdueOrdersAsync(now.AddDays(1)));

            db.ChangeTracker.Clear();
            var order = await db.Orders.AsNoTracking().SingleAsync(o => o.Id == orderId);
            Assert.Equal(OrderStatus.Pending, order.Status);
            Assert.Equal(PaymentStatus.PendingConfirmation, order.PaymentStatus);
            Assert.Equal(now.AddMinutes(-5), order.PaymentExpiresAtUtc);
            Assert.Equal(4, (await db.Products.AsNoTracking().SingleAsync(p => p.Id == productId)).Stock);
            Assert.Equal(1, (await db.Coupons.AsNoTracking().SingleAsync(c => c.Id == couponId)).TimesUsed);

            var tx = await db.PaymentTransactions.AsNoTracking().SingleAsync(t => t.Id == txId);
            Assert.Equal(PaymentTransactionStatus.Pending, tx.Status);
            Assert.Null(tx.CompletedAt);
            Assert.Null(tx.Note);
            Assert.Empty(await db.OrderLogs.AsNoTracking().Where(l => l.OrderId == orderId).ToListAsync());
            Assert.Empty(await db.AuditLogs.AsNoTracking().Where(a => a.EntityName == "Order" && a.EntityId == orderId.ToString()).ToListAsync());
        }
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(1)]
    public async Task ConfirmBankTransferNotice_NearOrPastDeadline_IsNotCancelledByCleanup(int deadlineOffsetMinutes)
    {
        using var env = await SqliteEnv.CreateAsync();
        var now = FixedNow;
        AppUser user;
        Product product;
        Coupon coupon;
        Order order;
        PaymentTransaction tx;

        using (var seedScope = env.CreateScope())
        {
            var sp = seedScope.ServiceProvider;
            var db = sp.GetRequiredService<AppDbContext>();
            user = await CreateUserAsync(sp, $"pay007-confirm-{deadlineOffsetMinutes}@test.vn");
            product = new Product { Name = $"Pay007 Confirm {deadlineOffsetMinutes} Headphone", Price = 200_000, Stock = 4 };
            coupon = new Coupon
            {
                Code = $"CONF{deadlineOffsetMinutes}",
                DiscountPercent = 10,
                MaxUsage = 5,
                TimesUsed = 1,
                IsActive = true
            };
            db.Products.Add(product);
            db.Coupons.Add(coupon);
            await db.SaveChangesAsync();

            order = await SeedPendingOnlineOrderAsync(
                db, user, product, PaymentMethod.BankTransfer, now.AddMinutes(deadlineOffsetMinutes),
                OrderStatus.Pending, PaymentStatus.Pending, couponCode: coupon.Code);
            tx = AddPendingMoMoTransaction(db, order, $"40{deadlineOffsetMinutes}");
            await db.SaveChangesAsync();
        }

        using (var confirmScope = env.CreateScope())
        {
            var sp = confirmScope.ServiceProvider;
            var db = sp.GetRequiredService<AppDbContext>();
            var http = CreateHttp(user);
            var controller = BuildCheckoutController(
                sp, db, new FakeCartService(), user, http, new FakeMoMoPaymentService(),
                new PaymentOptions { PendingExpiryMinutes = 20 }, new FixedTimeProvider(now));

            var result = await controller.ConfirmBankTransferNotice(order.Id);
            var redirect = Assert.IsType<RedirectToActionResult>(result);
            Assert.Equal("Success", redirect.ActionName);
            Assert.NotNull(controller.TempData["Success"]);

            db.ChangeTracker.Clear();
            var notified = await db.Orders.AsNoTracking().SingleAsync(o => o.Id == order.Id);
            Assert.Equal(OrderStatus.Pending, notified.Status);
            Assert.Equal(PaymentStatus.PendingConfirmation, notified.PaymentStatus);
            Assert.Equal(now.AddMinutes(deadlineOffsetMinutes), notified.PaymentExpiresAtUtc);
        }

        // Even after the deadline has passed (cleanup at now+5m), cleanup must not cancel
        // a PendingConfirmation order awaiting admin bank reconciliation.
        using (var verifyScope = env.CreateScope())
        {
            var db = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var cleanupAt = now.AddMinutes(5);
            var service = NewExpiryService(db, cleanupAt);
            Assert.Equal(0, await service.ExpireOverdueOrdersAsync(cleanupAt));

            db.ChangeTracker.Clear();
            var stillPending = await db.Orders.AsNoTracking().SingleAsync(o => o.Id == order.Id);
            Assert.Equal(OrderStatus.Pending, stillPending.Status);
            Assert.Equal(PaymentStatus.PendingConfirmation, stillPending.PaymentStatus);
            Assert.Equal(now.AddMinutes(deadlineOffsetMinutes), stillPending.PaymentExpiresAtUtc);
            Assert.Equal(4, (await db.Products.AsNoTracking().SingleAsync(p => p.Id == product.Id)).Stock);
            Assert.Equal(1, (await db.Coupons.AsNoTracking().SingleAsync(c => c.Id == coupon.Id)).TimesUsed);

            var txRow = await db.PaymentTransactions.AsNoTracking().SingleAsync(t => t.Id == tx.Id);
            Assert.Equal(PaymentTransactionStatus.Pending, txRow.Status);

            var logs = await db.OrderLogs.AsNoTracking().Where(l => l.OrderId == order.Id).ToListAsync();
            var confirmLog = Assert.Single(logs);
            Assert.Equal("Customer VietQR", confirmLog.PerformedBy);
            Assert.Equal(OrderStatus.Pending, confirmLog.OldStatus);
            Assert.Equal(OrderStatus.Pending, confirmLog.NewStatus);
            Assert.DoesNotContain(logs, l => l.NewStatus == OrderStatus.Cancelled);
            Assert.Empty(await db.AuditLogs.AsNoTracking().Where(a => a.EntityName == "Order" && a.EntityId == order.Id.ToString()).ToListAsync());
        }
    }

    // ---------------------------------------------------------------------
    // 4. Bounded batch cleanup: processes at most batchSize per call, repeats until drained.
    // ---------------------------------------------------------------------

    [Fact]
    public async Task Cleanup_BoundedBatch_ProcessesOnlyBatchSize_ThenDrainsIdempotently()
    {
        using var env = await SqliteEnv.CreateAsync();
        var now = FixedNow;
        int productId;
        int couponId;
        int codOrderId = 0;
        int futureOrderId = 0;
        var expiredIds = new List<int>();
        var existingMoMoTx = new Dictionary<int, string>();
        int stockBefore;

        using (var scope = env.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var user = await CreateUserAsync(scope.ServiceProvider, "pay007-batch@test.vn");
            var product = new Product { Name = "Pay007 Batch Headphone", Price = 150_000, Stock = 20 };
            var coupon = new Coupon
            {
                Code = "BATCH10",
                DiscountPercent = 10,
                MaxUsage = 50,
                TimesUsed = 1,
                IsActive = true
            };
            db.Products.Add(product);
            db.Coupons.Add(coupon);
            await db.SaveChangesAsync();
            productId = product.Id;
            couponId = coupon.Id;

            // 3 expired MoMo + 1 expired BankTransfer + 1 future MoMo + 1 COD (null deadline).
            var plans = new (PaymentMethod Method, DateTime? Deadline, string? Coupon, bool AddTx)[]
            {
                (PaymentMethod.MoMo, now.AddMinutes(-3), "BATCH10", true),
                (PaymentMethod.MoMo, now.AddMinutes(-1), null, true),
                (PaymentMethod.MoMo, now.AddMinutes(-2), null, false),
                (PaymentMethod.BankTransfer, now.AddMinutes(-4), null, false),
                (PaymentMethod.MoMo, now.AddMinutes(30), null, false),
                (PaymentMethod.COD, null, null, false)
            };
            for (var i = 0; i < plans.Length; i++)
            {
                var plan = plans[i];
                var status = OrderStatus.Pending;
                var paymentStatus = plan.Method == PaymentMethod.COD ? PaymentStatus.Unpaid : PaymentStatus.Pending;
                var order = await SeedPendingOnlineOrderAsync(db, user, product, plan.Method, plan.Deadline, status, paymentStatus, plan.Coupon);
                if (i < 4) expiredIds.Add(order.Id);
                else if (plan.Method == PaymentMethod.COD) codOrderId = order.Id;
                else futureOrderId = order.Id;

                if (plan.AddTx)
                {
                    var tx = AddPendingMoMoTransaction(db, order, $"20{i}");
                    existingMoMoTx[order.Id] = tx.ProviderOrderId;
                }
            }
            // Simulate checkout reserving stock for the 4 expirable orders.
            product.Stock -= 4;
            await db.SaveChangesAsync();
            stockBefore = product.Stock;
            Assert.Equal(16, stockBefore);
        }

        using (var scope = env.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var service = NewExpiryService(db, now);

            Assert.Equal(2, await service.ExpireOverdueOrdersAsync(now, batchSize: 2));
            db.ChangeTracker.Clear();
            Assert.Equal(2, await db.Orders.AsNoTracking().CountAsync(o => o.Status == OrderStatus.Cancelled));
            Assert.Equal(2, await db.Orders.AsNoTracking().CountAsync(o => expiredIds.Contains(o.Id) && o.Status == OrderStatus.Pending));
            Assert.Equal(stockBefore + 2, (await db.Products.AsNoTracking().SingleAsync(p => p.Id == productId)).Stock);

            Assert.Equal(2, await service.ExpireOverdueOrdersAsync(now, batchSize: 2));
            Assert.Equal(0, await service.ExpireOverdueOrdersAsync(now, batchSize: 2));

            db.ChangeTracker.Clear();
            Assert.All(expiredIds, id =>
                Assert.Equal(OrderStatus.Cancelled, db.Orders.AsNoTracking().Single(o => o.Id == id).Status));
            Assert.Equal(OrderStatus.Pending, (await db.Orders.AsNoTracking().SingleAsync(o => o.Id == futureOrderId)).Status);
            Assert.Equal(OrderStatus.Pending, (await db.Orders.AsNoTracking().SingleAsync(o => o.Id == codOrderId)).Status);
            Assert.Equal(stockBefore + 4, (await db.Products.AsNoTracking().SingleAsync(p => p.Id == productId)).Stock);
            Assert.Equal(0, (await db.Coupons.AsNoTracking().SingleAsync(c => c.Id == couponId)).TimesUsed);

            // The pending MoMo transaction of an expired order is retired.
            foreach (var kv in existingMoMoTx)
            {
                var tx = await db.PaymentTransactions.AsNoTracking().SingleAsync(t => t.ProviderOrderId == kv.Value);
                Assert.Equal(PaymentTransactionStatus.Failed, tx.Status);
            }
        }
    }

    // ---------------------------------------------------------------------
    // 5. Confirm-vs-expiry race: conditional update yields exactly one winner.
    // ---------------------------------------------------------------------

    [Fact]
    public async Task ConfirmVsExpiryRace_ConditionalUpdate_ExactlyOneWinner()
    {
        using var env = await SqliteEnv.CreateAsync();
        var now = FixedNow;
        AppUser user;
        int orderId;
        int productId;
        int txId;
        string providerOrderId;
        long orderTotal;

        using (var scope = env.CreateScope())
        {
            var sp = scope.ServiceProvider;
            var db = sp.GetRequiredService<AppDbContext>();
            user = await CreateUserAsync(sp, "pay007-race@test.vn");
            var product = new Product { Name = "Pay007 Race Headphone", Price = 220_000, Stock = 10 };
            db.Products.Add(product);
            await db.SaveChangesAsync();
            productId = product.Id;

            var order = await SeedPendingOnlineOrderAsync(
                db, user, product, PaymentMethod.MoMo, now.AddMinutes(-1),
                OrderStatus.Pending, PaymentStatus.Pending, couponCode: null, total: 220_000);
            orderId = order.Id;
            orderTotal = order.DiscountedTotal;

            // Simulate checkout stock deduction (10 -> 9).
            product.Stock -= 1;
            var tx = AddPendingMoMoTransaction(db, order, "777");
            await db.SaveChangesAsync();
            txId = tx.Id;
            providerOrderId = tx.ProviderOrderId;
        }

        var payload = new MoMoCallbackPayload
        {
            PartnerCode = "MOMOTEST",
            OrderId = providerOrderId,
            RequestId = "REQ-RACE",
            Amount = orderTotal,
            TransId = 970001,
            ResultCode = 0,
            Message = "Successful."
        };

        var readyCount = 0;
        var bothReady = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void SignalReady()
        {
            if (Interlocked.Increment(ref readyCount) == 2)
                bothReady.TrySetResult(true);
        }

        var confirmTask = Task.Run(async () =>
        {
            using var scope = env.CreateScope();
            var sp = scope.ServiceProvider;
            var db = sp.GetRequiredService<AppDbContext>();
            var http = CreateHttp(user);
            var controller = BuildCheckoutController(sp, db, new FakeCartService(), user, http, new FakeMoMoPaymentService());
            SignalReady();
            await bothReady.Task;
            return (IActionResult)await controller.MoMoIpn(payload);
        });

        var expireTask = Task.Run(async () =>
        {
            using var scope = env.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var service = NewExpiryService(db, now);
            SignalReady();
            await bothReady.Task;
            return await service.ExpireOverdueOrdersAsync(now);
        });

        await Task.WhenAll(confirmTask, expireTask);
        var confirmResult = await confirmTask;
        var expireResult = await expireTask;
        Assert.IsType<NoContentResult>(confirmResult);
        Assert.InRange(expireResult, 0, 1);

        using var verifyScope = env.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        var reloaded = await verifyDb.Orders.AsNoTracking().SingleAsync(o => o.Id == orderId);
        var stock = (await verifyDb.Products.AsNoTracking().SingleAsync(p => p.Id == productId)).Stock;
        var logs = await verifyDb.OrderLogs.AsNoTracking().Where(l => l.OrderId == orderId).ToListAsync();
        var confirmLogs = logs.Count(l => l.OldStatus == OrderStatus.Pending && l.NewStatus == OrderStatus.Confirmed);
        var expiryLogs = logs.Count(l => l.OldStatus == OrderStatus.Pending && l.NewStatus == OrderStatus.Cancelled);
        var cancelReturnLogs = await verifyDb.StockLogs.AsNoTracking()
            .Where(l => l.ReferenceId == $"Order#{orderId}" && l.Type == StockChangeType.CancelReturn)
            .ToListAsync();
        var txRow = await verifyDb.PaymentTransactions.AsNoTracking().SingleAsync(t => t.Id == txId);

        // Exactly one state transition won the race; the conditional update prevents both.
        Assert.Equal(1, confirmLogs + expiryLogs);

        if (reloaded.Status == OrderStatus.Confirmed)
        {
            Assert.Equal(PaymentStatus.Paid, reloaded.PaymentStatus);
            Assert.Equal(1, confirmLogs);
            Assert.Equal(0, expiryLogs);
            Assert.Equal(9, stock);
            Assert.Empty(cancelReturnLogs);
            Assert.Equal(PaymentTransactionStatus.Paid, txRow.Status);
            Assert.Equal(0, expireResult);
        }
        else
        {
            Assert.Equal(OrderStatus.Cancelled, reloaded.Status);
            Assert.Equal(0, confirmLogs);
            Assert.Equal(1, expiryLogs);
            Assert.Equal(10, stock);
            Assert.Single(cancelReturnLogs);
            Assert.NotEqual(PaymentTransactionStatus.Pending, txRow.Status);
            Assert.Equal(1, expireResult);
        }
    }

    // ---------------------------------------------------------------------
    // 6. Hosted worker is a BackgroundService and exits promptly on cancellation
    //    (no busy loop), and PaymentOptions guards invalid TTL/interval values.
    // ---------------------------------------------------------------------

    [Fact]
    public async Task HostedService_HonorsCancellation_AndPaymentOptions_AreBounded()
    {
        Assert.True(typeof(BackgroundService).IsAssignableFrom(typeof(PendingOrderExpiryHostedService)));

        var defaults = new PaymentOptions();
        Assert.InRange(defaults.GetPendingExpiryTtl(), TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(30));
        Assert.True(defaults.GetCleanupInterval() >= TimeSpan.FromSeconds(5));

        var invalid = new PaymentOptions { PendingExpiryMinutes = 0, CleanupIntervalSeconds = -5, CleanupBatchSize = 0 };
        Assert.InRange(invalid.GetPendingExpiryTtl(), TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(30));
        Assert.True(invalid.GetCleanupInterval() >= TimeSpan.FromSeconds(5));
        Assert.True(invalid.GetCleanupBatchSize() >= 1);

        var services = new ServiceCollection();
        services.AddLogging();
        await using var provider = services.BuildServiceProvider();
        var hosted = new PendingOrderExpiryHostedService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new PaymentOptions { CleanupIntervalSeconds = 60 }),
            TimeProvider.System,
            NullLogger<PendingOrderExpiryHostedService>.Instance);

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await hosted.StartAsync(cts.Token);
        await hosted.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
    }

    // ---------------------------------------------------------------------
    // 7. Minimal UI expiry hint exists on Success/OrderDetails/Admin Details.
    // ---------------------------------------------------------------------

    [Fact]
    public void Views_ShowPaymentExpiryDeadline_ForPendingOnlineOrders()
    {
        var success = File.ReadAllText(ResolveRepoFile("TaiNgheVN.Web", "Views", "Checkout", "Success.cshtml"));
        var orderDetails = File.ReadAllText(ResolveRepoFile("TaiNgheVN.Web", "Views", "Account", "OrderDetails.cshtml"));
        var adminDetails = File.ReadAllText(ResolveRepoFile("TaiNgheVN.Web", "Areas", "Admin", "Views", "Orders", "Details.cshtml"));

        foreach (var view in new[] { success, orderDetails, adminDetails })
        {
            Assert.Contains("PaymentExpiresAtUtc", view);
            Assert.Contains("Hạn thanh toán", view);
        }

        // PendingConfirmation (customer reported bank transfer) must not promise auto-cancel.
        Assert.Contains("Model.PaymentStatus != PaymentStatus.PendingConfirmation", success);
        Assert.Contains("Model.PaymentStatus != TaiNgheVN.Core.Entities.PaymentStatus.PendingConfirmation", orderDetails);
        Assert.Contains("Model.PaymentStatus != TaiNgheVN.Core.Entities.PaymentStatus.PendingConfirmation", adminDetails);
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
}

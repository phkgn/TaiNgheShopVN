using System.Collections.Concurrent;
using System.Globalization;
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
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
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
using AdminOrdersController = TaiNgheVN.Web.Areas.Admin.Controllers.OrdersController;

namespace TaiNgheVN.Tests;

/// <summary>
/// Regression tests for ISSUE-PAYMENT-012: the customer's "I transferred via VietQR" notice
/// must be a durable, atomic state flag (Order.TransferNotifiedAtUtc) instead of a check-then-add
/// OrderLog string, must emit exactly one admin SignalR NewOrder notification with the standard
/// payload contract, must drive Success view state, and must block customer cancellation after
/// the notice without side effects while keeping admin cancellation functional.
/// Every SQLite harness uses the real EF migration pipeline (DB-011), never EnsureCreated.
/// </summary>
public class AuditFix_ISSUE_PAYMENT_012_Tests
{
    private const string BaselineMigration = "20261218163346_AddOrderShippingZoneSnapshot";

    private static readonly PropertyInfo? TransferNotifiedProperty =
        typeof(Order).GetProperty("TransferNotifiedAtUtc");

    // ---------------------------------------------------------------------
    // Test infrastructure
    // ---------------------------------------------------------------------

    private sealed class MutableTimeProvider : TimeProvider
    {
        private DateTime _utcNow;

        public MutableTimeProvider(DateTime utcNow) =>
            _utcNow = DateTime.SpecifyKind(utcNow, DateTimeKind.Utc);

        public void SetUtcNow(DateTime utcNow) =>
            _utcNow = DateTime.SpecifyKind(utcNow, DateTimeKind.Utc);

        public override DateTimeOffset GetUtcNow() =>
            new(DateTime.SpecifyKind(_utcNow, DateTimeKind.Utc), TimeSpan.Zero);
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
            => Task.FromResult(MoMoCreatePaymentResult.Failure("Not used in PAYMENT-012 tests."));

        public Task<MoMoQueryPaymentResult> QueryPaymentAsync(string momoOrderId, CancellationToken cancellationToken = default)
            => Task.FromResult(MoMoQueryPaymentResult.Failure("Not used in PAYMENT-012 tests."));

        public bool VerifyCallbackSignature(MoMoCallbackPayload payload) => false;

        public bool TryParseOrderId(string? momoOrderId, out int orderId)
        {
            orderId = 0;
            return false;
        }
    }

    private sealed record HubCall(string Group, string Method, object?[] Args);

    private sealed class RecordingHubContext : IHubContext<AdminHub>
    {
        public ConcurrentQueue<HubCall> Calls { get; } = new();
        public IHubClients Clients { get; }
        public IGroupManager Groups { get; } = new NoopGroupManager();

        public RecordingHubContext() => Clients = new RecordingHubClients(this);

        public void Clear() => Calls.Clear();

        public IReadOnlyList<HubCall> NewOrderCalls =>
            Calls.Where(c => c.Method == SignalRContract.NewOrder).ToList();

        private sealed class RecordingHubClients : IHubClients
        {
            private readonly RecordingHubContext _owner;
            public RecordingHubClients(RecordingHubContext owner) => _owner = owner;
            public IClientProxy All => new RecordingClientProxy(_owner, "(all)");
            public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => new RecordingClientProxy(_owner, "(all-except)");
            public IClientProxy Client(string connectionId) => new RecordingClientProxy(_owner, "(client)");
            public IClientProxy Clients(IReadOnlyList<string> connectionIds) => new RecordingClientProxy(_owner, "(clients)");
            public IClientProxy Group(string groupName) => new RecordingClientProxy(_owner, groupName);
            public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => new RecordingClientProxy(_owner, groupName);
            public IClientProxy Groups(IReadOnlyList<string> groupNames) => new RecordingClientProxy(_owner, string.Join(",", groupNames));
            public IClientProxy User(string userId) => new RecordingClientProxy(_owner, "(user)");
            public IClientProxy Users(IReadOnlyList<string> userIds) => new RecordingClientProxy(_owner, "(users)");
        }

        private sealed class RecordingClientProxy : IClientProxy
        {
            private readonly RecordingHubContext _owner;
            private readonly string _group;
            public RecordingClientProxy(RecordingHubContext owner, string group)
            {
                _owner = owner;
                _group = group;
            }

            public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default)
            {
                _owner.Calls.Enqueue(new HubCall(_group, method, args));
                return Task.CompletedTask;
            }
        }
    }

    private sealed class NoopGroupManager : IGroupManager
    {
        public Task AddToGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RemoveFromGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default) => Task.CompletedTask;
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
            var dbPath = Path.Combine(Path.GetTempPath(), $"tainghevn-pay012-{Guid.NewGuid():N}.db");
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
            return services.BuildServiceProvider();
        }

        public void Dispose()
        {
            _root.Dispose();
            SqliteConnection.ClearAllPools();
            foreach (var suffix in new[] { "", "-journal", "-wal", "-shm" })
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

    private static string ConnectionString(string dbPath) =>
        new SqliteConnectionStringBuilder { DataSource = dbPath, DefaultTimeout = 30 }.ToString();

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "TaiNgheVN.sln")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("Repo root (TaiNgheVN.sln) not found from " + AppContext.BaseDirectory);
    }

    private static string ReadRepoFile(params string[] relativePath)
        => File.ReadAllText(Path.Combine(new[] { RepoRoot() }.Concat(relativePath).ToArray()));

    private static DateTime NormalizeUtc(DateTime value) =>
        value.Kind == DateTimeKind.Utc ? value : DateTime.SpecifyKind(value, DateTimeKind.Utc);

    private static DateTime? GetTransferNotifiedViaReflection(Order order)
    {
        var prop = TransferNotifiedProperty;
        Assert.NotNull(prop);
        return (DateTime?)prop!.GetValue(order);
    }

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

    private static async Task<AppUser> CreateUserAsync(IServiceProvider sp, string email, string fullName = "Pay012 User")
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

    private static VietQrOptions ConfiguredVietQr() => new()
    {
        BankId = "MB",
        BankName = "MBBank",
        AccountNo = "0123456789",
        AccountName = "TAINGHEVN"
    };

    private static CheckoutController BuildCheckoutController(
        IServiceProvider sp,
        AppDbContext db,
        ICartService cart,
        DefaultHttpContext http,
        IHubContext<AdminHub> hub,
        TimeProvider timeProvider)
    {
        http.RequestServices = sp;
        var controller = new CheckoutController(
            new ProductRepository(db),
            new OrderRepository(db),
            cart,
            db,
            sp.GetRequiredService<UserManager<AppUser>>(),
            new NullEmailSender(),
            hub,
            new FakeMoMoPaymentService(),
            Options.Create(new MoMoOptions
            {
                PartnerCode = "MOMOTEST",
                AccessKey = "test-access-key",
                SecretKey = "test-secret-key"
            }),
            new StockService(db),
            NullLogger<CheckoutController>.Instance,
            new FakeWebHostEnvironment("Development"),
            Options.Create(ConfiguredVietQr()),
            Options.Create(new PaymentOptions()),
            timeProvider);
        controller.ControllerContext = new ControllerContext { HttpContext = http };
        controller.TempData = new TempDataDictionary(http, new DummyTempDataProvider());
        controller.Url = new TestUrlHelper(new ActionContext { HttpContext = http, RouteData = new RouteData() });
        return controller;
    }

    private static AccountController BuildAccountController(
        IServiceProvider sp,
        AppDbContext db,
        DefaultHttpContext http)
    {
        http.RequestServices = sp;
        var accessor = new HttpContextAccessor { HttpContext = http };
        var controller = new AccountController(
            sp.GetRequiredService<UserManager<AppUser>>(),
            sp.GetRequiredService<SignInManager<AppUser>>(),
            db,
            new DbCartService(accessor, db),
            new StockService(db),
            new NullEmailSender(),
            new ConfigurationBuilder().Build(),
            NullLogger<AccountController>.Instance);
        controller.ControllerContext = new ControllerContext { HttpContext = http };
        controller.TempData = new TempDataDictionary(http, new DummyTempDataProvider());
        controller.Url = new TestUrlHelper(new ActionContext { HttpContext = http, RouteData = new RouteData() });
        return controller;
    }

    private static AdminOrdersController BuildAdminOrdersController(
        AppDbContext db,
        DefaultHttpContext http)
    {
        var accessor = new HttpContextAccessor { HttpContext = http };
        var controller = new AdminOrdersController(
            db,
            new RecordingHubContext(),
            new StockService(db),
            new AuditLogger(db, accessor));
        controller.ControllerContext = new ControllerContext { HttpContext = http };
        controller.TempData = new TempDataDictionary(http, new DummyTempDataProvider());
        controller.Url = new TestUrlHelper(new ActionContext { HttpContext = http, RouteData = new RouteData() });
        return controller;
    }

    private static async Task<DateTime?> ReadTransferNotifiedRawAsync(string dbPath, int orderId)
    {
        await using var conn = new SqliteConnection(ConnectionString(dbPath));
        await conn.OpenAsync();
        return await ReadTransferNotifiedRawAsync(conn, orderId);
    }

    private static async Task<DateTime?> ReadTransferNotifiedRawAsync(SqliteConnection conn, long orderId)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT \"TransferNotifiedAtUtc\" FROM \"Orders\" WHERE \"Id\" = $id";
        cmd.Parameters.AddWithValue("$id", orderId);
        var value = await cmd.ExecuteScalarAsync();
        if (value is null || value is DBNull) return null;
        var text = Convert.ToString(value, CultureInfo.InvariantCulture)!;
        return DateTime.Parse(text, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
    }

    private static async Task<List<string>> GetOrderColumnsAsync(SqliteConnection conn)
    {
        var cols = new List<string>();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT name FROM pragma_table_info('Orders');";
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync()) cols.Add(reader.GetString(0));
        return cols;
    }

    private static async Task<long> InsertLegacyOrderAsync(
        SqliteConnection conn,
        string paymentMethod,
        string status,
        DateTime orderDate,
        string paymentStatus = "Unpaid")
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO "Orders"
                ("OrderDate","Total","DiscountedTotal","DiscountPercent","MembershipDiscountAmount",
                 "CouponDiscountPercent","CouponDiscountAmount","ShippingFee","PointsEarned",
                 "Status","IsReadByAdmin","ShippingName","ShippingAddress","ShippingPhone","PaymentMethod","PaymentStatus")
            VALUES
                ($d, 500000, 500000, 0, 0, 0, 0, 0, 0, $s, 0, 'Legacy Customer', '123 Legacy St', '0901234567', $m, $ps);
            SELECT last_insert_rowid();
            """;
        cmd.Parameters.AddWithValue("$d", orderDate);
        cmd.Parameters.AddWithValue("$s", status);
        cmd.Parameters.AddWithValue("$m", paymentMethod);
        cmd.Parameters.AddWithValue("$ps", paymentStatus);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync());
    }

    private static async Task InsertLegacyLogAsync(
        SqliteConnection conn,
        long orderId,
        DateTime timestamp,
        string performedBy,
        string? oldStatus,
        string newStatus,
        string? note)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO "OrderLogs" ("OrderId","Timestamp","PerformedBy","UserId","OldStatus","NewStatus","Note")
            VALUES ($oid, $ts, $by, NULL, $old, $new, $note);
            """;
        cmd.Parameters.AddWithValue("$oid", orderId);
        cmd.Parameters.AddWithValue("$ts", timestamp);
        cmd.Parameters.AddWithValue("$by", performedBy);
        cmd.Parameters.AddWithValue("$old", (object?)oldStatus ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$new", newStatus);
        cmd.Parameters.AddWithValue("$note", (object?)note ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync();
    }

    // ---------------------------------------------------------------------
    // 1. Concurrent + repeated notices: one timestamp, one log, one SignalR
    // ---------------------------------------------------------------------

    [Fact]
    public async Task ConfirmBankTransferNotice_ConcurrentAndRepeatedPosts_PersistSingleTimestampLogAndNotification()
    {
        using var env = await SqliteEnv.CreateAsync();
        var t1 = new DateTime(2026, 12, 19, 3, 0, 0, DateTimeKind.Utc);
        var t2 = t1.AddMinutes(7);
        var clock = new MutableTimeProvider(t1);
        var hub = new RecordingHubContext();

        AppUser user;
        Order order;
        using (var scope = env.CreateScope())
        {
            var sp = scope.ServiceProvider;
            var db = sp.GetRequiredService<AppDbContext>();
            user = await CreateUserAsync(sp, "pay012-race@test.vn", "Pay012 Race Buyer");

            var p1 = new Product { Name = "Pay012 Race Headphone A", Price = 100_000, Stock = 10 };
            var p2 = new Product { Name = "Pay012 Race Headphone B", Price = 50_000, Stock = 10 };
            db.Products.AddRange(p1, p2);
            await db.SaveChangesAsync();

            order = new Order
            {
                UserId = user.Id,
                Status = OrderStatus.Pending,
                PaymentMethod = PaymentMethod.BankTransfer,
                PaymentStatus = PaymentStatus.Pending,
                Total = 250_000,
                DiscountedTotal = 250_000,
                PointsEarned = 25,
                ShippingName = "Pay012 Race Buyer",
                ShippingAddress = "123 Race Street",
                ShippingPhone = "0901234567",
                OrderDate = t1,
                OrderItems = new List<OrderItem>
                {
                    new() { ProductId = p1.Id, Quantity = 2, UnitPrice = 100_000 },
                    new() { ProductId = p2.Id, Quantity = 1, UnitPrice = 50_000 }
                }
            };
            db.Orders.Add(order);
            await db.SaveChangesAsync();
        }

        Assert.NotNull(TransferNotifiedProperty);
        Assert.Null(await ReadTransferNotifiedRawAsync(env.DbPath, order.Id));

        var bothReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ready = 0;

        async Task<(IActionResult Result, string? Success)> PostAsync()
        {
            using var scope = env.CreateScope();
            var sp = scope.ServiceProvider;
            var db = sp.GetRequiredService<AppDbContext>();
            var http = CreateHttp(user);
            var controller = BuildCheckoutController(sp, db, new FakeCartService(), http, hub, clock);
            if (Interlocked.Increment(ref ready) == 2) bothReady.TrySetResult();
            await bothReady.Task;
            var result = await controller.ConfirmBankTransferNotice(order.Id);
            return (result, controller.TempData["Success"] as string);
        }

        var firstTask = Task.Run(PostAsync);
        var secondTask = Task.Run(PostAsync);
        var results = await Task.WhenAll(firstTask, secondTask);

        foreach (var result in results)
        {
            Assert.IsType<RedirectToActionResult>(result.Result);
            Assert.False(string.IsNullOrWhiteSpace(result.Success));
        }

        Assert.Equal(t1, await ReadTransferNotifiedRawAsync(env.DbPath, order.Id));

        using (var verifyScope = env.CreateScope())
        {
            var db = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var logs = await db.OrderLogs.AsNoTracking().Where(l => l.OrderId == order.Id).ToListAsync();
            var log = Assert.Single(logs);
            Assert.Equal("Customer VietQR", log.PerformedBy);
            Assert.Equal(t1, NormalizeUtc(log.Timestamp));

            var reloaded = await db.Orders.AsNoTracking().SingleAsync(o => o.Id == order.Id);
            Assert.Equal(OrderStatus.Pending, reloaded.Status);
            Assert.Equal(PaymentStatus.PendingConfirmation, reloaded.PaymentStatus);
            Assert.Equal(t1, NormalizeUtc(GetTransferNotifiedViaReflection(reloaded)!.Value));
        }

        var notifications = hub.NewOrderCalls;
        var notification = Assert.Single(notifications);
        Assert.Equal(SignalRContract.AdminGroup, notification.Group);

        // Sequential repeat at a later time must be idempotent and not mutate the timestamp.
        clock.SetUtcNow(t2);
        using (var repeatScope = env.CreateScope())
        {
            var sp = repeatScope.ServiceProvider;
            var db = sp.GetRequiredService<AppDbContext>();
            var http = CreateHttp(user);
            var controller = BuildCheckoutController(sp, db, new FakeCartService(), http, hub, clock);
            var repeat = await controller.ConfirmBankTransferNotice(order.Id);
            Assert.IsType<RedirectToActionResult>(repeat);
            Assert.False(string.IsNullOrWhiteSpace(controller.TempData["Success"] as string));
        }

        Assert.Equal(t1, await ReadTransferNotifiedRawAsync(env.DbPath, order.Id));
        Assert.Single(hub.NewOrderCalls);
        using (var finalScope = env.CreateScope())
        {
            var db = finalScope.ServiceProvider.GetRequiredService<AppDbContext>();
            Assert.Equal(1, await db.OrderLogs.AsNoTracking().CountAsync(l => l.OrderId == order.Id));
        }
    }

    // ---------------------------------------------------------------------
    // 2. SignalR NewOrder payload uses shared standard contract
    // ---------------------------------------------------------------------

    [Fact]
    public async Task ConfirmBankTransferNotice_SignalRNewOrderPayload_MatchesStandardContract()
    {
        using var env = await SqliteEnv.CreateAsync();
        var t1 = new DateTime(2026, 12, 19, 4, 0, 0, DateTimeKind.Utc);
        var hub = new RecordingHubContext();
        AppUser user;
        Order order;

        using (var scope = env.CreateScope())
        {
            var sp = scope.ServiceProvider;
            var db = sp.GetRequiredService<AppDbContext>();
            user = await CreateUserAsync(sp, "pay012-payload@test.vn", "Pay012 Payload Buyer");
            var p1 = new Product { Name = "Pay012 Payload Headphone A", Price = 100_000, Stock = 10 };
            var p2 = new Product { Name = "Pay012 Payload Headphone B", Price = 50_000, Stock = 10 };
            db.Products.AddRange(p1, p2);
            await db.SaveChangesAsync();

            order = new Order
            {
                UserId = user.Id,
                Status = OrderStatus.Pending,
                PaymentMethod = PaymentMethod.BankTransfer,
                PaymentStatus = PaymentStatus.Pending,
                Total = 250_000,
                DiscountedTotal = 250_000,
                PointsEarned = 25,
                ShippingName = "Pay012 Payload Buyer",
                ShippingAddress = "123 Payload Street",
                ShippingPhone = "0901234567",
                OrderDate = t1,
                OrderItems = new List<OrderItem>
                {
                    new() { ProductId = p1.Id, Quantity = 2, UnitPrice = 100_000 },
                    new() { ProductId = p2.Id, Quantity = 1, UnitPrice = 50_000 }
                }
            };
            db.Orders.Add(order);
            await db.SaveChangesAsync();
        }

        using (var scope = env.CreateScope())
        {
            var sp = scope.ServiceProvider;
            var db = sp.GetRequiredService<AppDbContext>();
            var http = CreateHttp(user);
            var controller = BuildCheckoutController(sp, db, new FakeCartService(), http, hub, new MutableTimeProvider(t1));
            var result = await controller.ConfirmBankTransferNotice(order.Id);
            Assert.IsType<RedirectToActionResult>(result);
        }

        var noticeCall = Assert.Single(hub.NewOrderCalls);
        Assert.Equal(SignalRContract.AdminGroup, noticeCall.Group);
        using var noticeDoc = JsonDocument.Parse(JsonSerializer.Serialize(noticeCall.Args[0]));
        var notice = noticeDoc.RootElement;
        Assert.Equal(order.Id, notice.GetProperty("orderId").GetInt32());
        Assert.Equal(250_000, notice.GetProperty("total").GetInt64());
        Assert.Equal(2, notice.GetProperty("itemCount").GetInt32());
        Assert.Equal("BankTransfer", notice.GetProperty("paymentMethod").GetString());
        Assert.False(string.IsNullOrWhiteSpace(notice.GetProperty("totalFormatted").GetString()));
        Assert.False(string.IsNullOrWhiteSpace(notice.GetProperty("time").GetString()));
        Assert.Contains("VietQR", notice.GetProperty("customerName").GetString());
        var noticePropertyNames = notice.EnumerateObject().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray();

        // Compare against the standard order-created admin notification for the same order.
        hub.Clear();
        using (var standardScope = env.CreateScope())
        {
            var sp = standardScope.ServiceProvider;
            var db = sp.GetRequiredService<AppDbContext>();
            var loadedOrder = await db.Orders.Include(o => o.OrderItems).SingleAsync(o => o.Id == order.Id);
            var http = CreateHttp(user);
            var controller = BuildCheckoutController(sp, db, new FakeCartService(), http, hub, new MutableTimeProvider(t1));
            var method = typeof(CheckoutController).GetMethod(
                "NotifyAdminNewOrderAsync", BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.NotNull(method);
            await (Task)method!.Invoke(controller, new object[] { loadedOrder })!;
        }

        var standardCall = Assert.Single(hub.NewOrderCalls);
        using var standardDoc = JsonDocument.Parse(JsonSerializer.Serialize(standardCall.Args[0]));
        var standard = standardDoc.RootElement;
        var standardPropertyNames = standard.EnumerateObject().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray();

        Assert.Equal(standardPropertyNames, noticePropertyNames);
        Assert.Equal(standard.GetProperty("itemCount").GetInt32(), notice.GetProperty("itemCount").GetInt32());
        Assert.Equal(standard.GetProperty("paymentMethod").GetString(), notice.GetProperty("paymentMethod").GetString());
        Assert.Equal(standard.GetProperty("total").GetInt64(), notice.GetProperty("total").GetInt64());
        Assert.Equal(2, standard.GetProperty("itemCount").GetInt32());
    }

    // ---------------------------------------------------------------------
    // 3. Success + customer cancel consume durable flag; admin cancel intact
    // ---------------------------------------------------------------------

    [Fact]
    public async Task SuccessAndCustomerCancel_UseDurableFlag_AndBlockCancelWithoutSideEffects()
    {
        using var env = await SqliteEnv.CreateAsync();
        var t1 = new DateTime(2026, 12, 19, 5, 0, 0, DateTimeKind.Utc);
        var clock = new MutableTimeProvider(t1);
        var hub = new RecordingHubContext();
        AppUser user;
        Order order;
        int productId;
        const string couponCode = "P012";

        using (var scope = env.CreateScope())
        {
            var sp = scope.ServiceProvider;
            var db = sp.GetRequiredService<AppDbContext>();
            user = await CreateUserAsync(sp, "pay012-cancel@test.vn", "Pay012 Cancel Buyer");
            var product = new Product { Name = "Pay012 Cancel Headphone", Price = 100_000, Stock = 3 };
            var coupon = new Coupon
            {
                Code = couponCode,
                DiscountPercent = 10,
                MaxUsage = 5,
                TimesUsed = 1,
                IsActive = true
            };
            db.Products.Add(product);
            db.Coupons.Add(coupon);
            await db.SaveChangesAsync();
            productId = product.Id;

            order = new Order
            {
                UserId = user.Id,
                Status = OrderStatus.Pending,
                PaymentMethod = PaymentMethod.BankTransfer,
                PaymentStatus = PaymentStatus.Pending,
                Total = 200_000,
                DiscountedTotal = 200_000,
                CouponCode = couponCode,
                PointsEarned = 20,
                ShippingName = "Pay012 Cancel Buyer",
                ShippingAddress = "123 Cancel Street",
                ShippingPhone = "0901234567",
                OrderDate = t1,
                OrderItems = new List<OrderItem>
                {
                    new() { ProductId = product.Id, Quantity = 2, UnitPrice = 100_000 }
                }
            };
            db.Orders.Add(order);
            await db.SaveChangesAsync();
        }

        Assert.NotNull(TransferNotifiedProperty);
        Assert.Null(await ReadTransferNotifiedRawAsync(env.DbPath, order.Id));

        using (var scope = env.CreateScope())
        {
            var sp = scope.ServiceProvider;
            var db = sp.GetRequiredService<AppDbContext>();
            var http = CreateHttp(user);
            var controller = BuildCheckoutController(sp, db, new FakeCartService(), http, hub, clock);
            var before = await controller.Success(order.Id);
            Assert.IsType<ViewResult>(before);
            Assert.False((bool)controller.ViewBag.BankTransferNotified);

            var confirm = await controller.ConfirmBankTransferNotice(order.Id);
            Assert.IsType<RedirectToActionResult>(confirm);
        }

        using (var scope = env.CreateScope())
        {
            var sp = scope.ServiceProvider;
            var db = sp.GetRequiredService<AppDbContext>();
            var http = CreateHttp(user);
            var controller = BuildCheckoutController(sp, db, new FakeCartService(), http, hub, clock);
            var after = await controller.Success(order.Id);
            Assert.IsType<ViewResult>(after);
            Assert.True((bool)controller.ViewBag.BankTransferNotified);
        }

        var successView = ReadRepoFile("TaiNgheVN.Web", "Views", "Checkout", "Success.cshtml");
        Assert.Contains("Model.TransferNotifiedAtUtc", successView);
        var checkoutSource = ReadRepoFile("TaiNgheVN.Web", "Controllers", "CheckoutController.cs");
        Assert.Contains("ViewBag.BankTransferNotified = order.TransferNotifiedAtUtc.HasValue;", checkoutSource);

        using (var cancelScope = env.CreateScope())
        {
            var sp = cancelScope.ServiceProvider;
            var db = sp.GetRequiredService<AppDbContext>();
            var http = CreateHttp(user);
            var account = BuildAccountController(sp, db, http);
            var cancelResult = await account.CancelOrder(order.Id);
            Assert.IsType<RedirectToActionResult>(cancelResult);
            Assert.False(string.IsNullOrWhiteSpace(account.TempData["Error"] as string),
                "Customer cancel must be blocked once the bank transfer notice is recorded.");
        }

        using (var verifyScope = env.CreateScope())
        {
            var db = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var reloaded = await db.Orders.AsNoTracking().SingleAsync(o => o.Id == order.Id);
            Assert.Equal(OrderStatus.Pending, reloaded.Status);
            Assert.Equal(PaymentStatus.PendingConfirmation, reloaded.PaymentStatus);
            Assert.Equal(t1, NormalizeUtc(GetTransferNotifiedViaReflection(reloaded)!.Value));
            Assert.Equal(3, (await db.Products.AsNoTracking().SingleAsync(p => p.Id == productId)).Stock);
            Assert.Equal(1, (await db.Coupons.AsNoTracking().SingleAsync(c => c.Code == couponCode)).TimesUsed);
            Assert.False(await db.StockLogs.AsNoTracking().AnyAsync(l => l.ReferenceId == $"Order#{order.Id}"));
            var logs = await db.OrderLogs.AsNoTracking().Where(l => l.OrderId == order.Id).ToListAsync();
            var log = Assert.Single(logs);
            Assert.Equal("Customer VietQR", log.PerformedBy);
            Assert.Equal(t1, NormalizeUtc(log.Timestamp));
        }
    }

    [Fact]
    public async Task AdminCancellation_RemainsFunctional_ForCodPendingAndPaidBankTransfer()
    {
        using var env = await SqliteEnv.CreateAsync();
        var t1 = new DateTime(2026, 12, 19, 6, 0, 0, DateTimeKind.Utc);
        AppUser admin;
        int codOrderId;
        int codProductId;
        int bankOrderId;
        int bankProductId;

        using (var scope = env.CreateScope())
        {
            var sp = scope.ServiceProvider;
            var db = sp.GetRequiredService<AppDbContext>();
            admin = await CreateUserAsync(sp, "admin-pay012@test.vn", "Admin Pay012");

            var codProduct = new Product { Name = "Pay012 COD Headphone", Price = 100_000, Stock = 3 };
            var bankProduct = new Product { Name = "Pay012 Bank Headphone", Price = 100_000, Stock = 2 };
            var codCoupon = new Coupon { Code = "CODP12", DiscountPercent = 10, MaxUsage = 5, TimesUsed = 1, IsActive = true };
            var bankCoupon = new Coupon { Code = "BNKP12", DiscountPercent = 10, MaxUsage = 5, TimesUsed = 1, IsActive = true };
            db.Products.AddRange(codProduct, bankProduct);
            db.Coupons.AddRange(codCoupon, bankCoupon);
            await db.SaveChangesAsync();
            codProductId = codProduct.Id;
            bankProductId = bankProduct.Id;

            var codOrder = new Order
            {
                UserId = admin.Id,
                Status = OrderStatus.Pending,
                PaymentMethod = PaymentMethod.COD,
                PaymentStatus = PaymentStatus.Unpaid,
                Total = 200_000,
                DiscountedTotal = 200_000,
                CouponCode = "CODP12",
                ShippingName = "COD Customer",
                ShippingAddress = "1 COD Street",
                ShippingPhone = "0901234567",
                OrderDate = t1,
                OrderItems = new List<OrderItem>
                {
                    new() { ProductId = codProduct.Id, Quantity = 2, UnitPrice = 100_000 }
                }
            };
            var bankOrder = new Order
            {
                UserId = admin.Id,
                Status = OrderStatus.Confirmed,
                PaymentMethod = PaymentMethod.BankTransfer,
                PaymentStatus = PaymentStatus.Paid,
                PaidAtUtc = t1.AddMinutes(5),
                PaidAmount = 100_000,
                ProviderTransactionId = "P012-BANK-TX-1",
                Total = 100_000,
                DiscountedTotal = 100_000,
                CouponCode = "BNKP12",
                ShippingName = "Bank Customer",
                ShippingAddress = "2 Bank Street",
                ShippingPhone = "0901234567",
                OrderDate = t1,
                OrderItems = new List<OrderItem>
                {
                    new() { ProductId = bankProduct.Id, Quantity = 1, UnitPrice = 100_000 }
                }
            };
            db.Orders.AddRange(codOrder, bankOrder);
            await db.SaveChangesAsync();
            codOrderId = codOrder.Id;
            bankOrderId = bankOrder.Id;
        }

        using (var scope = env.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var adminController = BuildAdminOrdersController(db, CreateHttp(admin, "Admin"));
            var result = await adminController.UpdateStatus(codOrderId, OrderStatus.Cancelled);
            Assert.IsType<RedirectToActionResult>(result);
            Assert.Null(adminController.TempData["Error"]);
            Assert.False(string.IsNullOrWhiteSpace(adminController.TempData["Success"] as string));
        }

        using (var scope = env.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var adminController = BuildAdminOrdersController(db, CreateHttp(admin, "Admin"));
            var result = await adminController.UpdateStatus(bankOrderId, OrderStatus.Cancelled);
            Assert.IsType<RedirectToActionResult>(result);
            Assert.Null(adminController.TempData["Error"]);
            Assert.False(string.IsNullOrWhiteSpace(adminController.TempData["Success"] as string));
        }

        using (var verifyScope = env.CreateScope())
        {
            var db = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var cod = await db.Orders.AsNoTracking().SingleAsync(o => o.Id == codOrderId);
            var bank = await db.Orders.AsNoTracking().SingleAsync(o => o.Id == bankOrderId);
            Assert.Equal(OrderStatus.Cancelled, cod.Status);
            Assert.Equal(OrderStatus.Cancelled, bank.Status);
            Assert.Equal(5, (await db.Products.AsNoTracking().SingleAsync(p => p.Id == codProductId)).Stock);
            Assert.Equal(3, (await db.Products.AsNoTracking().SingleAsync(p => p.Id == bankProductId)).Stock);
            Assert.Equal(0, (await db.Coupons.AsNoTracking().SingleAsync(c => c.Code == "CODP12")).TimesUsed);
            Assert.Equal(0, (await db.Coupons.AsNoTracking().SingleAsync(c => c.Code == "BNKP12")).TimesUsed);
            Assert.True(await db.OrderLogs.AsNoTracking().AnyAsync(l => l.OrderId == codOrderId && l.NewStatus == OrderStatus.Cancelled));
            Assert.True(await db.OrderLogs.AsNoTracking().AnyAsync(l => l.OrderId == bankOrderId && l.NewStatus == OrderStatus.Cancelled));
        }
    }

    // ---------------------------------------------------------------------
    // 4. Migration: fresh migrate, upgrade/backfill from previous migration,
    //    repeatable up/down, model property mapped
    // ---------------------------------------------------------------------

    [Fact]
    public async Task Migration_AddsTransferNotifiedAtUtc_BackfillsLegacyLogs_AndIsReversible()
    {
        Assert.NotNull(TransferNotifiedProperty);

        var dbPath = Path.Combine(Path.GetTempPath(), $"tainghevn-pay012-mig-{Guid.NewGuid():N}.db");
        var freshPath = Path.Combine(Path.GetTempPath(), $"tainghevn-pay012-fresh-{Guid.NewGuid():N}.db");
        try
        {
            var baseDate = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
            long notifiedPendingId, notifiedConfirmedId, pendingConfirmationWithoutLogId, cleanPendingId, codPendingId;

            var options = new DbContextOptionsBuilder<AppDbContext>()
                .UseSqlite(ConnectionString(dbPath))
                .Options;

            await using (var db = new AppDbContext(options))
            {
                var migrator = db.GetService<IMigrator>();
                await migrator.MigrateAsync(BaselineMigration);

                await using (var conn = new SqliteConnection(ConnectionString(dbPath)))
                {
                    await conn.OpenAsync();
                    notifiedPendingId = await InsertLegacyOrderAsync(
                        conn, "BankTransfer", "Pending", baseDate.AddDays(1), "Pending");
                    await InsertLegacyLogAsync(conn, notifiedPendingId, baseDate.AddDays(1).AddMinutes(5),
                        "Customer VietQR", "Pending", "Pending", "Khách báo đã chuyển khoản VietQR (legacy)");

                    notifiedConfirmedId = await InsertLegacyOrderAsync(
                        conn, "BankTransfer", "Confirmed", baseDate.AddDays(2), "PendingConfirmation");
                    await InsertLegacyLogAsync(conn, notifiedConfirmedId, baseDate.AddDays(2).AddMinutes(7),
                        "Customer VietQR", "Pending", "Pending", "Khách báo đã chuyển khoản VietQR (legacy)");

                    pendingConfirmationWithoutLogId = await InsertLegacyOrderAsync(
                        conn, "BankTransfer", "Pending", baseDate.AddDays(3), "PendingConfirmation");

                    cleanPendingId = await InsertLegacyOrderAsync(
                        conn, "BankTransfer", "Pending", baseDate.AddDays(4), "Pending");

                    codPendingId = await InsertLegacyOrderAsync(
                        conn, "COD", "Pending", baseDate.AddDays(5), "Unpaid");
                    await InsertLegacyLogAsync(conn, codPendingId, baseDate.AddDays(5).AddMinutes(2),
                        "Admin", "Pending", "Pending", "Admin note only");
                }

                await migrator.MigrateAsync();

                await using (var conn = new SqliteConnection(ConnectionString(dbPath)))
                {
                    await conn.OpenAsync();
                    var cols = await GetOrderColumnsAsync(conn);
                    Assert.Contains("TransferNotifiedAtUtc", cols);

                    Assert.Equal(baseDate.AddDays(1).AddMinutes(5),
                        await ReadTransferNotifiedRawAsync(conn, notifiedPendingId));
                    Assert.Equal(baseDate.AddDays(2).AddMinutes(7),
                        await ReadTransferNotifiedRawAsync(conn, notifiedConfirmedId));

                    var fallback = await ReadTransferNotifiedRawAsync(conn, pendingConfirmationWithoutLogId);
                    Assert.NotNull(fallback);
                    Assert.Equal(baseDate.AddDays(3), fallback);

                    Assert.Null(await ReadTransferNotifiedRawAsync(conn, cleanPendingId));
                    Assert.Null(await ReadTransferNotifiedRawAsync(conn, codPendingId));
                }

                // Down migration removes only the new column and keeps existing order rows.
                await migrator.MigrateAsync(BaselineMigration);
                await using (var conn = new SqliteConnection(ConnectionString(dbPath)))
                {
                    await conn.OpenAsync();
                    var cols = await GetOrderColumnsAsync(conn);
                    Assert.DoesNotContain("TransferNotifiedAtUtc", cols);
                    await using var countCmd = conn.CreateCommand();
                    countCmd.CommandText = "SELECT COUNT(*) FROM \"Orders\";";
                    Assert.Equal(5L, Convert.ToInt64(await countCmd.ExecuteScalarAsync()));
                }

                // Re-applying Up restores the column and backfills again from persistent logs.
                await migrator.MigrateAsync();
                await using (var conn = new SqliteConnection(ConnectionString(dbPath)))
                {
                    await conn.OpenAsync();
                    Assert.Equal(baseDate.AddDays(1).AddMinutes(5),
                        await ReadTransferNotifiedRawAsync(conn, notifiedPendingId));
                    Assert.Null(await ReadTransferNotifiedRawAsync(conn, cleanPendingId));
                }
            }

            // Fresh database: MigrateAsync applies every migration including the new one,
            // and running MigrateAsync twice is stable.
            var freshOptions = new DbContextOptionsBuilder<AppDbContext>()
                .UseSqlite(ConnectionString(freshPath))
                .Options;
            await using (var freshDb = new AppDbContext(freshOptions))
            {
                var expectedMigrations = freshDb.GetService<IMigrationsAssembly>().Migrations.Keys
                    .OrderBy(x => x, StringComparer.Ordinal)
                    .ToList();
                Assert.Contains(expectedMigrations, m => m.EndsWith("_AddOrderTransferNotifiedAtUtc", StringComparison.Ordinal));

                await freshDb.Database.MigrateAsync();
                await freshDb.Database.MigrateAsync();
                var applied = (await freshDb.Database.GetAppliedMigrationsAsync())
                    .OrderBy(x => x, StringComparer.Ordinal)
                    .ToList();
                Assert.Equal(expectedMigrations, applied);
            }

            await using (var conn = new SqliteConnection(ConnectionString(freshPath)))
            {
                await conn.OpenAsync();
                var cols = await GetOrderColumnsAsync(conn);
                Assert.Contains("TransferNotifiedAtUtc", cols);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            foreach (var path in new[] { dbPath, freshPath })
            {
                foreach (var suffix in new[] { "", "-journal", "-wal", "-shm" })
                {
                    var file = path + suffix;
                    if (File.Exists(file)) File.Delete(file);
                }
            }
        }
    }
}

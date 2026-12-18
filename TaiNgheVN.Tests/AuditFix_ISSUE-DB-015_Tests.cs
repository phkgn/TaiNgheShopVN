using System.Data.Common;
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
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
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
/// Regression tests for ISSUE-DB-015: UserAddresses must enforce at most one default address
/// per user at the database level (filtered unique index), normalize legacy duplicate/zero
/// default data in the migration, and keep the invariant under transactional controller
/// operations (Create/Edit/SetDefault/Delete) including concurrent requests and failures.
/// Harnesses build SQLite through real EF migrations on file-backed connections.
/// </summary>
public class AuditFix_ISSUE_DB_015_Tests
{
    private const string PreFixMigration = "20261218092059_AddVariantForeignKeys";

    private static readonly string LocationsPath =
        Path.Combine(Path.GetTempPath(), "tainghevn-db015-missing-locations.json");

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
        public string Id => "db015-session";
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
        public string? Action(UrlActionContext actionContext) => $"/{actionContext.Action}";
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
                ProductId = productId, ProductName = productName, UnitPrice = unitPrice,
                Quantity = quantity, VariantId = variantId, VariantInfo = variantInfo, ImageUrl = imageUrl
            });
        public void RemoveItem(int productId, int variantId = 0)
            => Items.RemoveAll(i => i.ProductId == productId && i.VariantId == variantId);
        public void UpdateQuantity(int productId, int quantity, int variantId = 0) { }
        public void ClearCart() => Items.Clear();
        public int GetItemCount() => Items.Sum(i => i.Quantity);
        public long GetTotal() => Items.Sum(i => i.Subtotal);
    }

    private sealed class NullEmailSender : IEmailSender
    {
        public Task SendEmailAsync(string toEmail, string subject, string htmlBody) => Task.CompletedTask;
    }

    private sealed class NullPaymentGateway : IPaymentGateway
    {
        public Task<PaymentResult> ProcessPayment(Order order)
            => Task.FromResult(PaymentResult.Success($"MOCK-{order.Id}", "Mock approved."));
    }

    private sealed class FakeMoMoPaymentService : IMoMoPaymentService
    {
        public Task<MoMoCreatePaymentResult> CreatePaymentAsync(
            Order order, string redirectUrl, string ipnUrl, CancellationToken cancellationToken = default)
            => Task.FromResult(MoMoCreatePaymentResult.Failure("Not used in DB015 COD tests."));
        public Task<MoMoQueryPaymentResult> QueryPaymentAsync(string momoOrderId, CancellationToken cancellationToken = default)
            => Task.FromResult(MoMoQueryPaymentResult.Failure("Not used in DB015 COD tests."));
        public bool VerifyCallbackSignature(MoMoCallbackPayload payload) => false;
        public bool TryParseOrderId(string? momoOrderId, out int orderId)
        {
            orderId = 0;
            return false;
        }
    }

    private sealed class NoopClientProxy : IClientProxy
    {
        public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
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
        public Task AddToGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
        public Task RemoveFromGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }

    private sealed class NoopHubContext<THub> : IHubContext<THub> where THub : Hub
    {
        public IHubClients Clients { get; } = new NoopHubClients();
        public IGroupManager Groups { get; } = new NoopGroupManager();
    }

    private sealed class CheckoutEnv : IDisposable
    {
        public required ServiceProvider Root { get; init; }
        public required IServiceScope Scope { get; init; }
        public required IServiceProvider Services { get; init; }
        public required AppDbContext Db { get; init; }
        public required FakeCartService Cart { get; init; }
        public void Dispose()
        {
            Scope.Dispose();
            Root.Dispose();
        }
    }

    private static async Task<CheckoutEnv> CreateCheckoutEnvAsync(string dbPath)
    {
        var cart = new FakeCartService();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<AppDbContext>(o => o.UseSqlite(ConnectionString(dbPath)));
        services.AddIdentity<AppUser, IdentityRole>()
            .AddEntityFrameworkStores<AppDbContext>()
            .AddDefaultTokenProviders();
        services.AddHttpContextAccessor();
        services.AddSingleton<IWebHostEnvironment>(new FakeWebHostEnvironment("Production"));
        services.AddSingleton<ICartService>(cart);
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddScoped<IProductRepository, ProductRepository>();
        services.AddScoped<IOrderRepository, OrderRepository>();
        services.AddScoped<StockService>();
        services.AddScoped<IEmailSender, NullEmailSender>();
        services.AddScoped<IPaymentGateway, NullPaymentGateway>();
        services.AddSingleton<IHubContext<AdminHub>, NoopHubContext<AdminHub>>();

        var root = services.BuildServiceProvider();
        var scope = root.CreateScope();
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<AppDbContext>();
        await db.Database.MigrateAsync();
        return new CheckoutEnv
        {
            Root = root,
            Scope = scope,
            Services = sp,
            Db = db,
            Cart = cart
        };
    }

    private static DefaultHttpContext CreateCheckoutHttp(AppUser user)
    {
        var http = new DefaultHttpContext
        {
            User = BuildPrincipal(user),
            Session = new FakeSession()
        };
        http.RequestAborted = CancellationToken.None;
        http.Request.Scheme = "https";
        http.Request.Host = new HostString("localhost");
        return http;
    }

    private static CheckoutController CreateCheckoutController(CheckoutEnv env, AppUser user)
    {
        var http = CreateCheckoutHttp(user);
        env.Services.GetRequiredService<IHttpContextAccessor>().HttpContext = http;
        var controller = new CheckoutController(
            new ProductRepository(env.Db),
            new OrderRepository(env.Db),
            env.Cart,
            env.Db,
            env.Services.GetRequiredService<UserManager<AppUser>>(),
            new NullEmailSender(),
            new NoopHubContext<AdminHub>(),
            new NullPaymentGateway(),
            new FakeMoMoPaymentService(),
            Options.Create(new MoMoOptions()),
            new StockService(env.Db),
            new ConfigurationBuilder().Build(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<CheckoutController>.Instance,
            new FakeWebHostEnvironment("Production"),
            Options.Create(new VietQrOptions()));
        controller.ControllerContext = new ControllerContext { HttpContext = http };
        controller.TempData = new TempDataDictionary(http, new DummyTempDataProvider());
        controller.Url = new TestUrlHelper(new ActionContext
        {
            HttpContext = http,
            RouteData = new RouteData()
        });
        return controller;
    }

    private static async Task<Product> SeedCheckoutProductAsync(CheckoutEnv env, long price = 200_000)
    {
        var product = new Product { Name = "DB015 Checkout Headphone", Price = price, Stock = 5 };
        env.Db.Products.Add(product);
        await env.Db.SaveChangesAsync();
        env.Db.ChangeTracker.Clear();
        env.Cart.Items.Add(new CartItem
        {
            ProductId = product.Id,
            ProductName = product.Name,
            UnitPrice = product.Price,
            Quantity = 1,
            VariantId = 0
        });
        return product;
    }

    private static string NewDbPath()
        => Path.Combine(Path.GetTempPath(), $"tainghevn-db015-{Guid.NewGuid():N}.db");

    private static string ConnectionString(string dbPath)
        => $"Data Source={dbPath};Default Timeout=30";

    private static void DeleteDb(string dbPath)
    {
        SqliteConnection.ClearAllPools();
        foreach (var suffix in new[] { "", "-shm", "-wal" })
        {
            var file = dbPath + suffix;
            if (File.Exists(file)) File.Delete(file);
        }
    }

    private static DbContextOptions<AppDbContext> SqliteOptions(
        string dbPath, params IInterceptor[] interceptors)
    {
        var builder = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(ConnectionString(dbPath));
        if (interceptors.Length > 0) builder.AddInterceptors(interceptors);
        return builder.Options;
    }

    private static ServiceProvider BuildServices(string dbPath, params IInterceptor[] interceptors)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<AppDbContext>(options =>
        {
            options.UseSqlite(ConnectionString(dbPath));
            if (interceptors.Length > 0) options.AddInterceptors(interceptors);
        });
        services.AddIdentity<AppUser, IdentityRole>()
            .AddEntityFrameworkStores<AppDbContext>()
            .AddDefaultTokenProviders();
        services.AddHttpContextAccessor();
        return services.BuildServiceProvider();
    }

    private static AppUser NewUser(string email) => new()
    {
        Id = Guid.NewGuid().ToString("N"),
        UserName = email,
        NormalizedUserName = email.ToUpperInvariant(),
        Email = email,
        NormalizedEmail = email.ToUpperInvariant(),
        EmailConfirmed = true,
        FullName = "DB015 Test User",
        SecurityStamp = Guid.NewGuid().ToString("N"),
        ConcurrencyStamp = Guid.NewGuid().ToString("N")
    };

    private static ClaimsPrincipal BuildPrincipal(AppUser user)
        => new(new ClaimsIdentity(new[]
        {
            new Claim(ClaimTypes.NameIdentifier, user.Id),
            new Claim(ClaimTypes.Name, user.UserName ?? user.Email ?? "user"),
            new Claim(ClaimTypes.Email, user.Email ?? "")
        }, "TestAuth"));

    private static async Task MigrateLatestAsync(string dbPath)
    {
        await using var db = new AppDbContext(SqliteOptions(dbPath));
        await db.Database.MigrateAsync();
    }

    private static async Task<AppUser> SeedUserAsync(AppDbContext db, string email)
    {
        var user = NewUser(email);
        db.Users.Add(user);
        await db.SaveChangesAsync();
        return user;
    }

    private static async Task<UserAddress> SeedAddressAsync(
        AppDbContext db,
        string userId,
        bool isDefault,
        string detail)
    {
        var address = new UserAddress
        {
            UserId = userId,
            ReceiverName = "Seed Receiver",
            Phone = "0901234567",
            Province = "TP. HCM",
            District = "Quận 1",
            Ward = "Phường Bến Nghé",
            Detail = detail,
            IsDefault = isDefault,
            CreatedAt = DateTime.UtcNow
        };
        db.UserAddresses.Add(address);
        await db.SaveChangesAsync();
        return address;
    }

    private static AddressesController CreateAddressesController(
        IServiceProvider services,
        AppDbContext db,
        AppUser user)
    {
        var http = new DefaultHttpContext { User = BuildPrincipal(user) };
        return new AddressesController(
            db,
            services.GetRequiredService<UserManager<AppUser>>(),
            new VnLocationsService(LocationsPath))
        {
            ControllerContext = new ControllerContext { HttpContext = http },
            TempData = new TempDataDictionary(http, new DummyTempDataProvider())
        };
    }

    private static UserAddress EditModel(int id, bool isDefault, string detail) => new()
    {
        Id = id,
        ReceiverName = "Updated Receiver",
        Phone = "0912345678",
        Province = "TP. HCM",
        District = "Quận 1",
        Ward = "Phường Bến Nghé",
        Detail = detail,
        IsDefault = isDefault
    };

    private static async Task<List<UserAddress>> ReadAddressesAsync(string dbPath, string userId)
    {
        await using var db = new AppDbContext(SqliteOptions(dbPath));
        return await db.UserAddresses.AsNoTracking()
            .Where(a => a.UserId == userId)
            .OrderBy(a => a.Id)
            .ToListAsync();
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

    private static async Task<List<string>> GetIndexSqlAsync(AppDbContext db, string table)
    {
        var sql = new List<string>();
        await db.Database.OpenConnectionAsync();
        try
        {
            var names = new List<string>();
            await using (var cmd = db.Database.GetDbConnection().CreateCommand())
            {
                cmd.CommandText = $"PRAGMA index_list(\"{table}\");";
                await using var reader = await cmd.ExecuteReaderAsync();
                var nameOrd = reader.GetOrdinal("name");
                while (await reader.ReadAsync())
                    names.Add(reader.GetString(nameOrd));
            }

            foreach (var name in names)
            {
                await using var cmd = db.Database.GetDbConnection().CreateCommand();
                cmd.CommandText =
                    $"SELECT sql FROM sqlite_master WHERE type = 'index' AND tbl_name = '{table}' " +
                    $"AND name = '{name.Replace("'", "''")}';";
                var value = await cmd.ExecuteScalarAsync();
                if (value is string text && !string.IsNullOrWhiteSpace(text))
                    sql.Add(text);
            }
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
        return sql;
    }

    private static async Task<bool> HasDefaultFilteredUniqueIndexAsync(AppDbContext db, string table)
    {
        var sqls = await GetIndexSqlAsync(db, table);
        return sqls.Any(sql =>
            sql.Contains("UNIQUE", StringComparison.OrdinalIgnoreCase)
            && sql.Contains("IsDefault", StringComparison.OrdinalIgnoreCase)
            && sql.Contains("WHERE", StringComparison.OrdinalIgnoreCase)
            && sql.Contains("UserId", StringComparison.OrdinalIgnoreCase));
    }

    // -------------------------------------------------------------------------
    // Deterministic race amplifier: when the read runs WITHOUT a transaction
    // (pre-fix read-then-write code), both concurrent controllers are held right
    // after the reader returns so both observe "no addresses" before either
    // inserts. With the fixed serializable transaction, command.Transaction is
    // set and SQLite's write lock already serializes the second request.
    // -------------------------------------------------------------------------
    private sealed class AsyncTwoPartyBarrier
    {
        private readonly TaskCompletionSource _bothReached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _remaining;

        public AsyncTwoPartyBarrier(int parties) => _remaining = parties;

        public async Task SignalAndWaitAsync(CancellationToken ct)
        {
            if (Interlocked.Decrement(ref _remaining) == 0)
            {
                _bothReached.TrySetResult();
                return;
            }
            await _bothReached.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
        }
    }

    private sealed class UserAddressReadGateInterceptor : DbCommandInterceptor
    {
        private readonly AsyncTwoPartyBarrier _barrier;

        public UserAddressReadGateInterceptor(AsyncTwoPartyBarrier barrier) => _barrier = barrier;

        private bool ShouldWait(DbCommand command)
            => command.Transaction is null
               && command.CommandText.Contains("FROM \"UserAddresses\"", StringComparison.Ordinal);

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command,
            CommandExecutedEventData eventData,
            DbDataReader result,
            CancellationToken cancellationToken = default)
        {
            if (ShouldWait(command))
                await _barrier.SignalAndWaitAsync(cancellationToken);
            return result;
        }

        public override DbDataReader ReaderExecuted(
            DbCommand command,
            CommandExecutedEventData eventData,
            DbDataReader result)
        {
            if (ShouldWait(command))
                _barrier.SignalAndWaitAsync(CancellationToken.None).GetAwaiter().GetResult();
            return result;
        }

        public override async ValueTask<object?> ScalarExecutedAsync(
            DbCommand command,
            CommandExecutedEventData eventData,
            object? result,
            CancellationToken cancellationToken = default)
        {
            if (ShouldWait(command))
                await _barrier.SignalAndWaitAsync(cancellationToken);
            return result;
        }

        public override object? ScalarExecuted(
            DbCommand command,
            CommandExecutedEventData eventData,
            object? result)
        {
            if (ShouldWait(command))
                _barrier.SignalAndWaitAsync(CancellationToken.None).GetAwaiter().GetResult();
            return result;
        }
    }

    /// <summary>
    /// Fault injection: fails the UPDATE that would reassign the default address after a delete.
    /// A correct single-transaction Delete rolls the whole delete back; a split SaveChanges
    /// implementation leaves the address deleted with zero defaults committed.
    /// </summary>
    private sealed class FailDefaultUpdateInterceptor : DbCommandInterceptor
    {
        private static bool ShouldFail(DbCommand command)
            => command.CommandText.Contains("UPDATE \"UserAddresses\"", StringComparison.OrdinalIgnoreCase)
               && command.CommandText.Contains("\"IsDefault\"", StringComparison.OrdinalIgnoreCase);

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (ShouldFail(command))
                throw new InvalidOperationException("Simulated database failure while reassigning default address.");
            return ValueTask.FromResult(result);
        }

        public override InterceptionResult<int> NonQueryExecuting(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result)
        {
            if (ShouldFail(command))
                throw new InvalidOperationException("Simulated database failure while reassigning default address.");
            return result;
        }

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command,
            CommandExecutedEventData eventData,
            DbDataReader result,
            CancellationToken cancellationToken = default)
        {
            if (ShouldFail(command))
                throw new InvalidOperationException("Simulated database failure while reassigning default address.");
            return await Task.FromResult(result);
        }
    }

    // =========================================================================
    // 1. Database-level invariant: filtered unique index
    // =========================================================================

    [Fact]
    public async Task Schema_UserAddresses_HasFilteredUniqueIndexPerUserForDefault()
    {
        var dbPath = NewDbPath();
        try
        {
            await MigrateLatestAsync(dbPath);
            await using var db = new AppDbContext(SqliteOptions(dbPath));

            Assert.True(await HasDefaultFilteredUniqueIndexAsync(db, "UserAddresses"),
                "UserAddresses must have a filtered unique index on UserId WHERE IsDefault = 1 so the DB rejects a second default.");
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    [Fact]
    public async Task Database_RejectsSecondDefaultAddressForSameUser_AllowsNonDefaultsAndOtherUsers()
    {
        var dbPath = NewDbPath();
        try
        {
            await MigrateLatestAsync(dbPath);
            string user1Id, user2Id;
            await using (var seed = new AppDbContext(SqliteOptions(dbPath)))
            {
                var user1 = await SeedUserAsync(seed, "db015-unique-1@test.vn");
                var user2 = await SeedUserAsync(seed, "db015-unique-2@test.vn");
                user1Id = user1.Id;
                user2Id = user2.Id;
                await SeedAddressAsync(seed, user1Id, isDefault: true, "123 Default St");
            }

            await using (var db = new AppDbContext(SqliteOptions(dbPath)))
            {
                db.UserAddresses.Add(new UserAddress
                {
                    UserId = user1Id,
                    ReceiverName = "Duplicate Default",
                    Phone = "0901234567",
                    Detail = "456 Second Default St",
                    IsDefault = true
                });

                var ex = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
                var sqlite = Assert.IsType<SqliteException>(ex.InnerException);
                Assert.Equal(19, sqlite.SqliteErrorCode);
            }

            await using (var verify = new AppDbContext(SqliteOptions(dbPath)))
            {
                var user1Addresses = await verify.UserAddresses.AsNoTracking()
                    .Where(a => a.UserId == user1Id).ToListAsync();
                Assert.Single(user1Addresses);
                Assert.True(user1Addresses.Single().IsDefault);
            }

            await using (var db = new AppDbContext(SqliteOptions(dbPath)))
            {
                // Multiple non-default addresses per user remain allowed.
                db.UserAddresses.Add(new UserAddress
                {
                    UserId = user1Id, ReceiverName = "Second", Phone = "0901234567",
                    Detail = "Non-default 1", IsDefault = false
                });
                db.UserAddresses.Add(new UserAddress
                {
                    UserId = user1Id, ReceiverName = "Third", Phone = "0901234567",
                    Detail = "Non-default 2", IsDefault = false
                });
                // Another user may have its own default.
                db.UserAddresses.Add(new UserAddress
                {
                    UserId = user2Id, ReceiverName = "Other User", Phone = "0901234567",
                    Detail = "Other Default", IsDefault = true
                });
                await db.SaveChangesAsync();
            }

            await using (var db = new AppDbContext(SqliteOptions(dbPath)))
            {
                var nonDefault = await db.UserAddresses.AsNoTracking()
                    .FirstAsync(a => a.UserId == user1Id && !a.IsDefault);
                nonDefault.IsDefault = true;
                db.Update(nonDefault);
                var ex = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
                Assert.IsType<SqliteException>(ex.InnerException);
            }

            await using (var verify = new AppDbContext(SqliteOptions(dbPath)))
            {
                Assert.Equal(1, await verify.UserAddresses.CountAsync(a => a.UserId == user1Id && a.IsDefault));
                Assert.Equal(1, await verify.UserAddresses.CountAsync(a => a.UserId == user2Id && a.IsDefault));
            }
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    // =========================================================================
    // 2. Migration cleanup + up/down/fresh parity
    // =========================================================================

    [Fact]
    public async Task Migration_CleansDuplicateAndZeroDefaults_WithoutDeletingRows_AndCreatesIndex()
    {
        var dbPath = NewDbPath();
        try
        {
            int userA1, userA2, userA3;
            int userB1, userB2;
            int userC1, userC2;

            await using (var db = new AppDbContext(SqliteOptions(dbPath)))
            {
                await db.GetService<IMigrator>().MigrateAsync(PreFixMigration);

                var userA = await SeedUserAsync(db, "db015-mig-a@test.vn");
                var userB = await SeedUserAsync(db, "db015-mig-b@test.vn");
                var userC = await SeedUserAsync(db, "db015-mig-c@test.vn");
                await SeedUserAsync(db, "db015-mig-d@test.vn");

                userA1 = (await SeedAddressAsync(db, userA.Id, true, "A1")).Id;
                userA2 = (await SeedAddressAsync(db, userA.Id, true, "A2")).Id;
                userA3 = (await SeedAddressAsync(db, userA.Id, true, "A3")).Id;

                userB1 = (await SeedAddressAsync(db, userB.Id, false, "B1")).Id;
                userB2 = (await SeedAddressAsync(db, userB.Id, false, "B2")).Id;

                userC1 = (await SeedAddressAsync(db, userC.Id, true, "C1")).Id;
                userC2 = (await SeedAddressAsync(db, userC.Id, false, "C2")).Id;
            }

            await using (var db = new AppDbContext(SqliteOptions(dbPath)))
            {
                await db.Database.MigrateAsync();
                Assert.True(await HasDefaultFilteredUniqueIndexAsync(db, "UserAddresses"));
            }

            await using (var verify = new AppDbContext(SqliteOptions(dbPath)))
            {
                var all = await verify.UserAddresses.AsNoTracking().ToListAsync();
                Assert.Equal(7, all.Count);
                Assert.Equal(new[] { userA1, userA2, userA3 }.OrderBy(x => x), all
                    .Where(a => a.Id == userA1 || a.Id == userA2 || a.Id == userA3)
                    .Select(a => a.Id).OrderBy(x => x));
                Assert.True(all.Single(a => a.Id == userA1).IsDefault,
                    "Duplicate-default cleanup must keep the deterministic smallest Id.");
                Assert.False(all.Single(a => a.Id == userA2).IsDefault);
                Assert.False(all.Single(a => a.Id == userA3).IsDefault);

                Assert.True(all.Single(a => a.Id == userB1).IsDefault,
                    "A user with addresses but zero defaults must get the deterministic smallest Id as default.");
                Assert.False(all.Single(a => a.Id == userB2).IsDefault);

                Assert.True(all.Single(a => a.Id == userC1).IsDefault);
                Assert.False(all.Single(a => a.Id == userC2).IsDefault);

                foreach (var group in all.GroupBy(a => a.UserId))
                    Assert.Equal(1, group.Count(a => a.IsDefault));
            }
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    [Fact]
    public async Task Migrations_DownAndBackUp_CleansNewDuplicatesAndRestoresUniqueIndex()
    {
        var dbPath = NewDbPath();
        try
        {
            string userId;
            int originalId, duplicateId;

            await using (var db = new AppDbContext(SqliteOptions(dbPath)))
            {
                await db.Database.MigrateAsync();
                var user = await SeedUserAsync(db, "db015-roundtrip@test.vn");
                userId = user.Id;
                originalId = (await SeedAddressAsync(db, user.Id, true, "Original")).Id;
            }

            await using (var db = new AppDbContext(SqliteOptions(dbPath)))
            {
                var migrator = db.GetService<IMigrator>();
                await migrator.MigrateAsync(PreFixMigration);
                Assert.False(await HasDefaultFilteredUniqueIndexAsync(db, "UserAddresses"));

                var duplicate = await SeedAddressAsync(db, userId, true, "Down-level duplicate");
                duplicateId = duplicate.Id;
            }

            await using (var db = new AppDbContext(SqliteOptions(dbPath)))
            {
                await db.Database.MigrateAsync();
                Assert.True(await HasDefaultFilteredUniqueIndexAsync(db, "UserAddresses"));
            }

            await using (var verify = new AppDbContext(SqliteOptions(dbPath)))
            {
                var rows = await verify.UserAddresses.AsNoTracking()
                    .Where(a => a.UserId == userId).OrderBy(a => a.Id).ToListAsync();
                Assert.Equal(2, rows.Count);
                Assert.True(rows.Single(a => a.Id == originalId).IsDefault);
                Assert.False(rows.Single(a => a.Id == duplicateId).IsDefault);
            }
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    [Fact]
    public async Task FreshTempSqlite_MigrateAsync_MatchesSnapshot_IsStable_AndHasAddressIndex()
    {
        var dbPath = NewDbPath();
        try
        {
            var options = SqliteOptions(dbPath);
            await using var db = new AppDbContext(options);

            var expectedMigrations = db.GetService<IMigrationsAssembly>().Migrations.Keys
                .OrderBy(x => x, StringComparer.Ordinal).ToList();
            Assert.NotEmpty(expectedMigrations);

            var snapshotModel = db.GetService<IMigrationsAssembly>().ModelSnapshot?.Model;
            Assert.NotNull(snapshotModel);
            var runtimeModel = db.GetService<IDesignTimeModel>().Model;
            var initializedSnapshot = db.GetService<IModelRuntimeInitializer>().Initialize(snapshotModel!);
            var differences = db.GetService<IMigrationsModelDiffer>().GetDifferences(
                initializedSnapshot.GetRelationalModel(),
                runtimeModel.GetRelationalModel());
            Assert.Empty(differences);

            await db.Database.MigrateAsync();
            var applied = (await db.Database.GetAppliedMigrationsAsync())
                .OrderBy(x => x, StringComparer.Ordinal).ToList();
            Assert.Equal(expectedMigrations, applied);
            Assert.True(await HasDefaultFilteredUniqueIndexAsync(db, "UserAddresses"));

            await db.Database.MigrateAsync();
            var appliedAgain = (await db.Database.GetAppliedMigrationsAsync())
                .OrderBy(x => x, StringComparer.Ordinal).ToList();
            Assert.Equal(applied, appliedAgain);
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    // =========================================================================
    // 3. AddressesController Create / SetDefault / Delete / Edit invariants
    // =========================================================================

    [Fact]
    public async Task Create_FirstAddressBecomesDefault_AndLaterDefaultUnsetsPrevious()
    {
        var dbPath = NewDbPath();
        try
        {
            await MigrateLatestAsync(dbPath);
            AppUser user;
            await using (var seed = new AppDbContext(SqliteOptions(dbPath)))
                user = await SeedUserAsync(seed, "db015-create@test.vn");

            using (var services = BuildServices(dbPath))
            using (var scope = services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var controller = CreateAddressesController(scope.ServiceProvider, db, user);

                var firstResult = await controller.Create(new UserAddress
                {
                    ReceiverName = "First", Phone = "0901234567", Detail = "1 First St",
                    IsDefault = false
                });
                Assert.IsType<RedirectToActionResult>(firstResult);

                var secondResult = await controller.Create(new UserAddress
                {
                    ReceiverName = "Second", Phone = "0901234567", Detail = "2 Second St",
                    IsDefault = true
                });
                Assert.IsType<RedirectToActionResult>(secondResult);

                var thirdResult = await controller.Create(new UserAddress
                {
                    ReceiverName = "Third", Phone = "0901234567", Detail = "3 Third St",
                    IsDefault = false
                });
                Assert.IsType<RedirectToActionResult>(thirdResult);
            }

            var rows = await ReadAddressesAsync(dbPath, user.Id);
            Assert.Equal(3, rows.Count);
            Assert.False(rows.Single(a => a.Detail == "1 First St").IsDefault);
            Assert.True(rows.Single(a => a.Detail == "2 Second St").IsDefault);
            Assert.False(rows.Single(a => a.Detail == "3 Third St").IsDefault);
            Assert.Single(rows, a => a.IsDefault);
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    [Fact]
    public async Task Edit_UncheckingDefault_WithAnotherAddress_ReassignsDeterministically()
    {
        var dbPath = NewDbPath();
        try
        {
            await MigrateLatestAsync(dbPath);
            int addr1Id, addr2Id, addr3Id;
            AppUser user;
            await using (var seed = new AppDbContext(SqliteOptions(dbPath)))
            {
                user = await SeedUserAsync(seed, "db015-edit-unset@test.vn");
                addr1Id = (await SeedAddressAsync(seed, user.Id, true, "Default address")).Id;
                addr2Id = (await SeedAddressAsync(seed, user.Id, false, "Second address")).Id;
                addr3Id = (await SeedAddressAsync(seed, user.Id, false, "Third address")).Id;
            }

            using (var services = BuildServices(dbPath))
            using (var scope = services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var controller = CreateAddressesController(scope.ServiceProvider, db, user);

                var result = await controller.Edit(addr1Id, EditModel(addr1Id, isDefault: false, "Updated default address"));
                Assert.IsType<RedirectToActionResult>(result);
            }

            var rows = await ReadAddressesAsync(dbPath, user.Id);
            Assert.False(rows.Single(a => a.Id == addr1Id).IsDefault);
            Assert.Equal("Updated Receiver", rows.Single(a => a.Id == addr1Id).ReceiverName);
            Assert.Equal("Updated default address", rows.Single(a => a.Id == addr1Id).Detail);
            Assert.True(rows.Single(a => a.Id == addr2Id).IsDefault);
            Assert.False(rows.Single(a => a.Id == addr3Id).IsDefault);
            Assert.Single(rows, a => a.IsDefault);
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    [Fact]
    public async Task Edit_UncheckingDefault_OnSoleAddress_IsBlockedWithValidationError()
    {
        var dbPath = NewDbPath();
        try
        {
            await MigrateLatestAsync(dbPath);
            int addrId;
            AppUser user;
            await using (var seed = new AppDbContext(SqliteOptions(dbPath)))
            {
                user = await SeedUserAsync(seed, "db015-edit-sole@test.vn");
                addrId = (await SeedAddressAsync(seed, user.Id, true, "Only address")).Id;
            }

            using (var services = BuildServices(dbPath))
            using (var scope = services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var controller = CreateAddressesController(scope.ServiceProvider, db, user);

                var result = await controller.Edit(addrId, EditModel(addrId, isDefault: false, "Attempt unset"));

                var view = Assert.IsType<ViewResult>(result);
                Assert.False(controller.ModelState.IsValid);
                var errors = controller.ModelState.Values.SelectMany(v => v.Errors)
                    .Select(e => e.ErrorMessage).ToList();
                Assert.Contains(errors, m => m.Contains("mặc định", StringComparison.OrdinalIgnoreCase));
                var returned = Assert.IsType<UserAddress>(view.Model);
                Assert.Equal(addrId, returned.Id);
                Assert.True(returned.IsDefault,
                    "Blocked sole-address uncheck must re-check the default checkbox to reflect the persisted default.");

                // The view uses asp-validation-summary="ModelOnly", which omits property-level errors.
                // The IsDefault error must therefore be rendered by a property validation span.
                var keyedError = controller.ModelState
                    .FirstOrDefault(kvp => kvp.Key == nameof(UserAddress.IsDefault));
                Assert.False(string.IsNullOrEmpty(keyedError.Key),
                    "The sole-address default error must be keyed to IsDefault so the property span can render it.");
                Assert.Contains(keyedError.Value!.Errors,
                    e => e.ErrorMessage.Contains("mặc định", StringComparison.OrdinalIgnoreCase));

                var editView = File.ReadAllText(
                    ResolveRepoFile("TaiNgheVN.Web", "Views", "Addresses", "Edit.cshtml"));
                var validationSpan = System.Text.RegularExpressions.Regex.Match(
                    editView,
                    @"<span\b[^>]*\basp-validation-for=""IsDefault""[^>]*>",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                Assert.True(validationSpan.Success,
                    "Addresses/Edit.cshtml must render a <span asp-validation-for=\"IsDefault\"> so the sole-address error is visible.");
                Assert.Contains("field-error", validationSpan.Value, StringComparison.OrdinalIgnoreCase);
            }

            var rows = await ReadAddressesAsync(dbPath, user.Id);
            var only = Assert.Single(rows);
            Assert.True(only.IsDefault);
            Assert.Equal("Only address", only.Detail);
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    [Fact]
    public async Task Edit_CheckingDefault_OnLowerIdAddress_SwitchesDefaultWithoutConstraintFailure()
    {
        var dbPath = NewDbPath();
        try
        {
            await MigrateLatestAsync(dbPath);
            int lowerId, higherDefaultId;
            AppUser user;
            await using (var seed = new AppDbContext(SqliteOptions(dbPath)))
            {
                user = await SeedUserAsync(seed, "db015-edit-set@test.vn");
                lowerId = (await SeedAddressAsync(seed, user.Id, false, "Lower id non-default")).Id;
                higherDefaultId = (await SeedAddressAsync(seed, user.Id, true, "Higher id default")).Id;
            }

            using (var services = BuildServices(dbPath))
            using (var scope = services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var controller = CreateAddressesController(scope.ServiceProvider, db, user);

                var result = await controller.Edit(lowerId, EditModel(lowerId, isDefault: true, "Lower id non-default"));
                Assert.IsType<RedirectToActionResult>(result);
            }

            var rows = await ReadAddressesAsync(dbPath, user.Id);
            Assert.True(rows.Single(a => a.Id == lowerId).IsDefault);
            Assert.False(rows.Single(a => a.Id == higherDefaultId).IsDefault);
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    [Fact]
    public async Task Delete_DefaultAddress_ReassignsSmallestRemainingId()
    {
        var dbPath = NewDbPath();
        try
        {
            await MigrateLatestAsync(dbPath);
            int smallestId, defaultId, largestId;
            AppUser user;
            await using (var seed = new AppDbContext(SqliteOptions(dbPath)))
            {
                user = await SeedUserAsync(seed, "db015-delete@test.vn");
                smallestId = (await SeedAddressAsync(seed, user.Id, false, "Smallest id")).Id;
                defaultId = (await SeedAddressAsync(seed, user.Id, true, "Default to delete")).Id;
                largestId = (await SeedAddressAsync(seed, user.Id, false, "Largest id")).Id;
            }

            using (var services = BuildServices(dbPath))
            using (var scope = services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var controller = CreateAddressesController(scope.ServiceProvider, db, user);

                var result = await controller.Delete(defaultId);
                Assert.IsType<RedirectToActionResult>(result);
            }

            var rows = await ReadAddressesAsync(dbPath, user.Id);
            Assert.Equal(2, rows.Count);
            Assert.DoesNotContain(rows, a => a.Id == defaultId);
            Assert.True(rows.Single(a => a.Id == smallestId).IsDefault);
            Assert.False(rows.Single(a => a.Id == largestId).IsDefault);
            Assert.Single(rows, a => a.IsDefault);
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    [Fact]
    public async Task Delete_DefaultAddress_FailureDuringReassignRollsBackDeleteAtomically()
    {
        var dbPath = NewDbPath();
        try
        {
            await MigrateLatestAsync(dbPath);
            int defaultId, otherId;
            AppUser user;
            await using (var seed = new AppDbContext(SqliteOptions(dbPath)))
            {
                user = await SeedUserAsync(seed, "db015-delete-tx@test.vn");
                defaultId = (await SeedAddressAsync(seed, user.Id, true, "Default to delete")).Id;
                otherId = (await SeedAddressAsync(seed, user.Id, false, "Other address")).Id;
            }

            using (var services = BuildServices(dbPath, new FailDefaultUpdateInterceptor()))
            using (var scope = services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var controller = CreateAddressesController(scope.ServiceProvider, db, user);

                await Assert.ThrowsAnyAsync<Exception>(() => controller.Delete(defaultId));
            }

            var rows = await ReadAddressesAsync(dbPath, user.Id);
            Assert.Equal(2, rows.Count);
            Assert.Contains(rows, a => a.Id == defaultId && a.IsDefault);
            Assert.Contains(rows, a => a.Id == otherId && !a.IsDefault);
            Assert.Single(rows, a => a.IsDefault);
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    // =========================================================================
    // 4. Concurrency: real SQLite file, separate connections/contexts
    // =========================================================================

    [Fact]
    public async Task Create_ConcurrentDefaultRequests_SerializeAndKeepExactlyOneDefault()
    {
        var dbPath = NewDbPath();
        try
        {
            await MigrateLatestAsync(dbPath);
            AppUser user;
            await using (var seed = new AppDbContext(SqliteOptions(dbPath)))
                user = await SeedUserAsync(seed, "db015-concurrent-create@test.vn");

            var barrier = new AsyncTwoPartyBarrier(2);

            async Task<IActionResult> CreateOneAsync(string detail)
            {
                using var services = BuildServices(dbPath, new UserAddressReadGateInterceptor(barrier));
                using var scope = services.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var controller = CreateAddressesController(scope.ServiceProvider, db, user);
                return await controller.Create(new UserAddress
                {
                    ReceiverName = detail,
                    Phone = "0901234567",
                    Province = "TP. HCM",
                    District = "Quận 1",
                    Ward = "Phường Bến Nghé",
                    Detail = detail,
                    IsDefault = true
                });
            }

            var results = await Task.WhenAll(
                Task.Run(() => CreateOneAsync("Concurrent A")),
                Task.Run(() => CreateOneAsync("Concurrent B")))
                .WaitAsync(TimeSpan.FromSeconds(30));

            Assert.All(results, r => Assert.IsType<RedirectToActionResult>(r));
            var rows = await ReadAddressesAsync(dbPath, user.Id);
            Assert.Equal(2, rows.Count);
            Assert.Equal(1, rows.Count(a => a.IsDefault));
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    [Fact]
    public async Task SetDefault_ConcurrentRequests_SerializeAndKeepExactlyOneDefault()
    {
        var dbPath = NewDbPath();
        try
        {
            await MigrateLatestAsync(dbPath);
            int addrAId, addrBId;
            AppUser user;
            await using (var seed = new AppDbContext(SqliteOptions(dbPath)))
            {
                user = await SeedUserAsync(seed, "db015-concurrent-setdefault@test.vn");
                addrAId = (await SeedAddressAsync(seed, user.Id, true, "A")).Id;
                addrBId = (await SeedAddressAsync(seed, user.Id, false, "B")).Id;
            }

            var barrier = new AsyncTwoPartyBarrier(2);

            async Task<IActionResult> SetDefaultOneAsync(int id)
            {
                using var services = BuildServices(dbPath, new UserAddressReadGateInterceptor(barrier));
                using var scope = services.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var controller = CreateAddressesController(scope.ServiceProvider, db, user);
                return await controller.SetDefault(id);
            }

            var results = await Task.WhenAll(
                Task.Run(() => SetDefaultOneAsync(addrAId)),
                Task.Run(() => SetDefaultOneAsync(addrBId)))
                .WaitAsync(TimeSpan.FromSeconds(30));

            Assert.All(results, r => Assert.IsType<RedirectToActionResult>(r));
            var rows = await ReadAddressesAsync(dbPath, user.Id);
            Assert.Equal(2, rows.Count);
            Assert.Equal(1, rows.Count(a => a.IsDefault));
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    // =========================================================================
    // 5. Checkout sibling: auto-saved pending address default re-evaluation
    // =========================================================================

    [Fact]
    public async Task Checkout_PlaceOrderJson_SaveAddress_WithNoAddresses_CreatesDefaultAddress()
    {
        var dbPath = NewDbPath();
        try
        {
            using var env = await CreateCheckoutEnvAsync(dbPath);
            var user = await SeedUserAsync(env.Db, "db015-checkout-save1@test.vn");
            await SeedCheckoutProductAsync(env);
            var controller = CreateCheckoutController(env, user);

            var result = await controller.PlaceOrderJson(new CheckoutController.PlaceOrderJsonDto
            {
                ShippingName = "Checkout First",
                ShippingProvince = "Thành phố Hồ Chí Minh",
                ShippingDistrict = "Quận Tân Phú",
                ShippingAddress = "123 DB015 Street",
                ShippingPhone = "0901234567",
                PaymentMethod = "COD",
                SaveAddress = true
            });

            var json = Assert.IsType<JsonResult>(result);
            var element = JsonSerializer.SerializeToElement(json.Value);
            Assert.True(element.GetProperty("success").GetBoolean());

            env.Db.ChangeTracker.Clear();
            var rows = await env.Db.UserAddresses.AsNoTracking()
                .Where(a => a.UserId == user.Id).ToListAsync();
            var saved = Assert.Single(rows);
            Assert.True(saved.IsDefault);
            Assert.Equal("123 DB015 Street", saved.Detail);
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    [Fact]
    public async Task Checkout_PlaceOrderJson_SaveAddress_WithExistingDefault_SavesAsNonDefaultAndKeepsDefault()
    {
        var dbPath = NewDbPath();
        try
        {
            using var env = await CreateCheckoutEnvAsync(dbPath);
            var user = await SeedUserAsync(env.Db, "db015-checkout-save2@test.vn");
            var existing = await SeedAddressAsync(env.Db, user.Id, true, "Existing default address");
            await SeedCheckoutProductAsync(env);
            var controller = CreateCheckoutController(env, user);

            var result = await controller.PlaceOrderJson(new CheckoutController.PlaceOrderJsonDto
            {
                ShippingName = "Checkout Second",
                ShippingProvince = "Thành phố Hồ Chí Minh",
                ShippingDistrict = "Quận Tân Phú",
                ShippingAddress = "456 DB015 Other Street",
                ShippingPhone = "0912345678",
                PaymentMethod = "COD",
                SaveAddress = true
            });

            var json = Assert.IsType<JsonResult>(result);
            var element = JsonSerializer.SerializeToElement(json.Value);
            Assert.True(element.GetProperty("success").GetBoolean());

            env.Db.ChangeTracker.Clear();
            var rows = await env.Db.UserAddresses.AsNoTracking()
                .Where(a => a.UserId == user.Id).OrderBy(a => a.Id).ToListAsync();
            Assert.Equal(2, rows.Count);
            Assert.True(rows.Single(a => a.Id == existing.Id).IsDefault);
            var added = rows.Single(a => a.Id != existing.Id);
            Assert.False(added.IsDefault);
            Assert.Equal("456 DB015 Other Street", added.Detail);
            Assert.Single(rows, a => a.IsDefault);
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }
}

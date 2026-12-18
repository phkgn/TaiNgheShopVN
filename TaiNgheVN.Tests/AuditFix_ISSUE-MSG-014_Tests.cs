using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.AspNetCore.Mvc;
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
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Infrastructure.Repositories;
using TaiNgheVN.Infrastructure.Services;
using TaiNgheVN.Web.Controllers;
using TaiNgheVN.Web.Hubs;
using TaiNgheVN.Web.Services;
using AdminChatController = TaiNgheVN.Web.Areas.Admin.Controllers.ChatController;
using AdminDashboardController = TaiNgheVN.Web.Areas.Admin.Controllers.DashboardController;
using AdminOrdersController = TaiNgheVN.Web.Areas.Admin.Controllers.OrdersController;

namespace TaiNgheVN.Tests;

/// <summary>
/// Regression tests for ISSUE-MSG-014:
/// SignalR group names, room prefixes and event names must come from a single shared
/// server-side contract (<c>TaiNgheVN.Web.Hubs.SignalRContract</c>) while keeping the
/// exact wire values expected by existing admin/chat JS clients.
/// </summary>
public class AuditFix_ISSUE_MSG_014_Tests
{
    private const string ContractTypeName = "TaiNgheVN.Web.Hubs.SignalRContract";

    // -------------------------------------------------------------------------
    // Shared test doubles
    // -------------------------------------------------------------------------

    private sealed class RecordingHubClients : IHubCallerClients, IHubClients
    {
        public List<(string Target, string Method, object?[] Args)> Sent { get; } = new();

        public void Clear() => Sent.Clear();

        private sealed class Proxy : IClientProxy
        {
            private readonly RecordingHubClients _owner;
            private readonly string _target;

            public Proxy(RecordingHubClients owner, string target)
            {
                _owner = owner;
                _target = target;
            }

            public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default)
            {
                _owner.Sent.Add((_target, method, args));
                return Task.CompletedTask;
            }
        }

        private IClientProxy ProxyFor(string target) => new Proxy(this, target);

        public IClientProxy Caller => ProxyFor("Caller");
        public IClientProxy Others => ProxyFor("Others");
        public IClientProxy All => ProxyFor("All");
        public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => ProxyFor("AllExcept");
        public IClientProxy Client(string connectionId) => ProxyFor("Client:" + connectionId);
        public IClientProxy Clients(IReadOnlyList<string> connectionIds) => ProxyFor("Clients");
        public IClientProxy Group(string groupName) => ProxyFor("Group:" + groupName);
        public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds)
            => ProxyFor("GroupExcept:" + groupName);
        public IClientProxy Groups(IReadOnlyList<string> groupNames) => ProxyFor("Groups");
        public IClientProxy User(string userId) => ProxyFor("User:" + userId);
        public IClientProxy Users(IReadOnlyList<string> userIds) => ProxyFor("Users");
        public IClientProxy OthersInGroup(string groupName) => ProxyFor("OthersInGroup:" + groupName);
    }

    private sealed class RecordingGroupManager : IGroupManager
    {
        public List<(string ConnectionId, string GroupName)> Added { get; } = new();
        public List<(string ConnectionId, string GroupName)> Removed { get; } = new();

        public Task AddToGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default)
        {
            Added.Add((connectionId, groupName));
            return Task.CompletedTask;
        }

        public Task RemoveFromGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default)
        {
            Removed.Add((connectionId, groupName));
            return Task.CompletedTask;
        }
    }

    private sealed class FakeHubContext<THub> : IHubContext<THub> where THub : Hub
    {
        public RecordingHubClients Recording { get; } = new();
        public IHubClients Clients => Recording;
        public IGroupManager Groups { get; } = new RecordingGroupManager();
    }

    private sealed class FakeHubCallerContext : HubCallerContext
    {
        public FakeHubCallerContext(string connectionId, string? userId, ClaimsPrincipal? user)
        {
            ConnectionId = connectionId;
            UserIdentifier = userId;
            User = user;
        }

        public override string ConnectionId { get; }
        public override string? UserIdentifier { get; }
        public override ClaimsPrincipal? User { get; }
        public override IDictionary<object, object?> Items { get; } = new Dictionary<object, object?>();
        public override IFeatureCollection Features { get; } = new FeatureCollection();
        public override CancellationToken ConnectionAborted { get; } = CancellationToken.None;
        public override void Abort() { }
    }

    private sealed class DbEnv : IAsyncDisposable
    {
        public required SqliteConnection Connection { get; init; }
        public required AppDbContext Db { get; init; }

        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
            await Connection.DisposeAsync();
        }
    }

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

    private sealed class FakeCartService : ICartService
    {
        public List<CartItem> GetCart() => new();
        public void AddItem(int productId, string productName, long unitPrice, string? imageUrl, int quantity = 1, int variantId = 0, string? variantInfo = null) { }
        public void RemoveItem(int productId, int variantId = 0) { }
        public void UpdateQuantity(int productId, int quantity, int variantId = 0) { }
        public void ClearCart() { }
        public int GetItemCount() => 0;
        public long GetTotal() => 0;
    }

    private sealed class FakeEmailSender : IEmailSender
    {
        public Task SendEmailAsync(string toEmail, string subject, string htmlBody) => Task.CompletedTask;
    }

    private sealed class FakePaymentGateway : IPaymentGateway
    {
        public Task<PaymentResult> ProcessPayment(Order order)
            => Task.FromResult(PaymentResult.Failure("Not used in MSG-014 tests."));
    }

    private sealed class FakeMoMoService : IMoMoPaymentService
    {
        public Task<MoMoCreatePaymentResult> CreatePaymentAsync(
            Order order, string redirectUrl, string ipnUrl, CancellationToken cancellationToken = default)
            => Task.FromResult(MoMoCreatePaymentResult.Failure("Not used in MSG-014 tests."));
        public Task<MoMoQueryPaymentResult> QueryPaymentAsync(string momoOrderId, CancellationToken cancellationToken = default)
            => Task.FromResult(MoMoQueryPaymentResult.Failure("Not used in MSG-014 tests."));
        public bool VerifyCallbackSignature(MoMoCallbackPayload payload) => false;
        public bool TryParseOrderId(string? momoOrderId, out int orderId) { orderId = 0; return false; }
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static async Task<DbEnv> CreateDbAsync()
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(connection)
            .Options;
        var db = new AppDbContext(options);
        // DB-011 guard: build the schema through real EF migrations.
        await db.Database.MigrateAsync();
        return new DbEnv { Connection = connection, Db = db };
    }

    private static async Task<AppUser> SeedUserAsync(AppDbContext db, string id, string fullName)
    {
        var email = id + "@test.local";
        var user = new AppUser
        {
            Id = id,
            UserName = email,
            NormalizedUserName = email.ToUpperInvariant(),
            Email = email,
            NormalizedEmail = email.ToUpperInvariant(),
            EmailConfirmed = true,
            FullName = fullName,
            SecurityStamp = Guid.NewGuid().ToString("N"),
            ConcurrencyStamp = Guid.NewGuid().ToString("N")
        };
        db.Users.Add(user);
        await db.SaveChangesAsync();
        return user;
    }

    private static ClaimsPrincipal Principal(string userId, params string[] roles)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, userId),
            new(ClaimTypes.Name, userId + "@test.local")
        };
        claims.AddRange(roles.Select(r => new Claim(ClaimTypes.Role, r)));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "TestAuth"));
    }

    private static UserManager<AppUser> CreateUserManager(AppDbContext db)
    {
        var store = new UserStore<AppUser, IdentityRole, AppDbContext>(db);
        return new UserManager<AppUser>(
            store,
            Options.Create(new IdentityOptions()),
            new PasswordHasher<AppUser>(),
            Array.Empty<IUserValidator<AppUser>>(),
            Array.Empty<IPasswordValidator<AppUser>>(),
            new UpperInvariantLookupNormalizer(),
            new IdentityErrorDescriber(),
            new ServiceCollection().BuildServiceProvider(),
            NullLogger<UserManager<AppUser>>.Instance);
    }

    private static Type GetContractType()
    {
        var type = typeof(AdminHub).Assembly.GetType(ContractTypeName, throwOnError: false);
        Assert.True(type is not null,
            $"Expected a shared SignalR contract type '{ContractTypeName}' in TaiNgheVN.Web.");
        Assert.True(type!.IsAbstract && type.IsSealed,
            $"{ContractTypeName} must be a static class.");
        return type;
    }

    private static string GetContractString(Type contractType, string memberName)
    {
        var field = contractType.GetField(memberName, BindingFlags.Public | BindingFlags.Static);
        Assert.True(field is not null && field.IsLiteral && field.FieldType == typeof(string),
            $"{ContractTypeName}.{memberName} must be a public const string.");
        return (string)field!.GetRawConstantValue()!;
    }

    private static string ContractRoomGroup(Type contractType, string userId)
    {
        var method = contractType.GetMethod(
            "RoomGroup",
            BindingFlags.Public | BindingFlags.Static,
            binder: null,
            types: new[] { typeof(string) },
            modifiers: null);
        Assert.True(method is not null && method.ReturnType == typeof(string),
            $"{ContractTypeName}.RoomGroup(string) must be a public static helper returning the room group name.");
        return (string)method!.Invoke(null, new object[] { userId })!;
    }

    private static string ResolveRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "TaiNgheVN.sln"))) return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("Could not locate repository root (TaiNgheVN.sln) from test output directory.");
    }

    private static string ReadRepoFile(params string[] relativePath)
    {
        var candidate = Path.Combine(new[] { ResolveRepoRoot() }.Concat(relativePath).ToArray());
        Assert.True(File.Exists(candidate), $"Expected repo file to exist: {string.Join('/', relativePath)}");
        return File.ReadAllText(candidate);
    }

    private static bool IsBuildOutputPath(string path)
    {
        var segments = path.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
            StringSplitOptions.RemoveEmptyEntries);
        return segments.Any(s => string.Equals(s, "bin", StringComparison.OrdinalIgnoreCase)
                              || string.Equals(s, "obj", StringComparison.OrdinalIgnoreCase));
    }

    // -------------------------------------------------------------------------
    // 1. Contract values
    // -------------------------------------------------------------------------

    [Fact]
    public void SignalRContract_ExposesExactWireGroupAndEventValues()
    {
        var contract = GetContractType();

        Assert.Equal("Admins", GetContractString(contract, "AdminGroup"));
        Assert.Equal("Staff", GetContractString(contract, "StaffGroup"));
        Assert.Equal("room:", GetContractString(contract, "RoomGroupPrefix"));
        Assert.Equal("room:cust-123", ContractRoomGroup(contract, "cust-123"));
        Assert.Equal("room:", ContractRoomGroup(contract, string.Empty));

        Assert.Equal("NewOrder", GetContractString(contract, "NewOrder"));
        Assert.Equal("NotificationsRead", GetContractString(contract, "NotificationsRead"));
        Assert.Equal("ReceiveMessage", GetContractString(contract, "ReceiveMessage"));
        Assert.Equal("ChatNotify", GetContractString(contract, "ChatNotify"));
        Assert.Equal("ChatRead", GetContractString(contract, "ChatRead"));
    }

    // -------------------------------------------------------------------------
    // 2. No hardcoded server-side SignalR wire literals outside the contract
    // -------------------------------------------------------------------------

    [Fact]
    public void ServerCsharpSources_DoNotHardcodeSignalRGroupOrEventLiteralsOutsideContract()
    {
        var repoRoot = ResolveRepoRoot();
        var serverProjects = new[] { "TaiNgheVN.Web", "TaiNgheVN.Core", "TaiNgheVN.Infrastructure" };
        var hardcodedLiteral = new Regex(
            "\"(?:Admins|Staff|NewOrder|NotificationsRead|ReceiveMessage|ChatNotify|ChatRead)\"|\"room:",
            RegexOptions.Compiled);

        var violations = new List<string>();
        foreach (var project in serverProjects)
        {
            var projectDir = Path.Combine(repoRoot, project);
            foreach (var file in Directory.EnumerateFiles(projectDir, "*.cs", SearchOption.AllDirectories))
            {
                if (IsBuildOutputPath(file)) continue;
                var relative = Path.GetRelativePath(repoRoot, file).Replace('\\', '/');
                if (relative.Equals("TaiNgheVN.Web/Hubs/SignalRContract.cs", StringComparison.OrdinalIgnoreCase))
                    continue;

                var lines = File.ReadAllLines(file);
                for (var i = 0; i < lines.Length; i++)
                {
                    if (hardcodedLiteral.IsMatch(lines[i]))
                        violations.Add($"{relative}:{i + 1}: {lines[i].Trim()}");
                }
            }
        }

        Assert.True(violations.Count == 0,
            "SignalR group/prefix/event literals must live only in TaiNgheVN.Web/Hubs/SignalRContract.cs; found:\n"
            + string.Join('\n', violations));
    }

    // -------------------------------------------------------------------------
    // 3. Existing browser clients keep receiving the exact wire names
    // -------------------------------------------------------------------------

    [Fact]
    public void ClientAssets_KeepExactWireGroupAndEventNames()
    {
        var adminLayout = ReadRepoFile("TaiNgheVN.Web", "Areas", "Admin", "Views", "Shared", "_AdminLayout.cshtml");
        var adminChat = ReadRepoFile("TaiNgheVN.Web", "Areas", "Admin", "Views", "Chat", "Index.cshtml");
        var customerChat = ReadRepoFile("TaiNgheVN.Web", "wwwroot", "js", "chat.js");

        Assert.Contains("connection.on('NewOrder'", adminLayout);
        Assert.Contains("connection.on('NotificationsRead'", adminLayout);
        Assert.Contains("conn.on('ReceiveMessage'", adminChat);
        Assert.Contains("conn.on('ChatNotify'", adminChat);
        Assert.Contains("conn.on('ChatRead'", adminChat);
        Assert.Contains("conn.on('ReceiveMessage'", customerChat);
    }

    // -------------------------------------------------------------------------
    // 4. Server hubs add/remove contract groups
    // -------------------------------------------------------------------------

    [Fact]
    public async Task AdminHub_AddsAndRemovesConnectionsUsingContractAdminGroup()
    {
        var contract = GetContractType();
        var adminGroup = GetContractString(contract, "AdminGroup");
        Assert.Equal("Admins", adminGroup);

        var groups = new RecordingGroupManager();
        var hub = new AdminHub
        {
            Context = new FakeHubCallerContext("conn-admin", "admin-1", Principal("admin-1", "Admin")),
            Groups = groups
        };

        await hub.OnConnectedAsync();
        Assert.Contains(("conn-admin", adminGroup), groups.Added);

        await hub.OnDisconnectedAsync(null);
        Assert.Contains(("conn-admin", adminGroup), groups.Removed);

        var authorize = typeof(AdminHub).GetCustomAttribute<AuthorizeAttribute>();
        Assert.NotNull(authorize);
        Assert.Equal("Admin,Manager", authorize!.Roles);
    }

    [Fact]
    public async Task ChatHub_OnConnected_AddsRoomGroup_AndStaffGroupOnlyForStaff()
    {
        await using var env = await CreateDbAsync();
        var contract = GetContractType();
        var staffGroup = GetContractString(contract, "StaffGroup");
        Assert.Equal("Staff", staffGroup);

        var customerGroups = new RecordingGroupManager();
        var customerHub = new ChatHub(env.Db)
        {
            Context = new FakeHubCallerContext("conn-customer", "cust-1", Principal("cust-1", "Customer")),
            Groups = customerGroups,
            Clients = new RecordingHubClients()
        };
        await customerHub.OnConnectedAsync();
        Assert.Contains(("conn-customer", ContractRoomGroup(contract, "cust-1")), customerGroups.Added);
        Assert.Contains(("conn-customer", "room:cust-1"), customerGroups.Added);
        Assert.DoesNotContain(customerGroups.Added, g => g.GroupName == staffGroup);

        var staffGroups = new RecordingGroupManager();
        var staffHub = new ChatHub(env.Db)
        {
            Context = new FakeHubCallerContext("conn-staff", "admin-1", Principal("admin-1", "Admin")),
            Groups = staffGroups,
            Clients = new RecordingHubClients()
        };
        await staffHub.OnConnectedAsync();
        Assert.Contains(("conn-staff", ContractRoomGroup(contract, "admin-1")), staffGroups.Added);
        Assert.Contains(("conn-staff", staffGroup), staffGroups.Added);
    }

    [Fact]
    public async Task ChatHub_SendAndStaffMarkRead_BroadcastContractEventsToContractGroups()
    {
        await using var env = await CreateDbAsync();
        await SeedUserAsync(env.Db, "cust-1", "Khách Một");
        await SeedUserAsync(env.Db, "admin-1", "Quản Trị");

        var contract = GetContractType();
        var staffGroup = GetContractString(contract, "StaffGroup");
        var receiveMessage = GetContractString(contract, "ReceiveMessage");
        var chatNotify = GetContractString(contract, "ChatNotify");
        var chatRead = GetContractString(contract, "ChatRead");
        var roomGroup = ContractRoomGroup(contract, "cust-1");

        var clients = new RecordingHubClients();
        var customerHub = new ChatHub(env.Db)
        {
            Context = new FakeHubCallerContext("conn-customer", "cust-1", Principal("cust-1", "Customer")),
            Groups = new RecordingGroupManager(),
            Clients = clients
        };

        await customerHub.SendMessage(string.Empty, "Xin chào");

        var roomEcho = Assert.Single(clients.Sent, s => s.Method == receiveMessage);
        Assert.Equal("Group:" + roomGroup, roomEcho.Target);
        Assert.Equal("Group:room:cust-1", roomEcho.Target);

        var staffNotify = Assert.Single(clients.Sent, s => s.Method == chatNotify);
        Assert.Equal("Group:" + staffGroup, staffNotify.Target);
        Assert.Equal("Group:Staff", staffNotify.Target);

        clients.Clear();
        var staffHub = new ChatHub(env.Db)
        {
            Context = new FakeHubCallerContext("conn-staff", "admin-1", Principal("admin-1", "Admin")),
            Groups = new RecordingGroupManager(),
            Clients = clients
        };

        await staffHub.MarkRead("cust-1");

        var readBroadcast = Assert.Single(clients.Sent, s => s.Method == chatRead);
        Assert.Equal("Group:" + staffGroup, readBroadcast.Target);
        Assert.Equal("Group:Staff", readBroadcast.Target);
    }

    // -------------------------------------------------------------------------
    // 5. Server controllers broadcast using the same contract values
    // -------------------------------------------------------------------------

    [Fact]
    public async Task AdminOrdersController_MarkReadActions_BroadcastContractGroupAndEvent()
    {
        await using var env = await CreateDbAsync();
        var contract = GetContractType();
        var adminGroup = GetContractString(contract, "AdminGroup");
        var notificationsRead = GetContractString(contract, "NotificationsRead");

        env.Db.Orders.Add(new Order
        {
            Status = OrderStatus.Pending,
            Total = 100000,
            DiscountedTotal = 100000,
            ShippingName = "Khách",
            ShippingAddress = "Địa chỉ",
            ShippingPhone = "0900000000"
        });
        await env.Db.SaveChangesAsync();

        var hub = new FakeHubContext<AdminHub>();
        var controller = new AdminOrdersController(
            env.Db,
            hub,
            new StockService(env.Db),
            new AuditLogger(env.Db, new HttpContextAccessor()))
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

        var id = await env.Db.Orders.Select(o => o.Id).SingleAsync();
        Assert.IsType<OkResult>(await controller.MarkAsRead(id));

        var markOne = Assert.Single(hub.Recording.Sent);
        Assert.Equal("Group:" + adminGroup, markOne.Target);
        Assert.Equal("Group:Admins", markOne.Target);
        Assert.Equal(notificationsRead, markOne.Method);
        Assert.Equal("NotificationsRead", markOne.Method);

        env.Db.Orders.Add(new Order
        {
            Status = OrderStatus.Pending,
            Total = 200000,
            DiscountedTotal = 200000,
            ShippingName = "Khách 2",
            ShippingAddress = "Địa chỉ",
            ShippingPhone = "0900000000"
        });
        await env.Db.SaveChangesAsync();
        hub.Recording.Clear();

        Assert.IsType<OkResult>(await controller.MarkAllAsRead());
        var markAll = Assert.Single(hub.Recording.Sent);
        Assert.Equal("Group:" + adminGroup, markAll.Target);
        Assert.Equal(notificationsRead, markAll.Method);
    }

    [Fact]
    public async Task AdminDashboardController_TestNotification_UsesContractAdminGroupAndNewOrderEvent()
    {
        await using var env = await CreateDbAsync();
        var contract = GetContractType();
        var adminGroup = GetContractString(contract, "AdminGroup");
        var newOrder = GetContractString(contract, "NewOrder");

        var hub = new FakeHubContext<AdminHub>();
        var controller = new AdminDashboardController(
            env.Db,
            CreateUserManager(env.Db),
            hub,
            new StockService(env.Db));
        var http = new DefaultHttpContext();
        controller.ControllerContext = new ControllerContext { HttpContext = http };
        controller.TempData = new TempDataDictionary(http, new DummyTempDataProvider());

        var result = await controller.TestNotification();

        Assert.IsType<RedirectToActionResult>(result);
        var sent = Assert.Single(hub.Recording.Sent);
        Assert.Equal("Group:" + adminGroup, sent.Target);
        Assert.Equal("Group:Admins", sent.Target);
        Assert.Equal(newOrder, sent.Method);
        Assert.Equal("NewOrder", sent.Method);
    }

    [Fact]
    public async Task CheckoutController_NotifyAdminNewOrder_UsesContractAdminGroupAndNewOrderEvent()
    {
        await using var env = await CreateDbAsync();
        var contract = GetContractType();
        var adminGroup = GetContractString(contract, "AdminGroup");
        var newOrder = GetContractString(contract, "NewOrder");

        var hub = new FakeHubContext<AdminHub>();
        var controller = new CheckoutController(
            new ProductRepository(env.Db),
            new OrderRepository(env.Db),
            new FakeCartService(),
            env.Db,
            CreateUserManager(env.Db),
            new FakeEmailSender(),
            hub,
            new FakePaymentGateway(),
            new FakeMoMoService(),
            Options.Create(new MoMoOptions()),
            new StockService(env.Db),
            new ConfigurationBuilder().Build(),
            NullLogger<CheckoutController>.Instance,
            new FakeWebHostEnvironment("Development"),
            Options.Create(new VietQrOptions()));

        var order = new Order
        {
            Id = 42,
            Status = OrderStatus.Pending,
            Total = 123000,
            DiscountedTotal = 123000,
            ShippingName = "Khách Checkout",
            ShippingAddress = "Địa chỉ",
            ShippingPhone = "0900000000",
            PaymentMethod = PaymentMethod.COD
        };
        order.OrderItems.Add(new OrderItem { ProductId = 1, Quantity = 1, UnitPrice = 123000 });

        var notify = typeof(CheckoutController).GetMethod(
            "NotifyAdminNewOrderAsync",
            BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(notify);
        var task = (Task)notify!.Invoke(controller, new object[] { order })!;
        await task;

        var sent = Assert.Single(hub.Recording.Sent);
        Assert.Equal("Group:" + adminGroup, sent.Target);
        Assert.Equal("Group:Admins", sent.Target);
        Assert.Equal(newOrder, sent.Method);
        Assert.Equal("NewOrder", sent.Method);

        using var payload = JsonDocument.Parse(JsonSerializer.Serialize(sent.Args[0]));
        Assert.Equal(42, payload.RootElement.GetProperty("orderId").GetInt32());
        Assert.Equal("Khách Checkout", payload.RootElement.GetProperty("customerName").GetString());

        // Both CheckoutController admin notification call sites (PlaceOrder/Json path and VietQR transfer notice)
        // must reference the shared contract rather than literals.
        var checkoutSource = ReadRepoFile("TaiNgheVN.Web", "Controllers", "CheckoutController.cs");
        var contractCalls = Regex.Matches(
            checkoutSource,
            Regex.Escape("Clients.Group(SignalRContract.AdminGroup).SendAsync(SignalRContract.NewOrder"));
        Assert.True(contractCalls.Count >= 2,
            "CheckoutController must route both admin new-order notifications through SignalRContract group/event constants.");
    }

    [Fact]
    public async Task AdminChatController_MarkReadAndSend_BroadcastContractGroupsAndEvents()
    {
        await using var env = await CreateDbAsync();
        await SeedUserAsync(env.Db, "cust-1", "Khách Một");
        await SeedUserAsync(env.Db, "admin-1", "Quản Trị");

        var contract = GetContractType();
        var staffGroup = GetContractString(contract, "StaffGroup");
        var receiveMessage = GetContractString(contract, "ReceiveMessage");
        var chatNotify = GetContractString(contract, "ChatNotify");
        var chatRead = GetContractString(contract, "ChatRead");
        var roomGroup = ContractRoomGroup(contract, "cust-1");

        env.Db.ChatMessages.Add(new ChatMessage
        {
            RoomId = "cust-1",
            SenderId = "cust-1",
            SenderName = "Khách Một",
            Message = "Chưa đọc",
            IsFromAdmin = false,
            IsRead = false
        });
        await env.Db.SaveChangesAsync();

        var hub = new FakeHubContext<ChatHub>();
        var controller = new AdminChatController(env.Db, hub)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = Principal("admin-1", "Admin")
                }
            }
        };

        var markReadResult = await controller.MarkRead("cust-1");
        Assert.IsType<JsonResult>(markReadResult);
        var readBroadcast = Assert.Single(hub.Recording.Sent, s => s.Method == chatRead);
        Assert.Equal("Group:" + staffGroup, readBroadcast.Target);
        Assert.Equal("Group:Staff", readBroadcast.Target);
        Assert.Equal("ChatRead", readBroadcast.Method);

        hub.Recording.Clear();
        var sendResult = await controller.Send("cust-1", "Shop trả lời");
        Assert.IsType<JsonResult>(sendResult);

        var roomEcho = Assert.Single(hub.Recording.Sent, s => s.Method == receiveMessage);
        Assert.Equal("Group:" + roomGroup, roomEcho.Target);
        Assert.Equal("Group:room:cust-1", roomEcho.Target);
        Assert.Equal("ReceiveMessage", roomEcho.Method);

        var staffNotify = Assert.Single(hub.Recording.Sent, s => s.Method == chatNotify);
        Assert.Equal("Group:" + staffGroup, staffNotify.Target);
        Assert.Equal("Group:Staff", staffNotify.Target);
        Assert.Equal("ChatNotify", staffNotify.Method);
    }
}

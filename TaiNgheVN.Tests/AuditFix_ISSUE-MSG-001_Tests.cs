using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Web.Hubs;

namespace TaiNgheVN.Tests;

/// <summary>
/// Regression tests for ISSUE-MSG-001:
/// ChatHub.MarkRead must not broadcast ChatRead to Staff for customer marks or
/// no-op updates, and staff marks must carry the server-computed unread count.
/// </summary>
public class AuditFix_ISSUE_MSG_001_Tests
{
    private sealed class RecordingHubClients : IHubCallerClients
    {
        public List<(string Target, string Method, object?[] Args)> Sent { get; } = new();

        private sealed class Proxy : IClientProxy
        {
            private readonly RecordingHubClients _owner;
            private readonly string _target;
            public Proxy(RecordingHubClients owner, string target) { _owner = owner; _target = target; }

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
        public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => ProxyFor("GroupExcept:" + groupName);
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

    private sealed class FakeHubCallerContext : HubCallerContext
    {
        public FakeHubCallerContext(string connectionId, string userId, ClaimsPrincipal user)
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

    private static (SqliteConnection Connection, AppDbContext Db, RecordingHubClients Clients, ChatHub Hub) CreateHub(
        string userId, params string[] roles)
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(connection)
            .Options;
        var db = new AppDbContext(options);
        db.Database.Migrate();

        var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, userId) };
        claims.AddRange(roles.Select(r => new Claim(ClaimTypes.Role, r)));
        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, "TestAuth"));

        var clients = new RecordingHubClients();
        var hub = new ChatHub(db)
        {
            Context = new FakeHubCallerContext("conn-test", userId, principal),
            Clients = clients,
            Groups = new RecordingGroupManager()
        };
        return (connection, db, clients, hub);
    }

    private static async Task SeedMessagesAsync(AppDbContext db)
    {
        // FK-valid fixture users for ChatMessage.RoomId/SenderId (ISSUE-MSG-011).
        foreach (var (id, name) in new[] { ("cust-1", "Khách 1"), ("cust-2", "Khách 2"), ("admin-1", "Admin") })
        {
            if (await db.Users.AnyAsync(u => u.Id == id)) continue;
            var email = id + "@msg001.test.local";
            db.Users.Add(new AppUser
            {
                Id = id,
                UserName = email,
                NormalizedUserName = email.ToUpperInvariant(),
                Email = email,
                NormalizedEmail = email.ToUpperInvariant(),
                EmailConfirmed = true,
                FullName = name,
                SecurityStamp = Guid.NewGuid().ToString("N"),
                ConcurrencyStamp = Guid.NewGuid().ToString("N")
            });
        }
        await db.SaveChangesAsync();

        db.ChatMessages.AddRange(
            new ChatMessage
            {
                RoomId = "cust-1", SenderId = "cust-1", SenderName = "Khách 1",
                IsFromAdmin = false, Message = "Tin khách 1", IsRead = false
            },
            new ChatMessage
            {
                RoomId = "cust-1", SenderId = "cust-1", SenderName = "Khách 1",
                IsFromAdmin = false, Message = "Tin khách 2", IsRead = false
            },
            new ChatMessage
            {
                RoomId = "cust-1", SenderId = "admin-1", SenderName = "Admin",
                IsFromAdmin = true, Message = "Tin admin", IsRead = false
            },
            new ChatMessage
            {
                RoomId = "cust-2", SenderId = "cust-2", SenderName = "Khách 2",
                IsFromAdmin = false, Message = "Tin khách khác", IsRead = false
            });
        await db.SaveChangesAsync();
    }

    private static JsonElement ReadChatReadPayload((string Target, string Method, object?[] Args) sent)
    {
        Assert.Equal("Group:Staff", sent.Target);
        Assert.Equal("ChatRead", sent.Method);
        Assert.Single(sent.Args);
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(sent.Args[0]));
        return doc.RootElement.Clone();
    }

    [Fact]
    public async Task CustomerMarkRead_DoesNotBroadcastChatRead_AndOnlyMarksAdminMessagesRead()
    {
        var (connection, db, clients, hub) = CreateHub("cust-1", "Customer");
        await using var _ = db;
        using var __ = connection;
        await SeedMessagesAsync(db);

        await hub.MarkRead("");

        Assert.DoesNotContain(clients.Sent, s => s.Method == "ChatRead");

        var room1 = await db.ChatMessages.AsNoTracking().Where(m => m.RoomId == "cust-1").OrderBy(m => m.Id).ToListAsync();
        Assert.True(room1.Single(m => m.IsFromAdmin).IsRead);
        Assert.All(room1.Where(m => !m.IsFromAdmin), m => Assert.False(m.IsRead));

        var otherRoom = await db.ChatMessages.AsNoTracking().SingleAsync(m => m.RoomId == "cust-2");
        Assert.False(otherRoom.IsRead);
    }

    [Fact]
    public async Task CustomerMarkRead_WhenNoUnreadAdminMessages_DoesNotBroadcastChatRead()
    {
        var (connection, db, clients, hub) = CreateHub("cust-1", "Customer");
        await using var _ = db;
        using var __ = connection;
        await SeedMessagesAsync(db);

        // Customer already read all admin messages; only customer messages remain unread.
        var adminMsg = await db.ChatMessages.SingleAsync(m => m.RoomId == "cust-1" && m.IsFromAdmin);
        adminMsg.IsRead = true;
        await db.SaveChangesAsync();

        await hub.MarkRead("");

        Assert.DoesNotContain(clients.Sent, s => s.Method == "ChatRead");
        Assert.Equal(2, await db.ChatMessages.AsNoTracking()
            .CountAsync(m => m.RoomId == "cust-1" && !m.IsFromAdmin && !m.IsRead));
    }

    [Fact]
    public async Task StaffMarkRead_MarksCustomerMessagesRead_AndBroadcastsActualUnreadToStaff()
    {
        var (connection, db, clients, hub) = CreateHub("admin-1", "Admin");
        await using var _ = db;
        using var __ = connection;
        await SeedMessagesAsync(db);

        await hub.MarkRead("cust-1");

        var room1 = await db.ChatMessages.AsNoTracking().Where(m => m.RoomId == "cust-1").ToListAsync();
        Assert.All(room1.Where(m => !m.IsFromAdmin), m => Assert.True(m.IsRead));
        Assert.False(room1.Single(m => m.IsFromAdmin).IsRead);

        var otherRoom = await db.ChatMessages.AsNoTracking().SingleAsync(m => m.RoomId == "cust-2");
        Assert.False(otherRoom.IsRead);

        var chatRead = Assert.Single(clients.Sent, s => s.Method == "ChatRead");
        var payload = ReadChatReadPayload(chatRead);
        Assert.Equal("cust-1", payload.GetProperty("roomId").GetString());
        Assert.Equal(0, payload.GetProperty("unread").GetInt32());
        Assert.True(payload.GetProperty("byStaff").GetBoolean());
    }

    [Fact]
    public async Task StaffMarkRead_WhenNoUnreadCustomerMessages_DoesNotBroadcastChatRead()
    {
        var (connection, db, clients, hub) = CreateHub("admin-1", "Manager");
        await using var _ = db;
        using var __ = connection;
        await SeedMessagesAsync(db);

        // All customer messages already read; admin message still unread.
        foreach (var m in db.ChatMessages.Where(m => m.RoomId == "cust-1" && !m.IsFromAdmin))
            m.IsRead = true;
        await db.SaveChangesAsync();

        await hub.MarkRead("cust-1");

        Assert.DoesNotContain(clients.Sent, s => s.Method == "ChatRead");
        Assert.False((await db.ChatMessages.AsNoTracking()
            .SingleAsync(m => m.RoomId == "cust-1" && m.IsFromAdmin)).IsRead);
    }

    [Fact]
    public async Task CustomerMarkRead_OtherUsersRoom_IsIgnored_WithNoDbChangeOrBroadcast()
    {
        var (connection, db, clients, hub) = CreateHub("cust-1", "Customer");
        await using var _ = db;
        using var __ = connection;
        await SeedMessagesAsync(db);

        await hub.MarkRead("cust-2");

        Assert.DoesNotContain(clients.Sent, s => s.Method == "ChatRead");
        Assert.Equal(3, await db.ChatMessages.AsNoTracking()
            .CountAsync(m => m.RoomId == "cust-1" && !m.IsRead));
        Assert.False((await db.ChatMessages.AsNoTracking()
            .SingleAsync(m => m.RoomId == "cust-2")).IsRead);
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

    [Fact]
    public void AdminChatView_ChatReadHandler_RequiresStaffFlag_AndUsesServerUnread()
    {
        var view = File.ReadAllText(ResolveRepoFile("TaiNgheVN.Web", "Areas", "Admin", "Views", "Chat", "Index.cshtml"));
        var handlerStart = view.IndexOf("conn.on('ChatRead'", StringComparison.Ordinal);
        Assert.True(handlerStart >= 0, "Admin chat view must register a ChatRead handler.");
        var handlerEnd = view.IndexOf("});", handlerStart, StringComparison.Ordinal);
        Assert.True(handlerEnd > handlerStart, "Admin chat ChatRead handler must be terminated.");
        var handler = view.Substring(handlerStart, handlerEnd - handlerStart);

        Assert.Contains("byStaff", handler);
        Assert.Contains("unread", handler);
        Assert.DoesNotContain("setRoomUnread(d.roomId, 0)", handler);
    }
}

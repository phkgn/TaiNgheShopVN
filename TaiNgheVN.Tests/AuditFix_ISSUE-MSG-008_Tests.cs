using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Web.Hubs;
using AdminChatController = TaiNgheVN.Web.Areas.Admin.Controllers.ChatController;

namespace TaiNgheVN.Tests;

/// <summary>
/// Regression tests for ISSUE-MSG-008:
/// Admin chat must not rely on SignalR alone for read-state (and degraded send) updates.
/// - Admin ChatController exposes CSRF-protected, staff-only POST endpoints for MarkRead and Send.
/// - MarkRead updates only customer messages in the requested room, returns server unread and
///   broadcasts the same ChatRead contract as ChatHub.
/// - Polling fallback on /Admin/Chat triggers server-confirmed mark-read and send fallback.
/// </summary>
public class AuditFix_ISSUE_MSG_008_Tests
{
    private sealed class RecordingHubClients : IHubCallerClients, IHubClients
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

    private sealed class NoopGroupManager : IGroupManager
    {
        public Task AddToGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
        public Task RemoveFromGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }

    private sealed class FakeHubContext : IHubContext<ChatHub>
    {
        public RecordingHubClients Recording { get; } = new();
        public IHubClients Clients => Recording;
        public IGroupManager Groups { get; } = new NoopGroupManager();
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

    private sealed class TestEnv : IAsyncDisposable
    {
        public required SqliteConnection Connection { get; init; }
        public required AppDbContext Db { get; init; }
        public FakeHubContext Hub { get; } = new();

        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
            await Connection.DisposeAsync();
        }
    }

    private static async Task<TestEnv> CreateEnvAsync()
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(connection)
            .Options;
        var db = new AppDbContext(options);
        await db.Database.MigrateAsync();
        return new TestEnv { Connection = connection, Db = db };
    }

    private static async Task<AppUser> SeedUserAsync(TestEnv env, string id, string fullName)
    {
        var email = id + "@msg008.test.local";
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
        env.Db.Users.Add(user);
        await env.Db.SaveChangesAsync();
        return user;
    }

    private static async Task SeedMessagesAsync(TestEnv env)
    {
        await SeedUserAsync(env, "cust-1", "Khách Một");
        await SeedUserAsync(env, "cust-2", "Khách Hai");
        await SeedUserAsync(env, "admin-1", "Quản Trị");

        env.Db.ChatMessages.AddRange(
            new ChatMessage
            {
                RoomId = "cust-1", SenderId = "cust-1", SenderName = "Khách Một",
                IsFromAdmin = false, Message = "Tin khách 1", IsRead = false
            },
            new ChatMessage
            {
                RoomId = "cust-1", SenderId = "cust-1", SenderName = "Khách Một",
                IsFromAdmin = false, Message = "Tin khách 2", IsRead = false
            },
            new ChatMessage
            {
                RoomId = "cust-1", SenderId = "admin-1", SenderName = "Quản Trị",
                IsFromAdmin = true, Message = "Tin admin", IsRead = false
            },
            new ChatMessage
            {
                RoomId = "cust-2", SenderId = "cust-2", SenderName = "Khách Hai",
                IsFromAdmin = false, Message = "Tin phòng khác", IsRead = false
            });
        await env.Db.SaveChangesAsync();
    }

    private static ClaimsPrincipal CreatePrincipal(string userId, string? userName, params string[] roles)
    {
        var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, userId) };
        if (!string.IsNullOrEmpty(userName))
            claims.Add(new Claim(ClaimTypes.Name, userName));
        claims.AddRange(roles.Select(r => new Claim(ClaimTypes.Role, r)));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "TestAuth"));
    }

    private static AdminChatController CreateController(
        AppDbContext db, FakeHubContext hub, ClaimsPrincipal user)
    {
        var ctor = typeof(AdminChatController)
            .GetConstructors(BindingFlags.Public | BindingFlags.Instance)
            .OrderByDescending(c => c.GetParameters().Length)
            .First();
        var args = ctor.GetParameters().Select(p =>
        {
            if (p.ParameterType == typeof(AppDbContext)) return (object)db;
            if (typeof(IHubContext<ChatHub>).IsAssignableFrom(p.ParameterType)) return hub;
            if (p.HasDefaultValue) return p.DefaultValue!;
            throw new InvalidOperationException("Unexpected Admin ChatController dependency: " + p.ParameterType);
        }).ToArray();
        var controller = (AdminChatController)ctor.Invoke(args);
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext { User = user }
        };
        return controller;
    }

    private static async Task<IActionResult> InvokeActionAsync(
        AdminChatController controller, string actionName, params object?[] args)
    {
        var method = typeof(AdminChatController).GetMethod(
            actionName, BindingFlags.Public | BindingFlags.Instance);
        Assert.True(method is not null,
            $"Admin ChatController must expose public action '{actionName}' for SignalR-degraded fallback.");
        var returned = method!.Invoke(controller, args);
        var task = Assert.IsAssignableFrom<Task>(returned);
        await task;
        var result = task.GetType().GetProperty("Result")?.GetValue(task);
        return Assert.IsAssignableFrom<IActionResult>(result);
    }

    private static JsonElement JsonOf(IActionResult result)
    {
        var json = Assert.IsType<JsonResult>(result);
        Assert.NotNull(json.Value);
        var payload = JsonSerializer.Serialize(json.Value, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        using var doc = JsonDocument.Parse(payload);
        return doc.RootElement.Clone();
    }

    private static JsonElement ReadHubPayload((string Target, string Method, object?[] Args) sent)
    {
        Assert.Single(sent.Args);
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(sent.Args[0]));
        return doc.RootElement.Clone();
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
    public void AdminChatController_ExposesStaffHttpFallbackActions_WithPostAntiForgeryAndRoleGate()
    {
        var controllerType = typeof(AdminChatController);

        var authorize = controllerType.GetCustomAttribute<AuthorizeAttribute>(inherit: true);
        Assert.NotNull(authorize);
        Assert.Contains("Admin", authorize!.Roles ?? string.Empty);
        Assert.Contains("Manager", authorize.Roles ?? string.Empty);

        foreach (var action in new[] { "MarkRead", "Send" })
        {
            var method = controllerType.GetMethod(action, BindingFlags.Public | BindingFlags.Instance);
            Assert.True(method is not null, $"Admin ChatController must expose HTTP fallback action '{action}'.");
            Assert.NotNull(method!.GetCustomAttribute<HttpPostAttribute>());
            Assert.NotNull(method.GetCustomAttribute<ValidateAntiForgeryTokenAttribute>());
        }
    }

    [Fact]
    public async Task MarkRead_Http_AsStaff_MarksOnlyCustomerMessagesInRoom_ReturnsUnreadAndBroadcastsChatRead()
    {
        await using var env = await CreateEnvAsync();
        await SeedMessagesAsync(env);
        var controller = CreateController(env.Db, env.Hub, CreatePrincipal("admin-1", "admin@test.local", "Admin"));

        var result = await InvokeActionAsync(controller, "MarkRead", "cust-1");

        var root = JsonOf(result);
        Assert.Equal("cust-1", root.GetProperty("roomId").GetString());
        Assert.Equal(0, root.GetProperty("unread").GetInt32());
        Assert.True(root.GetProperty("byStaff").GetBoolean());

        var room1 = await env.Db.ChatMessages.AsNoTracking().Where(m => m.RoomId == "cust-1").ToListAsync();
        Assert.All(room1.Where(m => !m.IsFromAdmin), m => Assert.True(m.IsRead));
        Assert.False(room1.Single(m => m.IsFromAdmin).IsRead);

        var room2 = await env.Db.ChatMessages.AsNoTracking().SingleAsync(m => m.RoomId == "cust-2");
        Assert.False(room2.IsRead);

        var broadcast = Assert.Single(env.Hub.Recording.Sent, s => s.Method == "ChatRead");
        Assert.Equal("Group:Staff", broadcast.Target);
        var payload = ReadHubPayload(broadcast);
        Assert.Equal("cust-1", payload.GetProperty("roomId").GetString());
        Assert.Equal(0, payload.GetProperty("unread").GetInt32());
        Assert.True(payload.GetProperty("byStaff").GetBoolean());
    }

    [Fact]
    public async Task MarkRead_Http_WhenNoUnreadCustomerMessages_DoesNotBroadcastChatRead()
    {
        await using var env = await CreateEnvAsync();
        await SeedMessagesAsync(env);
        foreach (var m in env.Db.ChatMessages.Where(m => m.RoomId == "cust-1" && !m.IsFromAdmin))
            m.IsRead = true;
        await env.Db.SaveChangesAsync();
        var controller = CreateController(env.Db, env.Hub, CreatePrincipal("admin-1", "admin@test.local", "Manager"));

        var result = await InvokeActionAsync(controller, "MarkRead", "cust-1");

        Assert.Equal(0, JsonOf(result).GetProperty("unread").GetInt32());
        Assert.DoesNotContain(env.Hub.Recording.Sent, s => s.Method == "ChatRead");
        Assert.False((await env.Db.ChatMessages.AsNoTracking()
            .SingleAsync(m => m.RoomId == "cust-1" && m.IsFromAdmin)).IsRead);
    }

    [Fact]
    public async Task MarkRead_Http_EmptyOrWhitespaceRoom_ReturnsBadRequest_WithNoDbChangeOrBroadcast()
    {
        await using var env = await CreateEnvAsync();
        await SeedMessagesAsync(env);
        var controller = CreateController(env.Db, env.Hub, CreatePrincipal("admin-1", "admin@test.local", "Admin"));

        foreach (var invalid in new[] { "", "   ", null })
        {
            var result = await InvokeActionAsync(controller, "MarkRead", invalid);
            Assert.IsType<BadRequestObjectResult>(result);
        }

        Assert.Equal(2, await env.Db.ChatMessages.AsNoTracking()
            .CountAsync(m => m.RoomId == "cust-1" && !m.IsFromAdmin && !m.IsRead));
        Assert.Empty(env.Hub.Recording.Sent);
    }

    [Fact]
    public async Task MarkRead_Http_CustomerPrincipal_IsForbidden_AndTouchesNoRoom()
    {
        await using var env = await CreateEnvAsync();
        await SeedMessagesAsync(env);
        var controller = CreateController(env.Db, env.Hub, CreatePrincipal("cust-1", "cust1@test.local", "Customer"));

        var result = await InvokeActionAsync(controller, "MarkRead", "cust-1");

        Assert.IsType<ForbidResult>(result);
        Assert.Equal(2, await env.Db.ChatMessages.AsNoTracking()
            .CountAsync(m => m.RoomId == "cust-1" && !m.IsFromAdmin && !m.IsRead));
        Assert.Empty(env.Hub.Recording.Sent);
    }

    [Fact]
    public async Task Send_Http_AsStaff_PersistsTrimmedAdminMessage_AndBroadcastsRoomAndStaff()
    {
        await using var env = await CreateEnvAsync();
        await SeedMessagesAsync(env);
        var controller = CreateController(env.Db, env.Hub, CreatePrincipal("admin-1", "admin@test.local", "Admin"));

        var result = await InvokeActionAsync(controller, "Send", "cust-1", "  Shop trả lời  ");

        var root = JsonOf(result);
        var confirmedId = root.GetProperty("id").GetInt32();
        Assert.True(confirmedId > 0);
        Assert.Equal("cust-1", root.GetProperty("roomId").GetString());
        Assert.Equal("Quản Trị", root.GetProperty("senderName").GetString());
        Assert.True(root.GetProperty("isFromAdmin").GetBoolean());
        Assert.Equal("Shop trả lời", root.GetProperty("message").GetString());
        Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("time").GetString()));

        var saved = await env.Db.ChatMessages.AsNoTracking().SingleAsync(m => m.Id == confirmedId);
        Assert.Equal("cust-1", saved.RoomId);
        Assert.Equal("admin-1", saved.SenderId);
        Assert.Equal("Quản Trị", saved.SenderName);
        Assert.True(saved.IsFromAdmin);
        Assert.Equal("Shop trả lời", saved.Message);
        Assert.False(saved.IsRead);

        var roomEcho = Assert.Single(env.Hub.Recording.Sent, s => s.Method == "ReceiveMessage");
        Assert.Equal("Group:room:cust-1", roomEcho.Target);
        var staffNotify = Assert.Single(env.Hub.Recording.Sent, s => s.Method == "ChatNotify");
        Assert.Equal("Group:Staff", staffNotify.Target);
        foreach (var sent in new[] { roomEcho, staffNotify })
        {
            var payload = ReadHubPayload(sent);
            Assert.Equal(confirmedId, payload.GetProperty("id").GetInt32());
            Assert.Equal("cust-1", payload.GetProperty("roomId").GetString());
            Assert.Equal("Shop trả lời", payload.GetProperty("message").GetString());
            Assert.True(payload.GetProperty("isFromAdmin").GetBoolean());
        }
    }

    [Fact]
    public async Task Send_Http_InvalidPayloadOrCustomerPrincipal_Rejected_WithNoPersistenceOrBroadcast()
    {
        await using var env = await CreateEnvAsync();
        await SeedMessagesAsync(env);
        var adminController = CreateController(env.Db, env.Hub, CreatePrincipal("admin-1", "admin@test.local", "Admin"));
        var initialCount = await env.Db.ChatMessages.AsNoTracking().CountAsync();

        foreach (var badMessage in new[] { "", "   ", null!, new string('a', 2001) })
        {
            var result = await InvokeActionAsync(adminController, "Send", "cust-1", badMessage);
            Assert.IsType<BadRequestObjectResult>(result);
        }
        var emptyRoom = await InvokeActionAsync(adminController, "Send", "  ", "hop le");
        Assert.IsType<BadRequestObjectResult>(emptyRoom);
        Assert.Equal(initialCount, await env.Db.ChatMessages.AsNoTracking().CountAsync());
        Assert.Empty(env.Hub.Recording.Sent);

        var customerController = CreateController(env.Db, env.Hub, CreatePrincipal("cust-1", "cust1@test.local", "Customer"));
        var forbidden = await InvokeActionAsync(customerController, "Send", "cust-1", "Tin xâm phạm");
        Assert.IsType<ForbidResult>(forbidden);
        Assert.Equal(initialCount, await env.Db.ChatMessages.AsNoTracking().CountAsync());
        Assert.Empty(env.Hub.Recording.Sent);
    }

    [Fact]
    public async Task Hub_MarkRead_AsStaff_ReturnsServerUnreadAndBroadcastsSameContractAsHttp()
    {
        await using var env = await CreateEnvAsync();
        await SeedMessagesAsync(env);
        var hubClients = new RecordingHubClients();
        var hub = new ChatHub(env.Db)
        {
            Context = new FakeHubCallerContext("conn-msg008", "admin-1", CreatePrincipal("admin-1", "admin@test.local", "Admin")),
            Clients = hubClients,
            Groups = new NoopGroupManager()
        };

        var result = await hub.MarkRead("cust-1");

        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(result));
        var root = doc.RootElement;
        Assert.Equal("cust-1", root.GetProperty("roomId").GetString());
        Assert.Equal(0, root.GetProperty("unread").GetInt32());
        Assert.True(root.GetProperty("byStaff").GetBoolean());

        var room1 = await env.Db.ChatMessages.AsNoTracking().Where(m => m.RoomId == "cust-1").ToListAsync();
        Assert.All(room1.Where(m => !m.IsFromAdmin), m => Assert.True(m.IsRead));
        Assert.False(room1.Single(m => m.IsFromAdmin).IsRead);
        Assert.False((await env.Db.ChatMessages.AsNoTracking()
            .SingleAsync(m => m.RoomId == "cust-2")).IsRead);

        var broadcast = Assert.Single(hubClients.Sent, s => s.Method == "ChatRead");
        Assert.Equal("Group:Staff", broadcast.Target);
        var payload = ReadHubPayload(broadcast);
        Assert.Equal("cust-1", payload.GetProperty("roomId").GetString());
        Assert.Equal(0, payload.GetProperty("unread").GetInt32());
        Assert.True(payload.GetProperty("byStaff").GetBoolean());
    }

    [Fact]
    public void AdminChatView_UsesCsrfProtectedHttpFallbacks_ForMarkReadAndSend_WhenSignalRDegraded()
    {
        var view = File.ReadAllText(ResolveRepoFile("TaiNgheVN.Web", "Areas", "Admin", "Views", "Chat", "Index.cshtml"));

        // CSRF token source must exist for POST fetch fallbacks (layout renders #adminCsrf).
        Assert.Contains("RequestVerificationToken", view);
        Assert.Contains("__RequestVerificationToken", view);

        // Server-confirmed mark-read HTTP fallback updates badge from server unread.
        var markHttpStart = view.IndexOf("function markReadHttp", StringComparison.Ordinal);
        Assert.True(markHttpStart >= 0, "Admin chat view must define markReadHttp HTTP fallback.");
        var markHttpEnd = view.IndexOf("function markRoomRead", markHttpStart, StringComparison.Ordinal);
        Assert.True(markHttpEnd > markHttpStart, "markReadHttp must be followed by markRoomRead.");
        var markHttpBlock = view.Substring(markHttpStart, markHttpEnd - markHttpStart);
        Assert.Contains("/Admin/Chat/MarkRead", markHttpBlock);
        Assert.Contains("POST", markHttpBlock);
        Assert.Contains("RequestVerificationToken", markHttpBlock);
        Assert.Contains("unread", markHttpBlock);
        Assert.Contains("setRoomUnread", markHttpBlock);

        // Unified read marker chooses hub when connected, HTTP otherwise.
        var markRoomEnd = view.IndexOf("var CONNECTED_STATE", markHttpEnd, StringComparison.Ordinal);
        if (markRoomEnd < 0) markRoomEnd = view.IndexOf("function joinRoom", markHttpEnd, StringComparison.Ordinal);
        Assert.True(markRoomEnd > markHttpEnd, "markRoomRead must be terminated before connection setup.");
        var markRoomBlock = view.Substring(markHttpEnd, markRoomEnd - markHttpEnd);
        Assert.Contains("markReadHttp", markRoomBlock);
        Assert.Contains("MarkRead", markRoomBlock);

        // Degraded startup path marks the opened room read even before/without SignalR.
        Assert.Contains("markRoomRead()", view);

        // Send fallback uses CSRF-protected HTTP POST and still keeps SignalR SendMessage primary.
        var sendStart = view.IndexOf("function send()", StringComparison.Ordinal);
        Assert.True(sendStart >= 0, "Admin chat view must define send().");
        var sendEnd = view.IndexOf("document.getElementById('adminChatSend')", sendStart, StringComparison.Ordinal);
        Assert.True(sendEnd > sendStart, "send() must be terminated by send button registration.");
        var sendBlock = view.Substring(sendStart, sendEnd - sendStart);
        Assert.Contains("/Admin/Chat/Send", sendBlock);
        Assert.Contains("RequestVerificationToken", sendBlock);
        Assert.Contains("conn.invoke('SendMessage'", sendBlock);
        Assert.Contains("message=", sendBlock);
        Assert.Contains(".id", sendBlock);
        Assert.Contains("inp.value = ''", sendBlock);

        // Polling fallback must mark read when it pulls new messages instead of only appending them.
        var pollStart = view.IndexOf("// Poll dự phòng", StringComparison.Ordinal);
        Assert.True(pollStart >= 0, "Admin chat view must keep polling fallback.");
        var pollBlock = view.Substring(pollStart);
        Assert.Contains("Messages?room=", pollBlock);
        Assert.Contains("markRoomRead", pollBlock);

        // Existing contracts preserved: MSG-001 staff-only ChatRead handler and XSS escaping.
        Assert.Contains("d.byStaff !== true", view);
        Assert.Contains("esc(m.message)", view);
        Assert.DoesNotContain("setRoomUnread(d.roomId, 0)", view);
    }
}

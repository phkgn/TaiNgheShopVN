using System.Reflection;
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
/// Regression tests for ISSUE-MSG-005:
/// Chat send failures must not be silently dropped or shown as sent.
/// - ChatHub.SendMessage rejects empty/too-long messages with HubException and returns the persisted payload id.
/// - Customer widget keeps a pending bubble, reconciles it with the server confirmation id/time,
///   and rolls back + restores input + re-enables send on failure.
/// - Admin chat only clears input after the server confirms the persisted id, validates input client-side,
///   re-enables the send button and displays errors.
/// </summary>
public class AuditFix_ISSUE_MSG_005_Tests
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

    private sealed class HubEnv : IAsyncDisposable
    {
        public required SqliteConnection Connection { get; init; }
        public required AppDbContext Db { get; init; }
        public RecordingHubClients Clients { get; } = new();
        public RecordingGroupManager Groups { get; } = new();

        public ChatHub CreateHub(string userId, string? userName, params string[] roles)
        {
            var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, userId) };
            if (!string.IsNullOrEmpty(userName))
                claims.Add(new Claim(ClaimTypes.Name, userName));
            claims.AddRange(roles.Select(r => new Claim(ClaimTypes.Role, r)));
            var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, "TestAuth"));
            return new ChatHub(Db)
            {
                Context = new FakeHubCallerContext("conn-msg005", userId, principal),
                Clients = Clients,
                Groups = Groups
            };
        }

        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
            await Connection.DisposeAsync();
        }
    }

    private static async Task<HubEnv> CreateEnvAsync()
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(connection)
            .Options;
        var db = new AppDbContext(options);
        await db.Database.MigrateAsync();
        return new HubEnv { Connection = connection, Db = db };
    }

    private static async Task<AppUser> SeedUserAsync(HubEnv env, string id, string fullName)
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
        env.Db.Users.Add(user);
        await env.Db.SaveChangesAsync();
        return user;
    }

    /// <summary>
    /// Invokes SendMessage through reflection so this red test compiles against the baseline
    /// void Task signature while asserting the fixed contract returns a confirmation payload.
    /// </summary>
    private static async Task<object?> InvokeSendMessageAsync(ChatHub hub, string roomId, string? message)
    {
        var method = typeof(ChatHub).GetMethod(nameof(ChatHub.SendMessage), BindingFlags.Public | BindingFlags.Instance)
            ?? throw new InvalidOperationException("ChatHub.SendMessage not found.");
        var task = (Task)(method.Invoke(hub, new object?[] { roomId, message })
            ?? throw new InvalidOperationException("SendMessage did not return a Task."));
        await task;
        if (!method.ReturnType.IsGenericType) return null;
        var resultProperty = method.ReturnType.GetProperty("Result");
        return resultProperty?.GetValue(task);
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
    public async Task SendMessage_EmptyOrWhitespace_ThrowsHubException_AndPersistsOrBroadcastsNothing()
    {
        await using var env = await CreateEnvAsync();
        await SeedUserAsync(env, "cust-1", "Khách Một");
        var hub = env.CreateHub("cust-1", "cust-1@test.local", "Customer");

        foreach (var invalid in new[] { "", "   ", "\t \n" })
        {
            var ex = await Assert.ThrowsAsync<HubException>(() => hub.SendMessage("", invalid));
            Assert.False(string.IsNullOrWhiteSpace(ex.Message), "Rejected send must carry a clear error message.");
        }

        var nullEx = await Assert.ThrowsAsync<HubException>(() => hub.SendMessage("", null!));
        Assert.False(string.IsNullOrWhiteSpace(nullEx.Message));

        Assert.Equal(0, await env.Db.ChatMessages.CountAsync());
        Assert.Empty(env.Clients.Sent);
    }

    [Fact]
    public async Task SendMessage_LongerThan2000Chars_ThrowsHubException_AndPersistsOrBroadcastsNothing()
    {
        await using var env = await CreateEnvAsync();
        await SeedUserAsync(env, "cust-1", "Khách Một");
        var hub = env.CreateHub("cust-1", "cust-1@test.local", "Customer");

        var tooLong = new string('a', 2001);
        var ex = await Assert.ThrowsAsync<HubException>(() => hub.SendMessage("", tooLong));
        Assert.False(string.IsNullOrWhiteSpace(ex.Message), "Rejected send must carry a clear error message.");
        Assert.Contains("2000", ex.Message);

        Assert.Equal(0, await env.Db.ChatMessages.CountAsync());
        Assert.Empty(env.Clients.Sent);
    }

    [Fact]
    public async Task SendMessage_ValidMessage_TrimsPersistsBroadcasts_AndReturnsConfirmedPayload()
    {
        await using var env = await CreateEnvAsync();
        var customer = await SeedUserAsync(env, "cust-1", "Khách Một");
        var hub = env.CreateHub("cust-1", "cust-1@test.local", "Customer");

        var result = await InvokeSendMessageAsync(hub, "", "  Xin chào shop  ");
        Assert.NotNull(result);

        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(result));
        var root = doc.RootElement;
        var confirmedId = root.GetProperty("id").GetInt32();
        Assert.True(confirmedId > 0, "SendMessage must return the persisted message id.");
        Assert.Equal("cust-1", root.GetProperty("roomId").GetString());
        Assert.Equal("Khách Một", root.GetProperty("senderName").GetString());
        Assert.False(root.GetProperty("isFromAdmin").GetBoolean());
        Assert.Equal("Xin chào shop", root.GetProperty("message").GetString());
        Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("time").GetString()));

        var saved = await env.Db.ChatMessages.AsNoTracking().SingleAsync();
        Assert.Equal(confirmedId, saved.Id);
        Assert.Equal(customer.Id, saved.RoomId);
        Assert.Equal(customer.Id, saved.SenderId);
        Assert.Equal("Khách Một", saved.SenderName);
        Assert.False(saved.IsFromAdmin);
        Assert.Equal("Xin chào shop", saved.Message);
        Assert.False(saved.IsRead);

        var roomEcho = Assert.Single(env.Clients.Sent, s => s.Method == "ReceiveMessage");
        Assert.Equal("Group:room:cust-1", roomEcho.Target);
        var staffNotify = Assert.Single(env.Clients.Sent, s => s.Method == "ChatNotify");
        Assert.Equal("Group:Staff", staffNotify.Target);
        foreach (var sent in new[] { roomEcho, staffNotify })
        {
            using var payloadDoc = JsonDocument.Parse(JsonSerializer.Serialize(sent.Args[0]));
            Assert.Equal(confirmedId, payloadDoc.RootElement.GetProperty("id").GetInt32());
            Assert.Equal("Xin chào shop", payloadDoc.RootElement.GetProperty("message").GetString());
        }
    }

    [Fact]
    public async Task SendMessage_MessageOfExactly2000Chars_IsAccepted()
    {
        await using var env = await CreateEnvAsync();
        await SeedUserAsync(env, "cust-1", "Khách Một");
        var hub = env.CreateHub("cust-1", "cust-1@test.local", "Customer");

        var boundary = new string('b', 2000);
        var result = await InvokeSendMessageAsync(hub, "", boundary);
        Assert.NotNull(result);

        var saved = await env.Db.ChatMessages.AsNoTracking().SingleAsync();
        Assert.Equal(2000, saved.Message.Length);
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(result));
        Assert.Equal(saved.Id, doc.RootElement.GetProperty("id").GetInt32());
    }

    [Fact]
    public async Task SendMessage_CustomerToOtherUsersRoom_StillRejectedWithForbidden_AndPersistsNothing()
    {
        await using var env = await CreateEnvAsync();
        await SeedUserAsync(env, "cust-1", "Khách Một");
        await SeedUserAsync(env, "cust-2", "Khách Hai");
        var hub = env.CreateHub("cust-1", "cust-1@test.local", "Customer");

        var ex = await Assert.ThrowsAsync<HubException>(() => hub.SendMessage("cust-2", "Tin xâm phạm"));
        Assert.Contains("Forbidden", ex.Message, StringComparison.OrdinalIgnoreCase);

        Assert.Equal(0, await env.Db.ChatMessages.CountAsync());
        Assert.Empty(env.Clients.Sent);
    }

    [Fact]
    public async Task SendMessage_StaffToCustomerRoom_ReturnsConfirmedPayload_AndFlagsAdminMessage()
    {
        await using var env = await CreateEnvAsync();
        await SeedUserAsync(env, "cust-1", "Khách Một");
        await SeedUserAsync(env, "admin-1", "Quản Trị");
        var hub = env.CreateHub("admin-1", "admin-1@test.local", "Admin");

        var result = await InvokeSendMessageAsync(hub, "cust-1", " Shop đã nhận tin ");
        Assert.NotNull(result);

        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(result));
        var root = doc.RootElement;
        Assert.Equal("cust-1", root.GetProperty("roomId").GetString());
        Assert.True(root.GetProperty("isFromAdmin").GetBoolean());
        Assert.Equal("Shop đã nhận tin", root.GetProperty("message").GetString());
        var confirmedId = root.GetProperty("id").GetInt32();

        var saved = await env.Db.ChatMessages.AsNoTracking().SingleAsync();
        Assert.Equal(confirmedId, saved.Id);
        Assert.True(saved.IsFromAdmin);
        Assert.Equal("cust-1", saved.RoomId);
        Assert.Equal("admin-1", saved.SenderId);
    }

    [Fact]
    public void CustomerChatScript_UsesPendingReconcileRollbackAndNeverSwallowsSendFailure()
    {
        var js = File.ReadAllText(ResolveRepoFile("TaiNgheVN.Web", "wwwroot", "js", "chat.js"));

        var sendStart = js.IndexOf("function send", StringComparison.Ordinal);
        Assert.True(sendStart >= 0, "chat.js must define send().");
        var sendEnd = js.IndexOf("document.getElementById('chatSend')", sendStart, StringComparison.Ordinal);
        Assert.True(sendEnd > sendStart, "send() must be terminated by the send button registration.");
        var sendBlock = js.Substring(sendStart, sendEnd - sendStart);

        // The baseline swallowed invoke rejections with .catch(function () {}); failures must surface.
        Assert.DoesNotContain("catch(function () {})", sendBlock.Replace(" ", ""));
        Assert.DoesNotContain("catch(function(){})", sendBlock.Replace(" ", ""));

        // Client-side validation mirrors the hub limit and keeps input on invalid content.
        Assert.Contains("2000", sendBlock);
        Assert.Contains("showToast", sendBlock);

        // Connectivity must be checked BEFORE showing a pending optimistic bubble or clearing the input.
        var connectedCheck = sendBlock.IndexOf("isConnected()", StringComparison.Ordinal);
        var optimisticRender = sendBlock.IndexOf("render(", StringComparison.Ordinal);
        var clearInput = sendBlock.IndexOf("input.value = ''", StringComparison.Ordinal);
        Assert.True(connectedCheck >= 0, "Customer send must check the connection before optimistic UI.");
        Assert.True(optimisticRender > connectedCheck, "Disconnected send must return before rendering an optimistic message.");
        Assert.True(clearInput > connectedCheck, "Disconnected send must return before clearing the input.");

        // Optimistic message must be pending (not falsely shown as sent) and reconciled from server confirmation.
        Assert.Contains("Đang gửi", sendBlock);
        Assert.Contains(".id", sendBlock);

        // Failure must rollback the optimistic bubble, restore the text for retry, re-enable the button and toast.
        Assert.Contains("removeChild", sendBlock);
        Assert.Contains("input.value = v", sendBlock);
        Assert.Contains("disabled = true", sendBlock);
        Assert.Contains("disabled = false", sendBlock);

        // Existing MSG-004/MSG-001 guarantees stay intact: no raw HTML, textContent rendering preserved.
        Assert.DoesNotContain("innerHTML", js);
        Assert.Contains("textContent = m.message", js);
    }

    [Fact]
    public void AdminChatView_SendClearsInputOnlyAfterConfirmedId_ReenablesButtonAndValidates()
    {
        var view = File.ReadAllText(ResolveRepoFile("TaiNgheVN.Web", "Areas", "Admin", "Views", "Chat", "Index.cshtml"));

        var sendStart = view.IndexOf("function send()", StringComparison.Ordinal);
        Assert.True(sendStart >= 0, "Admin chat view must define send().");
        var sendEnd = view.IndexOf("document.getElementById('adminChatSend')", sendStart, StringComparison.Ordinal);
        Assert.True(sendEnd > sendStart, "Admin send() must be terminated by the send button registration.");
        var sendBlock = view.Substring(sendStart, sendEnd - sendStart);

        // Client-side validation mirrors the hub limit and surfaces feedback instead of silently dropping.
        Assert.Contains("2000", sendBlock);
        Assert.Contains("showToast", sendBlock);

        // Input must only be cleared after the hub confirms a persisted message id.
        var idCheck = sendBlock.IndexOf("res.id", StringComparison.Ordinal);
        var clearInput = sendBlock.IndexOf("inp.value = ''", StringComparison.Ordinal);
        Assert.True(idCheck >= 0, "Admin send must verify the server-confirmed message id before clearing input.");
        Assert.True(clearInput > idCheck, "Admin input must not be cleared before server confirmation.");

        // Button must be disabled while sending and re-enabled on both success and failure paths.
        Assert.Contains("disabled = true", sendBlock);
        Assert.Contains("disabled = false", sendBlock);

        // Rejection handler must report an error rather than swallow it.
        var rejectStart = sendBlock.IndexOf("function ()", sendBlock.IndexOf("conn.invoke('SendMessage'", StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.True(rejectStart >= 0, "Admin send must register a rejection handler for SendMessage.");
        var rejectBlock = sendBlock.Substring(rejectStart);
        Assert.Contains("showToast", rejectBlock);
        Assert.Contains("disabled = false", rejectBlock);

        // Existing XSS escaping helper stays in use on admin message rendering.
        Assert.Contains("esc(", view);
    }
}
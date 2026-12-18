using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Web.Controllers;
using TaiNgheVN.Web.Hubs;

namespace TaiNgheVN.Tests;

/// <summary>
/// Regression tests for ISSUE-MSG-004:
/// The customer chat widget must initialize its unread badge from persisted DB state
/// (admin messages with IsRead == false) on page load, keep the backend History contract
/// authoritative, and preserve read-state / XSS behavior from ISSUE-MSG-001.
/// </summary>
public class AuditFix_ISSUE_MSG_004_Tests
{
    private sealed class TestEnv : IAsyncDisposable
    {
        public required SqliteConnection Connection { get; init; }
        public required ServiceProvider RootServices { get; init; }
        public required IServiceScope Scope { get; init; }
        public required AppDbContext Db { get; init; }
        public required IServiceProvider Services { get; init; }

        public AppDbContext CreateRequestDbContext()
        {
            var options = new DbContextOptionsBuilder<AppDbContext>()
                .UseSqlite(Connection)
                .Options;
            return new AppDbContext(options);
        }

        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
            Scope.Dispose();
            await RootServices.DisposeAsync();
            await Connection.DisposeAsync();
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

    private static async Task<TestEnv> CreateEnvAsync()
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<AppDbContext>(o => o.UseSqlite(connection));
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

        var root = services.BuildServiceProvider();
        var scope = root.CreateScope();
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<AppDbContext>();
        await db.Database.MigrateAsync();

        // FK-valid sender used by seeded admin chat messages (ISSUE-MSG-011).
        if (!await db.Users.AnyAsync(u => u.Id == "admin-1"))
        {
            db.Users.Add(new AppUser
            {
                Id = "admin-1",
                UserName = "admin-1@msg004.test.local",
                NormalizedUserName = "ADMIN-1@MSG004.TEST.LOCAL",
                Email = "admin-1@msg004.test.local",
                NormalizedEmail = "ADMIN-1@MSG004.TEST.LOCAL",
                EmailConfirmed = true,
                FullName = "Admin",
                SecurityStamp = Guid.NewGuid().ToString("N"),
                ConcurrencyStamp = Guid.NewGuid().ToString("N")
            });
            await db.SaveChangesAsync();
        }

        return new TestEnv
        {
            Connection = connection,
            RootServices = root,
            Scope = scope,
            Db = db,
            Services = sp
        };
    }

    private static async Task<AppUser> CreateUserAsync(TestEnv env, string email, string fullName)
    {
        var user = new AppUser
        {
            Id = Guid.NewGuid().ToString("N"),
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

    private static ClaimsPrincipal CreatePrincipal(AppUser user, params string[] roles)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, user.Id),
            new(ClaimTypes.Name, user.Email ?? user.UserName ?? "customer")
        };
        claims.AddRange(roles.Select(r => new Claim(ClaimTypes.Role, r)));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "TestAuth"));
    }

    private static async Task<ChatMessage> AddMessageAsync(
        TestEnv env,
        string roomId,
        string senderId,
        string senderName,
        bool isFromAdmin,
        string message,
        bool isRead)
    {
        var entity = new ChatMessage
        {
            RoomId = roomId,
            SenderId = senderId,
            SenderName = senderName,
            IsFromAdmin = isFromAdmin,
            Message = message,
            IsRead = isRead,
            SentAt = DateTime.UtcNow
        };
        env.Db.ChatMessages.Add(entity);
        await env.Db.SaveChangesAsync();
        return entity;
    }

    private static async Task<JsonElement> GetHistoryJsonAsync(TestEnv env, AppUser user, params string[] roles)
    {
        await using var requestDb = env.CreateRequestDbContext();
        var http = new DefaultHttpContext { User = CreatePrincipal(user, roles) };
        var controller = new ChatController(
            requestDb,
            env.Services.GetRequiredService<UserManager<AppUser>>())
        {
            ControllerContext = new ControllerContext { HttpContext = http }
        };

        var result = await controller.History();
        var json = Assert.IsType<JsonResult>(result);
        Assert.NotNull(json.Value);

        // Mirror MVC's JsonResult serialization defaults (camelCase property names).
        var payload = JsonSerializer.Serialize(json.Value, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        using var doc = JsonDocument.Parse(payload);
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
    public async Task History_ReturnsPersistedUnreadCountAndIsRead_ForCurrentCustomerRoomOnly()
    {
        await using var env = await CreateEnvAsync();
        var customer = await CreateUserAsync(env, "msg004-cust1@test.local", "Khách Một");
        var otherCustomer = await CreateUserAsync(env, "msg004-cust2@test.local", "Khách Hai");

        await AddMessageAsync(env, customer.Id, "admin-1", "Admin", isFromAdmin: true,
            message: "Admin trả lời 1", isRead: false);
        await AddMessageAsync(env, customer.Id, "admin-1", "Admin", isFromAdmin: true,
            message: "Admin trả lời 2", isRead: false);
        await AddMessageAsync(env, customer.Id, "admin-1", "Admin", isFromAdmin: true,
            message: "Admin trả lời cũ", isRead: true);
        await AddMessageAsync(env, customer.Id, customer.Id, customer.FullName, isFromAdmin: false,
            message: "Khách hỏi", isRead: false);
        await AddMessageAsync(env, otherCustomer.Id, "admin-1", "Admin", isFromAdmin: true,
            message: "Tin phòng khác", isRead: false);

        var root = await GetHistoryJsonAsync(env, customer);

        Assert.Equal(JsonValueKind.Object, root.ValueKind);
        Assert.Equal(2, root.GetProperty("unreadCount").GetInt32());

        var messages = root.GetProperty("messages");
        Assert.Equal(JsonValueKind.Array, messages.ValueKind);
        Assert.Equal(4, messages.GetArrayLength());

        var items = messages.EnumerateArray().ToList();
        var ids = items.Select(m => m.GetProperty("id").GetInt32()).ToList();
        Assert.Equal(ids.OrderBy(x => x).ToList(), ids);

        foreach (var item in items)
        {
            Assert.True(item.TryGetProperty("isRead", out var isRead),
                "History message must expose persisted isRead.");
            Assert.True(item.TryGetProperty("isFromAdmin", out _),
                "History message must expose isFromAdmin.");
            Assert.True(isRead.ValueKind is JsonValueKind.True or JsonValueKind.False,
                "isRead must be a JSON boolean.");
        }

        var byMessage = items.ToDictionary(
            m => m.GetProperty("message").GetString()!,
            m => m);

        Assert.DoesNotContain("Tin phòng khác", byMessage.Keys);
        Assert.False(byMessage["Admin trả lời 1"].GetProperty("isRead").GetBoolean());
        Assert.False(byMessage["Admin trả lời 2"].GetProperty("isRead").GetBoolean());
        Assert.True(byMessage["Admin trả lời cũ"].GetProperty("isRead").GetBoolean());
        Assert.False(byMessage["Khách hỏi"].GetProperty("isRead").GetBoolean());
        Assert.True(byMessage["Khách hỏi"].GetProperty("isMine").GetBoolean());
        Assert.True(byMessage["Admin trả lời 1"].GetProperty("isFromAdmin").GetBoolean());
    }

    [Fact]
    public async Task History_UnreadCount_IsAuthoritativeEvenWhenUnreadAdminMessageIsOutsideLatest200()
    {
        await using var env = await CreateEnvAsync();
        var customer = await CreateUserAsync(env, "msg004-window@test.local", "Khách Cửa Sổ");

        // Oldest message: unread admin reply.
        await AddMessageAsync(env, customer.Id, "admin-1", "Admin", isFromAdmin: true,
            message: "Admin unread cũ", isRead: false);

        // 200 newer customer messages push the admin reply outside Take(200).
        for (var i = 1; i <= 200; i++)
        {
            env.Db.ChatMessages.Add(new ChatMessage
            {
                RoomId = customer.Id,
                SenderId = customer.Id,
                SenderName = customer.FullName,
                IsFromAdmin = false,
                Message = $"Khách gửi {i}",
                IsRead = true,
                SentAt = DateTime.UtcNow
            });
        }
        await env.Db.SaveChangesAsync();

        var root = await GetHistoryJsonAsync(env, customer);

        Assert.Equal(JsonValueKind.Object, root.ValueKind);
        Assert.Equal(1, root.GetProperty("unreadCount").GetInt32());
        var messages = root.GetProperty("messages");
        Assert.Equal(200, messages.GetArrayLength());
        Assert.DoesNotContain(messages.EnumerateArray(), m => m.GetProperty("isFromAdmin").GetBoolean());
    }

    [Fact]
    public async Task CustomerMarkRead_ThenHistoryReportsZeroUnread_AndOnlyOwnAdminMessagesAreRead()
    {
        await using var env = await CreateEnvAsync();
        var customer = await CreateUserAsync(env, "msg004-mark@test.local", "Khách Đọc");
        var otherCustomer = await CreateUserAsync(env, "msg004-other@test.local", "Khách Khác");

        await AddMessageAsync(env, customer.Id, "admin-1", "Admin", isFromAdmin: true,
            message: "Admin 1", isRead: false);
        await AddMessageAsync(env, customer.Id, "admin-1", "Admin", isFromAdmin: true,
            message: "Admin 2", isRead: false);
        await AddMessageAsync(env, customer.Id, customer.Id, customer.FullName, isFromAdmin: false,
            message: "Khách gửi", isRead: false);
        await AddMessageAsync(env, otherCustomer.Id, "admin-1", "Admin", isFromAdmin: true,
            message: "Admin phòng khác", isRead: false);

        var principal = CreatePrincipal(customer, "Customer");
        var hub = new ChatHub(env.Db)
        {
            Context = new FakeHubCallerContext("conn-msg004", customer.Id, principal)
        };

        // Customer opens the chat panel -> chat.js invokes MarkRead. ISSUE-MSG-001 ensured
        // this only marks admin messages in the caller's own room read.
        await hub.MarkRead("");

        var ownHistory = await GetHistoryJsonAsync(env, customer, "Customer");
        Assert.Equal(0, ownHistory.GetProperty("unreadCount").GetInt32());
        var ownMessages = ownHistory.GetProperty("messages").EnumerateArray().ToList();
        Assert.All(ownMessages.Where(m => m.GetProperty("isFromAdmin").GetBoolean()),
            m => Assert.True(m.GetProperty("isRead").GetBoolean()));
        var customerMessage = Assert.Single(ownMessages, m => !m.GetProperty("isFromAdmin").GetBoolean());
        Assert.False(customerMessage.GetProperty("isRead").GetBoolean());

        var otherHistory = await GetHistoryJsonAsync(env, otherCustomer, "Customer");
        Assert.Equal(1, otherHistory.GetProperty("unreadCount").GetInt32());
    }

    [Fact]
    public async Task History_WithoutSignedInUser_ReturnsUnauthorized()
    {
        await using var env = await CreateEnvAsync();
        await using var requestDb = env.CreateRequestDbContext();
        var http = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity()) };
        var controller = new ChatController(
            requestDb,
            env.Services.GetRequiredService<UserManager<AppUser>>())
        {
            ControllerContext = new ControllerContext { HttpContext = http }
        };

        var result = await controller.History();

        Assert.IsType<UnauthorizedResult>(result);
    }

    [Fact]
    public void ChatWidgetScript_InitializesUnreadFromPersistedHistory_AndPreservesReadAndXssSemantics()
    {
        var js = File.ReadAllText(ResolveRepoFile("TaiNgheVN.Web", "wwwroot", "js", "chat.js"));

        // History response contract consumed by the widget: authoritative unreadCount + per-message read state.
        Assert.Contains("unreadCount", js);
        Assert.Contains("isRead", js);
        Assert.Contains("historyMessages", js);
        Assert.Contains("historyUnread", js);

        // Initial history load must initialize the badge (not only realtime messages).
        var initialStart = js.IndexOf("fetchHistory().then", StringComparison.Ordinal);
        Assert.True(initialStart >= 0, "chat.js must load initial history.");
        var initialEnd = js.IndexOf("function startConn", initialStart, StringComparison.Ordinal);
        Assert.True(initialEnd > initialStart, "Initial history handler must be followed by startConn.");
        var initialBlock = js.Substring(initialStart, initialEnd - initialStart);
        Assert.Contains("historyUnread", initialBlock);
        Assert.Contains("unread", initialBlock);
        Assert.Contains("setBadge", initialBlock);
        Assert.Contains("startConn", initialBlock);

        // Opening the panel clears the badge and marks messages read (persisted read-state semantics).
        var toggleStart = js.IndexOf("function toggle", StringComparison.Ordinal);
        Assert.True(toggleStart >= 0, "chat.js must define toggle.");
        var toggleEnd = js.IndexOf("fab.addEventListener", toggleStart, StringComparison.Ordinal);
        Assert.True(toggleEnd > toggleStart, "toggle function must be terminated by listener registration.");
        var toggleBlock = js.Substring(toggleStart, toggleEnd - toggleStart);
        Assert.Contains("unread = 0", toggleBlock);
        Assert.Contains("setBadge", toggleBlock);
        Assert.Contains("markRead", toggleBlock);

        // Missed mark-read while SignalR was still connecting must be retried once connected.
        Assert.Contains("pendingRead", js);
        Assert.Contains("onreconnected", js);

        // Polling fallback must consume the same History response contract.
        var pollStart = js.IndexOf("// Polling dự phòng", StringComparison.Ordinal);
        Assert.True(pollStart >= 0, "chat.js must keep the polling fallback.");
        var pollBlock = js.Substring(pollStart);
        Assert.Contains("historyMessages", pollBlock);
        Assert.Contains("setBadge", pollBlock);

        // XSS: message content is still rendered through textContent, never raw HTML.
        Assert.Contains("textContent = m.message", js);
        Assert.DoesNotContain("innerHTML", js);
    }
}

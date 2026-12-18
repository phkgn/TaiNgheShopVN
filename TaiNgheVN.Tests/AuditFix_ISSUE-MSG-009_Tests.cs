using System.Collections;
using System.Reflection;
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
using AdminChatController = TaiNgheVN.Web.Areas.Admin.Controllers.ChatController;

namespace TaiNgheVN.Tests;

/// <summary>
/// Regression tests for ISSUE-MSG-009:
/// chat history / room lists must be explicitly paginated with bounded contracts instead of
/// silently truncating at Take(50) / Take(200), while preserving ascending order, cursor/polling
/// semantics, authoritative unread counts (MSG-001/004/005/008) and room ownership / XSS guards.
/// </summary>
public class AuditFix_ISSUE_MSG_009_Tests
{
    private sealed class NoopHubClients : IHubCallerClients, IHubClients
    {
        private sealed class Proxy : IClientProxy
        {
            public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default)
                => Task.CompletedTask;
        }

        private static readonly IClientProxy SharedProxy = new Proxy();
        public IClientProxy Caller => SharedProxy;
        public IClientProxy Others => SharedProxy;
        public IClientProxy All => SharedProxy;
        public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => SharedProxy;
        public IClientProxy Client(string connectionId) => SharedProxy;
        public IClientProxy Clients(IReadOnlyList<string> connectionIds) => SharedProxy;
        public IClientProxy Group(string groupName) => SharedProxy;
        public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => SharedProxy;
        public IClientProxy Groups(IReadOnlyList<string> groupNames) => SharedProxy;
        public IClientProxy User(string userId) => SharedProxy;
        public IClientProxy Users(IReadOnlyList<string> userIds) => SharedProxy;
        public IClientProxy OthersInGroup(string groupName) => SharedProxy;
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
        public IHubClients Clients { get; } = new NoopHubClients();
        public IGroupManager Groups { get; } = new NoopGroupManager();
    }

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

    private static async Task<TestEnv> CreateEnvAsync()
    {
        // DB-011 guard: build the SQLite schema through the real EF migration pipeline.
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

        return new TestEnv
        {
            Connection = connection,
            RootServices = root,
            Scope = scope,
            Db = db,
            Services = sp
        };
    }

    private static async Task<AppUser> CreateUserAsync(TestEnv env, string id, string email, string fullName)
    {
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

    private static ClaimsPrincipal CreatePrincipal(string userId, params string[] roles)
    {
        var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, userId) };
        claims.AddRange(roles.Select(r => new Claim(ClaimTypes.Role, r)));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "TestAuth"));
    }

    private static async Task<IActionResult> InvokeActionAsync(
        object controller, string actionName, Dictionary<string, object?>? namedArgs = null)
    {
        var method = controller.GetType().GetMethod(actionName, BindingFlags.Public | BindingFlags.Instance);
        Assert.True(method is not null, $"Controller must expose action '{actionName}'.");
        namedArgs ??= new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);

        var parameters = method!.GetParameters();
        var values = new object?[parameters.Length];
        for (var i = 0; i < parameters.Length; i++)
        {
            var p = parameters[i];
            if (namedArgs.TryGetValue(p.Name!, out var supplied))
            {
                values[i] = supplied;
            }
            else if (p.HasDefaultValue)
            {
                values[i] = p.DefaultValue;
            }
            else
            {
                throw new InvalidOperationException(
                    $"Test invocation for '{actionName}' is missing required parameter '{p.Name}'.");
            }
        }

        var returned = method.Invoke(controller, values);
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

    private static List<int> MessageIds(JsonElement messages)
    {
        Assert.Equal(JsonValueKind.Array, messages.ValueKind);
        return messages.EnumerateArray().Select(m => m.GetProperty("id").GetInt32()).ToList();
    }

    private static async Task<JsonElement> GetCustomerHistoryAsync(
        TestEnv env, AppUser user, int? beforeId = null, int? limit = null)
    {
        await using var requestDb = env.CreateRequestDbContext();
        var controller = new ChatController(
            requestDb,
            env.Services.GetRequiredService<UserManager<AppUser>>())
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = CreatePrincipal(user.Id) }
            }
        };

        var result = await InvokeActionAsync(controller, "History", new Dictionary<string, object?>
        {
            ["beforeId"] = beforeId,
            ["limit"] = limit
        });
        return JsonOf(result);
    }

    private static AdminChatController CreateAdminController(TestEnv env, params string[] roles)
    {
        var controller = new AdminChatController(env.Db, new FakeHubContext())
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = CreatePrincipal("admin-1", roles) }
            }
        };
        return controller;
    }

    private static async Task<(IActionResult Result, AdminChatController Controller)> InvokeAdminIndexAsync(
        TestEnv env, string? room = null, string? q = null, int? page = null)
    {
        var controller = CreateAdminController(env, "Admin");
        var result = await InvokeActionAsync(controller, "Index", new Dictionary<string, object?>
        {
            ["room"] = room,
            ["q"] = q,
            ["page"] = page ?? 1
        });
        return (result, controller);
    }

    private static List<object> RoomsOf(Controller controller)
    {
        var rooms = controller.ViewData["Rooms"];
        Assert.NotNull(rooms);
        return Assert.IsAssignableFrom<IEnumerable>(rooms).Cast<object>().ToList();
    }

    private static object ReadProp(object item, string property)
    {
        var prop = item.GetType().GetProperty(property, BindingFlags.Public | BindingFlags.Instance);
        Assert.True(prop is not null, $"Expected property '{property}' on room item.");
        return prop!.GetValue(item)!;
    }

    private static async Task SeedRoomMessagesAsync(
        TestEnv env, string roomId, string senderId, string senderName,
        int count, DateTime startUtc)
    {
        for (var i = 1; i <= count; i++)
        {
            env.Db.ChatMessages.Add(new ChatMessage
            {
                RoomId = roomId,
                SenderId = senderId,
                SenderName = senderName,
                IsFromAdmin = false,
                Message = $"{roomId}-msg-{i}",
                IsRead = true,
                SentAt = startUtc.AddSeconds(i)
            });
        }
        await env.Db.SaveChangesAsync();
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
    public async Task CustomerHistory_IsExplicitlyPaginated_LatestDefaultAndBeforeIdWalkCoverAllMessagesAscending()
    {
        await using var env = await CreateEnvAsync();
        var customer = await CreateUserAsync(env, "msg009-cust", "msg009-cust@test.local", "Khách Chín");
        var other = await CreateUserAsync(env, "msg009-other", "msg009-other@test.local", "Khách Khác");
        await CreateUserAsync(env, "admin-1", "admin-1@msg009.test.local", "Admin");
        var now = new DateTime(2026, 12, 18, 2, 0, 0, DateTimeKind.Utc);

        // Oldest message is an unread admin reply (must remain authoritative unread even when paged out).
        env.Db.ChatMessages.Add(new ChatMessage
        {
            RoomId = customer.Id,
            SenderId = "admin-1",
            SenderName = "Admin",
            IsFromAdmin = true,
            Message = "Admin unread cũ",
            IsRead = false,
            SentAt = now
        });
        for (var i = 2; i <= 250; i++)
        {
            env.Db.ChatMessages.Add(new ChatMessage
            {
                RoomId = customer.Id,
                SenderId = customer.Id,
                SenderName = customer.FullName,
                IsFromAdmin = false,
                Message = $"Khách gửi {i}",
                IsRead = true,
                SentAt = now.AddSeconds(i)
            });
        }
        await env.Db.SaveChangesAsync();

        for (var i = 1; i <= 5; i++)
        {
            env.Db.ChatMessages.Add(new ChatMessage
            {
                RoomId = other.Id,
                SenderId = other.Id,
                SenderName = other.FullName,
                IsFromAdmin = false,
                Message = $"Phòng khác {i}",
                IsRead = false,
                SentAt = now.AddSeconds(1000 + i)
            });
        }
        await env.Db.SaveChangesAsync();

        var allCustomerIds = await env.Db.ChatMessages.AsNoTracking()
            .Where(m => m.RoomId == customer.Id).OrderBy(m => m.Id).Select(m => m.Id).ToListAsync();
        Assert.Equal(250, allCustomerIds.Count);

        // Default page must be explicit about its 200-message bound and report older data.
        var latest = await GetCustomerHistoryAsync(env, customer);
        Assert.Equal(JsonValueKind.Object, latest.ValueKind);
        Assert.True(latest.TryGetProperty("hasMore", out var hasMoreProp),
            "Customer History response must expose hasMore so the client never truncates silently.");
        Assert.True(hasMoreProp.GetBoolean());
        Assert.Equal(200, latest.GetProperty("limit").GetInt32());
        Assert.Equal(allCustomerIds[50], latest.GetProperty("oldestId").GetInt32());
        Assert.Equal(allCustomerIds[249], latest.GetProperty("newestId").GetInt32());
        Assert.Equal(1, latest.GetProperty("unreadCount").GetInt32());
        Assert.Equal(allCustomerIds.Skip(50).ToList(), MessageIds(latest.GetProperty("messages")));

        // Walk older pages with an explicit bounded limit; each page keeps ascending order and no gaps.
        var collected = new List<int>();
        int? beforeId = null;
        var pages = 0;
        while (true)
        {
            var page = await GetCustomerHistoryAsync(env, customer, beforeId: beforeId, limit: 50);
            Assert.Equal(JsonValueKind.Object, page.ValueKind);
            Assert.Equal(50, page.GetProperty("limit").GetInt32());
            Assert.Equal(1, page.GetProperty("unreadCount").GetInt32());

            var pageIds = MessageIds(page.GetProperty("messages"));
            Assert.NotEmpty(pageIds);
            Assert.Equal(pageIds.OrderBy(x => x).ToList(), pageIds);
            Assert.Equal(pageIds[0], page.GetProperty("oldestId").GetInt32());
            Assert.Equal(pageIds[^1], page.GetProperty("newestId").GetInt32());
            collected.AddRange(pageIds);

            var more = page.GetProperty("hasMore").GetBoolean();
            if (!more) break;
            beforeId = pageIds[0];
            pages++;
            Assert.True(pages < 10, "beforeId pagination must terminate.");
        }

        Assert.Equal(5, pages + 1);
        Assert.Equal(allCustomerIds, collected.OrderBy(x => x).ToList());
        Assert.DoesNotContain(collected, id => !allCustomerIds.Contains(id));

        // Oldest unread admin message is reachable via load-more and keeps its persisted read state.
        var oldestPage = await GetCustomerHistoryAsync(env, customer, beforeId: allCustomerIds[1], limit: 50);
        var oldestMessages = oldestPage.GetProperty("messages").EnumerateArray().ToList();
        Assert.Equal(allCustomerIds.Take(1).ToList(), MessageIds(oldestPage.GetProperty("messages")));
        Assert.False(oldestPage.GetProperty("hasMore").GetBoolean());
        Assert.False(oldestMessages[0].GetProperty("isRead").GetBoolean());
        Assert.True(oldestMessages[0].GetProperty("isFromAdmin").GetBoolean());
    }

    [Fact]
    public async Task CustomerHistory_EnforcesBoundedLimit_RejectsNonPositive_AndKeepsRoomOwnership()
    {
        await using var env = await CreateEnvAsync();
        var customer = await CreateUserAsync(env, "msg009-cap", "msg009-cap@test.local", "Khách Cap");
        var other = await CreateUserAsync(env, "msg009-other2", "msg009-other2@test.local", "Khách Khác");
        await SeedRoomMessagesAsync(env, customer.Id, customer.Id, customer.FullName, 250,
            new DateTime(2026, 12, 18, 3, 0, 0, DateTimeKind.Utc));
        await SeedRoomMessagesAsync(env, other.Id, other.Id, other.FullName, 5,
            new DateTime(2026, 12, 18, 4, 0, 0, DateTimeKind.Utc));

        // Oversized limit is capped at the explicit server maximum (200), never unbounded.
        var capped = await GetCustomerHistoryAsync(env, customer, limit: 9999);
        Assert.Equal(JsonValueKind.Object, capped.ValueKind);
        Assert.Equal(200, capped.GetProperty("limit").GetInt32());
        Assert.Equal(200, capped.GetProperty("messages").GetArrayLength());
        Assert.True(capped.GetProperty("hasMore").GetBoolean());

        // Non-positive limit is rejected explicitly instead of silently interpreted.
        await using var requestDb = env.CreateRequestDbContext();
        var controller = new ChatController(
            requestDb,
            env.Services.GetRequiredService<UserManager<AppUser>>())
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = CreatePrincipal(customer.Id) }
            }
        };
        var invalid = await InvokeActionAsync(controller, "History", new Dictionary<string, object?>
        {
            ["beforeId"] = null,
            ["limit"] = 0
        });
        var badRequest = Assert.IsType<BadRequestObjectResult>(invalid);
        Assert.NotNull(badRequest.Value);

        // Ownership: room is always derived from the signed-in user; beforeId cannot cross rooms.
        var otherRoomIds = await env.Db.ChatMessages.AsNoTracking()
            .Where(m => m.RoomId == other.Id).Select(m => m.Id).ToListAsync();
        var own = await GetCustomerHistoryAsync(env, customer, beforeId: otherRoomIds[^1], limit: 50);
        var ownIds = MessageIds(own.GetProperty("messages"));
        Assert.NotEmpty(ownIds);
        Assert.DoesNotContain(ownIds, id => otherRoomIds.Contains(id));
        Assert.All(ownIds, id => Assert.True(id < otherRoomIds[0]));
        // beforeId is a hard cursor (<), so using the smallest own id yields no items.
        var none = await GetCustomerHistoryAsync(env, customer, beforeId: await env.Db.ChatMessages
            .Where(m => m.RoomId == customer.Id).MinAsync(m => m.Id));
        Assert.Empty(MessageIds(none.GetProperty("messages")));
        Assert.False(none.GetProperty("hasMore").GetBoolean());
    }

    [Fact]
    public async Task AdminIndex_RoomListSupportsPaginationBeyond50_AndSearchByRoomOrCustomerName()
    {
        await using var env = await CreateEnvAsync();
        var baseTime = new DateTime(2026, 12, 18, 5, 0, 0, DateTimeKind.Utc);
        await CreateUserAsync(env, "admin-1", "admin-1@msg009.test.local", "Quản Trị");

        for (var i = 1; i <= 60; i++)
        {
            var id = $"room-{i:D2}";
            await CreateUserAsync(env, id, $"{id}@msg009.test.local", $"Khách {i:D2}");
            env.Db.ChatMessages.Add(new ChatMessage
            {
                RoomId = id,
                SenderId = id,
                SenderName = $"Khách {i:D2}",
                IsFromAdmin = false,
                Message = $"Xin chào {i:D2}",
                IsRead = i > 3, // rooms 01..03 have unread customer messages => total unread 3
                SentAt = baseTime.AddMinutes(i)
            });
        }
        // Admin message in room-60 must not count toward customer unread.
        env.Db.ChatMessages.Add(new ChatMessage
        {
            RoomId = "room-60",
            SenderId = "admin-1",
            SenderName = "Quản Trị",
            IsFromAdmin = true,
            Message = "Admin trả lời",
            IsRead = false,
            SentAt = baseTime.AddMinutes(61)
        });
        await env.Db.SaveChangesAsync();

        var (page1, controller) = await InvokeAdminIndexAsync(env, page: 1);
        Assert.IsType<ViewResult>(page1);
        var rooms1 = RoomsOf(controller);
        Assert.Equal(50, rooms1.Count);
        Assert.Equal(60, Convert.ToInt32(controller.ViewData["TotalRooms"]));
        Assert.Equal(3, Convert.ToInt32(controller.ViewData["TotalUnread"]));
        Assert.Equal(1, Convert.ToInt32(controller.ViewData["Page"]));
        Assert.Equal(50, Convert.ToInt32(controller.ViewData["PageSize"]));
        Assert.True(Convert.ToBoolean(controller.ViewData["HasMoreRooms"]));
        Assert.Equal("room-60", (string)ReadProp(rooms1[0], "RoomId"));
        Assert.Equal("room-11", (string)ReadProp(rooms1[^1], "RoomId"));

        var (page2, page2Controller) = await InvokeAdminIndexAsync(env, page: 2);
        controller = page2Controller;
        Assert.IsType<ViewResult>(page2);
        var rooms2 = RoomsOf(controller);
        Assert.Equal(10, rooms2.Count);
        Assert.Equal(60, Convert.ToInt32(controller.ViewData["TotalRooms"]));
        Assert.Equal(2, Convert.ToInt32(controller.ViewData["Page"]));
        Assert.False(Convert.ToBoolean(controller.ViewData["HasMoreRooms"]));
        Assert.Equal("room-10", (string)ReadProp(rooms2[0], "RoomId"));
        Assert.Equal("room-01", (string)ReadProp(rooms2[^1], "RoomId"));

        // Out-of-range page is clamped to the last page rather than rendering an empty silent list.
        var (clamped, clampedController) = await InvokeAdminIndexAsync(env, page: 99);
        Assert.IsType<ViewResult>(clamped);
        Assert.Equal(2, Convert.ToInt32(clampedController.ViewData["Page"]));
        Assert.Equal(10, RoomsOf(clampedController).Count);

        // Search by customer name reaches rooms outside the default top-50 page.
        var (byName, nameController) = await InvokeAdminIndexAsync(env, q: "Khách 55", page: 1);
        Assert.IsType<ViewResult>(byName);
        var nameRooms = RoomsOf(nameController);
        Assert.Single(nameRooms);
        Assert.Equal("room-55", (string)ReadProp(nameRooms[0], "RoomId"));
        Assert.Equal(1, Convert.ToInt32(nameController.ViewData["TotalRooms"]));
        Assert.False(Convert.ToBoolean(nameController.ViewData["HasMoreRooms"]));
        Assert.Equal(3, Convert.ToInt32(nameController.ViewData["TotalUnread"]));

        // Search by room id also works (case-insensitive substring).
        var (byRoom, roomController) = await InvokeAdminIndexAsync(env, q: "ROOM-55", page: 1);
        Assert.IsType<ViewResult>(byRoom);
        var roomRooms = RoomsOf(roomController);
        Assert.Single(roomRooms);
        Assert.Equal("room-55", (string)ReadProp(roomRooms[0], "RoomId"));
        Assert.Equal(1, Convert.ToInt32(roomController.ViewData["TotalRooms"]));

        var (noMatch, noMatchController) = await InvokeAdminIndexAsync(env, q: "khong-ton-tai", page: 1);
        Assert.IsType<ViewResult>(noMatch);
        Assert.Empty(RoomsOf(noMatchController));
        Assert.Equal(0, Convert.ToInt32(noMatchController.ViewData["TotalRooms"]));
        Assert.False(Convert.ToBoolean(noMatchController.ViewData["HasMoreRooms"]));
    }

    [Fact]
    public async Task AdminIndex_ActiveRoom_ExposesInitialThreadPagingMetadata()
    {
        await using var env = await CreateEnvAsync();
        var customer = await CreateUserAsync(env, "room-active", "room-active@test.local", "Khách Active");
        await SeedRoomMessagesAsync(env, customer.Id, customer.Id, customer.FullName, 250,
            new DateTime(2026, 12, 18, 6, 0, 0, DateTimeKind.Utc));

        var (result, controller) = await InvokeAdminIndexAsync(env, room: customer.Id, page: 1);
        Assert.IsType<ViewResult>(result);

        var msgs = Assert.IsAssignableFrom<IEnumerable<ChatMessage>>(controller.ViewData["Messages"])
            .Select(m => m.Id).ToList();
        var allIds = await env.Db.ChatMessages.AsNoTracking()
            .Where(m => m.RoomId == customer.Id).OrderBy(m => m.Id).Select(m => m.Id).ToListAsync();
        Assert.Equal(allIds.Skip(50).ToList(), msgs);
        Assert.True(Convert.ToBoolean(controller.ViewData["MessagesHasMore"]),
            "Admin Index must expose whether older messages exist beyond the initial page.");
        Assert.Equal(allIds[50], Convert.ToInt32(controller.ViewData["MessagesOldestId"]));
    }

    [Fact]
    public async Task AdminMessages_ExposesBoundedBeforeIdBackwardPaging_AndAfterIdForwardPolling()
    {
        await using var env = await CreateEnvAsync();
        await CreateUserAsync(env, "msg009-admin", "msg009-admin@test.local", "Quản Trị");
        await CreateUserAsync(env, "room-a", "room-a@msg009.test.local", "Khách A");
        await CreateUserAsync(env, "cust-a", "cust-a@msg009.test.local", "Khách A");
        await CreateUserAsync(env, "room-b", "room-b@msg009.test.local", "Khách B");
        await CreateUserAsync(env, "cust-b", "cust-b@msg009.test.local", "Khách B");
        await SeedRoomMessagesAsync(env, "room-a", "cust-a", "Khách A", 250,
            new DateTime(2026, 12, 18, 7, 0, 0, DateTimeKind.Utc));
        await SeedRoomMessagesAsync(env, "room-b", "cust-b", "Khách B", 5,
            new DateTime(2026, 12, 18, 8, 0, 0, DateTimeKind.Utc));

        var allA = await env.Db.ChatMessages.AsNoTracking()
            .Where(m => m.RoomId == "room-a").OrderBy(m => m.Id).Select(m => m.Id).ToListAsync();
        var allB = await env.Db.ChatMessages.AsNoTracking()
            .Where(m => m.RoomId == "room-b").OrderBy(m => m.Id).Select(m => m.Id).ToListAsync();
        Assert.Equal(250, allA.Count);

        async Task<IActionResult> CallMessagesAsync(int afterId, int? beforeId, int? limit, string room = "room-a")
        {
            var controller = CreateAdminController(env, "Admin");
            return await InvokeActionAsync(controller, "Messages", new Dictionary<string, object?>
            {
                ["room"] = room,
                ["afterId"] = afterId,
                ["beforeId"] = beforeId,
                ["limit"] = limit
            });
        }

        // Initial load: latest bounded page (200) ascending, with hasMore/oldestId/newestId metadata.
        var initial = JsonOf(await CallMessagesAsync(0, null, null));
        Assert.Equal(JsonValueKind.Object, initial.ValueKind);
        Assert.Equal("room-a", initial.GetProperty("roomId").GetString());
        Assert.Equal(200, initial.GetProperty("limit").GetInt32());
        Assert.True(initial.GetProperty("hasMore").GetBoolean());
        Assert.Equal(allA[50], initial.GetProperty("oldestId").GetInt32());
        Assert.Equal(allA[249], initial.GetProperty("newestId").GetInt32());
        Assert.Equal(allA.Skip(50).ToList(), MessageIds(initial.GetProperty("messages")));

        // Backward cursor: explicit page before the current oldest id.
        var older = JsonOf(await CallMessagesAsync(0, allA[50], 50));
        Assert.Equal(50, older.GetProperty("limit").GetInt32());
        Assert.False(older.GetProperty("hasMore").GetBoolean());
        Assert.Equal(allA.Take(50).ToList(), MessageIds(older.GetProperty("messages")));

        // Backward cursor in the middle keeps ascending order and reports remaining older rows.
        var mid = JsonOf(await CallMessagesAsync(0, allA[120], 50));
        Assert.True(mid.GetProperty("hasMore").GetBoolean());
        Assert.Equal(allA.Skip(70).Take(50).ToList(), MessageIds(mid.GetProperty("messages")));
        Assert.Equal(allA[70], mid.GetProperty("oldestId").GetInt32());
        Assert.Equal(allA[119], mid.GetProperty("newestId").GetInt32());

        // Forward polling: afterId returns only newer messages in ascending order with bounded page.
        var forward = JsonOf(await CallMessagesAsync(allA[239], null, 5));
        Assert.Equal(allA.Skip(240).Take(5).ToList(), MessageIds(forward.GetProperty("messages")));
        Assert.True(forward.GetProperty("hasMore").GetBoolean());
        var forwardTail = JsonOf(await CallMessagesAsync(allA[244], null, 5));
        Assert.Equal(allA.Skip(245).Take(5).ToList(), MessageIds(forwardTail.GetProperty("messages")));
        Assert.False(forwardTail.GetProperty("hasMore").GetBoolean());
        var forwardEmpty = JsonOf(await CallMessagesAsync(allA[249], null, 5));
        Assert.Empty(MessageIds(forwardEmpty.GetProperty("messages")));
        Assert.False(forwardEmpty.GetProperty("hasMore").GetBoolean());

        // Cap enforcement: oversized limit is clamped to 200 and echoed.
        var capped = JsonOf(await CallMessagesAsync(0, null, 9999));
        Assert.Equal(200, capped.GetProperty("limit").GetInt32());
        Assert.Equal(200, capped.GetProperty("messages").GetArrayLength());

        // Non-positive limit and blank room are rejected explicitly.
        Assert.IsType<BadRequestObjectResult>(await CallMessagesAsync(0, null, 0));
        Assert.IsType<BadRequestObjectResult>(await CallMessagesAsync(0, null, 10, room: "  "));

        // Room isolation: room-b messages never appear in room-a responses.
        foreach (var payload in new[] { initial, older, mid, forward, forwardTail, capped })
        {
            var ids = MessageIds(payload.GetProperty("messages"));
            Assert.DoesNotContain(ids, id => allB.Contains(id));
        }
        var roomB = JsonOf(await CallMessagesAsync(0, null, 10, room: "room-b"));
        Assert.Equal(allB, MessageIds(roomB.GetProperty("messages")));
        Assert.False(roomB.GetProperty("hasMore").GetBoolean());
    }

    [Fact]
    public void ChatViewsAndScripts_ExposePaginationSearchAndLoadOlder_WithoutWeakeningXssOrPolling()
    {
        var widget = File.ReadAllText(ResolveRepoFile("TaiNgheVN.Web", "Views", "Shared", "_ChatWidget.cshtml"));
        var js = File.ReadAllText(ResolveRepoFile("TaiNgheVN.Web", "wwwroot", "js", "chat.js"));
        var adminView = File.ReadAllText(ResolveRepoFile(
            "TaiNgheVN.Web", "Areas", "Admin", "Views", "Chat", "Index.cshtml"));

        // Customer widget: load-older control + cursor fetch + prepend preserving ascending order.
        Assert.Contains("id=\"chatLoadMore\"", widget);
        Assert.Contains("Tải tin cũ hơn", widget);
        Assert.Contains("chatLoadMore", js);
        Assert.Contains("beforeId=", js);
        Assert.Contains("hasMore", js);
        Assert.Contains("oldestId", js);
        Assert.Contains("insertBefore", js);
        Assert.DoesNotContain("innerHTML", js);
        Assert.Contains("textContent = m.message", js);
        Assert.Contains("historyMessages", js);
        Assert.Contains("unreadCount", js);

        // Admin room list: search + explicit paging + totals, and thread load-older via cursor.
        Assert.Contains("name=\"q\"", adminView);
        Assert.Contains("asp-route-page", adminView);
        Assert.Contains("asp-route-q", adminView);
        Assert.Contains("totalRooms", adminView);
        Assert.Contains("totalUnread", adminView);
        Assert.Contains("hasMoreRooms", adminView);
        Assert.Contains("totalPages", adminView);
        Assert.Contains("adminChatLoadMore", adminView);
        Assert.Contains("beforeId=", adminView);
        Assert.Contains("hasMore", adminView);
        Assert.Contains("oldestId", adminView);
        Assert.Contains("insertBefore", adminView);
        Assert.Contains("/Admin/Chat/Messages?room=", adminView);
        Assert.Contains("afterId=", adminView);
        Assert.Contains("markRoomRead", adminView);
        Assert.Contains("esc(m.message)", adminView);
        Assert.Contains("esc(m.senderName)", adminView);
    }
}

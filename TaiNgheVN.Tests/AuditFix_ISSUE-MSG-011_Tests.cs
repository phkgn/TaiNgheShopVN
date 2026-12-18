using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Web.Hubs;
using AdminChatController = TaiNgheVN.Web.Areas.Admin.Controllers.ChatController;

namespace TaiNgheVN.Tests;

/// <summary>
/// Regression tests for ISSUE-MSG-011:
/// ChatMessages RoomId/SenderId must be real FKs to AspNetUsers with cleanup of legacy
/// orphan/over-long rows in the migration; staff ChatHub send/join and the admin HTTP
/// send fallback must only target existing user rooms with RoomId <= 100 chars, throwing
/// friendly errors or returning BadRequest without persisting/broadcasting rows.
/// Customer own-room send/join and deletion cascade policy are preserved.
/// Every harness builds SQLite through real EF migrations (MigrateAsync), never EnsureCreated.
/// </summary>
public class AuditFix_ISSUE_MSG_011_Tests
{
    private const string PreFixMigration = "20261218103223_AddUserAddressDefaultFilteredUniqueIndex";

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

    private sealed class FakeHubContext : IHubContext<ChatHub>
    {
        public RecordingHubClients Recording { get; } = new();
        public IHubClients Clients => Recording;
        public IGroupManager Groups { get; } = new RecordingGroupManager();
    }

    private sealed class FakeHubCallerContext : HubCallerContext
    {
        public FakeHubCallerContext(string connectionId, string? userId, ClaimsPrincipal user)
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
        public RecordingHubClients Clients { get; } = new();
        public RecordingGroupManager Groups { get; } = new();

        public ChatHub CreateHub(string userId, params string[] roles)
        {
            var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, userId) };
            claims.AddRange(roles.Select(r => new Claim(ClaimTypes.Role, r)));
            var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, "TestAuth"));
            return new ChatHub(Db)
            {
                Context = new FakeHubCallerContext("conn-msg011", userId, principal),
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

    private static async Task<DbEnv> CreateEnvAsync()
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(connection)
            .Options;
        var db = new AppDbContext(options);
        await db.Database.MigrateAsync();
        return new DbEnv { Connection = connection, Db = db };
    }

    private static async Task<AppUser> SeedUserAsync(AppDbContext db, string id, string fullName)
    {
        var email = id + "@msg011.test.local";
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

    private static ClaimsPrincipal CreatePrincipal(string userId, params string[] roles)
    {
        var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, userId) };
        claims.AddRange(roles.Select(r => new Claim(ClaimTypes.Role, r)));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "TestAuth"));
    }

    private static AdminChatController CreateAdminController(
        AppDbContext db, IHubContext<ChatHub> hub, string userId, params string[] roles)
    {
        var controller = new AdminChatController(db, hub)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = CreatePrincipal(userId, roles)
                }
            }
        };
        return controller;
    }

    private static async Task<ChatMessage> AddMessageAsync(
        AppDbContext db, string roomId, string senderId, string senderName, bool isFromAdmin, string message)
    {
        var entity = new ChatMessage
        {
            RoomId = roomId,
            SenderId = senderId,
            SenderName = senderName,
            IsFromAdmin = isFromAdmin,
            Message = message,
            IsRead = false,
            SentAt = DateTime.UtcNow
        };
        db.ChatMessages.Add(entity);
        await db.SaveChangesAsync();
        return entity;
    }

    private static async Task<List<(string From, string Table, string To, string OnDelete)>> GetForeignKeysAsync(
        AppDbContext db, string table)
    {
        var result = new List<(string, string, string, string)>();
        await db.Database.OpenConnectionAsync();
        try
        {
            await using var cmd = db.Database.GetDbConnection().CreateCommand();
            cmd.CommandText = $"PRAGMA foreign_key_list(\"{table}\");";
            await using var reader = await cmd.ExecuteReaderAsync();
            var fromOrd = reader.GetOrdinal("from");
            var tableOrd = reader.GetOrdinal("table");
            var toOrd = reader.GetOrdinal("to");
            var onDeleteOrd = reader.GetOrdinal("on_delete");
            while (await reader.ReadAsync())
            {
                result.Add((
                    reader.GetString(fromOrd),
                    reader.GetString(tableOrd),
                    reader.GetString(toOrd),
                    reader.GetString(onDeleteOrd)));
            }
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
        return result;
    }

    private static async Task<long> ScalarLongAsync(AppDbContext db, string sql)
    {
        await db.Database.OpenConnectionAsync();
        try
        {
            await using var cmd = db.Database.GetDbConnection().CreateCommand();
            cmd.CommandText = sql;
            var value = await cmd.ExecuteScalarAsync();
            return Convert.ToInt64(value);
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    // ---------------------------------------------------------------------
    // ChatHub staff send/join validation
    // ---------------------------------------------------------------------

    [Fact]
    public async Task SendMessage_StaffToNonexistentRoom_ThrowsHubException_AndPersistsOrBroadcastsNothing()
    {
        await using var env = await CreateEnvAsync();
        await SeedUserAsync(env.Db, "admin-1", "Quản Trị");
        var hub = env.CreateHub("admin-1", "Admin");

        var ex = await Assert.ThrowsAsync<HubException>(() => hub.SendMessage("ghost-room", "Xin chào"));
        Assert.False(string.IsNullOrWhiteSpace(ex.Message), "Staff send to a missing room must carry a friendly error.");

        Assert.Equal(0, await env.Db.ChatMessages.AsNoTracking().CountAsync());
        Assert.Empty(env.Clients.Sent);
    }

    [Fact]
    public async Task SendMessage_StaffRoomIdLongerThan100_ThrowsHubException_AndPersistsNothing()
    {
        await using var env = await CreateEnvAsync();
        await SeedUserAsync(env.Db, "admin-1", "Quản Trị");
        var longRoomId = new string('r', 101);
        await SeedUserAsync(env.Db, longRoomId, "Phòng Quá Dài");
        var hub = env.CreateHub("admin-1", "Admin");

        var ex = await Assert.ThrowsAsync<HubException>(() => hub.SendMessage(longRoomId, "Xin chào"));
        Assert.Contains("100", ex.Message);

        Assert.Equal(0, await env.Db.ChatMessages.AsNoTracking().CountAsync());
        Assert.Empty(env.Clients.Sent);
    }

    [Fact]
    public async Task JoinRoom_StaffMissingOrOverlongRoom_ThrowsHubException_AndAddsNoGroup()
    {
        await using var env = await CreateEnvAsync();
        await SeedUserAsync(env.Db, "admin-1", "Quản Trị");
        var longRoomId = new string('j', 101);
        await SeedUserAsync(env.Db, longRoomId, "Phòng Quá Dài");
        var hub = env.CreateHub("admin-1", "Admin");

        var missing = await Assert.ThrowsAsync<HubException>(() => hub.JoinRoom("ghost-room"));
        Assert.False(string.IsNullOrWhiteSpace(missing.Message));
        var overlong = await Assert.ThrowsAsync<HubException>(() => hub.JoinRoom(longRoomId));
        Assert.Contains("100", overlong.Message);

        Assert.Empty(env.Groups.Added);
    }

    [Fact]
    public async Task JoinRoom_CustomerOwnRoom_StillSucceeds_AndOtherRoomRemainsForbidden()
    {
        await using var env = await CreateEnvAsync();
        await SeedUserAsync(env.Db, "cust-1", "Khách Một");
        await SeedUserAsync(env.Db, "cust-2", "Khách Hai");
        var hub = env.CreateHub("cust-1", "Customer");

        await hub.JoinRoom("cust-1");
        Assert.Contains(env.Groups.Added, g => g.GroupName == "room:cust-1");

        var ex = await Assert.ThrowsAsync<HubException>(() => hub.JoinRoom("cust-2"));
        Assert.Contains("Forbidden", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(env.Groups.Added, g => g.GroupName == "room:cust-2");
    }

    [Fact]
    public async Task SendMessage_CustomerOwnRoom_StillPersistsFkValidMessage()
    {
        await using var env = await CreateEnvAsync();
        await SeedUserAsync(env.Db, "cust-1", "Khách Một");
        var hub = env.CreateHub("cust-1", "Customer");

        var result = await hub.SendMessage("", "  Xin chào shop  ");
        Assert.NotNull(result);

        var saved = await env.Db.ChatMessages.AsNoTracking().SingleAsync();
        Assert.Equal("cust-1", saved.RoomId);
        Assert.Equal("cust-1", saved.SenderId);
        Assert.Equal("Khách Một", saved.SenderName);
        Assert.Equal("Xin chào shop", saved.Message);
        Assert.False(saved.IsFromAdmin);
    }

    // ---------------------------------------------------------------------
    // Admin HTTP fallback sibling validation
    // ---------------------------------------------------------------------

    [Fact]
    public async Task AdminHttpSend_MissingOrOverlongRoom_ReturnsBadRequest_AndPersistsOrBroadcastsNothing()
    {
        await using var env = await CreateEnvAsync();
        await SeedUserAsync(env.Db, "admin-1", "Quản Trị");
        var longRoomId = new string('h', 101);
        await SeedUserAsync(env.Db, longRoomId, "Phòng Quá Dài");
        var hub = new FakeHubContext();
        var controller = CreateAdminController(env.Db, hub, "admin-1", "Admin");

        var missing = await controller.Send("ghost-room", "Xin chào");
        Assert.IsType<BadRequestObjectResult>(missing);
        var overlong = await controller.Send(longRoomId, "Xin chào");
        Assert.IsType<BadRequestObjectResult>(overlong);
        var empty = await controller.Send("   ", "Xin chào");
        Assert.IsType<BadRequestObjectResult>(empty);

        Assert.Equal(0, await env.Db.ChatMessages.AsNoTracking().CountAsync());
        Assert.Empty(hub.Recording.Sent);
    }

    // ---------------------------------------------------------------------
    // Schema + FK enforcement + deletion policy
    // ---------------------------------------------------------------------

    [Fact]
    public async Task Schema_ChatMessages_HasCascadingForeignKeysToAspNetUsers()
    {
        await using var env = await CreateEnvAsync();
        var fks = await GetForeignKeysAsync(env.Db, "ChatMessages");

        Assert.Contains(fks, fk => fk.From == "RoomId" && fk.Table == "AspNetUsers"
            && string.Equals(fk.OnDelete, "CASCADE", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(fks, fk => fk.From == "SenderId" && fk.Table == "AspNetUsers"
            && string.Equals(fk.OnDelete, "CASCADE", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task SaveChanges_InvalidRoomOrSender_IsRejectedByForeignKey()
    {
        await using var env = await CreateEnvAsync();
        var user = await SeedUserAsync(env.Db, "cust-valid", "Khách Hợp Lệ");

        env.Db.ChatMessages.Add(new ChatMessage
        {
            RoomId = "missing-room", SenderId = user.Id, SenderName = user.FullName,
            IsFromAdmin = false, Message = "orphan room"
        });
        await Assert.ThrowsAsync<DbUpdateException>(() => env.Db.SaveChangesAsync());
        env.Db.ChangeTracker.Clear();

        env.Db.ChatMessages.Add(new ChatMessage
        {
            RoomId = user.Id, SenderId = "missing-sender", SenderName = "Orphan",
            IsFromAdmin = true, Message = "orphan sender"
        });
        await Assert.ThrowsAsync<DbUpdateException>(() => env.Db.SaveChangesAsync());
        env.Db.ChangeTracker.Clear();

        await AddMessageAsync(env.Db, user.Id, user.Id, user.FullName, false, "valid message");
        Assert.Equal(1, await env.Db.ChatMessages.AsNoTracking().CountAsync());
    }

    [Fact]
    public async Task DeleteUser_CascadesTheirRoomAndSentMessages_AndPreservesOtherSenderSnapshots()
    {
        await using var env = await CreateEnvAsync();
        var customerA = await SeedUserAsync(env.Db, "cust-a", "Khách A");
        var customerB = await SeedUserAsync(env.Db, "cust-b", "Khách B");
        var admin = await SeedUserAsync(env.Db, "admin-1", "Quản Trị");

        await AddMessageAsync(env.Db, customerA.Id, customerA.Id, customerA.FullName, false, "A hỏi");
        await AddMessageAsync(env.Db, customerA.Id, admin.Id, admin.FullName, true, "Admin trả A");
        await AddMessageAsync(env.Db, customerB.Id, customerB.Id, customerB.FullName, false, "B hỏi");
        await AddMessageAsync(env.Db, customerB.Id, admin.Id, admin.FullName, true, "Admin trả B");

        env.Db.ChangeTracker.Clear();
        await env.Db.Database.ExecuteSqlRawAsync("DELETE FROM \"AspNetUsers\" WHERE \"Id\" = {0}", customerA.Id);
        env.Db.ChangeTracker.Clear();

        Assert.Equal(0, await env.Db.ChatMessages.AsNoTracking().CountAsync(m => m.RoomId == customerA.Id));
        Assert.Equal(2, await env.Db.ChatMessages.AsNoTracking().CountAsync(m => m.RoomId == customerB.Id));

        await env.Db.Database.ExecuteSqlRawAsync("DELETE FROM \"AspNetUsers\" WHERE \"Id\" = {0}", admin.Id);
        env.Db.ChangeTracker.Clear();

        var remaining = await env.Db.ChatMessages.AsNoTracking().SingleAsync(m => m.RoomId == customerB.Id);
        Assert.Equal(customerB.Id, remaining.SenderId);
        Assert.Equal(customerB.FullName, remaining.SenderName);
        Assert.False(remaining.IsFromAdmin);
    }

    // ---------------------------------------------------------------------
    // Migration cleanup + up/down/up stability
    // ---------------------------------------------------------------------

    [Fact]
    public async Task Migration_CleansLegacyOrphansAndOverlongRooms_ThenUpDownUpKeepsValidRowsAndFk()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"tainghevn-msg011-{Guid.NewGuid():N}.db");
        try
        {
            int validId;
            var longRoom = new string('x', 101);
            var options = new DbContextOptionsBuilder<AppDbContext>()
                .UseSqlite($"Data Source={dbPath};Default Timeout=30")
                .Options;

            await using (var db = new AppDbContext(options))
            {
                await db.GetService<IMigrator>().MigrateAsync(PreFixMigration);
                var validUser = await SeedUserAsync(db, "cust-valid", "Khách Hợp Lệ");
                var admin = await SeedUserAsync(db, "admin-valid", "Quản Trị");

                var valid = await AddMessageAsync(db, validUser.Id, validUser.Id, validUser.FullName, false, "valid room/sender");
                await AddMessageAsync(db, "ghost-room", admin.Id, admin.FullName, true, "orphan room");
                await AddMessageAsync(db, validUser.Id, "ghost-sender", "Ghost", true, "orphan sender");
                await AddMessageAsync(db, longRoom, admin.Id, admin.FullName, true, "overlong room");
                validId = valid.Id;
            }

            await using (var db = new AppDbContext(options))
            {
                await db.Database.MigrateAsync();

                Assert.Equal(1, await db.ChatMessages.AsNoTracking().CountAsync());
                var kept = await db.ChatMessages.AsNoTracking().SingleAsync();
                Assert.Equal(validId, kept.Id);
                Assert.Equal("valid room/sender", kept.Message);
                Assert.Equal(0, await ScalarLongAsync(db,
                    "SELECT COUNT(*) FROM \"ChatMessages\" m WHERE NOT EXISTS " +
                    "(SELECT 1 FROM \"AspNetUsers\" u WHERE u.\"Id\" = m.\"RoomId\") " +
                    "OR NOT EXISTS (SELECT 1 FROM \"AspNetUsers\" u WHERE u.\"Id\" = m.\"SenderId\") " +
                    "OR LENGTH(m.\"RoomId\") > 100;"));

                var fks = await GetForeignKeysAsync(db, "ChatMessages");
                Assert.Equal(2, fks.Count);
                Assert.Contains(fks, fk => fk.From == "RoomId" && fk.Table == "AspNetUsers");
                Assert.Contains(fks, fk => fk.From == "SenderId" && fk.Table == "AspNetUsers");
            }

            // Down to the previous migration must remove the new FKs but keep valid data.
            await using (var db = new AppDbContext(options))
            {
                await db.GetService<IMigrator>().MigrateAsync(PreFixMigration);
                Assert.Empty(await GetForeignKeysAsync(db, "ChatMessages"));
                Assert.Equal(1, await db.ChatMessages.AsNoTracking().CountAsync());
                Assert.Equal(validId, (await db.ChatMessages.AsNoTracking().SingleAsync()).Id);
            }

            // Re-applying the migration restores FK enforcement and preserves the valid row.
            await using (var db = new AppDbContext(options))
            {
                await db.Database.MigrateAsync();
                Assert.Equal(2, (await GetForeignKeysAsync(db, "ChatMessages")).Count);
                Assert.Equal(1, await db.ChatMessages.AsNoTracking().CountAsync());
                var kept = await db.ChatMessages.AsNoTracking().SingleAsync();
                Assert.Equal(validId, kept.Id);
                Assert.Equal(0, await ScalarLongAsync(db,
                    "SELECT COUNT(*) FROM \"ChatMessages\" m WHERE m.\"RoomId\" <> 'cust-valid';"));
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            foreach (var suffix in new[] { "", "-shm", "-wal" })
            {
                var file = dbPath + suffix;
                if (File.Exists(file)) File.Delete(file);
            }
        }
    }
}

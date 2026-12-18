using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Web.Data;
using AppChatMessage = TaiNgheVN.Core.Entities.ChatMessage;

namespace TaiNgheVN.Tests;

/// <summary>
/// Regression tests for ISSUE-MSG-012:
/// Demo chat seeding must be idempotent across Development restarts (per room/user),
/// keep the first-run sample rooms/messages/read states/timestamps/roles intact, never
/// duplicate existing history, and must not be suppressed by unrelated chat rooms.
/// Every harness builds SQLite through real EF migrations (Database.MigrateAsync).
/// </summary>
public class AuditFix_ISSUE_MSG_012_Tests
{
    private sealed record ChatRow(
        int Id,
        string RoomId,
        string SenderId,
        string SenderName,
        bool IsFromAdmin,
        string Message,
        bool IsRead,
        DateTime SentAt);

    private static readonly (string Message, bool FromAdmin)[][] ExpectedScripts =
    {
        new[]
        {
            ("Shop ơi, Sony WH-1000XM5 còn hàng màu đen không ạ?", false),
            ("Dạ còn ạ, bên em còn 24 chiếc. Anh/chị cần tư vấn thêm không ạ?", true),
            ("Tai nghe này bảo hành bao lâu vậy shop?", false),
            ("Bảo hành 12 tháng chính hãng, đổi trả 7 ngày nếu lỗi ạ.", true),
            ("Mình đặt hôm nay thì mấy ngày nhận được?", false)
        },
        new[]
        {
            ("Bên mình có bán eartips size L cho AirPods Pro 2 không?", false),
            ("Dạ có ạ, shop còn SpinFit và Comply. Anh/chị đang dùng size nào ạ?", true),
            ("Mình đang dùng size M, muốn thử size L xem có êm hơn không.", false),
            ("Dạ anh/chị ghé shop hoặc đặt online, bên em hỗ trợ đổi size trong 7 ngày ạ.", true),
            ("Ok để mình đặt luôn.", false)
        },
        new[]
        {
            ("Đơn #35 của mình đã giao chưa shop?", false),
            ("Dạ đơn đã bàn giao cho đơn vị vận chuyển, dự kiến chiều nay giao ạ.", true),
            ("Cảm ơn shop, mình nhận được rồi. Tai nghe nghe rất ổn.", false)
        },
        new[]
        {
            ("Shop tư vấn giúp mình tai nghe chống ồn dưới 5 triệu với ạ.", false),
            ("Dạ anh/chị tham khảo Soundcore Liberty 4 Pro hoặc EarFun Air Pro 4 ạ.", true),
            ("Con nào pin lâu hơn ạ?", false),
            ("EarFun Air Pro 4 pin khoảng 9 giờ, kèm case thì 32 giờ ạ.", true),
            ("Để mình xem thêm rồi chốt, cảm ơn shop.", false)
        }
    };

    private sealed class TempChatSeedDb : IAsyncDisposable
    {
        private TempChatSeedDb(string dbPath)
        {
            DbPath = dbPath;
        }

        public string DbPath { get; }

        public static Task<TempChatSeedDb> CreateAsync()
        {
            var path = Path.Combine(Path.GetTempPath(), $"tainghevn-msg012-{Guid.NewGuid():N}.db");
            return Task.FromResult(new TempChatSeedDb(path));
        }

        private ServiceProvider BuildProvider()
        {
            var connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = DbPath
            }.ToString();

            var services = new ServiceCollection();
            services.AddLogging();
            services.AddDbContext<AppDbContext>(o => o.UseSqlite(connectionString));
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
            return services.BuildServiceProvider();
        }

        /// <summary>
        /// Simulates one Development app startup: a brand-new DI container + DbContext,
        /// real MigrateAsync, roles/admin bootstrap (as Program.SeedDataAsync), optional
        /// pre-seed hook, then DemoDataSeeder.SeedAsync.
        /// </summary>
        public async Task SeedAsync(Func<IServiceProvider, AppDbContext, Task>? beforeSeed = null)
        {
            await using var provider = BuildProvider();
            using var scope = provider.CreateScope();
            var sp = scope.ServiceProvider;
            var db = sp.GetRequiredService<AppDbContext>();
            await db.Database.MigrateAsync();

            var roleManager = sp.GetRequiredService<RoleManager<IdentityRole>>();
            foreach (var role in new[] { "Admin", "Manager", "Customer" })
            {
                if (!await roleManager.RoleExistsAsync(role))
                {
                    var createRole = await roleManager.CreateAsync(new IdentityRole(role));
                    Assert.True(createRole.Succeeded, string.Join("; ", createRole.Errors.Select(e => e.Description)));
                }
            }

            var userManager = sp.GetRequiredService<UserManager<AppUser>>();
            const string adminEmail = "admin@tainghe.vn";
            if (await userManager.FindByEmailAsync(adminEmail) is null)
            {
                var admin = new AppUser
                {
                    UserName = adminEmail,
                    Email = adminEmail,
                    FullName = "Quản Trị Viên",
                    EmailConfirmed = true,
                    MembershipPoints = 10_000
                };
                var createAdmin = await userManager.CreateAsync(admin, "Admin@123");
                Assert.True(createAdmin.Succeeded, string.Join("; ", createAdmin.Errors.Select(e => e.Description)));
                var addRole = await userManager.AddToRoleAsync(admin, "Admin");
                Assert.True(addRole.Succeeded, string.Join("; ", addRole.Errors.Select(e => e.Description)));
            }

            if (beforeSeed is not null)
                await beforeSeed(sp, db);

            await DemoDataSeeder.SeedAsync(sp);
        }

        public async Task<T> QueryAsync<T>(Func<IServiceProvider, AppDbContext, Task<T>> query)
        {
            await using var provider = BuildProvider();
            using var scope = provider.CreateScope();
            var sp = scope.ServiceProvider;
            var db = sp.GetRequiredService<AppDbContext>();
            await db.Database.MigrateAsync();
            return await query(sp, db);
        }

        public async ValueTask DisposeAsync()
        {
            SqliteConnection.ClearAllPools();
            await Task.CompletedTask;
            foreach (var suffix in new[] { "", "-shm", "-wal" })
            {
                var file = DbPath + suffix;
                if (File.Exists(file))
                    File.Delete(file);
            }
        }
    }

    private static async Task<List<AppUser>> GetDemoRoomUsersAsync(AppDbContext db)
    {
        var emails = new[]
        {
            "demo01@tainghe.vn",
            "demo02@tainghe.vn",
            "demo03@tainghe.vn",
            "demo04@tainghe.vn"
        };
        var users = await db.Users.AsNoTracking()
            .Where(u => u.Email != null && emails.Contains(u.Email))
            .ToListAsync();
        return emails
            .Select(email => users.Single(u => string.Equals(u.Email, email, StringComparison.OrdinalIgnoreCase)))
            .ToList();
    }

    private static async Task<List<ChatRow>> GetChatRowsAsync(AppDbContext db) =>
        (await db.ChatMessages.AsNoTracking().OrderBy(m => m.Id).ToListAsync())
            .Select(m => new ChatRow(
                m.Id,
                m.RoomId,
                m.SenderId,
                m.SenderName,
                m.IsFromAdmin,
                m.Message,
                m.IsRead,
                m.SentAt))
            .ToList();

    [Fact]
    public async Task SeedAsync_TwiceAndRestart_IsIdempotent_AndPreservesFirstRunChatDemo()
    {
        await using var dbFile = await TempChatSeedDb.CreateAsync();
        var beforeFirstSeed = DateTime.UtcNow;
        await dbFile.SeedAsync();
        var afterFirstSeed = DateTime.UtcNow;

        var firstRun = await dbFile.QueryAsync(async (sp, db) =>
        {
            var admin = await db.Users.AsNoTracking().SingleAsync(u => u.Email == "admin@tainghe.vn");
            var demoUsers = await GetDemoRoomUsersAsync(db);
            var messages = await db.ChatMessages.AsNoTracking().OrderBy(m => m.Id).ToListAsync();
            var userManager = sp.GetRequiredService<UserManager<AppUser>>();

            var rows = await GetChatRowsAsync(db);
            var roleChecks = new List<bool>();
            foreach (var user in demoUsers)
                roleChecks.Add(await userManager.IsInRoleAsync(user, "Customer"));
            roleChecks.Add(await userManager.IsInRoleAsync(admin, "Admin"));

            return new { admin, demoUsers, messages, rows, roleChecks };
        });

        // First run keeps the 4 sample rooms x (5, 5, 3, 5) = 18 messages.
        Assert.Equal(18, firstRun.messages.Count);
        Assert.Equal(4, firstRun.messages.Select(m => m.RoomId).Distinct().Count());
        Assert.Equal(new[] { true, true, true, true, true }, firstRun.roleChecks);
        Assert.Equal(
            firstRun.demoUsers.Select(u => u.Id).OrderBy(x => x, StringComparer.Ordinal),
            firstRun.messages.Select(m => m.RoomId).Distinct().OrderBy(x => x, StringComparer.Ordinal));

        for (var room = 0; room < firstRun.demoUsers.Count; room++)
        {
            var user = firstRun.demoUsers[room];
            var script = ExpectedScripts[room];
            var roomMessages = firstRun.messages
                .Where(m => m.RoomId == user.Id)
                .OrderBy(m => m.SentAt)
                .ThenBy(m => m.Id)
                .ToList();
            Assert.Equal(script.Length, roomMessages.Count);

            var expectedRoomFirst = beforeFirstSeed.AddDays(-(room + 1));
            var actualFirst = roomMessages[0].SentAt;
            Assert.True(
                actualFirst >= expectedRoomFirst.AddSeconds(-2) && actualFirst <= afterFirstSeed.AddDays(-(room + 1)).AddSeconds(2),
                $"Room {room} first SentAt must stay in the original -{room + 1} day window but was {actualFirst:O}.");

            for (var m = 0; m < script.Length; m++)
            {
                var (expectedMessage, fromAdmin) = script[m];
                var actual = roomMessages[m];
                Assert.Equal(expectedMessage, actual.Message);
                Assert.Equal(fromAdmin, actual.IsFromAdmin);
                // Read state semantics: admin messages are read by the customer; customer messages start unread for staff.
                Assert.Equal(fromAdmin, actual.IsRead);
                Assert.Equal(fromAdmin ? firstRun.admin.Id : user.Id, actual.SenderId);
                Assert.Equal(fromAdmin ? firstRun.admin.FullName : user.FullName, actual.SenderName);

                var expectedOffset = TimeSpan.FromMinutes(4 * m);
                var actualOffset = actual.SentAt - roomMessages[0].SentAt;
                Assert.True(
                    Math.Abs((actualOffset - expectedOffset).TotalMilliseconds) < 1,
                    $"Room {room} message {m} timestamp offset drifted: expected {expectedOffset}, got {actualOffset}.");
            }

            // First two rooms end with an unread customer message (unread badge for admin).
            if (room < 2)
                Assert.False(roomMessages[^1].IsRead);
        }

        // Restart #1: new DI container, same DB, SeedAsync again -> zero duplicated chat rows.
        await dbFile.SeedAsync();
        var afterSecondRun = await dbFile.QueryAsync(async (_, db) => await GetChatRowsAsync(db));
        Assert.Equal(18, afterSecondRun.Count);
        Assert.Equal(firstRun.rows, afterSecondRun);

        // Simulate live chat after the demo seed, then restart #2: the live message is kept
        // untouched and the demo script is not appended again.
        const string liveMessage = "Tin nhắn thật sau khi seed";
        var liveSentAt = DateTime.UtcNow.AddHours(-2);
        await dbFile.SeedAsync(async (_, db) =>
        {
            var user = await db.Users.SingleAsync(u => u.Email == "demo01@tainghe.vn");
            db.ChatMessages.Add(new AppChatMessage
            {
                RoomId = user.Id,
                SenderId = user.Id,
                SenderName = user.FullName,
                IsFromAdmin = false,
                Message = liveMessage,
                IsRead = false,
                SentAt = liveSentAt
            });
            await db.SaveChangesAsync();
        });

        var afterThirdRun = await dbFile.QueryAsync(async (_, db) => await GetChatRowsAsync(db));
        Assert.Equal(19, afterThirdRun.Count);
        var live = Assert.Single(afterThirdRun, m => m.Message == liveMessage);
        Assert.Equal(1, afterThirdRun.Count(m => m.Message == liveMessage));
        Assert.Equal(liveSentAt, live.SentAt);
        Assert.Equal(firstRun.rows, afterThirdRun.Where(m => m.Message != liveMessage).ToList());
    }

    [Fact]
    public async Task SeedAsync_SeedsDemoRoomsEvenWhenOtherChatRoomsExist_AndRemainsIdempotent()
    {
        await using var dbFile = await TempChatSeedDb.CreateAsync();

        // Old guard `existingRooms >= 5` returned early when >= 5 unrelated rooms existed.
        await dbFile.SeedAsync(async (_, db) =>
        {
            for (var i = 1; i <= 5; i++)
            {
                // FK-valid users for the unrelated rooms (ISSUE-MSG-011).
                var email = $"external{i}@msg012.test.local";
                db.Users.Add(new AppUser
                {
                    Id = $"external-room-{i}",
                    UserName = email,
                    NormalizedUserName = email.ToUpperInvariant(),
                    Email = email,
                    NormalizedEmail = email.ToUpperInvariant(),
                    EmailConfirmed = true,
                    FullName = $"Khách ngoài demo {i}",
                    SecurityStamp = Guid.NewGuid().ToString("N"),
                    ConcurrencyStamp = Guid.NewGuid().ToString("N")
                });
                db.ChatMessages.Add(new AppChatMessage
                {
                    RoomId = $"external-room-{i}",
                    SenderId = $"external-room-{i}",
                    SenderName = "Khách ngoài demo",
                    IsFromAdmin = false,
                    Message = $"Tin nhắn phòng ngoài {i}",
                    IsRead = false,
                    SentAt = DateTime.UtcNow.AddDays(-30).AddMinutes(i)
                });
            }
            await db.SaveChangesAsync();
        });

        var firstRun = await dbFile.QueryAsync(async (_, db) =>
        {
            var demoUsers = await GetDemoRoomUsersAsync(db);
            var rows = await GetChatRowsAsync(db);
            return new { demoUserIds = demoUsers.Select(u => u.Id).ToList(), rows };
        });

        Assert.Equal(23, firstRun.rows.Count);
        Assert.Equal(5, firstRun.rows.Count(m => m.RoomId.StartsWith("external-room-", StringComparison.Ordinal)));
        Assert.Equal(18, firstRun.rows.Count(m => firstRun.demoUserIds.Contains(m.RoomId)));
        Assert.Equal(4, firstRun.rows.Where(m => firstRun.demoUserIds.Contains(m.RoomId)).Select(m => m.RoomId).Distinct().Count());

        // Second startup must not duplicate either the demo rooms or the external rooms.
        await dbFile.SeedAsync();
        var secondRun = await dbFile.QueryAsync(async (_, db) => await GetChatRowsAsync(db));
        Assert.Equal(23, secondRun.Count);
        Assert.Equal(firstRun.rows, secondRun);
    }

    [Fact]
    public async Task SeedAsync_PreservesExistingRealChatInDemoRoom_AndSeedsOnlyMissingRooms()
    {
        await using var dbFile = await TempChatSeedDb.CreateAsync();

        const string existingMessage = "Tin thật của khách trước khi seed";
        var existingSentAt = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);

        await dbFile.SeedAsync(async (sp, db) =>
        {
            var userManager = sp.GetRequiredService<UserManager<AppUser>>();
            var demo1 = new AppUser
            {
                UserName = "demo01@tainghe.vn",
                Email = "demo01@tainghe.vn",
                FullName = "Nguyễn Minh Anh",
                EmailConfirmed = true,
                MembershipPoints = 6_000
            };
            var create = await userManager.CreateAsync(demo1, "Demo@123");
            Assert.True(create.Succeeded, string.Join("; ", create.Errors.Select(e => e.Description)));
            var addRole = await userManager.AddToRoleAsync(demo1, "Customer");
            Assert.True(addRole.Succeeded, string.Join("; ", addRole.Errors.Select(e => e.Description)));

            db.ChatMessages.Add(new AppChatMessage
            {
                RoomId = demo1.Id,
                SenderId = demo1.Id,
                SenderName = demo1.FullName,
                IsFromAdmin = false,
                Message = existingMessage,
                IsRead = false,
                SentAt = existingSentAt
            });
            await db.SaveChangesAsync();
        });

        var firstRun = await dbFile.QueryAsync(async (sp, db) =>
        {
            var demoUsers = await GetDemoRoomUsersAsync(db);
            var rows = await GetChatRowsAsync(db);
            var userManager = sp.GetRequiredService<UserManager<AppUser>>();
            var roles = new List<bool>();
            foreach (var user in demoUsers)
                roles.Add(await userManager.IsInRoleAsync(user, "Customer"));
            return new { demoUsers, rows, roles };
        });

        // Room 0 already had real history -> untouched (1 message); rooms 1..3 seeded with scripts[1..3].
        Assert.Equal(1 + 5 + 3 + 5, firstRun.rows.Count);
        Assert.Equal(new[] { true, true, true, true }, firstRun.roles);

        var room0 = firstRun.rows.Where(m => m.RoomId == firstRun.demoUsers[0].Id).ToList();
        var existing = Assert.Single(room0);
        Assert.Equal(existingMessage, existing.Message);
        Assert.Equal(existingSentAt, existing.SentAt);
        Assert.Equal(firstRun.demoUsers[0].FullName, existing.SenderName);

        for (var room = 1; room < 4; room++)
        {
            var roomMessages = firstRun.rows
                .Where(m => m.RoomId == firstRun.demoUsers[room].Id)
                .OrderBy(m => m.SentAt)
                .ThenBy(m => m.Id)
                .ToList();
            Assert.Equal(ExpectedScripts[room].Length, roomMessages.Count);
            Assert.Equal(
                ExpectedScripts[room].Select(x => x.Message),
                roomMessages.Select(m => m.Message));
        }

        // Second startup keeps both the real conversation and the seeded rooms unchanged.
        await dbFile.SeedAsync();
        var secondRun = await dbFile.QueryAsync(async (_, db) => await GetChatRowsAsync(db));
        Assert.Equal(14, secondRun.Count);
        Assert.Equal(firstRun.rows, secondRun);
    }
}

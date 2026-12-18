using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Web.Areas.Admin.Controllers;
using TaiNgheVN.Web.Hubs;
using TaiNgheVN.Web.Services;

namespace TaiNgheVN.Tests;

/// <summary>
/// Regression tests for ISSUE-MSG-007:
/// The admin notification bell must keep synchronizing through the polling endpoint
/// (/Admin/Orders/GetUnreadNotifications) when SignalR is unavailable, disconnected,
/// or the CDN fails to load. Polling must not return early on missing signalR, must
/// coalesce/ignore failed requests, refresh after mark-read actions, and keep the
/// existing escaped rendering, AdminHub authorization and stealth-404 behavior intact.
/// </summary>
public class AuditFix_ISSUE_MSG_007_Tests
{
    private sealed class RecordingHubClients : IHubClients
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

        public IClientProxy All => ProxyFor("All");
        public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => ProxyFor("AllExcept");
        public IClientProxy Client(string connectionId) => ProxyFor("Client:" + connectionId);
        public IClientProxy Clients(IReadOnlyList<string> connectionIds) => ProxyFor("Clients");
        public IClientProxy Group(string groupName) => ProxyFor("Group:" + groupName);
        public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => ProxyFor("GroupExcept:" + groupName);
        public IClientProxy Groups(IReadOnlyList<string> groupNames) => ProxyFor("Groups");
        public IClientProxy User(string userId) => ProxyFor("User:" + userId);
        public IClientProxy Users(IReadOnlyList<string> userIds) => ProxyFor("Users");
    }

    private sealed class NoopGroupManager : IGroupManager
    {
        public Task AddToGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RemoveFromGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class RecordingGroupManager : IGroupManager
    {
        public List<(string ConnectionId, string GroupName)> Added { get; } = new();
        public Task AddToGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default)
        {
            Added.Add((connectionId, groupName));
            return Task.CompletedTask;
        }
        public Task RemoveFromGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class RecordingAdminHubContext : IHubContext<AdminHub>
    {
        public RecordingHubClients Clients { get; } = new();
        public IGroupManager Groups { get; } = new NoopGroupManager();
        IHubClients IHubContext<AdminHub>.Clients => Clients;
    }

    private sealed class FakeHubCallerContext : HubCallerContext
    {
        public FakeHubCallerContext(string connectionId, ClaimsPrincipal user)
        {
            ConnectionId = connectionId;
            User = user;
        }

        public override string ConnectionId { get; }
        public override string? UserIdentifier => null;
        public override ClaimsPrincipal? User { get; }
        public override IDictionary<object, object?> Items { get; } = new Dictionary<object, object?>();
        public override IFeatureCollection Features { get; } = new FeatureCollection();
        public override CancellationToken ConnectionAborted { get; } = CancellationToken.None;
        public override void Abort() { }
    }

    private sealed class OrdersEnv : IAsyncDisposable
    {
        public required SqliteConnection Connection { get; init; }
        public required AppDbContext Db { get; init; }
        public required RecordingAdminHubContext Hub { get; init; }
        public required OrdersController Controller { get; init; }

        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
            await Connection.DisposeAsync();
        }
    }

    private static async Task<OrdersEnv> CreateOrdersEnvAsync()
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(connection)
            .Options;
        var db = new AppDbContext(options);
        await db.Database.MigrateAsync();

        var hub = new RecordingAdminHubContext();
        var controller = new OrdersController(
            db,
            hub,
            new StockService(db),
            new AuditLogger(db, new HttpContextAccessor()))
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

        return new OrdersEnv
        {
            Connection = connection,
            Db = db,
            Hub = hub,
            Controller = controller
        };
    }

    private static Order NewOrder(
        DateTime orderDateUtc,
        OrderStatus status,
        long discountedTotal,
        string shippingName,
        bool isReadByAdmin = false)
        => new()
        {
            OrderDate = orderDateUtc,
            Status = status,
            DiscountedTotal = discountedTotal,
            Total = discountedTotal,
            IsReadByAdmin = isReadByAdmin,
            ShippingName = shippingName,
            ShippingAddress = "Test Address",
            ShippingPhone = "0900000000"
        };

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

    private static string ReadAdminLayout()
        => File.ReadAllText(ResolveRepoFile("TaiNgheVN.Web", "Areas", "Admin", "Views", "Shared", "_AdminLayout.cshtml"));

    private static string ExtractBetween(string text, string startMarker, string endMarker)
    {
        var start = text.IndexOf(startMarker, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Missing expected marker in source: {startMarker}");
        var end = text.IndexOf(endMarker, start + startMarker.Length, StringComparison.Ordinal);
        Assert.True(end > start, $"Missing expected end marker after {startMarker}: {endMarker}");
        return text.Substring(start, end - start);
    }

    // -------------------------------------------------------------------------
    // Client-side polling fallback contract
    // -------------------------------------------------------------------------

    [Fact]
    public void AdminLayout_RegistersPollingFallback_IndependentlyOfSignalR()
    {
        var layout = ReadAdminLayout();

        // Root cause: early return when signalR CDN is unavailable skipped all notification setup.
        Assert.DoesNotContain("if (typeof signalR === 'undefined') return;", layout);

        var domStart = layout.IndexOf("window.addEventListener('DOMContentLoaded'", StringComparison.Ordinal);
        Assert.True(domStart >= 0, "Admin layout must initialize notifications on DOMContentLoaded.");
        var dom = layout.Substring(domStart);

        var pollMatch = Regex.Match(
            dom,
            @"setInterval\s*\(\s*function\s*\(\)\s*\{(?<body>[\s\S]*?)\}\s*,\s*(?<ms>\d+)\s*\)",
            RegexOptions.Singleline);
        Assert.True(pollMatch.Success, "Admin layout must register a polling fallback timer inside DOMContentLoaded.");
        var intervalMs = int.Parse(pollMatch.Groups["ms"].Value);
        Assert.InRange(intervalMs, 10000, 15000);

        var pollBody = pollMatch.Groups["body"].Value;
        Assert.Contains("refreshNotifications", pollBody);
        Assert.True(
            pollBody.Contains("isHubConnected", StringComparison.Ordinal) ||
            (pollBody.Contains("connection", StringComparison.Ordinal) && pollBody.Contains("state", StringComparison.Ordinal)),
            "Polling fallback must only run its refresh while the SignalR connection is unavailable.");

        var builderIndex = dom.IndexOf("new signalR.HubConnectionBuilder", StringComparison.Ordinal);
        Assert.True(builderIndex >= 0, "Admin layout must still build the AdminHub SignalR connection.");
        Assert.True(pollMatch.Index < builderIndex,
            "Polling fallback must be registered before/independently of building the SignalR connection.");

        var initialRefreshIndex = dom.IndexOf("refreshNotifications();", StringComparison.Ordinal);
        Assert.True(initialRefreshIndex >= 0, "Notification bell must load initial state.");
        Assert.True(initialRefreshIndex < builderIndex,
            "Initial notification refresh must run even when SignalR is unavailable.");

        Assert.Contains("typeof signalR !== 'undefined'", dom);
    }

    [Fact]
    public void AdminLayout_RefreshNotifications_HandlesFailures_AndCoalescesInFlightRequests()
    {
        var layout = ReadAdminLayout();
        var refresh = ExtractBetween(layout, "function refreshNotifications()", "function adminCsrf()");

        // Network/HTTP failures must not throw unbounded promise rejections or break the bell.
        Assert.Contains("r.ok", refresh);
        Assert.Contains(".catch(", refresh);
        Assert.Contains("Array.isArray(data)", refresh);

        // Avoid overlapping/duplicate concurrent polls and stale overwrites; queue one follow-up.
        Assert.Contains("refreshInFlight", refresh);
        Assert.Contains("refreshQueued", refresh);
        Assert.Contains("refreshNotifications();", refresh);
    }

    [Fact]
    public void AdminLayout_MarkReadActions_HandleErrors_AndRefreshBellWithoutSignalR()
    {
        var layout = ReadAdminLayout();
        var markOne = ExtractBetween(layout, "window.markAsRead = function", "window.markAllAsRead = function");
        var markAll = ExtractBetween(layout, "window.markAllAsRead = function", "function isHubConnected");

        foreach (var fn in new[] { markOne, markAll })
        {
            Assert.Contains("RequestVerificationToken", fn);
            Assert.Contains("adminCsrf()", fn);
            Assert.Contains("r.ok", fn);
            Assert.Contains(".catch(", fn);
            Assert.Contains("refreshNotifications();", fn);
        }
    }

    [Fact]
    public void AdminLayout_RefreshesBell_OnVisibilityChange_Reconnect_AndPreservesHubEvents()
    {
        var layout = ReadAdminLayout();

        Assert.Contains("visibilitychange", layout);
        Assert.Contains("document.hidden", layout);
        Assert.Contains("onreconnected", layout);
        Assert.Contains("connection.on('NewOrder'", layout);
        Assert.Contains("connection.on('NotificationsRead'", layout);
        Assert.Contains("showToast(", layout);
    }

    [Fact]
    public void AdminLayout_KeepsEscapedBellRendering_AndNumericOrderIds()
    {
        var layout = ReadAdminLayout();

        Assert.Contains("escapeHtml(item.customerName)", layout);
        Assert.Contains("escapeHtml(item.totalFormatted)", layout);
        Assert.Contains("Number(item.orderId)", layout);
        Assert.Contains("el.querySelector('span').textContent = message", layout);
    }

    // -------------------------------------------------------------------------
    // Server-side polling endpoint + AdminHub preservation
    // -------------------------------------------------------------------------

    [Fact]
    public async Task GetUnreadNotifications_ReturnsLatest15PendingUnread_WithNoStoreHeaders()
    {
        await using var env = await CreateOrdersEnvAsync();
        var baseTime = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        // 17 unread pending orders; only the 15 newest must be returned.
        for (var i = 1; i <= 17; i++)
        {
            env.Db.Orders.Add(NewOrder(
                baseTime.AddMinutes(i),
                OrderStatus.Pending,
                i * 1000,
                $"Khách {i}"));
        }
        // Excluded: read pending, unread non-pending.
        env.Db.Orders.Add(NewOrder(baseTime.AddMinutes(30), OrderStatus.Pending, 222000, "Đã đọc", isReadByAdmin: true));
        env.Db.Orders.Add(NewOrder(baseTime.AddMinutes(31), OrderStatus.Confirmed, 333000, "Đã xác nhận"));
        env.Db.Orders.Add(NewOrder(baseTime.AddMinutes(32), OrderStatus.Cancelled, 444000, "Đã hủy"));
        await env.Db.SaveChangesAsync();

        var result = await env.Controller.GetUnreadNotifications();
        var json = Assert.IsType<JsonResult>(result);
        Assert.NotNull(json.Value);
        Assert.Equal("no-store, no-cache, must-revalidate", env.Controller.Response.Headers["Cache-Control"].ToString());
        Assert.Equal("no-cache", env.Controller.Response.Headers["Pragma"].ToString());

        var payload = JsonSerializer.Serialize(json.Value, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        using var doc = JsonDocument.Parse(payload);
        var items = doc.RootElement.EnumerateArray().ToList();

        Assert.Equal(15, items.Count);
        var names = items.Select(i => i.GetProperty("customerName").GetString() ?? string.Empty).ToList();
        Assert.Equal(Enumerable.Range(3, 15).Reverse().Select(i => $"Khách {i}").ToList(), names);
        Assert.All(items, item =>
        {
            Assert.True(item.GetProperty("orderId").GetInt32() > 0);
            Assert.EndsWith(" ₫", item.GetProperty("totalFormatted").GetString());
        });
    }

    [Fact]
    public async Task MarkAllAsRead_MarksPendingUnreadRead_AndBroadcastsNotificationsReadToAdmins()
    {
        await using var env = await CreateOrdersEnvAsync();
        var baseTime = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        env.Db.Orders.AddRange(
            NewOrder(baseTime.AddMinutes(1), OrderStatus.Pending, 1000, "A"),
            NewOrder(baseTime.AddMinutes(2), OrderStatus.Pending, 2000, "B"),
            NewOrder(baseTime.AddMinutes(3), OrderStatus.Pending, 3000, "C", isReadByAdmin: true),
            NewOrder(baseTime.AddMinutes(4), OrderStatus.Confirmed, 4000, "D"));
        await env.Db.SaveChangesAsync();

        var result = await env.Controller.MarkAllAsRead();

        Assert.IsType<OkResult>(result);
        var send = Assert.Single(env.Hub.Clients.Sent);
        Assert.Equal("Group:Admins", send.Target);
        Assert.Equal("NotificationsRead", send.Method);

        var orders = await env.Db.Orders.AsNoTracking().OrderBy(o => o.Id).ToListAsync();
        Assert.True(orders[0].IsReadByAdmin);
        Assert.True(orders[1].IsReadByAdmin);
        Assert.True(orders[2].IsReadByAdmin);
        Assert.False(orders[3].IsReadByAdmin);
    }

    [Fact]
    public async Task MarkAsRead_SingleOrder_BroadcastsOnce_AndSecondCallIsNoOp()
    {
        await using var env = await CreateOrdersEnvAsync();
        env.Db.Orders.Add(NewOrder(DateTime.UtcNow, OrderStatus.Pending, 5000, "A"));
        await env.Db.SaveChangesAsync();
        var id = await env.Db.Orders.Select(o => o.Id).SingleAsync();

        var first = await env.Controller.MarkAsRead(id);
        Assert.IsType<OkResult>(first);
        Assert.True((await env.Db.Orders.AsNoTracking().SingleAsync()).IsReadByAdmin);
        var send = Assert.Single(env.Hub.Clients.Sent);
        Assert.Equal("Group:Admins", send.Target);
        Assert.Equal("NotificationsRead", send.Method);

        var second = await env.Controller.MarkAsRead(id);
        Assert.IsType<OkResult>(second);
        Assert.Single(env.Hub.Clients.Sent);
    }

    [Fact]
    public async Task AdminHub_StillRequiresStaffRole_AndAddsConnectionsToAdminsGroup()
    {
        var hubType = typeof(AdminHub);
        var authorize = hubType.GetCustomAttribute<AuthorizeAttribute>();
        Assert.NotNull(authorize);
        Assert.Equal("Admin,Manager", authorize!.Roles);

        var customer = new ClaimsPrincipal(new ClaimsIdentity(new[]
        {
            new Claim(ClaimTypes.NameIdentifier, "cust-1"),
            new Claim(ClaimTypes.Role, "Customer")
        }, "TestAuth"));
        var admin = new ClaimsPrincipal(new ClaimsIdentity(new[]
        {
            new Claim(ClaimTypes.NameIdentifier, "admin-1"),
            new Claim(ClaimTypes.Role, "Admin")
        }, "TestAuth"));

        Assert.True(SecurityGuards.ShouldStealthHideAs404(new PathString("/hubs/admin"), customer));
        Assert.False(SecurityGuards.ShouldStealthHideAs404(new PathString("/hubs/admin"), admin));
        Assert.False(SecurityGuards.ShouldStealthHideAs404(
            new PathString("/hubs/admin"),
            new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.Role, "Manager") }, "TestAuth"))));

        var groups = new RecordingGroupManager();
        var hub = new AdminHub
        {
            Context = new FakeHubCallerContext("conn-adminhub", admin),
            Groups = groups
        };
        await hub.OnConnectedAsync();
        Assert.Contains(("conn-adminhub", "Admins"), groups.Added);
    }

    [Fact]
    public void NotificationEndpoints_PreserveAuthorizationAndAntiForgeryContracts()
    {
        var controller = typeof(OrdersController);
        var authorize = controller.GetCustomAttribute<AuthorizeAttribute>();
        Assert.NotNull(authorize);
        Assert.Equal("Admin,Manager", authorize!.Roles);

        var getUnread = controller.GetMethod(nameof(OrdersController.GetUnreadNotifications), BindingFlags.Public | BindingFlags.Instance);
        Assert.NotNull(getUnread);
        Assert.NotNull(getUnread!.GetCustomAttribute<HttpGetAttribute>());

        foreach (var name in new[] { nameof(OrdersController.MarkAsRead), nameof(OrdersController.MarkAllAsRead) })
        {
            var method = controller.GetMethod(name, BindingFlags.Public | BindingFlags.Instance);
            Assert.NotNull(method);
            Assert.NotNull(method!.GetCustomAttribute<HttpPostAttribute>());
            Assert.NotNull(method.GetCustomAttribute<ValidateAntiForgeryTokenAttribute>());
        }
    }
}

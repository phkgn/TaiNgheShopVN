using System.Collections;
using System.Reflection;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Web.Hubs;
using TaiNgheVN.Web.Services;
using AdminOrdersController = TaiNgheVN.Web.Areas.Admin.Controllers.OrdersController;

namespace TaiNgheVN.Tests;

/// <summary>
/// Regression tests for ISSUE-ORDER-005: the OrderStatus state machine and status presentation
/// metadata must have one source of truth (Core OrderStateMachine) consumed by the admin
/// controller and Razor views. The 6x6 transition table, payment-aware admin actions, customer
/// timeline steps, labels and view delegation are locked down here.
/// </summary>
public class AuditFix_ISSUE_ORDER_005_Tests
{
    private const string StateMachineTypeName = "TaiNgheVN.Core.Entities.OrderStateMachine";

    // ---------------------------------------------------------------------
    // 1. Transition table: full 6x6 matrix + NextStatuses agreement
    // ---------------------------------------------------------------------

    [Fact]
    public void StateMachine_NextStatuses_AndIsValidTransition_MatchFull6x6Table()
    {
        var expectedNext = new Dictionary<OrderStatus, OrderStatus[]>
        {
            [OrderStatus.Pending] = [OrderStatus.Confirmed, OrderStatus.Cancelled],
            [OrderStatus.Confirmed] = [OrderStatus.Processing, OrderStatus.Cancelled],
            [OrderStatus.Processing] = [OrderStatus.Shipped, OrderStatus.Cancelled],
            [OrderStatus.Shipped] = [OrderStatus.Delivered],
            [OrderStatus.Delivered] = [],
            [OrderStatus.Cancelled] = []
        };

        var allStatuses = Enum.GetValues<OrderStatus>();
        Assert.Equal(6, allStatuses.Length);
        Assert.Equal(allStatuses.OrderBy(s => s).ToArray(), expectedNext.Keys.OrderBy(s => s).ToArray());

        foreach (var from in allStatuses)
        {
            var actualNext = InvokeNextStatuses(from);
            Assert.Equal(expectedNext[from], actualNext);
            Assert.Equal(actualNext.Length, actualNext.Distinct().Count());

            foreach (var to in allStatuses)
            {
                var expected = expectedNext[from].Contains(to);
                Assert.Equal(expected, InvokeIsValidTransition(from, to));
                Assert.Equal(expected, actualNext.Contains(to));
            }
        }
    }

    [Fact]
    public void StateMachine_TimelineSteps_AndStatusIndex_MapFulfillmentLifecycle()
    {
        var expectedSteps = new[]
        {
            OrderStatus.Pending,
            OrderStatus.Confirmed,
            OrderStatus.Processing,
            OrderStatus.Shipped,
            OrderStatus.Delivered
        };

        Assert.Equal(expectedSteps, InvokeTimelineSteps());

        for (var i = 0; i < expectedSteps.Length; i++)
        {
            Assert.Equal(i, InvokeTimelineStepIndex(expectedSteps[i]));
        }
        Assert.Equal(-1, InvokeTimelineStepIndex(OrderStatus.Cancelled));

        Assert.Equal("bi-hourglass-split", InvokeTimelineIcon(OrderStatus.Pending));
        Assert.Equal("bi-check-circle", InvokeTimelineIcon(OrderStatus.Confirmed));
        Assert.Equal("bi-gear", InvokeTimelineIcon(OrderStatus.Processing));
        Assert.Equal("bi-truck", InvokeTimelineIcon(OrderStatus.Shipped));
        Assert.Equal("bi-house-check", InvokeTimelineIcon(OrderStatus.Delivered));
    }

    [Fact]
    public void StateMachine_StatusMetadata_AndTerminalHelpers_AreConsistent()
    {
        var expectedNames = new Dictionary<OrderStatus, string>
        {
            [OrderStatus.Pending] = "Chờ xử lý",
            [OrderStatus.Confirmed] = "Đã xác nhận",
            [OrderStatus.Processing] = "Đang xử lý",
            [OrderStatus.Shipped] = "Đang giao",
            [OrderStatus.Delivered] = "Đã giao",
            [OrderStatus.Cancelled] = "Đã huỷ"
        };
        var expectedBadges = new Dictionary<OrderStatus, string>
        {
            [OrderStatus.Pending] = "bg-warning text-dark",
            [OrderStatus.Confirmed] = "bg-info text-dark",
            [OrderStatus.Processing] = "bg-primary",
            [OrderStatus.Shipped] = "bg-ship",
            [OrderStatus.Delivered] = "bg-success",
            [OrderStatus.Cancelled] = "bg-danger"
        };

        foreach (var status in Enum.GetValues<OrderStatus>())
        {
            Assert.Equal(expectedNames[status], InvokeGetStatusName(status));
            Assert.Equal(expectedBadges[status], InvokeGetStatusBadgeClass(status));
            Assert.Equal(expectedNames[status], AdminOrdersController.GetStatusName(status));
            Assert.Equal(expectedBadges[status], AdminOrdersController.GetStatusBadgeClass(status));

            var expectedTerminal = status is OrderStatus.Delivered or OrderStatus.Cancelled;
            Assert.Equal(expectedTerminal, InvokeBool("IsTerminal", status));
            Assert.Equal(!expectedTerminal, InvokeBool("IsInProgress", status));
            Assert.Equal(
                status is OrderStatus.Confirmed or OrderStatus.Processing or OrderStatus.Shipped or OrderStatus.Delivered,
                InvokeBool("IsFulfillmentStatus", status));
        }
    }

    public static IEnumerable<object[]> EffectiveNextStatusCases()
    {
        yield return [PaymentMethod.COD, OrderStatus.Pending, PaymentStatus.Unpaid, new[] { OrderStatus.Confirmed, OrderStatus.Cancelled }];
        yield return [PaymentMethod.COD, OrderStatus.Confirmed, PaymentStatus.Unpaid, new[] { OrderStatus.Processing, OrderStatus.Cancelled }];
        yield return [PaymentMethod.COD, OrderStatus.Processing, PaymentStatus.Unpaid, new[] { OrderStatus.Shipped, OrderStatus.Cancelled }];
        yield return [PaymentMethod.COD, OrderStatus.Shipped, PaymentStatus.Unpaid, new[] { OrderStatus.Delivered }];
        yield return [PaymentMethod.COD, OrderStatus.Delivered, PaymentStatus.Paid, Array.Empty<OrderStatus>()];
        yield return [PaymentMethod.COD, OrderStatus.Cancelled, PaymentStatus.Unpaid, Array.Empty<OrderStatus>()];

        // Online Pending must never offer Cancel; MoMo Pending unpaid cannot be manually confirmed.
        yield return [PaymentMethod.MoMo, OrderStatus.Pending, PaymentStatus.Pending, Array.Empty<OrderStatus>()];
        yield return [PaymentMethod.MoMo, OrderStatus.Pending, PaymentStatus.Paid, new[] { OrderStatus.Confirmed }];
        yield return [PaymentMethod.MoMo, OrderStatus.Pending, PaymentStatus.Failed, Array.Empty<OrderStatus>()];

        // BankTransfer Pending uses UpdateStatus + bank transaction code, so confirm stays available.
        yield return [PaymentMethod.BankTransfer, OrderStatus.Pending, PaymentStatus.PendingConfirmation, new[] { OrderStatus.Confirmed }];
        yield return [PaymentMethod.BankTransfer, OrderStatus.Pending, PaymentStatus.Paid, new[] { OrderStatus.Confirmed }];

        // Post-Pending online unpaid orders can be cancelled but not fulfilled until payment proof exists.
        yield return [PaymentMethod.BankTransfer, OrderStatus.Confirmed, PaymentStatus.Pending, new[] { OrderStatus.Cancelled }];
        yield return [PaymentMethod.BankTransfer, OrderStatus.Confirmed, PaymentStatus.Paid, new[] { OrderStatus.Processing, OrderStatus.Cancelled }];
        yield return [PaymentMethod.MoMo, OrderStatus.Processing, PaymentStatus.Pending, new[] { OrderStatus.Cancelled }];
        yield return [PaymentMethod.MoMo, OrderStatus.Processing, PaymentStatus.Paid, new[] { OrderStatus.Shipped, OrderStatus.Cancelled }];
        yield return [PaymentMethod.MoMo, OrderStatus.Shipped, PaymentStatus.Pending, Array.Empty<OrderStatus>()];
        yield return [PaymentMethod.MoMo, OrderStatus.Shipped, PaymentStatus.Paid, new[] { OrderStatus.Delivered }];

        // RMA keeps PaymentStatus.Refunded independent from OrderStatus; it cannot re-open fulfillment.
        yield return [PaymentMethod.BankTransfer, OrderStatus.Confirmed, PaymentStatus.Refunded, new[] { OrderStatus.Cancelled }];
        yield return [PaymentMethod.MoMo, OrderStatus.Delivered, PaymentStatus.Refunded, Array.Empty<OrderStatus>()];
    }

    [Theory]
    [MemberData(nameof(EffectiveNextStatusCases))]
    public void StateMachine_NextStatusesForOrder_AppliesPaymentAndCancellationGuards(
        PaymentMethod method,
        OrderStatus status,
        PaymentStatus paymentStatus,
        OrderStatus[] expected)
    {
        var order = new Order
        {
            PaymentMethod = method,
            Status = status,
            PaymentStatus = paymentStatus
        };

        Assert.Equal(expected, InvokeNextStatuses(order));
    }

    // ---------------------------------------------------------------------
    // 2. Controller + views consume the shared helper (no duplicated maps)
    // ---------------------------------------------------------------------

    [Fact]
    public void AdminOrdersController_DelegatesStateMachineAndLabelsWithoutDuplicatedMaps()
    {
        var source = ReadRepoFile("TaiNgheVN.Web", "Areas", "Admin", "Controllers", "OrdersController.cs");

        Assert.Contains("OrderStateMachine.IsValidTransition(oldStatus, newStatus)", source);
        Assert.Contains("OrderStateMachine.GetStatusName", source);
        Assert.Contains("OrderStateMachine.GetStatusBadgeClass", source);

        Assert.DoesNotContain("(OrderStatus.Pending, OrderStatus.Confirmed) => true", source);
        Assert.DoesNotContain("OrderStatus.Pending => \"Chờ xử lý\"", source);
        Assert.DoesNotContain("OrderStatus.Delivered => \"bg-success\"", source);
        Assert.DoesNotContain("private static bool IsValidTransition", source);
    }

    [Fact]
    public void AdminOrderDetailsView_UsesSharedNextStatusesAndTimeline_NoManualSwitch()
    {
        var view = ReadRepoFile("TaiNgheVN.Web", "Areas", "Admin", "Views", "Orders", "Details.cshtml");

        Assert.Contains("OrderStateMachine.NextStatuses(Model)", view);
        Assert.Contains("OrderStateMachine.TimelineSteps", view);
        Assert.Contains("OrderStateMachine.GetTimelineStepIndex(Model.Status)", view);
        Assert.Contains("OrderStateMachine.GetStatusName", view);
        Assert.Contains("OrderStateMachine.GetStatusBadgeClass", view);
        Assert.Contains("OrderStateMachine.IsFulfillmentStatus(Model.Status)", view);

        Assert.DoesNotContain("switch (Model.Status)", view);
        Assert.DoesNotContain("nextStatuses.Add", view);
        Assert.DoesNotContain("case TaiNgheVN.Core.Entities.OrderStatus.", view);
        Assert.DoesNotContain("var steps = new[]", view);
        Assert.DoesNotContain("Html.Raw", view);
    }

    [Fact]
    public void CustomerOrderDetailsView_UsesSharedTimelineAndLabels_NoDuplicatedStepsOrSwitch()
    {
        var view = ReadRepoFile("TaiNgheVN.Web", "Views", "Account", "OrderDetails.cshtml");

        Assert.Contains("OrderStateMachine.GetStatusName(Model.Status)", view);
        Assert.Contains("OrderStateMachine.GetStatusBadgeClass(Model.Status)", view);
        Assert.Contains("OrderStateMachine.TimelineSteps", view);
        Assert.Contains("OrderStateMachine.GetTimelineStepIndex(Model.Status)", view);
        Assert.Contains("OrderStateMachine.GetTimelineIcon", view);

        Assert.DoesNotContain("Model.Status switch", view);
        Assert.DoesNotContain("OrderStatus.Pending => 0", view);
        Assert.DoesNotContain("var steps = new[]", view);
        Assert.DoesNotContain("(\"Chờ xử lý\",", view);
        Assert.DoesNotContain("(\"Đã xác nhận\",", view);
        Assert.DoesNotContain("(\"Đang xử lý\",", view);
        Assert.DoesNotContain("(\"Đang giao\",", view);
        Assert.DoesNotContain("(\"Đã giao\",", view);
        Assert.DoesNotContain("Html.Raw", view);
    }

    [Fact]
    public void SiblingOrderViews_ConsumeSharedStatusMetadata_NotLocalLabelMaps()
    {
        var myOrders = ReadRepoFile("TaiNgheVN.Web", "Views", "Account", "MyOrders.cshtml");
        Assert.Contains("OrderStateMachine.GetStatusName(order.Status)", myOrders);
        Assert.Contains("OrderStateMachine.GetStatusBadgeClass(order.Status)", myOrders);
        Assert.Contains("OrderStateMachine.IsInProgress", myOrders);
        Assert.DoesNotContain(
            "o.Status != TaiNgheVN.Core.Entities.OrderStatus.Delivered && o.Status != TaiNgheVN.Core.Entities.OrderStatus.Cancelled",
            myOrders);

        var profile = ReadRepoFile("TaiNgheVN.Web", "Views", "Account", "Profile.cshtml");
        Assert.Contains("OrderStateMachine.GetStatusName(order.Status)", profile);
        Assert.Contains("OrderStateMachine.GetStatusBadgeClass(order.Status)", profile);

        var reports = ReadRepoFile("TaiNgheVN.Web", "Areas", "Admin", "Views", "Reports", "Index.cshtml");
        Assert.Contains("OrderStateMachine.GetStatusName", reports);
        Assert.Contains("OrderStateMachine.GetStatusBadgeClass", reports);
        Assert.DoesNotContain("\"Pending\" => \"Chờ xử lý\"", reports);
        Assert.DoesNotContain("\"Delivered\" => \"bg-success\"", reports);

        var success = ReadRepoFile("TaiNgheVN.Web", "Views", "Checkout", "Success.cshtml");
        Assert.Contains("OrderStateMachine.GetStatusName", success);
        Assert.Contains("OrderStateMachine.FulfillmentStatuses", success);
        Assert.Contains("orderStatusLabelsJson", success);
        Assert.Contains("fulfillmentStatusesJson", success);
        Assert.DoesNotContain("Pending: 'Chờ xử lý'", success);
        Assert.DoesNotContain("Cancelled: 'Đã huỷ'", success);
    }

    // ---------------------------------------------------------------------
    // 3. Admin UpdateStatus keeps auth, validation and atomic audit behavior
    // ---------------------------------------------------------------------

    [Fact]
    public async Task AdminUpdateStatus_UsesStateMachine_WithMigratedDatabase_AndPreservesAudit()
    {
        await using var env = await CreateEnvAsync();
        var order = NewOrder(OrderStatus.Pending, PaymentMethod.COD);
        env.Db.Orders.Add(order);
        await env.Db.SaveChangesAsync();

        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.NameIdentifier, "missing-admin"),
                new Claim(ClaimTypes.Name, "Admin Test")
            }, "TestAuth"))
        };
        var controller = BuildAdminOrdersController(env.Db, http);

        var valid = await controller.UpdateStatus(order.Id, OrderStatus.Confirmed);
        Assert.IsType<RedirectToActionResult>(valid);
        Assert.Null(controller.TempData["Error"]);
        Assert.False(string.IsNullOrWhiteSpace(controller.TempData["Success"] as string));

        env.Db.ChangeTracker.Clear();
        Assert.Equal(OrderStatus.Confirmed, (await env.Db.Orders.AsNoTracking().SingleAsync(o => o.Id == order.Id)).Status);
        var log = await env.Db.OrderLogs.AsNoTracking().SingleAsync(l => l.OrderId == order.Id);
        Assert.Equal(OrderStatus.Pending, log.OldStatus);
        Assert.Equal(OrderStatus.Confirmed, log.NewStatus);
        Assert.True(await env.Db.AuditLogs.AsNoTracking().AnyAsync(a =>
            a.EntityName == "Order" && a.EntityId == order.Id.ToString() && a.Action == "StatusChange"));

        // Confirmed -> Delivered is not a valid transition (must pass through Processing/Shipped).
        var invalid = await controller.UpdateStatus(order.Id, OrderStatus.Delivered);
        Assert.IsType<RedirectToActionResult>(invalid);
        Assert.False(string.IsNullOrWhiteSpace(controller.TempData["Error"] as string));
        env.Db.ChangeTracker.Clear();
        Assert.Equal(OrderStatus.Confirmed, (await env.Db.Orders.AsNoTracking().SingleAsync(o => o.Id == order.Id)).Status);
        Assert.Equal(1, await env.Db.OrderLogs.AsNoTracking().CountAsync(l => l.OrderId == order.Id));
    }

    [Fact]
    public void AdminUpdateStatus_KeepsRoleRestrictionAndAntiforgery()
    {
        var authorize = typeof(AdminOrdersController)
            .GetCustomAttributes(typeof(AuthorizeAttribute), inherit: true)
            .OfType<AuthorizeAttribute>()
            .FirstOrDefault();
        Assert.NotNull(authorize);
        Assert.Equal("Admin,Manager", authorize!.Roles);

        var update = typeof(AdminOrdersController).GetMethod(
            nameof(AdminOrdersController.UpdateStatus),
            BindingFlags.Public | BindingFlags.Instance);
        Assert.NotNull(update);
        Assert.Contains(update!.GetCustomAttributes(typeof(HttpPostAttribute), inherit: true), a => a is HttpPostAttribute);
        Assert.Contains(update.GetCustomAttributes(typeof(ValidateAntiForgeryTokenAttribute), inherit: true),
            a => a is ValidateAntiForgeryTokenAttribute);
    }

    // ---------------------------------------------------------------------
    // Reflection helpers keep the red test compiling against the pre-fix baseline
    // ---------------------------------------------------------------------

    private static Type RequireStateMachineType()
    {
        var type = typeof(Order).Assembly.GetType(StateMachineTypeName, throwOnError: false);
        Assert.True(type is not null,
            $"{StateMachineTypeName} is missing; OrderStatus state machine/presentation metadata must live in Core (ISSUE-ORDER-005).");
        return type!;
    }

    private static MethodInfo RequireStaticMethod(string name, params Type[] parameterTypes)
    {
        var type = RequireStateMachineType();
        var method = type.GetMethod(
            name,
            BindingFlags.Public | BindingFlags.Static,
            binder: null,
            types: parameterTypes,
            modifiers: null);
        Assert.True(method is not null,
            $"{StateMachineTypeName}.{name}({string.Join(", ", parameterTypes.Select(t => t.Name))}) is missing (ISSUE-ORDER-005).");
        return method!;
    }

    private static OrderStatus[] InvokeNextStatuses(OrderStatus from)
    {
        var method = RequireStaticMethod("NextStatuses", typeof(OrderStatus));
        var result = method.Invoke(null, [from]);
        Assert.NotNull(result);
        return ((IEnumerable)result!).Cast<OrderStatus>().ToArray();
    }

    private static OrderStatus[] InvokeNextStatuses(Order order)
    {
        var type = RequireStateMachineType();
        var method = type.GetMethod(
            "NextStatuses",
            BindingFlags.Public | BindingFlags.Static,
            binder: null,
            types: [typeof(Order)],
            modifiers: null);
        Assert.True(method is not null,
            $"{StateMachineTypeName}.NextStatuses(Order) is missing; admin buttons must use the shared payment-aware state machine (ISSUE-ORDER-005).");
        var result = method!.Invoke(null, [order]);
        Assert.NotNull(result);
        return ((IEnumerable)result!).Cast<OrderStatus>().ToArray();
    }

    private static bool InvokeIsValidTransition(OrderStatus from, OrderStatus to)
    {
        var method = RequireStaticMethod("IsValidTransition", typeof(OrderStatus), typeof(OrderStatus));
        return Assert.IsType<bool>(method.Invoke(null, [from, to]));
    }

    private static string InvokeGetStatusName(OrderStatus status)
    {
        var method = RequireStaticMethod("GetStatusName", typeof(OrderStatus));
        return Assert.IsType<string>(method.Invoke(null, [status]));
    }

    private static string InvokeGetStatusBadgeClass(OrderStatus status)
    {
        var method = RequireStaticMethod("GetStatusBadgeClass", typeof(OrderStatus));
        return Assert.IsType<string>(method.Invoke(null, [status]));
    }

    private static OrderStatus[] InvokeTimelineSteps()
    {
        var type = RequireStateMachineType();
        var method = type.GetMethod("GetTimelineSteps", BindingFlags.Public | BindingFlags.Static, null, Type.EmptyTypes, null);
        object? value;
        if (method is not null)
        {
            value = method.Invoke(null, null);
        }
        else
        {
            var prop = type.GetProperty("TimelineSteps", BindingFlags.Public | BindingFlags.Static);
            Assert.True(prop is not null,
                $"{StateMachineTypeName}.TimelineSteps / GetTimelineSteps() is missing (ISSUE-ORDER-005).");
            value = prop!.GetValue(null);
        }
        Assert.NotNull(value);
        return ((IEnumerable)value!).Cast<OrderStatus>().ToArray();
    }

    private static int InvokeTimelineStepIndex(OrderStatus status)
    {
        var method = RequireStaticMethod("GetTimelineStepIndex", typeof(OrderStatus));
        return Assert.IsType<int>(method.Invoke(null, [status]));
    }

    private static string InvokeTimelineIcon(OrderStatus status)
    {
        var method = RequireStaticMethod("GetTimelineIcon", typeof(OrderStatus));
        return Assert.IsType<string>(method.Invoke(null, [status]));
    }

    private static bool InvokeBool(string methodName, OrderStatus status)
    {
        var method = RequireStaticMethod(methodName, typeof(OrderStatus));
        return Assert.IsType<bool>(method.Invoke(null, [status]));
    }

    private static Order NewOrder(OrderStatus status, PaymentMethod method) => new()
    {
        Status = status,
        PaymentMethod = method,
        PaymentStatus = PaymentStatusHelper.InitialStatus(method),
        Total = 100_000,
        DiscountedTotal = 100_000,
        ShippingName = "Order005 Customer",
        ShippingAddress = "123 Order005 Street",
        ShippingPhone = "0901234567",
        OrderDate = DateTime.UtcNow
    };

    private static AdminOrdersController BuildAdminOrdersController(AppDbContext db, DefaultHttpContext http)
    {
        var controller = new AdminOrdersController(
            db,
            new NoopHubContext<AdminHub>(),
            new StockService(db),
            new AuditLogger(db, new HttpContextAccessor { HttpContext = http }))
        {
            ControllerContext = new ControllerContext { HttpContext = http },
            TempData = new TempDataDictionary(http, new DummyTempDataProvider())
        };
        return controller;
    }

    private static string ReadRepoFile(params string[] relativePath)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(new[] { dir.FullName }.Concat(relativePath).ToArray());
            if (File.Exists(candidate)) return File.ReadAllText(candidate);
            dir = dir.Parent;
        }
        throw new FileNotFoundException("Repo file not found for test: " + string.Join('/', relativePath));
    }

    private static async Task<TestEnv> CreateEnvAsync()
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(connection)
            .Options;
        var db = new AppDbContext(options);
        // DB-011 guard: exercise the real EF migration pipeline instead of EnsureCreated.
        await db.Database.MigrateAsync();
        return new TestEnv(connection, db);
    }

    private sealed class TestEnv : IAsyncDisposable
    {
        private readonly SqliteConnection _connection;

        public TestEnv(SqliteConnection connection, AppDbContext db)
        {
            _connection = connection;
            Db = db;
        }

        public AppDbContext Db { get; }

        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
            await _connection.DisposeAsync();
        }
    }

    private sealed class DummyTempDataProvider : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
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
        public Task AddToGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RemoveFromGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class NoopHubContext<THub> : IHubContext<THub> where THub : Hub
    {
        public IHubClients Clients { get; } = new NoopHubClients();
        public IGroupManager Groups { get; } = new NoopGroupManager();
    }
}

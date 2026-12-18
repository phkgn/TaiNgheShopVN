using System.Globalization;
using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Core.Models;
using TaiNgheVN.Core.Pricing;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Web.Areas.Admin.Controllers;
using TaiNgheVN.Web.Hubs;
using TaiNgheVN.Web.Services;

namespace TaiNgheVN.Tests;

/// <summary>
/// Regression tests for ISSUE-ORDER-009: the printed invoice must not hardcode a 10% VAT rate
/// or present VAT as an add-on computed on the shipping-inclusive total. Tax configuration lives
/// in StoreOptions and the VAT breakdown is computed in Core from the order snapshot:
/// goods subtotal -> member/coupon discounts -> goods after discounts (excl. shipping) ->
/// shipping -> payable total (<see cref="Order"/>.DiscountedTotal). VAT is only an informational
/// "already included in goods" breakdown and never changes the payable total.
/// </summary>
public class AuditFix_ISSUE_ORDER_009_Tests
{
    // ---------------------------------------------------------------------
    // 1. View contract: no hardcoded VAT, presentation reconciles snapshot lines
    // ---------------------------------------------------------------------

    [Fact]
    public void PrintInvoiceView_DoesNotHardcodeVatRateOrPresentVatAsAddOn()
    {
        var view = ReadInvoiceView();

        Assert.DoesNotContain("0.10m", view);
        Assert.DoesNotContain("taxRate", view);
        Assert.DoesNotContain("subtotalBeforeTax", view);
        Assert.DoesNotContain("taxAmount", view);
        Assert.DoesNotContain("Thuế VAT", view);
        Assert.DoesNotContain("<span>Sau giảm giá</span>", view);

        // Tax rate comes from centralized StoreOptions and the breakdown from the Core helper.
        Assert.Contains("store.VatRatePercent", view);
        Assert.Contains("OrderMath.VatBreakdown(Model, store.VatRatePercent)", view);
        Assert.Contains("@vat.Label", view);
        Assert.Contains("@vat.VatAmount.ToString(\"N0\")", view);
    }

    [Fact]
    public void PrintInvoiceView_ReconcilesSnapshotLinesWithoutInflatingTotal()
    {
        var view = ReadInvoiceView();

        var goodsIdx = view.IndexOf("Tổng hàng hoá sau giảm", StringComparison.Ordinal);
        var shippingIdx = view.IndexOf("<span>Phí vận chuyển</span>", StringComparison.Ordinal);
        var grandIdx = view.IndexOf("<span>Tổng thanh toán</span>", StringComparison.Ordinal);
        var vatIdx = view.IndexOf("@vat.Label", StringComparison.Ordinal);

        Assert.True(goodsIdx >= 0, "Invoice must show goods subtotal after discounts (excluding shipping).");
        Assert.True(shippingIdx > goodsIdx, "Shipping must be displayed separately after goods subtotal after discounts.");
        Assert.True(grandIdx > shippingIdx, "Grand total must follow the goods + shipping lines.");
        Assert.True(vatIdx > grandIdx,
            "VAT is an informational included breakdown rendered after the grand total, not an add-on line before it.");

        // Existing snapshot rendering, formatting and encoding-preserving Razor expressions stay intact.
        Assert.Contains("OrderMath.GoodsPaidTotal(Model)", view);
        Assert.Contains("Model.ShippingFee", view);
        Assert.Contains("Model.DiscountedTotal.ToString(\"N0\")", view);
        Assert.Contains("OrderMath.EffectiveMembershipDiscount(Model)", view);
        Assert.Contains("OrderMath.EffectiveCouponDiscount(Model)", view);
        Assert.Contains("Model.RefundedAmount.ToString(\"N0\")", view);
        Assert.Contains("OrderMath.NetRevenue(Model).ToString(\"N0\")", view);
    }

    // ---------------------------------------------------------------------
    // 2. Central tax configuration (StoreOptions + appsettings)
    // ---------------------------------------------------------------------

    [Fact]
    public void StoreOptions_DefinesCentralVatRate_DefaultTen_BoundFromAppSettings()
    {
        var property = RequireStoreOptionProperty("VatRatePercent");
        Assert.Equal(typeof(decimal), property.PropertyType);

        var options = new StoreOptions();
        Assert.Equal(10m, Convert.ToDecimal(property.GetValue(options)));

        var jsonPath = ResolveRepoFile("TaiNgheVN.Web", "appsettings.json");
        using var doc = JsonDocument.Parse(File.ReadAllText(jsonPath));
        Assert.True(doc.RootElement.TryGetProperty("Store", out var store), "Store section missing from appsettings.json.");
        Assert.True(store.TryGetProperty("VatRatePercent", out var rate),
            "Store:VatRatePercent must be configurable in appsettings.json (ISSUE-ORDER-009).");
        Assert.Equal(10m, rate.GetDecimal());
    }

    // ---------------------------------------------------------------------
    // 3. Core helper semantics: VAT-inclusive amount, goods-only base, labels
    // ---------------------------------------------------------------------

    [Theory]
    [InlineData(900_000L, "10", 81_818L)]
    [InlineData(850_000L, "10", 77_273L)]
    [InlineData(100_000L, "10", 9_091L)]
    [InlineData(100_000L, "8", 7_407L)]
    [InlineData(100_000L, "8.5", 7_834L)]
    [InlineData(100_000L, "0", 0L)]
    [InlineData(0L, "10", 0L)]
    [InlineData(-50_000L, "10", 0L)]
    [InlineData(100_000L, "200", 50_000L)]
    [InlineData(100_000L, "-5", 0L)]
    public void IncludedVatAmount_ComputesVatPortionInsideGoodsAmount(long amount, string rateText, long expected)
    {
        var rate = decimal.Parse(rateText, CultureInfo.InvariantCulture);

        Assert.Equal(expected, InvokeIncludedVat(amount, rate));
    }

    [Fact]
    public void VatBreakdown_UsesGoodsPaidExcludingShipping_AndLabelsVatAsIncluded()
    {
        var order = NewOrder(
            total: 1_000_000,
            memberDiscount: 100_000,
            couponDiscount: 50_000,
            shipping: 20_000,
            discountPercent: 10,
            couponPercent: 5,
            couponCode: "SAVE5");

        // 1,000,000 - 100,000 - 50,000 = 850,000 goods; + 20,000 shipping = 870,000 payable.
        Assert.Equal(850_000L, OrderMath.GoodsPaidTotal(order));
        Assert.Equal(870_000L, order.DiscountedTotal);

        var breakdown = InvokeVatBreakdown(order, 10m);

        Assert.True(ReadProp<bool>(breakdown, "IsApplicable"));
        Assert.Equal(10m, ReadProp<decimal>(breakdown, "RatePercent"));
        Assert.Equal(850_000L, ReadProp<long>(breakdown, "TaxableGoodsAmount"));
        Assert.Equal(77_273L, ReadProp<long>(breakdown, "VatAmount"));

        var label = ReadProp<string>(breakdown, "Label");
        Assert.Contains("Đã bao gồm VAT (10%)", label);
        Assert.DoesNotContain("Thuế VAT", label);
        Assert.DoesNotContain("+", label);

        // Included VAT is part of goods value (never added on top) and total stays the recorded snapshot.
        var vatAmount = ReadProp<long>(breakdown, "VatAmount");
        Assert.True(vatAmount > 0 && vatAmount < OrderMath.GoodsPaidTotal(order));
        Assert.Equal(order.DiscountedTotal, OrderMath.GoodsPaidTotal(order) + order.ShippingFee);
    }

    [Fact]
    public void VatBreakdown_WhenRateDisabledOrNoGoodsValue_IsNotApplicable()
    {
        var order = NewOrder(
            total: 1_000_000,
            memberDiscount: 100_000,
            couponDiscount: 50_000,
            shipping: 20_000,
            discountPercent: 10,
            couponPercent: 5,
            couponCode: "SAVE5");

        var disabled = InvokeVatBreakdown(order, 0m);
        Assert.False(ReadProp<bool>(disabled, "IsApplicable"));
        Assert.Equal(0L, ReadProp<long>(disabled, "VatAmount"));

        var fullyDiscounted = NewOrder(
            total: 100_000,
            memberDiscount: 100_000,
            couponDiscount: 0,
            shipping: 20_000,
            discountPercent: 10);
        Assert.Equal(0L, OrderMath.GoodsPaidTotal(fullyDiscounted));

        var noGoods = InvokeVatBreakdown(fullyDiscounted, 10m);
        Assert.False(ReadProp<bool>(noGoods, "IsApplicable"));
        Assert.Equal(0L, ReadProp<long>(noGoods, "VatAmount"));
    }

    // ---------------------------------------------------------------------
    // 4. Admin authorization and action contract stay intact
    // ---------------------------------------------------------------------

    [Fact]
    public async Task PrintInvoice_Action_RemainsAdminManagerProtectedAndReturnsOrderView()
    {
        var controllerType = typeof(OrdersController);
        var authorize = controllerType.GetCustomAttributes(typeof(AuthorizeAttribute), inherit: true)
            .OfType<AuthorizeAttribute>()
            .FirstOrDefault();
        Assert.NotNull(authorize);
        Assert.Equal("Admin,Manager", authorize!.Roles);

        var action = controllerType.GetMethod("PrintInvoice", BindingFlags.Public | BindingFlags.Instance);
        Assert.NotNull(action);

        await using var env = await CreateEnvAsync();
        var order = NewOrder(total: 500_000, shipping: 20_000, discountPercent: 0);
        env.Db.Orders.Add(order);
        await env.Db.SaveChangesAsync();

        var controller = new OrdersController(
            env.Db,
            new NoopHubContext<AdminHub>(),
            new StockService(env.Db),
            new AuditLogger(env.Db, new HttpContextAccessor()))
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

        var result = await controller.PrintInvoice(order.Id);
        var view = Assert.IsType<ViewResult>(result);
        var model = Assert.IsType<Order>(view.Model);
        Assert.Equal(order.Id, model.Id);

        var missing = await controller.PrintInvoice(int.MaxValue);
        Assert.IsType<NotFoundResult>(missing);
    }

    // ---------------------------------------------------------------------
    // Reflection helpers so this red test compiles against the pre-fix baseline
    // ---------------------------------------------------------------------

    private static PropertyInfo RequireStoreOptionProperty(string name)
    {
        var property = typeof(StoreOptions).GetProperty(name, BindingFlags.Instance | BindingFlags.Public);
        Assert.True(property is not null,
            $"StoreOptions.{name} is missing; VAT configuration must be centralized in StoreOptions (ISSUE-ORDER-009).");
        return property!;
    }

    private static MethodInfo RequireOrderMathMethod(string name, params Type[] parameterTypes)
    {
        var method = typeof(OrderMath).GetMethod(
            name,
            BindingFlags.Public | BindingFlags.Static,
            binder: null,
            types: parameterTypes,
            modifiers: null);
        Assert.True(method is not null,
            $"OrderMath.{name}(...) is missing; VAT calculation must be centralized in Core (ISSUE-ORDER-009).");
        return method!;
    }

    private static long InvokeIncludedVat(long amount, decimal rate)
    {
        var method = RequireOrderMathMethod("IncludedVatAmount", typeof(long), typeof(decimal));
        var result = method.Invoke(null, new object[] { amount, rate });
        return Assert.IsType<long>(result);
    }

    private static object InvokeVatBreakdown(Order order, decimal rate)
    {
        var method = RequireOrderMathMethod("VatBreakdown", typeof(Order), typeof(decimal));
        var result = method.Invoke(null, new object[] { order, rate });
        Assert.NotNull(result);
        return result!;
    }

    private static T ReadProp<T>(object instance, string name)
    {
        var property = instance.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.Public);
        Assert.True(property is not null, $"VAT breakdown result must expose public property {name}.");
        return Assert.IsType<T>(property!.GetValue(instance));
    }

    private static Order NewOrder(
        long total,
        long memberDiscount = 0,
        long couponDiscount = 0,
        long shipping = 0,
        int discountPercent = 0,
        int couponPercent = 0,
        string? couponCode = null)
    {
        return new Order
        {
            OrderDate = new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc),
            Status = OrderStatus.Delivered,
            Total = total,
            DiscountPercent = discountPercent,
            MembershipDiscountAmount = memberDiscount,
            CouponCode = couponCode,
            CouponDiscountPercent = couponPercent,
            CouponDiscountAmount = couponDiscount,
            ShippingFee = shipping,
            DiscountedTotal = OrderMath.GrandTotalWithShipping(total, memberDiscount, couponDiscount, shipping),
            ShippingName = "Invoice Customer",
            ShippingAddress = "123 Invoice Street",
            ShippingPhone = "0900000000",
            PaymentMethod = PaymentMethod.COD
        };
    }

    private static string ReadInvoiceView()
        => File.ReadAllText(ResolveRepoFile(
            "TaiNgheVN.Web", "Areas", "Admin", "Views", "Orders", "PrintInvoice.cshtml"));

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

    private static async Task<TestEnv> CreateEnvAsync()
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(connection)
            .Options;
        var db = new AppDbContext(options);
        // DB-011 guard: exercise the real migration pipeline instead of EnsureCreated.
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
        public Task AddToGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
        public Task RemoveFromGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }

    private sealed class NoopHubContext<THub> : IHubContext<THub> where THub : Hub
    {
        public IHubClients Clients { get; } = new NoopHubClients();
        public IGroupManager Groups { get; } = new NoopGroupManager();
    }
}
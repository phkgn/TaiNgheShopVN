using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Core.Pricing;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Web.Areas.Admin.Controllers;
using TaiNgheVN.Web.Areas.Admin.Models;
using TaiNgheVN.Web.Hubs;
using TaiNgheVN.Web.Services;

namespace TaiNgheVN.Tests;

/// <summary>
/// Regression tests for ISSUE-ADMIN-002: Dashboard best-seller "Doanh thu" must be
/// net goods revenue (after membership/coupon discounts, excluding shipping, net of
/// returned quantities) allocated per product with the shared OrderMath basis, not
/// the gross UnitPrice * Quantity sum.
/// </summary>
public class AuditFix_ISSUE_ADMIN_002_Tests
{
    private static async Task<(SqliteConnection Connection, AppDbContext Db)> CreateSqliteDbAsync()
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(connection)
            .Options;
        var db = new AppDbContext(options);
        // DB-011 guard: build the schema through real EF migrations, never EnsureCreated.
        await db.Database.MigrateAsync();
        return (connection, db);
    }

    private static DashboardController CreateController(AppDbContext db)
    {
        var userManager = CreateUserManager(db);
        return new DashboardController(db, userManager, new NoopAdminHubContext(), new StockService(db));
    }

    private static UserManager<AppUser> CreateUserManager(AppDbContext db)
    {
        var store = new UserStore<AppUser, IdentityRole, AppDbContext>(db);
        return new UserManager<AppUser>(
            store,
            Options.Create(new IdentityOptions()),
            new PasswordHasher<AppUser>(),
            Array.Empty<IUserValidator<AppUser>>(),
            Array.Empty<IPasswordValidator<AppUser>>(),
            new UpperInvariantLookupNormalizer(),
            new IdentityErrorDescriber(),
            new ServiceCollection().BuildServiceProvider(),
            NullLogger<UserManager<AppUser>>.Instance);
    }

    private static Order NewOrder(OrderStatus status, long total, long discountedTotal, long shippingFee,
        long membershipDiscount, long couponDiscount)
        => new()
        {
            OrderDate = DateTime.UtcNow.AddHours(-1),
            Status = status,
            Total = total,
            DiscountedTotal = discountedTotal,
            ShippingFee = shippingFee,
            MembershipDiscountAmount = membershipDiscount,
            DiscountPercent = 0,
            CouponDiscountAmount = couponDiscount,
            CouponDiscountPercent = 0,
            ShippingName = "Test Customer",
            ShippingAddress = "Test Address",
            ShippingPhone = "0900000000"
        };

    private static OrderItem NewItem(int productId, int quantity, long unitPrice, int returnedQuantity = 0)
        => new()
        {
            ProductId = productId,
            Quantity = quantity,
            UnitPrice = unitPrice,
            ReturnedQuantity = returnedQuantity
        };

    // -------------------------------------------------------------------------
    // 1. Multi-product discounted order: per-product best-seller revenue must
    //    allocate GoodsPaidTotal (after membership + coupon discounts, excluding
    //    shipping) proportionally to each line's gross value, so the sum of
    //    allocations equals OrderMath.GoodsPaidTotal (and not the gross items).
    // -------------------------------------------------------------------------
    [Fact]
    public async Task Index_BestSellerRevenue_AllocatesNetGoodsRevenue_NotGross()
    {
        var (connection, db) = await CreateSqliteDbAsync();
        await using var _ = db;
        using var __ = connection;

        db.Products.AddRange(
            new Product { Id = 201, Name = "Tai nghe A", Price = 500_000, Stock = 10 },
            new Product { Id = 202, Name = "Tai nghe B", Price = 1_000_000, Stock = 10 });
        await db.SaveChangesAsync();

        // Gross goods: 2 x 500,000 (line A) + 1 x 1,000,000 (line B) = 2,000,000.
        // Discounts: 100,000 membership + 200,000 coupon; shipping 50,000.
        // DiscountedTotal = 1,750,000 -> GoodsPaidTotal = 1,700,000.
        var order = NewOrder(OrderStatus.Confirmed, total: 2_000_000, discountedTotal: 1_750_000,
            shippingFee: 50_000, membershipDiscount: 100_000, couponDiscount: 200_000);
        order.OrderItems.Add(NewItem(201, quantity: 2, unitPrice: 500_000));
        order.OrderItems.Add(NewItem(202, quantity: 1, unitPrice: 1_000_000));

        // Pending order must stay outside the revenue cohort and best sellers.
        var pending = NewOrder(OrderStatus.Pending, total: 5_000_000, discountedTotal: 5_000_000,
            shippingFee: 0, membershipDiscount: 0, couponDiscount: 0);
        pending.OrderItems.Add(NewItem(201, quantity: 99, unitPrice: 500_000));

        db.Orders.AddRange(order, pending);
        await db.SaveChangesAsync();

        var controller = CreateController(db);
        var vm = Assert.IsType<DashboardViewModel>(Assert.IsType<ViewResult>(await controller.Index()).Model);

        // Dashboard total revenue keeps the existing definition (DiscountedTotal, incl. shipping).
        Assert.Equal(1, vm.TotalOrders);
        Assert.Equal(1_750_000, vm.TotalRevenue);

        Assert.Equal(2, vm.BestSellers.Count);
        var bestA = Assert.Single(vm.BestSellers, b => b.ProductId == 201);
        var bestB = Assert.Single(vm.BestSellers, b => b.ProductId == 202);
        Assert.Equal(2, bestA.TotalQuantity);
        Assert.Equal(1, bestB.TotalQuantity);

        // 1,000,000 * 1,700,000 / 2,000,000 = 850,000 for each product line.
        Assert.Equal(850_000, bestA.TotalRevenue);
        Assert.Equal(850_000, bestB.TotalRevenue);

        var goodsPaid = OrderMath.GoodsPaidTotal(order);
        Assert.Equal(1_700_000, goodsPaid);
        Assert.Equal(goodsPaid, vm.BestSellers.Sum(b => b.TotalRevenue));

        // Ordering by sold quantity is preserved (A sold 2, B sold 1).
        Assert.Equal(201, vm.BestSellers[0].ProductId);
    }

    // -------------------------------------------------------------------------
    // 2. Partial return: remaining quantities are allocated at the same net
    //    goods rate used by OrderMath.RefundAmount/GoodsPaidTotal, so the sum of
    //    product allocations equals GoodsPaidTotal minus the refunded goods
    //    amount (shipping excluded from best sellers, retained in TotalRevenue).
    // -------------------------------------------------------------------------
    [Fact]
    public async Task Index_BestSellerRevenue_WithPartialReturn_MatchesNetGoodsAfterRefund()
    {
        var (connection, db) = await CreateSqliteDbAsync();
        await using var _ = db;
        using var __ = connection;

        db.Products.AddRange(
            new Product { Id = 203, Name = "Tai nghe C", Price = 500_000, Stock = 10 },
            new Product { Id = 204, Name = "Tai nghe D", Price = 1_000_000, Stock = 10 });
        await db.SaveChangesAsync();

        // Same discounted order as above; 1 of the 2 units of product 203 was returned.
        // RefundedAmount = OrderMath.RefundAmount(500,000, 1, 2,000,000, 1,700,000) = 425,000.
        var order = NewOrder(OrderStatus.Delivered, total: 2_000_000, discountedTotal: 1_750_000,
            shippingFee: 50_000, membershipDiscount: 100_000, couponDiscount: 200_000);
        order.RefundedAmount = 425_000;
        order.OrderItems.Add(NewItem(203, quantity: 2, unitPrice: 500_000, returnedQuantity: 1));
        order.OrderItems.Add(NewItem(204, quantity: 1, unitPrice: 1_000_000));

        db.Orders.Add(order);
        await db.SaveChangesAsync();

        var controller = CreateController(db);
        var vm = Assert.IsType<DashboardViewModel>(Assert.IsType<ViewResult>(await controller.Index()).Model);

        // Dashboard total revenue = DiscountedTotal - RefundedAmount (shipping retained).
        Assert.Equal(1_325_000, vm.TotalRevenue);

        var bestC = Assert.Single(vm.BestSellers, b => b.ProductId == 203);
        var bestD = Assert.Single(vm.BestSellers, b => b.ProductId == 204);
        Assert.Equal(1, bestC.TotalQuantity);
        Assert.Equal(1, bestD.TotalQuantity);

        // C: remaining gross 500,000 * 1,700,000 / 2,000,000 = 425,000.
        // D: 1,000,000 * 1,700,000 / 2,000,000 = 850,000.
        Assert.Equal(425_000, bestC.TotalRevenue);
        Assert.Equal(850_000, bestD.TotalRevenue);

        var netGoods = OrderMath.GoodsPaidTotal(order) - order.RefundedAmount;
        Assert.Equal(1_275_000, netGoods);
        Assert.Equal(netGoods, vm.BestSellers.Sum(b => b.TotalRevenue));
    }

    // -------------------------------------------------------------------------
    // 3. The shared OrderMath allocation helper uses the same rounding basis as
    //    RefundAmount and handles non-positive/malformed inputs safely.
    // -------------------------------------------------------------------------
    [Fact]
    public void OrderMath_AllocatedGoodsRevenue_MatchesRefundBasisAndRoundsHalfAwayFromZero()
    {
        const long orderTotal = 2_000_000;
        const long goodsPaid = 1_700_000;

        Assert.Equal(850_000, OrderMath.AllocatedGoodsRevenue(1_000_000, orderTotal, goodsPaid));
        Assert.Equal(425_000, OrderMath.AllocatedGoodsRevenue(500_000, orderTotal, goodsPaid));

        // 101 * 100 / 200 = 50.5 -> 51 (half away from zero, same as RefundAmount).
        Assert.Equal(51, OrderMath.AllocatedGoodsRevenue(101, 200, 100));

        Assert.Equal(0, OrderMath.AllocatedGoodsRevenue(0, orderTotal, goodsPaid));
        Assert.Equal(0, OrderMath.AllocatedGoodsRevenue(-1, orderTotal, goodsPaid));
        Assert.Equal(0, OrderMath.AllocatedGoodsRevenue(100, 0, goodsPaid));
        Assert.Equal(0, OrderMath.AllocatedGoodsRevenue(100, orderTotal, 0));
        Assert.Equal(0, OrderMath.AllocatedGoodsRevenue(100, orderTotal, -5));
    }

    // -------------------------------------------------------------------------
    // 4. The Dashboard view must label the best-seller metric explicitly so it
    //    cannot be confused with the shipping-inclusive TotalRevenue card.
    // -------------------------------------------------------------------------
    [Fact]
    public void DashboardView_LabelsBestSellerRevenueAsNetGoodsRevenue()
    {
        var view = File.ReadAllText(ResolveRepoFile(
            "TaiNgheVN.Web", "Areas", "Admin", "Views", "Dashboard", "Index.cshtml"));

        Assert.Contains("Doanh thu hàng hóa", view, StringComparison.Ordinal);
        Assert.Contains("chưa gồm phí ship", view, StringComparison.Ordinal);
        Assert.Contains("giảm giá", view, StringComparison.Ordinal);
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

    private sealed class NoopAdminHubContext : IHubContext<AdminHub>
    {
        public IHubClients Clients { get; } = new NoopHubClients();
        public IGroupManager Groups { get; } = new NoopGroupManager();
    }
}

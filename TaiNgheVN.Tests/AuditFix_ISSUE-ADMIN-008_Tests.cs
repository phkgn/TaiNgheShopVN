using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TaiNgheVN.Core;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Web.Areas.Admin.Controllers;
using TaiNgheVN.Web.Areas.Admin.Models;
using TaiNgheVN.Web.Hubs;
using TaiNgheVN.Web.Services;

namespace TaiNgheVN.Tests;

/// <summary>
/// Regression tests for ISSUE-ADMIN-008: the Dashboard customer conversion KPI
/// must use the registered-customer cohort (role Customer, active, no staff)
/// and the same revenue-order cohort (Confirmed/Processing/Shipped/Delivered)
/// as the other Dashboard KPIs.
/// </summary>
public class AuditFix_ISSUE_ADMIN_008_Tests
{
    private static TestEnv CreateEnv()
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<AppDbContext>(o => o.UseSqlite(connection));
        services.AddIdentity<AppUser, IdentityRole>()
            .AddEntityFrameworkStores<AppDbContext>();

        var sp = services.BuildServiceProvider();
        var db = sp.GetRequiredService<AppDbContext>();
        db.Database.Migrate();

        var roleManager = sp.GetRequiredService<RoleManager<IdentityRole>>();
        foreach (var role in new[] { "Admin", "Manager", "Customer" })
        {
            var roleResult = roleManager.CreateAsync(new IdentityRole(role)).GetAwaiter().GetResult();
            Assert.True(roleResult.Succeeded, string.Join("; ", roleResult.Errors.Select(e => e.Description)));
        }

        return new TestEnv(connection, sp, db);
    }

    private static async Task<AppUser> CreateUserAsync(
        TestEnv env,
        string email,
        string fullName,
        string? role = "Customer",
        bool locked = false)
    {
        var user = new AppUser
        {
            UserName = email,
            Email = email,
            FullName = fullName,
            EmailConfirmed = true
        };

        var create = await env.UserManager.CreateAsync(user, "Test@123");
        Assert.True(create.Succeeded, string.Join("; ", create.Errors.Select(e => e.Description)));

        if (role is not null)
        {
            var addRole = await env.UserManager.AddToRoleAsync(user, role);
            Assert.True(addRole.Succeeded, string.Join("; ", addRole.Errors.Select(e => e.Description)));
        }

        if (locked)
        {
            Assert.True((await env.UserManager.SetLockoutEnabledAsync(user, true)).Succeeded);
            var lockResult = await env.UserManager.SetLockoutEndDateAsync(user, DateTimeOffset.UtcNow.AddDays(30));
            Assert.True(lockResult.Succeeded, string.Join("; ", lockResult.Errors.Select(e => e.Description)));
        }

        return user;
    }

    private static DateTime LocalNoonUtc(DateTime localDate)
        => DateTime.SpecifyKind(localDate.Date.AddHours(12), DateTimeKind.Local).ToUniversalTime();

    private static Order NewOrder(DateTime orderDateUtc, OrderStatus status, long discountedTotal, string? userId = null)
        => new()
        {
            UserId = userId,
            OrderDate = orderDateUtc,
            Status = status,
            DiscountedTotal = discountedTotal,
            Total = discountedTotal,
            ShippingName = "Test Customer",
            ShippingAddress = "Test Address",
            ShippingPhone = "0900000000"
        };

    private static DashboardController CreateController(AppDbContext db, UserManager<AppUser> userManager)
        => new(db, userManager, new NoopAdminHubContext(), new StockService(db));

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

    // -------------------------------------------------------------------------
    // 1. Only active Customer-role accounts are in the denominator; only those
    //    with a revenue-cohort order are in the numerator. Cancelled/Pending
    //    orders, staff orders, guest orders must not inflate the conversion.
    // -------------------------------------------------------------------------
    [Fact]
    public async Task Index_ConversionRate_UsesRevenueCohortCustomers_AndExcludesStaffAndNonRevenueOrders()
    {
        using var env = CreateEnv();
        var admin = await CreateUserAsync(env, "admin@test.local", "Admin", "Admin");
        var manager = await CreateUserAsync(env, "manager@test.local", "Manager", "Manager");
        var cancelledOnly = await CreateUserAsync(env, "cancelled@test.local", "Customer Cancelled", "Customer");
        var confirmed = await CreateUserAsync(env, "confirmed@test.local", "Customer Confirmed", "Customer");
        var pendingOnly = await CreateUserAsync(env, "pending@test.local", "Customer Pending", "Customer");

        var nowUtc = LocalNoonUtc(DateTime.UtcNow.ToLocalFromUtc().Date);
        env.Db.Orders.AddRange(
            NewOrder(nowUtc, OrderStatus.Cancelled, 100_000, cancelledOnly.Id),
            NewOrder(nowUtc, OrderStatus.Confirmed, 200_000, confirmed.Id),
            NewOrder(nowUtc, OrderStatus.Pending, 300_000, pendingOnly.Id),
            NewOrder(nowUtc, OrderStatus.Delivered, 400_000, admin.Id),
            NewOrder(nowUtc, OrderStatus.Delivered, 500_000));
        await env.Db.SaveChangesAsync();

        var controller = CreateController(env.Db, env.UserManager);
        var result = await controller.Index();
        var vm = Assert.IsType<DashboardViewModel>(Assert.IsType<ViewResult>(result).Model);

        // 3 Customer-role accounts only: Admin, Manager and guest orders are not customers.
        Assert.Equal(3, vm.TotalCustomers);
        // Only the Confirmed order belongs to the revenue cohort for a registered customer.
        Assert.Equal(1, vm.BuyingCustomers);
        Assert.Equal(33.3, vm.ConversionRate, 1);
        // Revenue cohort itself still counts all revenue orders (including staff/guest).
        Assert.Equal(3, vm.TotalOrders);
        Assert.Equal(1_100_000, vm.TotalRevenue);
    }

    // -------------------------------------------------------------------------
    // 2. All four revenue statuses count as "bought"; locked Customer accounts
    //    are excluded from both numerator and denominator.
    // -------------------------------------------------------------------------
    [Fact]
    public async Task Index_ConversionRate_IncludesAllRevenueStatuses_AndExcludesLockedCustomers()
    {
        using var env = CreateEnv();
        var confirmed = await CreateUserAsync(env, "confirmed@test.local", "Confirmed", "Customer");
        var processing = await CreateUserAsync(env, "processing@test.local", "Processing", "Customer");
        var shipped = await CreateUserAsync(env, "shipped@test.local", "Shipped", "Customer");
        var delivered = await CreateUserAsync(env, "delivered@test.local", "Delivered", "Customer");
        await CreateUserAsync(env, "noorders@test.local", "No Orders", "Customer");
        var lockedWithOrder = await CreateUserAsync(env, "locked@test.local", "Locked", "Customer", locked: true);
        var admin = await CreateUserAsync(env, "admin@test.local", "Admin", "Admin");

        var nowUtc = LocalNoonUtc(DateTime.UtcNow.ToLocalFromUtc().Date);
        env.Db.Orders.AddRange(
            NewOrder(nowUtc, OrderStatus.Confirmed, 100_000, confirmed.Id),
            NewOrder(nowUtc, OrderStatus.Processing, 100_000, processing.Id),
            NewOrder(nowUtc, OrderStatus.Shipped, 100_000, shipped.Id),
            NewOrder(nowUtc, OrderStatus.Delivered, 100_000, delivered.Id),
            NewOrder(nowUtc, OrderStatus.Delivered, 100_000, lockedWithOrder.Id),
            NewOrder(nowUtc, OrderStatus.Delivered, 100_000, admin.Id));
        await env.Db.SaveChangesAsync();

        var controller = CreateController(env.Db, env.UserManager);
        var result = await controller.Index();
        var vm = Assert.IsType<DashboardViewModel>(Assert.IsType<ViewResult>(result).Model);

        // Active customers: confirmed, processing, shipped, delivered, noOrders = 5.
        // Locked customer and Admin are excluded.
        Assert.Equal(5, vm.TotalCustomers);
        // Four active customers have a revenue-cohort order.
        Assert.Equal(4, vm.BuyingCustomers);
        Assert.Equal(80.0, vm.ConversionRate, 1);
    }

    // -------------------------------------------------------------------------
    // 3. Guest orders never enter the registered-customer numerator or denominator.
    // -------------------------------------------------------------------------
    [Fact]
    public async Task Index_ConversionRate_GuestOrdersDoNotCountAsCustomers()
    {
        using var env = CreateEnv();
        await CreateUserAsync(env, "admin@test.local", "Admin", "Admin");
        await CreateUserAsync(env, "customer@test.local", "Customer", "Customer");

        var nowUtc = LocalNoonUtc(DateTime.UtcNow.ToLocalFromUtc().Date);
        env.Db.Orders.AddRange(
            NewOrder(nowUtc, OrderStatus.Delivered, 250_000),
            NewOrder(nowUtc, OrderStatus.Confirmed, 350_000),
            NewOrder(nowUtc, OrderStatus.Delivered, 450_000));
        await env.Db.SaveChangesAsync();

        var controller = CreateController(env.Db, env.UserManager);
        var result = await controller.Index();
        var vm = Assert.IsType<DashboardViewModel>(Assert.IsType<ViewResult>(result).Model);

        Assert.Equal(1, vm.TotalCustomers); // Admin excluded, customer included
        Assert.Equal(0, vm.BuyingCustomers); // guest orders do not count as a registered customer
        Assert.Equal(0.0, vm.ConversionRate, 1);
        Assert.Equal(3, vm.TotalOrders); // guest revenue still part of revenue cohort
    }

    // -------------------------------------------------------------------------
    // 4. No Customer-role accounts: conversion must be 0, never divide by zero
    //    or fall back to counting staff accounts.
    // -------------------------------------------------------------------------
    [Fact]
    public async Task Index_ConversionRate_NoCustomers_ReturnsZeroWithoutCountingStaff()
    {
        using var env = CreateEnv();
        var admin = await CreateUserAsync(env, "admin@test.local", "Admin", "Admin");
        await CreateUserAsync(env, "manager@test.local", "Manager", "Manager");

        var nowUtc = LocalNoonUtc(DateTime.UtcNow.ToLocalFromUtc().Date);
        env.Db.Orders.Add(NewOrder(nowUtc, OrderStatus.Delivered, 500_000, admin.Id));
        await env.Db.SaveChangesAsync();

        var controller = CreateController(env.Db, env.UserManager);
        var result = await controller.Index();
        var vm = Assert.IsType<DashboardViewModel>(Assert.IsType<ViewResult>(result).Model);

        Assert.Equal(0, vm.TotalCustomers);
        Assert.Equal(0, vm.BuyingCustomers);
        Assert.Equal(0.0, vm.ConversionRate, 1);
    }

    // -------------------------------------------------------------------------
    // 5. Dashboard view must label/tooltip the conversion as registered
    //    customers on the revenue-order cohort (not all orders / all accounts).
    // -------------------------------------------------------------------------
    [Fact]
    public void DashboardView_LabelAndTooltip_DescribeRegisteredCustomerConversionCohort()
    {
        var view = File.ReadAllText(ResolveRepoFile(
            "TaiNgheVN.Web", "Areas", "Admin", "Views", "Dashboard", "Index.cshtml"));

        Assert.Contains("khách đăng ký", view);
        Assert.Contains("Admin/Manager", view);
        Assert.Contains("ConversionRate", view);
    }

    private sealed class TestEnv : IDisposable
    {
        public TestEnv(SqliteConnection connection, ServiceProvider services, AppDbContext db)
        {
            Connection = connection;
            Services = services;
            Db = db;
        }

        public SqliteConnection Connection { get; }
        public ServiceProvider Services { get; }
        public AppDbContext Db { get; }
        public UserManager<AppUser> UserManager => Services.GetRequiredService<UserManager<AppUser>>();

        public void Dispose()
        {
            Services.Dispose();
            Connection.Dispose();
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

    private sealed class NoopAdminHubContext : IHubContext<AdminHub>
    {
        public IHubClients Clients { get; } = new NoopHubClients();
        public IGroupManager Groups { get; } = new NoopGroupManager();
    }
}

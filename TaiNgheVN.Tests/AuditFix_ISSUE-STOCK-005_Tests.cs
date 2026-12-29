using Microsoft.AspNetCore.Http;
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
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Web.Areas.Admin.Controllers;
using TaiNgheVN.Web.Areas.Admin.Models;
using TaiNgheVN.Web.Hubs;
using TaiNgheVN.Web.Services;
using AdminProductsController = TaiNgheVN.Web.Areas.Admin.Controllers.ProductsController;

namespace TaiNgheVN.Tests;

/// <summary>
/// Regression tests for ISSUE-STOCK-005: low-stock threshold and stock-unit scope must be
/// centralized in StockService (strictly `stock &lt; LowStockThreshold`, i.e. &lt; 5) and use
/// variant stock as the alert unit whenever a product has variants (DB-002 effective stock).
/// </summary>
public class AuditFix_ISSUE_STOCK_005_Tests
{
    private static async Task<(SqliteConnection Connection, AppDbContext Db)> CreateDbAsync()
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(connection)
            .Options;
        var db = new AppDbContext(options);
        await db.Database.MigrateAsync();

        // Remove seeded catalog rows so alert/filter counts in this fixture are deterministic.
        db.ProductVariants.RemoveRange(db.ProductVariants);
        db.Products.RemoveRange(db.Products);
        await db.SaveChangesAsync();
        return (connection, db);
    }

    private static async Task<Product> AddPlainAsync(AppDbContext db, string name, int stock)
    {
        var product = new Product { Name = name, Price = 1_000_000, Stock = stock };
        db.Products.Add(product);
        await db.SaveChangesAsync();
        return product;
    }

    private static async Task<Product> AddVariantAsync(AppDbContext db, string name, params int[] stocks)
    {
        var product = new Product
        {
            Name = name,
            Price = 1_000_000,
            Stock = stocks.Sum()
        };
        for (var i = 0; i < stocks.Length; i++)
        {
            product.Variants.Add(new ProductVariant
            {
                SKU = $"{name}-V{i}",
                Color = $"Mau{i}",
                OptionName = "Mac dinh",
                PriceType = "fixed",
                Price = 1_000_000,
                Stock = stocks[i]
            });
        }
        db.Products.Add(product);
        await db.SaveChangesAsync();
        return product;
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

    [Fact]
    public void IsLowStock_StrictlyLessThanThreshold()
    {
        Assert.Equal(5, StockService.LowStockThreshold);
        Assert.True(StockService.IsLowStock(4));
        Assert.False(StockService.IsLowStock(5));
        Assert.False(StockService.IsLowStock(6));
    }

    [Fact]
    public async Task LowStockAlertsAndFilters_ShareStrictThresholdAndVariantScope()
    {
        var (connection, db) = await CreateDbAsync();
        await using var _ = db;
        using var __ = connection;

        var variantLow = await AddVariantAsync(db, "STOCK005-VariantLow", 4, 30); // total 34, one variant < 5
        var variantAtThreshold = await AddVariantAsync(db, "STOCK005-VariantAtThreshold", 5, 30); // 5 is NOT low
        var plainAtThreshold = await AddPlainAsync(db, "STOCK005-PlainAtThreshold", 5); // 5 is NOT low
        var plainLow = await AddPlainAsync(db, "STOCK005-PlainLow", 4);
        var plainOut = await AddPlainAsync(db, "STOCK005-PlainOut", 0);
        var variantOut = await AddVariantAsync(db, "STOCK005-VariantOut", 0, 0);

        var stock = new StockService(db);

        // 1) SSOT alert query: variant-level low alerts (include 0 per legacy low-stock semantics).
        var low = await stock.GetLowStockAsync();
        var lowIds = low.Select(p => p.Id).OrderBy(id => id).ToList();
        var expectedLowIds = new[] { variantLow.Id, plainLow.Id, plainOut.Id, variantOut.Id }
            .OrderBy(id => id).ToList();
        Assert.Equal(expectedLowIds, lowIds);
        Assert.DoesNotContain(low, p => p.Id == variantAtThreshold.Id);
        Assert.DoesNotContain(low, p => p.Id == plainAtThreshold.Id);
        var lowVariantProduct = low.Single(p => p.Id == variantLow.Id);
        Assert.Contains(lowVariantProduct.Variants, v => v.Stock == 4);
        Assert.Equal(34, lowVariantProduct.EffectiveStock);

        // 2) Admin Products "low" filter: strictly < 5 on the alert unit, excludes fully out products.
        var admin = new AdminProductsController(db);
        var lowFilter = Assert.IsType<ViewResult>(
            await admin.Index(q: null, categoryId: null, filter: "low", page: 1));
        var lowFilterIds = Assert.IsAssignableFrom<IEnumerable<Product>>(lowFilter.Model)
            .Select(p => p.Id).ToHashSet();
        Assert.Contains(variantLow.Id, lowFilterIds);
        Assert.Contains(plainLow.Id, lowFilterIds);
        Assert.DoesNotContain(plainAtThreshold.Id, lowFilterIds);
        Assert.DoesNotContain(variantAtThreshold.Id, lowFilterIds);
        Assert.DoesNotContain(plainOut.Id, lowFilterIds);
        Assert.DoesNotContain(variantOut.Id, lowFilterIds);

        // 3) Admin Products "out" filter: effective stock <= 0 (all variants out for variant products).
        var outFilter = Assert.IsType<ViewResult>(
            await admin.Index(q: null, categoryId: null, filter: "out", page: 1));
        var outFilterIds = Assert.IsAssignableFrom<IEnumerable<Product>>(outFilter.Model)
            .Select(p => p.Id).ToHashSet();
        Assert.Contains(plainOut.Id, outFilterIds);
        Assert.Contains(variantOut.Id, outFilterIds);
        Assert.DoesNotContain(variantLow.Id, outFilterIds);
        Assert.DoesNotContain(plainLow.Id, outFilterIds);
        Assert.DoesNotContain(plainAtThreshold.Id, outFilterIds);

        // 4) Inventory alert list uses the same alert query.
        var inventory = new InventoryController(
            db, stock, new AuditLogger(db, new HttpContextAccessor()))
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        var inventoryResult = Assert.IsType<ViewResult>(
            await inventory.Index(productId: null, type: null, page: 1));
        Assert.IsType<ViewResult>(inventoryResult);
        var inventoryLow = Assert.IsAssignableFrom<IEnumerable<Product>>(inventory.ViewData["LowStock"]);
        Assert.Equal(expectedLowIds, inventoryLow.Select(p => p.Id).OrderBy(id => id).ToList());

        // 5) Dashboard alert card uses the same list (includes variant-low products).
        var dashboard = new DashboardController(
            db, CreateUserManager(db), new NoopAdminHubContext(), stock);
        var dashboardResult = await dashboard.Index();
        var dashboardVm = Assert.IsType<DashboardViewModel>(
            Assert.IsType<ViewResult>(dashboardResult).Model);
        Assert.Equal(expectedLowIds,
            dashboardVm.LowStockProducts.Select(p => p.Id).OrderBy(id => id).ToList());

        // 6) Reports count low units with the same strict threshold (variant rows + plain rows).
        var reports = new ReportsController(db, new ReportExporter())
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        Assert.IsType<ViewResult>(await reports.Index(from: null, to: null));
        // variantLow=1, variantAtThreshold=0, plainAtThreshold=0, plainLow=1, plainOut=1, variantOut=2
        Assert.Equal(5, reports.ViewData["LowCount"]);
    }

    [Fact]
    public void LowStockViews_UseCentralizedThresholdAndVariantDetails()
    {
        var card = File.ReadAllText(ResolveRepoFile(
            "TaiNgheVN.Web", "Views", "Shared", "_ProductCard.cshtml"));
        Assert.DoesNotContain("< 10", card);
        Assert.Contains("StockService.IsLowStock", card);

        var adminProducts = File.ReadAllText(ResolveRepoFile(
            "TaiNgheVN.Web", "Areas", "Admin", "Views", "Products", "Index.cshtml"));
        Assert.DoesNotContain("≤ 5", adminProducts);
        Assert.DoesNotContain("<= 5", adminProducts);
        Assert.Contains("StockService.LowStockThreshold", adminProducts);
        Assert.Contains("StockService.HasLowStockAlert", adminProducts);

        var inventory = File.ReadAllText(ResolveRepoFile(
            "TaiNgheVN.Web", "Components", "Admin", "InventoryManager.razor"));
        Assert.Contains("StockService.IsLowStock", inventory);

        var dashboard = File.ReadAllText(ResolveRepoFile(
            "TaiNgheVN.Web", "Areas", "Admin", "Views", "Dashboard", "Index.cshtml"));
        Assert.Contains("StockService.IsLowStock", dashboard);

        var quickView = File.ReadAllText(ResolveRepoFile(
            "TaiNgheVN.Web", "Views", "Products", "_QuickView.cshtml"));
        Assert.DoesNotContain("stock > 10", quickView);
        Assert.Contains("StockService.IsLowStock", quickView);

        var details = File.ReadAllText(ResolveRepoFile(
            "TaiNgheVN.Web", "Views", "Products", "Details.cshtml"));
        Assert.DoesNotContain("displayStock > 10", details);
        Assert.DoesNotContain("match.stock > 10", details);
        Assert.Contains("StockService.IsLowStock", details);

        var compare = File.ReadAllText(ResolveRepoFile(
            "TaiNgheVN.Web", "Components", "Compare", "CompareBoard.razor"));
        Assert.DoesNotContain("pStock > 10", compare);
        Assert.Contains("StockService.IsLowStock", compare);
    }
}

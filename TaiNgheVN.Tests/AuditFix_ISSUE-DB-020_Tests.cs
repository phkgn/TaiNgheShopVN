using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Web.Areas.Admin.Controllers;
using TaiNgheVN.Web.Areas.Admin.Models;
using TaiNgheVN.Web.Services;
using AdminOrdersController = TaiNgheVN.Web.Areas.Admin.Controllers.OrdersController;

namespace TaiNgheVN.Tests;

/// <summary>
/// Regression tests for ISSUE-DB-020:
/// Admin list screens must clamp page into [1, max(1, totalPages)] before Skip/Take,
/// expose consistent clamped page metadata, and sort timestamp ties deterministically
/// by Id descending so pagination never duplicates or skips rows when timestamps match.
/// Uses real SQLite migrations (Database.MigrateAsync), never EnsureCreated.
/// </summary>
public class AuditFix_ISSUE_DB_020_Tests
{
    private const int ReviewsPageSize = 20;
    private const int InventoryPageSize = 20;
    private const int OrdersPageSize = 15;
    private const int AuditLogsPageSize = 25;

    // ---------------------------------------------------------------------
    // Reviews
    // ---------------------------------------------------------------------

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(-20)]
    [InlineData(int.MinValue)]
    public async Task Reviews_Index_PageAtOrBelowZero_ClampsToFirstPage(int requestedPage)
    {
        await using var host = await Host.CreateAsync();
        var product = await host.SeedCatalogAsync();
        var seeded = await host.SeedReviewsAsync(product, 25, SameTimestamp);

        var result = await host.ReviewsIndexAsync(page: requestedPage);
        var expectedFirstPage = seeded
            .OrderByDescending(r => r.CreatedDate)
            .ThenByDescending(r => r.Id)
            .Take(ReviewsPageSize)
            .Select(r => r.Id)
            .ToList();

        Assert.Equal(1, result.CurrentPage);
        Assert.Equal(1, result.Page);
        Assert.Equal(2, result.TotalPages);
        Assert.Equal(25, result.TotalCount);
        Assert.Equal(expectedFirstPage, result.Model.Select(r => r.Id).ToList());
    }

    [Theory]
    [InlineData(99)]
    [InlineData(int.MaxValue)]
    public async Task Reviews_Index_PageBeyondLastPage_ClampsToLastPage(int requestedPage)
    {
        await using var host = await Host.CreateAsync();
        var product = await host.SeedCatalogAsync();
        var seeded = await host.SeedReviewsAsync(product, 25, SameTimestamp);

        var result = await host.ReviewsIndexAsync(page: requestedPage);
        var expectedLastPage = seeded
            .OrderByDescending(r => r.CreatedDate)
            .ThenByDescending(r => r.Id)
            .Skip(ReviewsPageSize)
            .Take(ReviewsPageSize)
            .Select(r => r.Id)
            .ToList();

        Assert.Equal(2, result.CurrentPage);
        Assert.Equal(2, result.Page);
        Assert.Equal(2, result.TotalPages);
        Assert.Equal(expectedLastPage, result.Model.Select(r => r.Id).ToList());
    }

    [Fact]
    public async Task Reviews_Index_EqualTimestamps_PaginateWithoutDuplicatesOrGaps_AndIdTieBreaker()
    {
        await using var host = await Host.CreateAsync();
        var product = await host.SeedCatalogAsync();
        var seeded = await host.SeedReviewsAsync(product, 45, SameTimestamp);

        var page1 = await host.ReviewsIndexAsync(page: 1);
        var page2 = await host.ReviewsIndexAsync(page: 2);
        var page3 = await host.ReviewsIndexAsync(page: 3);

        var expectedOrder = seeded
            .OrderByDescending(r => r.CreatedDate)
            .ThenByDescending(r => r.Id)
            .Select(r => r.Id)
            .ToList();

        Assert.Equal(expectedOrder.Take(20), page1.Model.Select(r => r.Id).ToList());
        Assert.Equal(expectedOrder.Skip(20).Take(20), page2.Model.Select(r => r.Id).ToList());
        Assert.Equal(expectedOrder.Skip(40).Take(20), page3.Model.Select(r => r.Id).ToList());

        var combined = page1.Model.Concat(page2.Model).Concat(page3.Model).Select(r => r.Id).ToList();
        Assert.Equal(45, combined.Count);
        Assert.Equal(45, combined.Distinct().Count());
        Assert.Equal(expectedOrder, combined);
    }

    [Fact]
    public async Task Reviews_Index_Empty_ReportsConsistentFirstPageAndTotalPages()
    {
        await using var host = await Host.CreateAsync();
        await host.SeedCatalogAsync();

        var result = await host.ReviewsIndexAsync(page: -5);

        Assert.Equal(1, result.CurrentPage);
        Assert.Equal(1, result.Page);
        Assert.Equal(1, result.TotalPages);
        Assert.Equal(0, result.TotalCount);
        Assert.Empty(result.Model);
    }

    [Fact]
    public async Task Reviews_Index_PreservesSearchFilter_WithClampedPagination()
    {
        await using var host = await Host.CreateAsync();
        var product = await host.SeedCatalogAsync("DB020 Match Product");
        var otherProduct = await host.SeedCatalogAsync("DB020 Other Product");
        var matching = await host.SeedReviewsAsync(product, 22, SameTimestamp);
        await host.SeedReviewsAsync(otherProduct, 10, SameTimestamp);

        var result = await host.ReviewsIndexAsync(search: "Match Product", page: 0);

        Assert.Equal(1, result.CurrentPage);
        Assert.Equal(22, result.TotalCount);
        Assert.Equal(2, result.TotalPages);
        var expectedFirstPage = matching
            .OrderByDescending(r => r.CreatedDate)
            .ThenByDescending(r => r.Id)
            .Take(20)
            .Select(r => r.Id)
            .ToList();
        Assert.Equal(expectedFirstPage, result.Model.Select(r => r.Id).ToList());
        Assert.Equal("Match Product", result.Search);
    }

    [Fact]
    public void ReviewsIndexView_PagerUsesClampedPrevNextLinks()
    {
        var view = File.ReadAllText(ResolveRepoFile(
            "TaiNgheVN.Web", "Areas", "Admin", "Views", "Reviews", "Index.cshtml"));
        var pager = File.ReadAllText(ResolveRepoFile(
            "TaiNgheVN.Web", "Views", "Shared", "_Pagination.cshtml"));

        Assert.Contains("~/Views/Shared/_Pagination.cshtml", view);
        Assert.Contains("var prevPage = Math.Max(1, Model.CurrentPage - 1);", pager);
        Assert.Contains("var nextPage = Math.Min(Model.TotalPages, Model.CurrentPage + 1);", pager);
        Assert.Contains("Model.PageUrl(prevPage)", pager);
        Assert.Contains("Model.PageUrl(nextPage)", pager);
        Assert.DoesNotContain("asp-route-page=\"@(currentPage - 1)\"", view);
        Assert.DoesNotContain("asp-route-page=\"@(currentPage + 1)\"", view);
    }

    // ---------------------------------------------------------------------
    // Inventory
    // ---------------------------------------------------------------------

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(-20)]
    [InlineData(int.MinValue)]
    public async Task Inventory_Index_PageAtOrBelowZero_ClampsToFirstPage(int requestedPage)
    {
        await using var host = await Host.CreateAsync();
        var product = await host.SeedCatalogAsync();
        var seeded = await host.SeedStockLogsAsync(product, 25, SameTimestamp);

        var result = await host.InventoryIndexAsync(page: requestedPage);
        var expectedFirstPage = seeded
            .OrderByDescending(s => s.Id)
            .Take(InventoryPageSize)
            .Select(s => s.Id)
            .ToList();

        Assert.Equal(1, result.Page);
        Assert.Equal(1, result.CurrentPage);
        Assert.Equal(2, result.TotalPages);
        Assert.Equal(25, result.Total);
        Assert.Equal(expectedFirstPage, result.Model.Select(s => s.Id).ToList());
    }

    [Theory]
    [InlineData(99)]
    [InlineData(int.MaxValue)]
    public async Task Inventory_Index_PageBeyondLastPage_ClampsToLastPage(int requestedPage)
    {
        await using var host = await Host.CreateAsync();
        var product = await host.SeedCatalogAsync();
        var seeded = await host.SeedStockLogsAsync(product, 25, SameTimestamp);

        var result = await host.InventoryIndexAsync(page: requestedPage);
        var expectedLastPage = seeded
            .OrderByDescending(s => s.Id)
            .Skip(InventoryPageSize)
            .Take(InventoryPageSize)
            .Select(s => s.Id)
            .ToList();

        Assert.Equal(2, result.Page);
        Assert.Equal(2, result.CurrentPage);
        Assert.Equal(2, result.TotalPages);
        Assert.Equal(expectedLastPage, result.Model.Select(s => s.Id).ToList());
    }

    [Fact]
    public async Task Inventory_Index_PreservesProductAndTypeFilter_WithClampedPagination()
    {
        await using var host = await Host.CreateAsync();
        var product = await host.SeedCatalogAsync();
        var otherProduct = await host.SeedCatalogAsync();
        var matching = await host.SeedStockLogsAsync(product, 22, SameTimestamp, StockChangeType.Import);
        await host.SeedStockLogsAsync(product, 4, SameTimestamp, StockChangeType.Sale);
        await host.SeedStockLogsAsync(otherProduct, 9, SameTimestamp, StockChangeType.Import);

        var result = await host.InventoryIndexAsync(
            productId: product.Id, type: StockChangeType.Import, page: 0);

        Assert.Equal(1, result.Page);
        Assert.Equal(1, result.CurrentPage);
        Assert.Equal(22, result.Total);
        Assert.Equal(2, result.TotalPages);
        var expectedFirstPage = matching
            .OrderByDescending(s => s.Id)
            .Take(20)
            .Select(s => s.Id)
            .ToList();
        Assert.Equal(expectedFirstPage, result.Model.Select(s => s.Id).ToList());
        Assert.All(result.Model, s =>
        {
            Assert.Equal(product.Id, s.ProductId);
            Assert.Equal(StockChangeType.Import, s.Type);
        });
    }

    [Fact]
    public async Task Inventory_Index_Empty_ReportsConsistentFirstPageAndTotalPages()
    {
        await using var host = await Host.CreateAsync();
        await host.SeedCatalogAsync();

        var result = await host.InventoryIndexAsync(page: -3);

        Assert.Equal(1, result.Page);
        Assert.Equal(1, result.CurrentPage);
        Assert.Equal(1, result.TotalPages);
        Assert.Equal(0, result.Total);
        Assert.Empty(result.Model);
    }

    // ---------------------------------------------------------------------
    // Orders
    // ---------------------------------------------------------------------

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(-15)]
    [InlineData(int.MinValue)]
    public async Task Orders_Index_PageAtOrBelowZero_ClampsToFirstPage(int requestedPage)
    {
        await using var host = await Host.CreateAsync();
        var seeded = await host.SeedOrdersAsync(35, SameTimestamp);

        var result = await host.OrdersIndexAsync(page: requestedPage);
        var expectedFirstPage = seeded
            .OrderByDescending(o => o.OrderDate)
            .ThenByDescending(o => o.Id)
            .Take(OrdersPageSize)
            .Select(o => o.Id)
            .ToList();

        Assert.Equal(1, result.CurrentPage);
        Assert.Equal(3, result.TotalPages);
        Assert.Equal(35, result.TotalOrders);
        Assert.Equal(expectedFirstPage, result.Orders.Select(o => o.Id).ToList());
    }

    [Theory]
    [InlineData(99)]
    [InlineData(int.MaxValue)]
    public async Task Orders_Index_PageBeyondLastPage_ClampsToLastPage(int requestedPage)
    {
        await using var host = await Host.CreateAsync();
        var seeded = await host.SeedOrdersAsync(35, SameTimestamp);

        var result = await host.OrdersIndexAsync(page: requestedPage);
        var expectedLastPage = seeded
            .OrderByDescending(o => o.OrderDate)
            .ThenByDescending(o => o.Id)
            .Skip(30)
            .Take(OrdersPageSize)
            .Select(o => o.Id)
            .ToList();

        Assert.Equal(3, result.CurrentPage);
        Assert.Equal(3, result.TotalPages);
        Assert.Equal(expectedLastPage, result.Orders.Select(o => o.Id).ToList());
    }

    [Fact]
    public async Task Orders_Index_EqualTimestamps_PaginateWithoutDuplicatesOrGaps_AndIdTieBreaker()
    {
        await using var host = await Host.CreateAsync();
        var seeded = await host.SeedOrdersAsync(35, SameTimestamp);

        var page1 = await host.OrdersIndexAsync(page: 1);
        var page2 = await host.OrdersIndexAsync(page: 2);
        var page3 = await host.OrdersIndexAsync(page: 3);

        var expectedOrder = seeded
            .OrderByDescending(o => o.OrderDate)
            .ThenByDescending(o => o.Id)
            .Select(o => o.Id)
            .ToList();

        Assert.Equal(expectedOrder.Take(15), page1.Orders.Select(o => o.Id).ToList());
        Assert.Equal(expectedOrder.Skip(15).Take(15), page2.Orders.Select(o => o.Id).ToList());
        Assert.Equal(expectedOrder.Skip(30).Take(15), page3.Orders.Select(o => o.Id).ToList());

        var combined = page1.Orders.Concat(page2.Orders).Concat(page3.Orders).Select(o => o.Id).ToList();
        Assert.Equal(35, combined.Count);
        Assert.Equal(35, combined.Distinct().Count());
        Assert.Equal(expectedOrder, combined);
    }

    [Fact]
    public async Task Orders_Index_Empty_ReportsConsistentFirstPageAndTotalPages()
    {
        await using var host = await Host.CreateAsync();

        var result = await host.OrdersIndexAsync(page: -4);

        Assert.Equal(1, result.CurrentPage);
        Assert.Equal(1, result.TotalPages);
        Assert.Equal(0, result.TotalOrders);
        Assert.Empty(result.Orders);
    }

    [Fact]
    public async Task Orders_Index_PreservesStatusAndSearchFilters_WithClampedPagination()
    {
        await using var host = await Host.CreateAsync();
        var match = await host.SeedOrdersAsync(17, SameTimestamp, status: OrderStatus.Confirmed, namePrefix: "FindMe");
        await host.SeedOrdersAsync(5, SameTimestamp, status: OrderStatus.Pending, namePrefix: "FindMe");
        await host.SeedOrdersAsync(6, SameTimestamp, status: OrderStatus.Confirmed, namePrefix: "Other");

        var result = await host.OrdersIndexAsync(page: 0, status: OrderStatus.Confirmed, q: "FindMe");

        Assert.Equal(1, result.CurrentPage);
        Assert.Equal(2, result.TotalPages);
        Assert.Equal(17, result.TotalOrders);
        var expectedFirstPage = match
            .OrderByDescending(o => o.OrderDate)
            .ThenByDescending(o => o.Id)
            .Take(15)
            .Select(o => o.Id)
            .ToList();
        Assert.Equal(expectedFirstPage, result.Orders.Select(o => o.Id).ToList());
        Assert.All(result.Orders, o =>
        {
            Assert.Equal(OrderStatus.Confirmed, o.Status);
            Assert.Contains("FindMe", o.ShippingName);
        });
    }

    [Fact]
    public async Task Orders_ExportCsv_EqualTimestamps_OrderedByIdDescending()
    {
        await using var host = await Host.CreateAsync();
        var seeded = await host.SeedOrdersAsync(3, SameTimestamp);

        var file = await host.OrdersExportCsvAsync();
        var text = Encoding.UTF8.GetString(file.FileContents).TrimStart('\uFEFF');
        var dataLines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Skip(1)
            .Select(l => l.TrimEnd('\r'))
            .ToList();

        var expected = seeded
            .OrderByDescending(o => o.OrderDate)
            .ThenByDescending(o => o.Id)
            .Select(o => o.Id.ToString())
            .ToList();

        Assert.Equal(expected, dataLines.Select(l => l.Split(',')[0]).ToList());
    }

    // ---------------------------------------------------------------------
    // AuditLogs (preserve ADMIN-018 clamp/search; consistent metadata)
    // ---------------------------------------------------------------------

    [Fact]
    public async Task AuditLogs_Index_ExposesConsistentClampedPageMetadata()
    {
        await using var host = await Host.CreateAsync();
        await host.SeedAuditLogsAsync(60, SameTimestamp);

        var low = await host.AuditLogsIndexAsync(page: 0);
        Assert.Equal(1, low.Page);
        Assert.Equal(1, low.CurrentPage);
        Assert.Equal(3, low.TotalPages);
        Assert.Equal(60, low.Total);

        var high = await host.AuditLogsIndexAsync(page: 999);
        Assert.Equal(3, high.Page);
        Assert.Equal(3, high.CurrentPage);
        Assert.Equal(3, high.TotalPages);
        Assert.Equal(10, high.Model.Count);
    }

    [Fact]
    public async Task AuditLogs_Index_Empty_ReportsConsistentFirstPageAndTotalPages()
    {
        await using var host = await Host.CreateAsync();

        var result = await host.AuditLogsIndexAsync(page: -2);

        Assert.Equal(1, result.Page);
        Assert.Equal(1, result.CurrentPage);
        Assert.Equal(1, result.TotalPages);
        Assert.Equal(0, result.Total);
        Assert.Empty(result.Model);
    }

    [Fact]
    public async Task AuditLogs_Index_PreservesSearchFilter_WithClampedPagination()
    {
        await using var host = await Host.CreateAsync();
        await host.SeedAuditLogsAsync(30, SameTimestamp, entityName: "Product", entityIdPrefix: "P-");
        await host.SeedAuditLogsAsync(20, SameTimestamp, entityName: "Order", entityIdPrefix: "O-");

        var result = await host.AuditLogsIndexAsync(entity: "Product", q: "p-0", page: 0);

        Assert.Equal(1, result.Page);
        Assert.Equal(1, result.CurrentPage);
        Assert.Equal(30, result.Total);
        Assert.Equal(2, result.TotalPages);
        Assert.Equal(25, result.Model.Count);
        Assert.All(result.Model, l => Assert.Equal("Product", l.EntityName));
    }

    // ---------------------------------------------------------------------
    // Fixtures / helpers
    // ---------------------------------------------------------------------

    private static readonly DateTime SameTimestamp = new(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);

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

    private static AppUser NewUser(string id, string email) => new()
    {
        Id = id,
        UserName = email,
        NormalizedUserName = email.ToUpperInvariant(),
        Email = email,
        NormalizedEmail = email.ToUpperInvariant(),
        EmailConfirmed = true,
        FullName = "DB020 User",
        SecurityStamp = Guid.NewGuid().ToString("N"),
        ConcurrencyStamp = Guid.NewGuid().ToString("N")
    };

    private sealed record ReviewsIndexResult(
        List<Review> Model, int CurrentPage, int Page, int TotalPages, int TotalCount, string? Search);

    private sealed record InventoryIndexResult(
        List<StockLog> Model, int Page, int CurrentPage, int TotalPages, int Total);

    private sealed record AuditLogsIndexResult(
        List<AuditLog> Model, int Page, int CurrentPage, int TotalPages, int Total);

    private sealed class Host : IAsyncDisposable
    {
        private readonly SqliteConnection _connection;
        private readonly ServiceProvider _services;

        private Host(SqliteConnection connection, ServiceProvider services)
        {
            _connection = connection;
            _services = services;
        }

        public static async Task<Host> CreateAsync()
        {
            var connection = new SqliteConnection("DataSource=:memory:");
            await connection.OpenAsync();

            var services = new ServiceCollection();
            services.AddLogging();
            services.AddDbContext<AppDbContext>(o => o.UseSqlite(connection));

            var provider = services.BuildServiceProvider();
            using (var scope = provider.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                await db.Database.MigrateAsync();
            }

            return new Host(connection, provider);
        }

        public async Task<Product> SeedCatalogAsync(string name = "DB020 Headphone")
        {
            using var scope = _services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var user = NewUser("db020-owner-" + Guid.NewGuid().ToString("N"), $"db020-{Guid.NewGuid():N}@test.vn");
            var product = new Product { Name = name, Price = 100_000, Stock = 5 };
            db.Users.Add(user);
            db.Products.Add(product);
            await db.SaveChangesAsync();
            return product;
        }

        public async Task<List<Review>> SeedReviewsAsync(Product product, int count, DateTime createdDate)
        {
            using var scope = _services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            // Reviews are unique per (UserId, ProductId), so give each row its own reviewer.
            var users = Enumerable.Range(0, count).Select(i =>
            {
                var suffix = Guid.NewGuid().ToString("N");
                return NewUser($"db020-reviewer-{suffix}", $"db020-reviewer-{suffix}@test.vn");
            }).ToList();
            db.Users.AddRange(users);
            await db.SaveChangesAsync();

            var reviews = users.Select((user, i) => new Review
            {
                UserId = user.Id,
                ProductId = product.Id,
                Rating = 5,
                Comment = $"Review {i}",
                IsApproved = true,
                CreatedDate = createdDate
            }).ToList();
            db.Reviews.AddRange(reviews);
            await db.SaveChangesAsync();
            return reviews;
        }

        public async Task<List<StockLog>> SeedStockLogsAsync(
            Product product, int count, DateTime createdAt, StockChangeType type = StockChangeType.Import)
        {
            using var scope = _services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var logs = Enumerable.Range(0, count).Select(i => new StockLog
            {
                ProductId = product.Id,
                VariantId = null,
                ChangeQty = 1,
                OldStock = i,
                NewStock = i + 1,
                Type = type,
                ReferenceId = $"REF-{i}",
                PerformedBy = "admin@db020.test",
                CreatedAt = createdAt
            }).ToList();
            db.StockLogs.AddRange(logs);
            await db.SaveChangesAsync();
            return logs;
        }

        public async Task<List<Order>> SeedOrdersAsync(
            int count,
            DateTime orderDate,
            OrderStatus status = OrderStatus.Pending,
            string namePrefix = "DB020 Customer")
        {
            using var scope = _services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var orders = Enumerable.Range(0, count).Select(i => new Order
            {
                OrderDate = orderDate,
                Total = 100_000,
                DiscountedTotal = 100_000,
                Status = status,
                PaymentMethod = PaymentMethod.COD,
                PaymentStatus = PaymentStatus.Unpaid,
                ShippingName = $"{namePrefix} {i}",
                ShippingAddress = "1 Test Street",
                ShippingPhone = $"09{i:D8}"
            }).ToList();
            db.Orders.AddRange(orders);
            await db.SaveChangesAsync();
            return orders;
        }

        public async Task<List<AuditLog>> SeedAuditLogsAsync(
            int count,
            DateTime timestamp,
            string entityName = "Product",
            string entityIdPrefix = "P-")
        {
            using var scope = _services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var logs = Enumerable.Range(0, count).Select(i => new AuditLog
            {
                EntityName = entityName,
                EntityId = $"{entityIdPrefix}{i:D3}",
                Action = "Update",
                UserName = "admin@db020.test",
                Timestamp = timestamp,
                UserId = "db020-admin",
                IpAddress = "127.0.0.1"
            }).ToList();
            db.AuditLogs.AddRange(logs);
            await db.SaveChangesAsync();
            return logs;
        }

        public async Task<ReviewsIndexResult> ReviewsIndexAsync(string? search = null, int page = 1)
        {
            using var scope = _services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var http = new DefaultHttpContext();
            var controller = new ReviewsController(db, new AuditLogger(db, new HttpContextAccessor { HttpContext = http }))
            {
                ControllerContext = new ControllerContext { HttpContext = http }
            };

            var action = await controller.Index(search, page);
            var view = Assert.IsType<ViewResult>(action);
            var model = Assert.IsType<List<Review>>(view.Model);
            return new ReviewsIndexResult(
                model,
                view.ViewData["CurrentPage"] is int currentPage ? currentPage : -999,
                view.ViewData["Page"] is int p ? p : -999,
                view.ViewData["TotalPages"] is int totalPages ? totalPages : -999,
                view.ViewData["TotalCount"] is int totalCount ? totalCount : -999,
                view.ViewData["Search"] as string);
        }

        public async Task<InventoryIndexResult> InventoryIndexAsync(
            int? productId = null, StockChangeType? type = null, int page = 1)
        {
            using var scope = _services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var http = new DefaultHttpContext();
            var controller = new InventoryController(
                db,
                new StockService(db),
                new AuditLogger(db, new HttpContextAccessor { HttpContext = http }))
            {
                ControllerContext = new ControllerContext { HttpContext = http }
            };

            var action = await controller.Index(productId, type, page);
            var view = Assert.IsType<ViewResult>(action);
            var model = Assert.IsType<List<StockLog>>(view.Model);
            return new InventoryIndexResult(
                model,
                view.ViewData["Page"] is int p ? p : -999,
                view.ViewData["CurrentPage"] is int currentPage ? currentPage : -999,
                view.ViewData["TotalPages"] is int totalPages ? totalPages : -999,
                view.ViewData["Total"] is int total ? total : -999);
        }

        public async Task<AdminOrderListViewModel> OrdersIndexAsync(
            int page = 1, OrderStatus? status = null, string? q = null)
        {
            using var scope = _services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var controller = BuildOrdersController(db);

            var action = await controller.Index(page, status, q);
            var view = Assert.IsType<ViewResult>(action);
            return Assert.IsType<AdminOrderListViewModel>(view.Model);
        }

        public async Task<FileContentResult> OrdersExportCsvAsync()
        {
            using var scope = _services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var controller = BuildOrdersController(db);

            var action = await controller.ExportCsv(null, null);
            return Assert.IsType<FileContentResult>(action);
        }

        private static AdminOrdersController BuildOrdersController(AppDbContext db)
        {
            var http = new DefaultHttpContext();
            return new AdminOrdersController(
                db,
                null!,
                new StockService(db),
                new AuditLogger(db, new HttpContextAccessor { HttpContext = http }))
            {
                ControllerContext = new ControllerContext { HttpContext = http }
            };
        }

        public async Task<AuditLogsIndexResult> AuditLogsIndexAsync(
            string? entity = null, string? q = null, int page = 1)
        {
            using var scope = _services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var http = new DefaultHttpContext();
            var controller = new AuditLogsController(db)
            {
                ControllerContext = new ControllerContext { HttpContext = http }
            };

            var action = await controller.Index(entity, q, page);
            var view = Assert.IsType<ViewResult>(action);
            var model = Assert.IsType<List<AuditLog>>(view.Model);
            return new AuditLogsIndexResult(
                model,
                view.ViewData["Page"] is int p ? p : -999,
                view.ViewData["CurrentPage"] is int currentPage ? currentPage : -999,
                view.ViewData["TotalPages"] is int totalPages ? totalPages : -999,
                view.ViewData["Total"] is int total ? total : -999);
        }

        public async ValueTask DisposeAsync()
        {
            await _services.DisposeAsync();
            await _connection.DisposeAsync();
        }
    }
}

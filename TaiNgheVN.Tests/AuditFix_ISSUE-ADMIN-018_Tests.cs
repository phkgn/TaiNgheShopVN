using System.Reflection;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Web.Areas.Admin.Controllers;

namespace TaiNgheVN.Tests;

/// <summary>
/// Regression tests for ISSUE-ADMIN-018:
/// AuditLogsController.Index must clamp page into [1, max(1,totalPages)] after counting
/// (like Users/Orders), keep ordering/filter/auth intact, search EntityId as a
/// case-insensitive substring matching the "mã đối tượng" placeholder, and the view
/// pager/empty state must reflect the clamped page and real total.
/// Uses real SQLite migrations (MigrateAsync), never a schema shortcut.
/// </summary>
public class AuditFix_ISSUE_ADMIN_018_Tests
{
    private const int PageSize = 25;

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(-25)]
    [InlineData(int.MinValue)]
    public async Task Index_PageAtOrBelowZero_ClampsToFirstPage(int requestedPage)
    {
        await using var host = await AuditLogHost.CreateAsync();
        var seeded = await host.SeedLogsAsync(60, i => Log("Product", (i + 1).ToString(), "Update"));
        var expectedFirstPage = seeded
            .OrderByDescending(l => l.Id)
            .Take(PageSize)
            .Select(l => l.Id)
            .ToList();

        var result = await host.IndexAsync(page: requestedPage);

        Assert.Equal(1, result.Page);
        Assert.Equal(60, result.Total);
        Assert.Equal(3, result.TotalPages);
        Assert.Equal(expectedFirstPage, result.Model.Select(l => l.Id).ToList());
    }

    [Theory]
    [InlineData(4)]
    [InlineData(999)]
    [InlineData(int.MaxValue)]
    public async Task Index_PageBeyondLastPage_ClampsToLastPage(int requestedPage)
    {
        await using var host = await AuditLogHost.CreateAsync();
        var seeded = await host.SeedLogsAsync(60, i => Log("Order", (i + 1).ToString(), "Update"));
        var expectedLastPage = seeded
            .OrderByDescending(l => l.Id)
            .Skip(2 * PageSize)
            .Take(PageSize)
            .Select(l => l.Id)
            .ToList();
        Assert.Equal(10, expectedLastPage.Count);

        var result = await host.IndexAsync(page: requestedPage);

        Assert.Equal(3, result.Page);
        Assert.Equal(3, result.TotalPages);
        Assert.Equal(60, result.Total);
        Assert.Equal(expectedLastPage, result.Model.Select(l => l.Id).ToList());
    }

    [Fact]
    public async Task Index_ClampsPageAfterEntityAndSearchFilter_WithNonEmptyTotal()
    {
        await using var host = await AuditLogHost.CreateAsync();
        await host.SeedLogsAsync(30, i => Log("Product", $"P-{i:D3}", "Update"));
        await host.SeedLogsAsync(20, i => Log("Order", $"O-{i:D3}", "Update"));

        var byEntity = await host.IndexAsync(entity: "Product", page: 999);
        Assert.Equal(30, byEntity.Total);
        Assert.Equal(2, byEntity.TotalPages);
        Assert.Equal(2, byEntity.Page);
        Assert.Equal(5, byEntity.Model.Count);
        Assert.All(byEntity.Model, l => Assert.Equal("Product", l.EntityName));

        var bySearch = await host.IndexAsync(entity: "Product", q: "p-01", page: 999);
        Assert.Equal(10, bySearch.Total);
        Assert.Equal(1, bySearch.TotalPages);
        Assert.Equal(1, bySearch.Page);
        Assert.Equal(10, bySearch.Model.Count);
        Assert.All(bySearch.Model, l => Assert.Equal("Product", l.EntityName));

        var noMatch = await host.IndexAsync(q: "does-not-exist", page: -7);
        Assert.Equal(0, noMatch.Total);
        Assert.Equal(1, noMatch.TotalPages);
        Assert.Equal(1, noMatch.Page);
        Assert.Empty(noMatch.Model);
    }

    [Fact]
    public async Task Index_SearchMatchesEntityIdPartialAndCaseInsensitive_AndPreservesOtherFields()
    {
        await using var host = await AuditLogHost.CreateAsync();
        var upperIdLog = Log("Product", "PROD-AbC-12345", "Update", userName: "alice@example.com");
        var guidLog = Log("Order", "550E8400-E29B-41D4-A716-446655440000", "StatusChange", userName: "bob@example.com");
        var numericLog = Log("Product", "42", "Delete", userName: "carol@example.com");
        await host.SeedAsync(upperIdLog, guidLog, numericLog);

        foreach (var query in new[] { "prod-abc", "ABC-123", "12345", "AbC" })
        {
            var result = await host.IndexAsync(q: query);
            Assert.Equal(1, result.Total);
            Assert.Equal(upperIdLog.Id, Assert.Single(result.Model).Id);
        }

        foreach (var query in new[] { "550e8400-e29b", "E29B-41D4", "446655440000" })
        {
            var result = await host.IndexAsync(q: query);
            Assert.Equal(1, result.Total);
            Assert.Equal(guidLog.Id, Assert.Single(result.Model).Id);
        }

        var exactNumeric = await host.IndexAsync(q: "42");
        Assert.Equal(numericLog.Id, Assert.Single(exactNumeric.Model).Id);

        var byUser = await host.IndexAsync(q: "ALICE@");
        Assert.Equal(upperIdLog.Id, Assert.Single(byUser.Model).Id);

        var byAction = await host.IndexAsync(q: "statuschange");
        Assert.Equal(guidLog.Id, Assert.Single(byAction.Model).Id);

        var filteredEntityMismatch = await host.IndexAsync(entity: "Order", q: "prod-abc");
        Assert.Equal(0, filteredEntityMismatch.Total);
        Assert.Empty(filteredEntityMismatch.Model);

        var filteredEntityMatch = await host.IndexAsync(entity: "Product", q: "abc");
        Assert.Equal(upperIdLog.Id, Assert.Single(filteredEntityMatch.Model).Id);
    }

    [Fact]
    public async Task Index_PreservesAdminAuthorizationAndNewestFirstOrdering()
    {
        await using var host = await AuditLogHost.CreateAsync();
        var seeded = await host.SeedLogsAsync(3, i =>
            Log("Product", (i + 1).ToString(), "Update", timestamp: new DateTime(2020, 1, 1).AddYears(-i)));

        var controllerType = typeof(AuditLogsController);
        var authorize = Assert.Single(controllerType.GetCustomAttributes<AuthorizeAttribute>(inherit: true));
        Assert.Equal("Admin", authorize.Roles);
        var area = Assert.Single(controllerType.GetCustomAttributes<AreaAttribute>(inherit: true));
        Assert.Equal("Admin", area.RouteValue);

        var result = await host.IndexAsync(page: 1);

        Assert.Equal(
            seeded.OrderByDescending(l => l.Id).Select(l => l.Id).ToList(),
            result.Model.Select(l => l.Id).ToList());
        Assert.Equal(3, result.Total);
        Assert.Equal(new[] { "Product" }, result.Entities.ToArray());
    }

    [Fact]
    public void AuditLogsIndexView_ClampsPagerLinks_AndDoesNotClaimNoLogsWhenTotalPositive()
    {
        var view = File.ReadAllText(ResolveRepoFile(
            "TaiNgheVN.Web", "Areas", "Admin", "Views", "AuditLogs", "Index.cshtml"));

        Assert.Contains("var prevPage = Math.Max(1, currentPage - 1);", view);
        Assert.Contains("var nextPage = Math.Min(totalPages, currentPage + 1);", view);
        Assert.Contains("asp-route-page=\"@prevPage\"", view);
        Assert.Contains("asp-route-page=\"@nextPage\"", view);
        Assert.DoesNotContain("asp-route-page=\"@(currentPage - 1)\"", view);
        Assert.DoesNotContain("asp-route-page=\"@(currentPage + 1)\"", view);
        Assert.Contains("totalRows > 0", view);
        Assert.Contains("Chưa có nhật ký nào.", view);
        Assert.Contains("placeholder=\"Người dùng, mã đối tượng, hành động...\"", view);
        Assert.Contains("name=\"entity\"", view);
        Assert.Contains("name=\"q\"", view);
    }

    private static AuditLog Log(
        string entityName,
        string entityId,
        string action,
        string userName = "admin@example.com",
        DateTime? timestamp = null)
        => new()
        {
            EntityName = entityName,
            EntityId = entityId,
            Action = action,
            UserName = userName,
            Timestamp = timestamp ?? DateTime.UtcNow,
            UserId = "user-1",
            IpAddress = "127.0.0.1"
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

    private sealed record IndexResult(
        List<AuditLog> Model,
        int Page,
        int TotalPages,
        int Total,
        string? Entity,
        string? Query,
        List<string> Entities);

    private sealed class AuditLogHost : IAsyncDisposable
    {
        private readonly SqliteConnection _connection;
        private readonly ServiceProvider _services;

        private AuditLogHost(SqliteConnection connection, ServiceProvider services)
        {
            _connection = connection;
            _services = services;
        }

        public static async Task<AuditLogHost> CreateAsync()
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

            return new AuditLogHost(connection, provider);
        }

        public async Task<List<AuditLog>> SeedLogsAsync(int count, Func<int, AuditLog> factory)
        {
            using var scope = _services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var logs = Enumerable.Range(0, count).Select(factory).ToList();
            db.AuditLogs.AddRange(logs);
            await db.SaveChangesAsync();
            return logs;
        }

        public async Task SeedAsync(params AuditLog[] logs)
        {
            using var scope = _services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.AuditLogs.AddRange(logs);
            await db.SaveChangesAsync();
        }

        public async Task<IndexResult> IndexAsync(string? entity = null, string? q = null, int page = 1)
        {
            using var scope = _services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var controller = new AuditLogsController(db)
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
            };

            var action = await controller.Index(entity, q, page);
            var view = Assert.IsType<ViewResult>(action);
            var model = Assert.IsType<List<AuditLog>>(view.Model);

            return new IndexResult(
                model,
                view.ViewData["Page"] is int currentPage ? currentPage : -999,
                view.ViewData["TotalPages"] is int totalPages ? totalPages : -999,
                view.ViewData["Total"] is int total ? total : -999,
                view.ViewData["Entity"] as string,
                view.ViewData["Query"] as string,
                view.ViewData["Entities"] as List<string> ?? new List<string>());
        }

        public async ValueTask DisposeAsync()
        {
            await _services.DisposeAsync();
            await _connection.DisposeAsync();
        }
    }
}

using System.Reflection;
using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Core.Utilities;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Web.Areas.Admin.Controllers;
using TaiNgheVN.Web.Services;

namespace TaiNgheVN.Tests;

/// <summary>
/// Regression tests for ISSUE-MSG-015:
/// /Admin/Subscribers silently took the 500 newest rows while the header/badges derived
/// totals from that truncated page and ExportCsv exported every active subscriber.
/// The admin list must page/search over the full table, expose real DB totals, keep
/// older rows reachable, and scope CSV export to the same search filter as the UI.
/// </summary>
public class AuditFix_ISSUE_MSG_015_Tests
{
    private const int ExpectedPageSize = 25;

    private sealed class SubscribersEnv : IAsyncDisposable
    {
        private readonly SqliteConnection _connection;
        private readonly IHttpContextAccessor _accessor;

        public AppDbContext Db { get; }

        private SubscribersEnv(SqliteConnection connection, AppDbContext db, IHttpContextAccessor accessor)
        {
            _connection = connection;
            Db = db;
            _accessor = accessor;
        }

        public static async Task<SubscribersEnv> CreateAsync()
        {
            var connection = new SqliteConnection("DataSource=:memory:");
            await connection.OpenAsync();
            var options = new DbContextOptionsBuilder<AppDbContext>()
                .UseSqlite(connection)
                .Options;
            var db = new AppDbContext(options);
            await db.Database.MigrateAsync();

            var http = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(new[]
                {
                    new Claim(ClaimTypes.NameIdentifier, "admin-msg015"),
                    new Claim(ClaimTypes.Name, "admin-msg015@test.vn"),
                    new Claim(ClaimTypes.Role, "Admin")
                }, "TestAuth"))
            };
            var accessor = new HttpContextAccessor { HttpContext = http };
            return new SubscribersEnv(connection, db, accessor);
        }

        public SubscribersController NewController()
        {
            var db = Db;
            var controller = new SubscribersController(db, new AuditLogger(db, _accessor));
            controller.ControllerContext = new ControllerContext { HttpContext = _accessor.HttpContext! };
            return controller;
        }

        public async Task SeedAsync(IEnumerable<(string Email, bool IsActive)> rows)
        {
            var now = DateTime.UtcNow;
            Db.Subscribers.AddRange(rows.Select(r => new Subscriber
            {
                Email = r.Email,
                IsActive = r.IsActive,
                SubscribedDate = now
            }));
            await Db.SaveChangesAsync();
        }

        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
            await _connection.DisposeAsync();
        }
    }

    private sealed record IndexSnapshot(
        IReadOnlyList<Subscriber> Items,
        int TotalCount,
        int ActiveCount,
        int InactiveCount,
        int MatchingCount,
        int MatchingActiveCount,
        int Page,
        int PageSize,
        int TotalPages,
        string? Query,
        bool HasPagingContract);

    private static List<(string Email, bool IsActive)> BuildDataset(int total, int inactiveEvery)
        => Enumerable.Range(1, total)
            .Select(i => ($"user{i:0000}@example.com", i % inactiveEvery != 0))
            .ToList();

    private static async Task<IActionResult> InvokeActionAsync(
        SubscribersController controller,
        string actionName,
        params (string Name, object? Value)[] supplied)
    {
        var method = typeof(SubscribersController).GetMethod(
            actionName, BindingFlags.Public | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"Action {actionName} not found.");

        var parameters = method.GetParameters();
        var args = new object?[parameters.Length];
        for (var i = 0; i < parameters.Length; i++)
        {
            var parameter = parameters[i];
            var matched = false;
            foreach (var s in supplied)
            {
                if (string.Equals(s.Name, parameter.Name, StringComparison.OrdinalIgnoreCase))
                {
                    args[i] = s.Value;
                    matched = true;
                    break;
                }
            }
            if (matched) continue;
            if (parameter.HasDefaultValue) { args[i] = parameter.DefaultValue; continue; }
            if (!parameter.ParameterType.IsValueType || Nullable.GetUnderlyingType(parameter.ParameterType) is not null)
            {
                args[i] = null;
                continue;
            }
            args[i] = Activator.CreateInstance(parameter.ParameterType);
        }

        var result = method.Invoke(controller, args);
        if (result is Task<IActionResult> task) return await task;
        throw new InvalidOperationException($"Action {actionName} did not return Task<IActionResult>.");
    }

    private static IndexSnapshot ReadIndexSnapshot(IActionResult result)
    {
        var view = Assert.IsType<ViewResult>(result);
        var model = view.Model;

        // Baseline / legacy shape: the list itself was the model, so every header/badge
        // figure was derived from the (truncated) page slice.
        if (model is IEnumerable<Subscriber> plain)
        {
            var items = plain.ToList();
            var active = items.Count(s => s.IsActive);
            return new IndexSnapshot(
                items,
                TotalCount: items.Count,
                ActiveCount: active,
                InactiveCount: items.Count - active,
                MatchingCount: items.Count,
                MatchingActiveCount: active,
                Page: 1,
                PageSize: items.Count,
                TotalPages: 1,
                Query: null,
                HasPagingContract: false);
        }

        if (model is null) throw new InvalidOperationException("Index view model is null.");
        var type = model.GetType();
        object? Read(string name) => type.GetProperty(name, BindingFlags.Public | BindingFlags.Instance)?.GetValue(model);
        int Int(string name) => Read(name) is int value
            ? value
            : throw new InvalidOperationException($"View model {type.Name} lacks int property '{name}'.");

        var subscribers = Read("Subscribers") as IEnumerable<Subscriber>
            ?? throw new InvalidOperationException($"View model {type.Name} lacks 'Subscribers' collection.");
        var list = subscribers.ToList();
        var total = Int("TotalCount");
        var activeCount = Int("ActiveCount");
        var inactive = Read("InactiveCount") is int inactiveValue ? inactiveValue : total - activeCount;

        return new IndexSnapshot(
            list,
            total,
            activeCount,
            inactive,
            Int("MatchingCount"),
            Int("MatchingActiveCount"),
            Int("Page"),
            Int("PageSize"),
            Int("TotalPages"),
            Read("Query") as string,
            HasPagingContract: true);
    }

    private static async Task<IndexSnapshot> InvokeIndexAsync(SubscribersEnv env, string? q, int page)
    {
        var controller = env.NewController();
        var result = await InvokeActionAsync(controller, "Index", ("q", q), ("page", page));
        return ReadIndexSnapshot(result);
    }

    private static async Task<IReadOnlyList<string>> InvokeExportCsvAsync(SubscribersEnv env, string? q)
    {
        var controller = env.NewController();
        var result = await InvokeActionAsync(controller, "ExportCsv", ("q", q));
        var file = Assert.IsType<FileContentResult>(result);
        Assert.Equal("text/csv", file.ContentType);
        Assert.Equal("subscribers.csv", file.FileDownloadName);
        Assert.True(file.FileContents.Length >= 3);
        Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, file.FileContents.Take(3).ToArray());

        var text = Encoding.UTF8.GetString(file.FileContents, 3, file.FileContents.Length - 3);
        var lines = text.Split('\n');
        Assert.Equal("Email", lines[0]);
        if (lines.Length == 1) return Array.Empty<string>();
        return lines.Skip(1).ToList();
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

    [Fact]
    public async Task Index_Over500_ReportsDatabaseTotals_AndFirstPageInsteadOfSilent500Slice()
    {
        await using var env = await SubscribersEnv.CreateAsync();
        await env.SeedAsync(BuildDataset(total: 520, inactiveEvery: 52)); // 520 total, 510 active

        var first = await InvokeIndexAsync(env, q: null, page: 1);

        Assert.True(first.HasPagingContract,
            "Subscribers Index must expose a paged view model with DB totals instead of a silently truncated List.");
        Assert.Equal(520, first.TotalCount);
        Assert.Equal(510, first.ActiveCount);
        Assert.Equal(10, first.InactiveCount);
        Assert.Equal(520, first.MatchingCount);
        Assert.Equal(510, first.MatchingActiveCount);
        Assert.Equal(1, first.Page);
        Assert.Equal(ExpectedPageSize, first.PageSize);
        Assert.Equal(21, first.TotalPages);
        Assert.Equal(ExpectedPageSize, first.Items.Count);
        Assert.Equal(520, first.Items[0].Id);
        Assert.Equal(496, first.Items[^1].Id);
        Assert.Null(first.Query);
    }

    [Fact]
    public async Task Index_Pagination_ClampsOutOfRangePages_AndExposesOldestRecords()
    {
        await using var env = await SubscribersEnv.CreateAsync();
        await env.SeedAsync(BuildDataset(total: 520, inactiveEvery: 52));

        var page2 = await InvokeIndexAsync(env, q: null, page: 2);
        Assert.Equal(2, page2.Page);
        Assert.Equal(ExpectedPageSize, page2.Items.Count);
        Assert.Equal(495, page2.Items[0].Id);
        Assert.Equal(471, page2.Items[^1].Id);

        var last = await InvokeIndexAsync(env, q: null, page: 21);
        Assert.Equal(21, last.Page);
        Assert.Equal(20, last.Items.Count);
        Assert.Equal(20, last.Items[0].Id);
        Assert.Equal(1, last.Items[^1].Id);
        Assert.Contains(last.Items, s => s.Email == "user0001@example.com");

        var zero = await InvokeIndexAsync(env, q: null, page: 0);
        Assert.Equal(1, zero.Page);
        Assert.Equal(ExpectedPageSize, zero.Items.Count);
        Assert.Equal(520, zero.Items[0].Id);

        var negative = await InvokeIndexAsync(env, q: null, page: -5);
        Assert.Equal(1, negative.Page);
        Assert.Equal(520, negative.Items[0].Id);

        var tooHigh = await InvokeIndexAsync(env, q: null, page: 999);
        Assert.Equal(21, tooHigh.Page);
        Assert.Equal(20, tooHigh.Items.Count);
        Assert.Equal(1, tooHigh.Items[^1].Id);
    }

    [Fact]
    public async Task Index_Search_FiltersCaseInsensitiveEmail_WithGlobalHeaderTotalsAndScopedMatchCounts()
    {
        await using var env = await SubscribersEnv.CreateAsync();
        await env.SeedAsync(BuildDataset(total: 520, inactiveEvery: 52));
        await env.SeedAsync(new[] { ("Legacy.Mixed@Example.COM", true) }); // 521 total, 511 active

        var legacy = await InvokeIndexAsync(env, q: "  legacy.mixed  ", page: 1);
        Assert.Equal(521, legacy.TotalCount);
        Assert.Equal(511, legacy.ActiveCount);
        Assert.Equal(10, legacy.InactiveCount);
        Assert.Equal(1, legacy.MatchingCount);
        Assert.Equal(1, legacy.MatchingActiveCount);
        Assert.Equal(1, legacy.Page);
        Assert.Equal(1, legacy.TotalPages);
        Assert.Equal("legacy.mixed", legacy.Query);
        Assert.Single(legacy.Items);
        Assert.Equal("Legacy.Mixed@Example.COM", legacy.Items[0].Email);

        var partial = await InvokeIndexAsync(env, q: "USER051", page: 1);
        Assert.Equal(10, partial.MatchingCount);
        Assert.Equal(10, partial.MatchingActiveCount);
        Assert.Equal(10, partial.Items.Count);
        Assert.Equal(1, partial.TotalPages);
        Assert.All(partial.Items, s => Assert.Contains("user051", s.Email));

        var none = await InvokeIndexAsync(env, q: "zzz-no-such-subscriber", page: 5);
        Assert.Equal(0, none.MatchingCount);
        Assert.Equal(0, none.MatchingActiveCount);
        Assert.Equal(1, none.TotalPages);
        Assert.Equal(1, none.Page);
        Assert.Empty(none.Items);
        Assert.Equal(521, none.TotalCount);
        Assert.Equal(511, none.ActiveCount);
    }

    [Fact]
    public async Task ExportCsv_ExportsAllActiveInDeterministicOrder_AndMatchesUiActiveScope()
    {
        await using var env = await SubscribersEnv.CreateAsync();
        await env.SeedAsync(BuildDataset(total: 520, inactiveEvery: 52));

        var index = await InvokeIndexAsync(env, q: null, page: 1);
        var csv = await InvokeExportCsvAsync(env, q: null);

        Assert.Equal(510, index.MatchingActiveCount);
        Assert.Equal(index.ActiveCount, index.MatchingActiveCount);
        Assert.Equal(510, csv.Count);
        Assert.Equal(510, csv.Distinct().Count());

        var expected = await env.Db.Subscribers.AsNoTracking()
            .Where(s => s.IsActive)
            .OrderByDescending(s => s.Id)
            .Select(s => s.Email)
            .ToListAsync();
        Assert.Equal(expected.Select(CsvFormat.Escape).ToList(), csv);
        Assert.Contains(CsvFormat.Escape("user0001@example.com"), csv); // oldest still reachable/exported
        Assert.DoesNotContain(CsvFormat.Escape("user0052@example.com"), csv); // inactive excluded
    }

    [Fact]
    public async Task ExportCsv_WithSearchFilter_ExportsOnlyActiveMatchingEmails_AndMatchesIndexCounts()
    {
        await using var env = await SubscribersEnv.CreateAsync();
        await env.SeedAsync(new[]
        {
            ("campaign.old@example.com", true),
            ("campaign.new@example.com", true),
            ("campaign.off@example.com", false),
            ("other@example.com", true),
            ("=CAMPAIGN.FORMULA@example.com", true)
        });

        var filtered = await InvokeIndexAsync(env, q: "  CAMPAIGN ", page: 1);
        Assert.Equal(5, filtered.TotalCount);
        Assert.Equal(4, filtered.ActiveCount);
        Assert.Equal(4, filtered.MatchingCount);
        Assert.Equal(3, filtered.MatchingActiveCount);
        Assert.Equal(4, filtered.Items.Count);
        Assert.Equal("CAMPAIGN", filtered.Query);

        var filteredCsv = await InvokeExportCsvAsync(env, q: "  CAMPAIGN ");
        Assert.Equal(3, filteredCsv.Count);
        Assert.Equal(new[]
        {
            CsvFormat.Escape("=CAMPAIGN.FORMULA@example.com"),
            CsvFormat.Escape("campaign.new@example.com"),
            CsvFormat.Escape("campaign.old@example.com")
        }, filteredCsv);
        Assert.StartsWith("\"'=", filteredCsv[0]); // formula injection still escaped

        var allCsv = await InvokeExportCsvAsync(env, q: null);
        Assert.Equal(4, allCsv.Count);
        Assert.Contains(CsvFormat.Escape("other@example.com"), allCsv);
    }

    [Fact]
    public void SubscribersController_PreservesAdminAuthorization_AndPostAntiforgeryMutations()
    {
        var type = typeof(SubscribersController);
        var authorize = type.GetCustomAttribute<AuthorizeAttribute>();
        Assert.NotNull(authorize);
        Assert.Equal("Admin,Manager", authorize!.Roles);
        Assert.DoesNotContain(
            type.GetMethods(BindingFlags.Public | BindingFlags.Instance),
            m => m.GetCustomAttribute<AllowAnonymousAttribute>() is not null);

        foreach (var actionName in new[] { "Toggle", "Delete" })
        {
            var action = type.GetMethod(actionName, BindingFlags.Public | BindingFlags.Instance);
            Assert.NotNull(action);
            Assert.NotNull(action!.GetCustomAttribute<HttpPostAttribute>());
            Assert.NotNull(action.GetCustomAttribute<ValidateAntiForgeryTokenAttribute>());
        }

        var export = type.GetMethod("ExportCsv", BindingFlags.Public | BindingFlags.Instance);
        Assert.NotNull(export);
        Assert.NotNull(export!.GetCustomAttribute<HttpGetAttribute>());
    }

    [Fact]
    public async Task IndexView_UsesPagedViewModel_SearchPagerAndFilterScopedCsvLink()
    {
        var source = await File.ReadAllTextAsync(ResolveRepoFile(
            "TaiNgheVN.Web", "Areas", "Admin", "Views", "Subscribers", "Index.cshtml"));

        Assert.Contains("@model TaiNgheVN.Web.Areas.Admin.Models.AdminSubscribersViewModel", source);
        Assert.Contains("name=\"q\"", source);
        Assert.Contains("Model.Subscribers", source);
        Assert.Contains("Model.TotalCount", source);
        Assert.Contains("Model.ActiveCount", source);
        Assert.Contains("Model.MatchingActiveCount", source);
        Assert.Contains("Model.TotalPages", source);
        Assert.Contains("_Pagination.cshtml", source);
        Assert.Contains("page = p", source);
        Assert.Contains("asp-route-q=\"@Model.Query\"", source);
        Assert.DoesNotContain("Take(500", source);
    }
}

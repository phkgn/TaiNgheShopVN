using System.Collections;
using System.Data.Common;
using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Infrastructure.Repositories;
using TaiNgheVN.Web.Controllers;
using TaiNgheVN.Web.Controllers.Api;
using TaiNgheVN.Web.Services;

namespace TaiNgheVN.Tests;

/// <summary>
/// Regression tests for ISSUE-CATALOG-008: live-search minimum query length must be
/// a single documented contract (2 characters) shared by SQL SearchSuggest, semantic
/// suggest service/controllers and the storefront JS. The frontend must not call either
/// suggest API at 0/1 character, must show the "Nhập thêm ký tự" state/chips instead,
/// and must keep debounce/abort/keyboard/XSS-escaping contracts intact.
/// Uses real EF migrations (DB-011 guard), never EnsureCreated.
/// </summary>
public class AuditFix_ISSUE_CATALOG_008_Tests
{
    private const int ExpectedMinLength = 2;

    // -------------------------------------------------------------------------
    // Harness helpers
    // -------------------------------------------------------------------------

    private static DbContextOptions<AppDbContext> FileOptions(string dbPath, DbCommandInterceptor? interceptor = null)
    {
        var builder = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={dbPath};Default Timeout=30");
        if (interceptor is not null) builder.AddInterceptors(interceptor);
        return builder.Options;
    }

    private static string NewDbPath()
        => Path.Combine(Path.GetTempPath(), $"tainghevn-catalog008-{Guid.NewGuid():N}.db");

    private static void DeleteDb(string dbPath)
    {
        SqliteConnection.ClearAllPools();
        foreach (var suffix in new[] { "", "-shm", "-wal" })
        {
            var file = dbPath + suffix;
            if (File.Exists(file)) File.Delete(file);
        }
    }

    private sealed class ReaderCounter : DbCommandInterceptor
    {
        public int Count;

        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
        {
            Count++;
            return result;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Count++;
            return ValueTask.FromResult(result);
        }
    }

    private sealed class FakeFileStorage : TaiNgheVN.Core.Interfaces.IFileStorageService
    {
        public Task<string> SaveFileAsync(TaiNgheVN.Core.Models.FileUploadData file, string folderName)
            => Task.FromResult($"/user-uploads/{folderName}/test.jpg");

        public Task DeleteFileAsync(string filePath) => Task.CompletedTask;
    }

    private sealed class SimpleUrlHelper : IUrlHelper
    {
        public ActionContext ActionContext { get; }
        public SimpleUrlHelper(ActionContext ctx) => ActionContext = ctx;
        public string? Action(UrlActionContext actionContext) => $"/{actionContext.Controller}/{actionContext.Action}";
        public string? Content(string? contentPath) => contentPath ?? "";
        public bool IsLocalUrl(string? url) => !string.IsNullOrEmpty(url) && url.StartsWith('/');
        public string? Link(string? routeName, object? values) => "/";
        public string? RouteUrl(UrlRouteContext routeContext) => "/";
    }

    private sealed class Env : IAsyncDisposable
    {
        public required SqliteConnection Connection { get; init; }
        public required ServiceProvider Services { get; init; }
        public required AppDbContext Db { get; init; }
        public required ProductsController Controller { get; init; }
        public required IMemoryCache Cache { get; init; }

        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
            Services.Dispose();
            await Connection.DisposeAsync();
        }
    }

    private static async Task SeedProductsAsync(AppDbContext db)
    {
        var now = DateTime.UtcNow;
        db.Products.Add(new Product
        {
            Name = "S Audio Reference",
            Brand = "S",
            Price = 1_500_000,
            Stock = 3,
            CategoryId = null,
            ImageUrl = "/images/catalog008-s.jpg",
            CreatedDate = now
        });
        db.Products.Add(new Product
        {
            Name = "Sony Live Search Headphone",
            Brand = "Sony",
            Price = 2_000_000,
            SalePrice = 1_800_000,
            Stock = 5,
            CategoryId = null,
            ImageUrl = "/images/catalog008-sony.jpg",
            CreatedDate = now
        });
        await db.SaveChangesAsync();
    }

    private static async Task<Env> CreateEnvAsync()
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<AppDbContext>(o => o.UseSqlite(connection));
        services.AddIdentity<AppUser, IdentityRole>()
            .AddEntityFrameworkStores<AppDbContext>()
            .AddDefaultTokenProviders();
        services.AddHttpContextAccessor();

        var sp = services.BuildServiceProvider();
        var db = sp.GetRequiredService<AppDbContext>();
        await db.Database.MigrateAsync();
        await SeedProductsAsync(db);

        var http = new DefaultHttpContext { RequestServices = sp };
        var accessor = new HttpContextAccessor { HttpContext = http };
        var controller = new ProductsController(
            new ProductRepository(db),
            new FakeFileStorage(),
            db,
            sp.GetRequiredService<UserManager<AppUser>>(),
            new AuditLogger(db, accessor));
        var actionContext = new ActionContext(http, new RouteData(), new ActionDescriptor());
        controller.ControllerContext = new ControllerContext { HttpContext = http };
        controller.Url = new SimpleUrlHelper(actionContext);

        return new Env
        {
            Connection = connection,
            Services = sp,
            Db = db,
            Controller = controller,
            Cache = new MemoryCache(new MemoryCacheOptions())
        };
    }

    private static SuggestController CreateSuggestController(ProductSuggestionService service)
    {
        var http = new DefaultHttpContext();
        var actionContext = new ActionContext(http, new RouteData(), new ActionDescriptor());
        return new SuggestController(service)
        {
            ControllerContext = new ControllerContext { HttpContext = http },
            Url = new SimpleUrlHelper(actionContext)
        };
    }

    private static ProductsApiController CreateApiController(AppDbContext db, ProductSuggestionService service)
    {
        var http = new DefaultHttpContext();
        var actionContext = new ActionContext(http, new RouteData(), new ActionDescriptor());
        return new ProductsApiController(new ProductRepository(db), db, service)
        {
            ControllerContext = new ControllerContext { HttpContext = http },
            Url = new SimpleUrlHelper(actionContext)
        };
    }

    private static object? GetProperty(object value, string name)
    {
        var prop = value.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
        Assert.NotNull(prop);
        return prop!.GetValue(value);
    }

    private static int SuggestCount(object controllerResult)
    {
        var value = controllerResult switch
        {
            JsonResult json => json.Value,
            OkObjectResult ok => ok.Value,
            _ => throw new Xunit.Sdk.XunitException($"Unexpected result type: {controllerResult.GetType().Name}")
        };
        Assert.NotNull(value);
        return (int)GetProperty(value!, "count")!;
    }

    private static List<object> SuggestItems(object controllerResult)
    {
        var value = controllerResult switch
        {
            JsonResult json => json.Value,
            OkObjectResult ok => ok.Value,
            _ => throw new Xunit.Sdk.XunitException($"Unexpected result type: {controllerResult.GetType().Name}")
        };
        Assert.NotNull(value);
        return Assert.IsAssignableFrom<IEnumerable>(GetProperty(value!, "items")).Cast<object>().ToList();
    }

    private static List<object> ApiItems(object controllerResult)
    {
        var ok = Assert.IsType<OkObjectResult>(controllerResult);
        Assert.NotNull(ok.Value);
        return Assert.IsAssignableFrom<IEnumerable>(ok.Value).Cast<object>().ToList();
    }

    private static string FindRepoFile(string relativePath)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, relativePath);
            if (File.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        throw new FileNotFoundException($"Không tìm thấy file repo: {relativePath}");
    }

    private static string ExtractJsFunction(string source, string signature)
    {
        var start = source.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Thiếu hàm JS: {signature}");
        var braceStart = source.IndexOf('{', start + signature.Length);
        Assert.True(braceStart > start, $"Không tìm thấy thân hàm cho: {signature}");

        var depth = 0;
        var quote = '\0';
        var escaped = false;
        for (var i = braceStart; i < source.Length; i++)
        {
            var c = source[i];
            if (quote != '\0')
            {
                if (escaped) { escaped = false; continue; }
                if (c == '\\') { escaped = true; continue; }
                if (c == quote) quote = '\0';
                continue;
            }
            if (c is '\'' or '"' or '`') { quote = c; continue; }
            if (c == '{') depth++;
            else if (c == '}')
            {
                depth--;
                if (depth == 0) return source.Substring(start, i - start + 1);
            }
        }
        Assert.Fail($"Không tìm thấy dấu đóng của hàm JS: {signature}");
        return "";
    }

    // -------------------------------------------------------------------------
    // 1. BE SSOT constant + documented behavior
    // -------------------------------------------------------------------------

    [Fact]
    public void ProductSuggestionService_ExposesMinQueryLengthConstant_At2()
    {
        var field = typeof(ProductSuggestionService).GetField(
            "MinQueryLength", BindingFlags.Public | BindingFlags.Static | BindingFlags.FlattenHierarchy);
        Assert.NotNull(field);
        Assert.True(field!.IsLiteral, "MinQueryLength phải là const để dùng chung như SSOT.");
        Assert.Equal(ExpectedMinLength, (int)field.GetRawConstantValue()!);
    }

    [Fact]
    public async Task ProductSuggestionService_BelowMinimum_ReturnsEmptyWithoutDbRead_At2ReturnsResults()
    {
        var dbPath = NewDbPath();
        try
        {
            var counter = new ReaderCounter();
            await using (var setupDb = new AppDbContext(FileOptions(dbPath)))
            {
                await setupDb.Database.MigrateAsync();
                await SeedProductsAsync(setupDb);
            }

            await using var db = new AppDbContext(FileOptions(dbPath, counter));
            var service = new ProductSuggestionService(db, new MemoryCache(new MemoryCacheOptions()));

            foreach (var q in new string?[] { null, "", " ", "\t\n", "s", "S", " s ", "\ts\t" })
            {
                counter.Count = 0;
                var result = await service.SuggestAsync(q, 6);
                Assert.Empty(result);
                Assert.Equal(0, counter.Count); // không chạm DB cho query dưới ngưỡng
            }

            counter.Count = 0;
            var atTwo = await service.SuggestAsync("sony", 6);
            Assert.NotEmpty(atTwo);
            Assert.True(counter.Count > 0, "Query đủ 2 ký tự phải chạy truy vấn suggest.");
            Assert.Contains(atTwo, x => x.Name.Contains("Sony", StringComparison.OrdinalIgnoreCase));

            // Khoảng trắng quanh query hợp lệ vẫn được trim và trả kết quả như bình thường.
            var padded = await service.SuggestAsync("  sony  ", 6);
            Assert.Equal(atTwo.Select(x => x.Id), padded.Select(x => x.Id));
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    [Fact]
    public async Task SuggestControllers_And_SqlSearchSuggest_ShareMinLengthContract_At0_1_2_Whitespace()
    {
        var env = await CreateEnvAsync();
        try
        {
            var semantic = new ProductSuggestionService(env.Db, env.Cache);
            var suggestController = CreateSuggestController(semantic);
            var apiController = CreateApiController(env.Db, semantic);

            foreach (var q in new string?[] { null, "", " ", "\t", "s", "S", " s ", "\ts\t" })
            {
                var suggest = await suggestController.Get(q!, 6);
                Assert.Equal(0, SuggestCount(suggest));
                Assert.Empty(SuggestItems(suggest));

                var api = await apiController.Suggest(q!, 6);
                Assert.Empty(ApiItems(api));

                var sql = await env.Controller.SearchSuggest(q, 8, env.Cache);
                var json = Assert.IsType<JsonResult>(sql);
                var sqlItems = Assert.IsAssignableFrom<IEnumerable>(json.Value).Cast<object>().ToList();
                Assert.Empty(sqlItems);
            }

            // Query 1 ký tự không được ghi cache suggest của SQL path.
            Assert.False(env.Cache.TryGetValue("suggest:s:8", out _));

            var atTwoSuggest = await suggestController.Get("sony", 6);
            Assert.True(SuggestCount(atTwoSuggest) > 0);
            Assert.True(SuggestItems(atTwoSuggest).Count > 0);

            var atTwoApi = await apiController.Suggest("sony", 6);
            Assert.NotEmpty(ApiItems(atTwoApi));

            var atTwoSql = await env.Controller.SearchSuggest("  sony  ", 8, env.Cache);
            var sqlJson = Assert.IsType<JsonResult>(atTwoSql);
            var sqlResults = Assert.IsAssignableFrom<IEnumerable>(sqlJson.Value).Cast<object>().ToList();
            Assert.NotEmpty(sqlResults);
            Assert.Contains(sqlResults, item => ((string?)GetProperty(item, "name"))!.Contains("Sony", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            await env.DisposeAsync();
        }
    }

    [Fact]
    public void SqlSearchSuggest_And_Service_UseSharedConstant_NotDuplicatedLiteralThreshold()
    {
        var productsControllerPath = FindRepoFile(Path.Combine("TaiNgheVN.Web", "Controllers", "ProductsController.cs"));
        var productsSource = File.ReadAllText(productsControllerPath);

        Assert.Contains("ProductSuggestionService.MinQueryLength", productsSource);
        Assert.DoesNotContain("q.Trim().Length < 2", productsSource);
        Assert.DoesNotMatch(new Regex(@"Length\s*<\s*2\b"), productsSource);

        var servicePath = FindRepoFile(Path.Combine("TaiNgheVN.Web", "Services", "ProductSuggestionService.cs"));
        var serviceSource = File.ReadAllText(servicePath);
        Assert.Contains("public const int MinQueryLength = 2;", serviceSource);
        Assert.DoesNotMatch(new Regex(@"q\.Length\s*<\s*2\b"), serviceSource);
    }

    // -------------------------------------------------------------------------
    // 2. FE source contract: min 2, no fetch at 0/1, state/chips, preserved UX
    // -------------------------------------------------------------------------

    [Fact]
    public void FrontendLiveSearch_UsesMinLengthTwo_NoFetchBelowThreshold_AndShowsHint()
    {
        var jsPath = FindRepoFile(Path.Combine("TaiNgheVN.Web", "wwwroot", "js", "site.js"));
        var source = File.ReadAllText(jsPath);

        Assert.Matches(new Regex(@"const\s+minSearchQueryLength\s*=\s*2\s*;"), source);

        var trigger = ExtractJsFunction(source, "function triggerSearch(query)");
        // Thoát sớm cho 0 ký tự (chips) và 1 ký tự (hint) trước khi hẹn giờ/gọi API.
        var emptyGuard = Regex.Match(trigger, @"if\s*\(\s*query\.length\s*===\s*0\s*\)\s*\{\s*renderQuickChips\(\)\s*;\s*return\s*;");
        Assert.True(emptyGuard.Success, "query rỗng phải hiển thị quick chips và return, không fetch.");
        var minGuard = Regex.Match(trigger, @"if\s*\(\s*query\.length\s*<\s*minSearchQueryLength\s*\)\s*\{\s*renderMinLengthState\(\)\s*;\s*return\s*;");
        Assert.True(minGuard.Success, "query < minSearchQueryLength phải hiển thị trạng thái 'Nhập thêm ký tự' và return.");
        Assert.True(minGuard.Index < trigger.IndexOf("setTimeout(", StringComparison.Ordinal));
        Assert.DoesNotContain("query.length < 1", trigger, StringComparison.Ordinal);

        var minState = ExtractJsFunction(source, "function renderMinLengthState()");
        Assert.Contains("Nhập thêm ký tự", minState);
        Assert.Contains("data-quick-q", source);
        Assert.DoesNotContain("Không tìm thấy", minState);

        var expand = ExtractJsFunction(source, "function expandSearch()");
        Assert.Contains("minSearchQueryLength", expand);
        Assert.DoesNotContain("q.length >= 1", expand);
        Assert.DoesNotContain("q.length >= 1", source);
        Assert.DoesNotContain("query.length < 1", source);

        // Hợp đồng fetch/debounce/abort/XSS/keyboard/navigation phải được giữ nguyên.
        Assert.Contains("/api/suggest?q=${encodeURIComponent(query)}&limit=6", source);
        Assert.Contains("/Products/SearchSuggest?q=${encodeURIComponent(query)}&limit=6", source);
        Assert.Contains("j?.items", source);
        Assert.Contains("p.originalPriceFormatted", source);
        Assert.Contains("escapeHtml(p.name)", source);
        Assert.Contains("escapeHtml(query)", source);
        Assert.Contains("clearTimeout(searchTimeout)", trigger);
        Assert.Contains("searchAbort.abort()", trigger);
        Assert.Contains("AbortController()", trigger);
        Assert.Contains("}, 160);", trigger);
        Assert.Contains("e.key === 'ArrowDown'", source);
        Assert.Contains("e.key === 'ArrowUp'", source);
        Assert.Contains("e.key === 'Escape'", source);
        Assert.Contains("e.key === 'Enter'", source);
        Assert.Contains("window.location.href = `/Products?keyword=${encodeURIComponent(this.value.trim())}`", source);
    }
}

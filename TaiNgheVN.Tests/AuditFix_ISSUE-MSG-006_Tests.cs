using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Infrastructure.Repositories;
using TaiNgheVN.Web.Controllers;

namespace TaiNgheVN.Tests;

/// <summary>
/// Regression tests for ISSUE-MSG-006:
/// - The public storefront must expose an accessible newsletter form posting to /Home/Subscribe
///   with an anti-forgery token.
/// - Subscribe must report feedback through the standard TempData keys rendered by _Layout
///   (Success/Error), never the orphaned NewsletterSuccess/NewsletterError keys.
/// - Duplicate detection is case-normalized and idempotent; invalid input is rejected with a
///   generic error that does not echo the submitted address.
/// </summary>
public class AuditFix_ISSUE_MSG_006_Tests
{
    private sealed class DummyTempDataProvider : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }

    private sealed class NewsletterEnv : IAsyncDisposable
    {
        public required SqliteConnection Connection { get; init; }
        public required AppDbContext Db { get; init; }
        public required IMemoryCache Cache { get; init; }
        public required IConfiguration Config { get; init; }

        public HomeController CreateController()
        {
            var http = new DefaultHttpContext();
            var controller = new HomeController(
                new ProductRepository(Db),
                Db,
                Cache,
                Config);
            controller.ControllerContext = new ControllerContext { HttpContext = http };
            controller.TempData = new TempDataDictionary(http, new DummyTempDataProvider());
            return controller;
        }

        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
            Cache.Dispose();
            await Connection.DisposeAsync();
        }
    }

    private static async Task<NewsletterEnv> CreateEnvAsync()
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(connection)
            .Options;
        var db = new AppDbContext(options);
        await db.Database.MigrateAsync();
        return new NewsletterEnv
        {
            Connection = connection,
            Db = db,
            Cache = new MemoryCache(new MemoryCacheOptions()),
            Config = new ConfigurationBuilder().Build()
        };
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
    public async Task Subscribe_ValidEmail_PersistsNormalizedSubscriber_AndSetsStandardSuccessTempData()
    {
        await using var env = await CreateEnvAsync();
        var controller = env.CreateController();
        var before = DateTime.UtcNow;

        var result = await controller.Subscribe("  New.User@Example.COM  ");

        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal(nameof(HomeController.Index), redirect.ActionName);

        var success = Assert.IsType<string>(controller.TempData["Success"]);
        Assert.False(string.IsNullOrWhiteSpace(success));
        Assert.Contains("thành công", success, StringComparison.OrdinalIgnoreCase);
        Assert.Null(controller.TempData["Error"]);
        Assert.Null(controller.TempData["NewsletterSuccess"]);
        Assert.Null(controller.TempData["NewsletterError"]);
        Assert.DoesNotContain("new.user@example.com", success, StringComparison.OrdinalIgnoreCase);

        var saved = await env.Db.Subscribers.AsNoTracking().SingleAsync();
        Assert.Equal("new.user@example.com", saved.Email);
        Assert.True(saved.IsActive);
        Assert.InRange(saved.SubscribedDate, before.AddSeconds(-2), DateTime.UtcNow.AddSeconds(2));
    }

    [Fact]
    public async Task Subscribe_DuplicateEmail_DifferentCaseOrWhitespace_DoesNotInsert_AndReportsAlreadyRegistered()
    {
        await using var env = await CreateEnvAsync();
        env.Db.Subscribers.Add(new Subscriber { Email = "existing@example.com" });
        await env.Db.SaveChangesAsync();
        var controller = env.CreateController();

        var result = await controller.Subscribe("  Existing@Example.COM ");

        Assert.IsType<RedirectToActionResult>(result);
        var success = Assert.IsType<string>(controller.TempData["Success"]);
        Assert.Contains("đã đăng ký", success, StringComparison.OrdinalIgnoreCase);
        Assert.Null(controller.TempData["Error"]);
        Assert.Null(controller.TempData["NewsletterSuccess"]);
        Assert.Null(controller.TempData["NewsletterError"]);
        Assert.Equal(1, await env.Db.Subscribers.CountAsync());
        Assert.Equal("existing@example.com", await env.Db.Subscribers.Select(s => s.Email).SingleAsync());
    }

    [Fact]
    public async Task Subscribe_LegacyMixedCaseSubscriber_IsRecognizedAsDuplicate()
    {
        await using var env = await CreateEnvAsync();
        env.Db.Subscribers.Add(new Subscriber { Email = "Legacy.Mixed@Example.COM" });
        await env.Db.SaveChangesAsync();
        var controller = env.CreateController();

        var result = await controller.Subscribe("legacy.mixed@example.com");

        Assert.IsType<RedirectToActionResult>(result);
        var success = Assert.IsType<string>(controller.TempData["Success"]);
        Assert.Contains("đã đăng ký", success, StringComparison.OrdinalIgnoreCase);
        Assert.Null(controller.TempData["Error"]);
        Assert.Equal(1, await env.Db.Subscribers.CountAsync());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not-an-email")]
    [InlineData("user@")]
    [InlineData("Display Name <user@example.com>")]
    [InlineData("a@b.com, c@d.com")]
    public async Task Subscribe_InvalidEmail_ReportsStandardError_AndPersistsNothing(string? email)
    {
        await using var env = await CreateEnvAsync();
        var controller = env.CreateController();

        var result = await controller.Subscribe(email);

        Assert.IsType<RedirectToActionResult>(result);
        var error = Assert.IsType<string>(controller.TempData["Error"]);
        Assert.Equal("Email không hợp lệ.", error);
        Assert.Null(controller.TempData["Success"]);
        Assert.Null(controller.TempData["NewsletterSuccess"]);
        Assert.Null(controller.TempData["NewsletterError"]);
        if (!string.IsNullOrWhiteSpace(email))
        {
            Assert.DoesNotContain(email, error, StringComparison.OrdinalIgnoreCase);
        }
        Assert.Equal(0, await env.Db.Subscribers.CountAsync());
    }

    [Fact]
    public void Subscribe_Action_IsPostOnly_AndRequiresAntiForgeryToken()
    {
        var method = typeof(HomeController).GetMethod(
            nameof(HomeController.Subscribe),
            BindingFlags.Public | BindingFlags.Instance);
        Assert.NotNull(method);
        Assert.NotNull(method!.GetCustomAttribute<HttpPostAttribute>());
        Assert.NotNull(method.GetCustomAttribute<ValidateAntiForgeryTokenAttribute>());
        Assert.Null(method.GetCustomAttribute<HttpGetAttribute>());
    }

    [Fact]
    public void HomeView_RendersAccessibleNewsletterForm_PostingToSubscribeWithAntiForgery()
    {
        var view = File.ReadAllText(ResolveRepoFile("TaiNgheVN.Web", "Views", "Home", "Index.cshtml"));

        var formMatch = Regex.Match(
            view,
            "<form\\b[^>]*asp-action=\"Subscribe\"[^>]*>.*?</form>",
            RegexOptions.Singleline | RegexOptions.IgnoreCase);
        Assert.True(formMatch.Success, "Home/Index must render a form posting to Home/Subscribe.");
        var form = formMatch.Value;

        Assert.Matches("asp-controller=\"Home\"", form);
        Assert.Matches("method=\"post\"", form);
        Assert.Contains("@Html.AntiForgeryToken()", form);

        var inputMatch = Regex.Match(form, "<input\\b[^>]*name=\"email\"[^>]*>", RegexOptions.Singleline | RegexOptions.IgnoreCase);
        Assert.True(inputMatch.Success, "Newsletter form must include an email input named email.");
        var input = inputMatch.Value;
        Assert.Matches("type=\"email\"", input);
        Assert.Matches("autocomplete=\"email\"", input);
        Assert.Matches("\\brequired\\b", input);

        var idMatch = Regex.Match(input, "\\bid=\"([^\"]+)\"");
        Assert.True(idMatch.Success, "Newsletter email input must have an id for its label.");
        var inputId = idMatch.Groups[1].Value;
        Assert.Matches($"<label\\b[^>]*for=\"{Regex.Escape(inputId)}\"", form);

        var describedByMatch = Regex.Match(input, "aria-describedby=\"([^\"]+)\"");
        Assert.True(describedByMatch.Success, "Newsletter email input should reference its hint text.");
        Assert.Matches($"id=\"{Regex.Escape(describedByMatch.Groups[1].Value)}\"", view);

        Assert.Matches("<button\\b[^>]*type=\"submit\"", form);
        Assert.Contains("newsletter-band", view);
        Assert.Contains("id=\"newsletter\"", view);
    }

    [Fact]
    public void Layout_RendersStandardTempDataFeedback_WithAccessibleStatusRoles()
    {
        var layout = File.ReadAllText(ResolveRepoFile("TaiNgheVN.Web", "Views", "Shared", "_Layout.cshtml"));

        Assert.Contains("TempData[\"Success\"]", layout);
        Assert.Contains("TempData[\"Error\"]", layout);
        Assert.Matches("toast-success\"[^>]*role=\"status\"|role=\"status\"[^>]*toast-success", layout);
        Assert.Matches("toast-error\"[^>]*role=\"alert\"|role=\"alert\"[^>]*toast-error", layout);
    }

    [Fact]
    public void NewsletterStyles_SupportTheNewsletterBandForm()
    {
        var css = File.ReadAllText(ResolveRepoFile("TaiNgheVN.Web", "wwwroot", "css", "storefront.css"));

        Assert.Contains(".newsletter-band", css);
        Assert.Contains(".newsletter-band form", css);
        Assert.Contains(".newsletter-band__hint", css);
    }
}

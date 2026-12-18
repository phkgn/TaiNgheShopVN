using System.ComponentModel.DataAnnotations;
using System.Net.Mail;
using System.Reflection;
using System.Text;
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
/// Regression tests for ISSUE-MSG-010:
/// Subscriber.Email had one limit in HomeController.Subscribe (254) and a different one in
/// the Subscriber entity ([StringLength(200)]), AppDbContext HasMaxLength(200), the SQLite
/// schema/migration snapshot and the storefront input maxlength (254). All layers must share
/// a single 200-character limit, reject longer addresses with the standard "Email không hợp lệ."
/// feedback, and never persist over-limit rows. Uses real SQLite migrations (MigrateAsync),
/// never EnsureCreated.
/// </summary>
public class AuditFix_ISSUE_MSG_010_Tests
{
    private const int ExpectedEmailMaxLength = 200;

    private sealed class DummyTempDataProvider : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }

    private sealed class SubscriberEmailEnv : IAsyncDisposable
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

    private static async Task<SubscriberEmailEnv> CreateEnvAsync()
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(connection)
            .Options;
        var db = new AppDbContext(options);
        await db.Database.MigrateAsync();
        return new SubscriberEmailEnv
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

    /// <summary>
    /// Builds a syntactically valid address of an exact length: 64-char local part (RFC max)
    /// plus a dotted domain whose labels never exceed 63 chars.
    /// </summary>
    private static string EmailOfLength(int length)
    {
        const int localLength = 64;
        if (length <= localLength + 1)
            return new string('a', Math.Max(1, length - 2)) + "@b";

        var domainLength = length - localLength - 1;
        var sb = new StringBuilder(length);
        sb.Append('a', localLength);
        sb.Append('@');

        var remaining = domainLength;
        while (remaining > 0)
        {
            var labelLength = Math.Min(63, remaining);
            if (remaining - labelLength == 1)
                labelLength--; // never leave a trailing dot / empty label
            sb.Append('b', labelLength);
            remaining -= labelLength;
            if (remaining > 0)
            {
                sb.Append('.');
                remaining--;
            }
        }

        return sb.ToString();
    }

    [Theory]
    [InlineData(200, true)]
    [InlineData(201, false)]
    [InlineData(254, false)]
    [InlineData(255, false)]
    public async Task Subscribe_EnforcesSharedEmailMaxLength_AtBoundaries(int length, bool shouldAccept)
    {
        var email = EmailOfLength(length);
        Assert.Equal(length, email.Length);
        Assert.True(MailAddress.TryCreate(email, out var parsed),
            $"Test fixture must be syntactically valid for MailAddress.TryCreate (length {length}).");
        Assert.Equal(email, parsed!.Address, StringComparer.OrdinalIgnoreCase);

        await using var env = await CreateEnvAsync();
        var controller = env.CreateController();

        var result = await controller.Subscribe(email);

        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal(nameof(HomeController.Index), redirect.ActionName);

        if (shouldAccept)
        {
            Assert.Null(controller.TempData["Error"]);
            Assert.IsType<string>(controller.TempData["Success"]);
            var saved = await env.Db.Subscribers.AsNoTracking().SingleAsync();
            Assert.Equal(email, saved.Email);
            Assert.Equal(length, saved.Email.Length);
        }
        else
        {
            Assert.Equal("Email không hợp lệ.", Assert.IsType<string>(controller.TempData["Error"]));
            Assert.Null(controller.TempData["Success"]);
            Assert.Equal(0, await env.Db.Subscribers.CountAsync());
        }
    }

    [Fact]
    public void SubscriberEntity_Validation_EnforcesMaxLength_WithStandardMessage()
    {
        var atLimit = new Subscriber { Email = EmailOfLength(ExpectedEmailMaxLength) };
        var atLimitResults = new List<ValidationResult>();
        Assert.True(Validator.TryValidateObject(
            atLimit,
            new ValidationContext(atLimit),
            atLimitResults,
            validateAllProperties: true),
            "Email at the max length must satisfy entity validation: " +
            string.Join("; ", atLimitResults.Select(r => r.ErrorMessage)));

        var overLimit = new Subscriber { Email = EmailOfLength(ExpectedEmailMaxLength + 1) };
        var overLimitResults = new List<ValidationResult>();
        Assert.False(Validator.TryValidateObject(
            overLimit,
            new ValidationContext(overLimit),
            overLimitResults,
            validateAllProperties: true),
            "Email over the max length must fail entity validation.");
        Assert.Contains(overLimitResults, r => r.ErrorMessage == "Email không hợp lệ.");
    }

    [Fact]
    public async Task AllLayers_ShareSingleSubscriberEmailMaxLength_AndUiMatches()
    {
        // Shared constant on the entity (reflection so this test compiles before the fix).
        var constant = typeof(Subscriber).GetField(
            "EmailMaxLength", BindingFlags.Public | BindingFlags.Static | BindingFlags.FlattenHierarchy);
        Assert.NotNull(constant);
        Assert.True(constant!.IsLiteral, "Subscriber.EmailMaxLength must be a compile-time const.");
        Assert.Equal(ExpectedEmailMaxLength, constant.GetRawConstantValue());

        // Entity DataAnnotation must use the same limit and the standard UX message.
        var stringLength = typeof(Subscriber)
            .GetProperty(nameof(Subscriber.Email))!
            .GetCustomAttribute<StringLengthAttribute>();
        Assert.NotNull(stringLength);
        Assert.Equal(ExpectedEmailMaxLength, stringLength!.MaximumLength);
        Assert.Equal("Email không hợp lệ.", stringLength.ErrorMessage);

        // EF Core runtime model must map the same max length.
        await using (var env = await CreateEnvAsync())
        {
            var emailProperty = env.Db.Model.FindEntityType(typeof(Subscriber))!
                .FindProperty(nameof(Subscriber.Email))!;
            Assert.Equal(ExpectedEmailMaxLength, emailProperty.GetMaxLength());
        }

        // Storefront form input must not allow more characters than the backend/entity/DB.
        var homeView = File.ReadAllText(ResolveRepoFile("TaiNgheVN.Web", "Views", "Home", "Index.cshtml"));
        var inputMatch = Regex.Match(
            homeView,
            "<input\\b[^>]*name=\"email\"[^>]*>",
            RegexOptions.Singleline | RegexOptions.IgnoreCase);
        Assert.True(inputMatch.Success, "Home/Index must render the newsletter email input.");
        var maxlengthMatch = Regex.Match(inputMatch.Value, "maxlength=\"([^\"]+)\"", RegexOptions.IgnoreCase);
        Assert.True(maxlengthMatch.Success, "Newsletter email input must declare a maxlength.");
        Assert.Equal("@Subscriber.EmailMaxLength", maxlengthMatch.Groups[1].Value);
    }
}

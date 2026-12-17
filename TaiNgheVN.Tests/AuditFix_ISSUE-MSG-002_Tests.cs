using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Core.Interfaces;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Web.Controllers;
using TaiNgheVN.Web.Models;
using TaiNgheVN.Web.Services;

namespace TaiNgheVN.Tests;

public class AuditFix_ISSUE_MSG_002_Tests
{
    private sealed class FailingEmailSender : IEmailSender
    {
        private readonly Exception _exception;
        public List<(string To, string Subject, string Body)> Attempts { get; } = new();

        public FailingEmailSender(Exception? exception = null)
            => _exception = exception ?? new InvalidOperationException("SMTP connection failed");

        public Task SendEmailAsync(string toEmail, string subject, string htmlBody)
        {
            Attempts.Add((toEmail, subject, htmlBody));
            throw _exception;
        }
    }

    private sealed class CapturingEmailSender : IEmailSender
    {
        public List<(string To, string Subject, string Body)> Sent { get; } = new();

        public Task SendEmailAsync(string toEmail, string subject, string htmlBody)
        {
            Sent.Add((toEmail, subject, htmlBody));
            return Task.CompletedTask;
        }
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Entries.Add((logLevel, formatter(state, exception), exception));
    }

    private sealed class DummyTempDataProvider : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }

    private sealed class FakeSession : ISession
    {
        private readonly Dictionary<string, byte[]> _store = new();
        public bool IsAvailable => true;
        public string Id => "test-session";
        public IEnumerable<string> Keys => _store.Keys;
        public void Clear() => _store.Clear();
        public Task CommitAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task LoadAsync(CancellationToken ct = default) => Task.CompletedTask;
        public void Remove(string key) => _store.Remove(key);
        public void Set(string key, byte[] value) => _store[key] = value;
        public bool TryGetValue(string key, out byte[] value) => _store.TryGetValue(key, out value!);
    }

    private sealed class SimpleUrlHelper : IUrlHelper
    {
        public ActionContext ActionContext { get; }
        public SimpleUrlHelper(ActionContext ctx) => ActionContext = ctx;
        public string? Action(UrlActionContext actionContext)
        {
            var qs = actionContext.Values is null
                ? ""
                : "?" + string.Join("&", actionContext.Values.GetType().GetProperties()
                    .Select(p => $"{p.Name}={Uri.EscapeDataString(p.GetValue(actionContext.Values)?.ToString() ?? "")}"));
            return $"/{actionContext.Controller ?? "Account"}/{actionContext.Action}{qs}";
        }
        public string Content(string? contentPath) => contentPath ?? "";
        public bool IsLocalUrl(string? url) => !string.IsNullOrEmpty(url) && url.StartsWith('/');
        public string? Link(string? routeName, object? values) => "/";
        public string? RouteUrl(UrlRouteContext routeContext) => "/";
    }

    private sealed record DisposableEnv(SqliteConnection Connection, ServiceProvider Services, AppDbContext Db) : IDisposable
    {
        public void Dispose()
        {
            Db.Dispose();
            Services.Dispose();
            Connection.Dispose();
        }
    }

    private static DisposableEnv CreateEnv()
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<AppDbContext>(o => o.UseSqlite(connection));
        services.AddIdentity<AppUser, IdentityRole>(o =>
        {
            o.Password.RequireDigit = true;
            o.Password.RequireLowercase = true;
            o.Password.RequireUppercase = true;
            o.Password.RequireNonAlphanumeric = true;
            o.Password.RequiredLength = 6;
            o.User.RequireUniqueEmail = true;
        })
        .AddEntityFrameworkStores<AppDbContext>()
        .AddDefaultTokenProviders();

        services.AddHttpContextAccessor();
        var sp = services.BuildServiceProvider();
        var db = sp.GetRequiredService<AppDbContext>();
        db.Database.EnsureCreated();
        var roleManager = sp.GetRequiredService<RoleManager<IdentityRole>>();
        Assert.True(roleManager.CreateAsync(new IdentityRole("Customer")).GetAwaiter().GetResult().Succeeded);
        return new DisposableEnv(connection, sp, db);
    }

    private static AccountController BuildAccountController(
        DisposableEnv env,
        IEmailSender emailSender,
        ILogger<AccountController> logger,
        bool requireConfirmedEmail)
    {
        var http = new DefaultHttpContext
        {
            Session = new FakeSession(),
            RequestServices = env.Services
        };
        http.Request.Scheme = "https";
        http.Request.Host = new HostString("tainghe.vn");

        var accessor = env.Services.GetRequiredService<IHttpContextAccessor>();
        accessor.HttpContext = http;

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Site:BaseUrl"] = "https://tainghe.vn",
                ["Identity:RequireConfirmedEmail"] = requireConfirmedEmail ? "true" : "false"
            })
            .Build();

        var userManager = env.Services.GetRequiredService<UserManager<AppUser>>();
        var signInManager = env.Services.GetRequiredService<SignInManager<AppUser>>();
        var controller = new AccountController(
            userManager,
            signInManager,
            env.Db,
            new DbCartService(accessor, env.Db),
            new StockService(env.Db),
            emailSender,
            config,
            logger);
        var ctx = new ControllerContext { HttpContext = http };
        controller.ControllerContext = ctx;
        controller.TempData = new TempDataDictionary(http, new DummyTempDataProvider());
        controller.Url = new SimpleUrlHelper(ctx);
        return controller;
    }

    [Fact]
    public async Task Register_WhenConfirmationEmailThrows_DoesNotThrow_PreservesAccount_AndShowsSafeError()
    {
        using var env = CreateEnv();
        const string sensitiveDetail = "SMTP auth failed: secret-smtp-detail";
        var sender = new FailingEmailSender(new InvalidOperationException(sensitiveDetail));
        var logger = new CapturingLogger<AccountController>();
        var controller = BuildAccountController(env, sender, logger, requireConfirmedEmail: true);

        var vm = new RegisterViewModel
        {
            FullName = "Nguyen Van A",
            Email = "newuser@test.vn",
            PhoneNumber = "0912345678",
            Password = "Test@123",
            ConfirmPassword = "Test@123"
        };

        IActionResult? result = null;
        var ex = await Record.ExceptionAsync(async () => result = await controller.Register(vm));
        Assert.Null(ex);

        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal("Login", redirect.ActionName);

        var userManager = env.Services.GetRequiredService<UserManager<AppUser>>();
        var created = await userManager.FindByEmailAsync(vm.Email);
        Assert.NotNull(created);
        Assert.False(created!.EmailConfirmed);

        var error = Assert.IsType<string>(controller.TempData["Error"]);
        Assert.False(string.IsNullOrWhiteSpace(error));
        Assert.Null(controller.TempData["Success"]);
        Assert.DoesNotContain(sensitiveDetail, error);
        Assert.DoesNotContain("code=", error, StringComparison.OrdinalIgnoreCase);

        var attempt = Assert.Single(sender.Attempts);
        var match = Regex.Match(attempt.Body, @"code=([^""&<]+)");
        Assert.True(match.Success);
        var tokenCode = Uri.UnescapeDataString(match.Groups[1].Value);
        Assert.DoesNotContain(tokenCode, error);
        Assert.DoesNotContain(tokenCode, attempt.Subject);

        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Warning);
        Assert.DoesNotContain(logger.Entries, e => e.Message.Contains(vm.Email, StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(logger.Entries, e => e.Message.Contains(tokenCode));
    }

    [Fact]
    public async Task Register_WithWorkingSender_StillSendsConfirmationAndShowsSuccess()
    {
        using var env = CreateEnv();
        var sender = new CapturingEmailSender();
        var logger = new CapturingLogger<AccountController>();
        var controller = BuildAccountController(env, sender, logger, requireConfirmedEmail: true);

        var vm = new RegisterViewModel
        {
            FullName = "Nguyen Van B",
            Email = "okuser@test.vn",
            PhoneNumber = "0912345679",
            Password = "Test@123",
            ConfirmPassword = "Test@123"
        };

        var result = await controller.Register(vm);
        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal("Login", redirect.ActionName);

        var userManager = env.Services.GetRequiredService<UserManager<AppUser>>();
        var created = await userManager.FindByEmailAsync(vm.Email);
        Assert.NotNull(created);
        Assert.False(created!.EmailConfirmed);
        Assert.Single(sender.Sent);
        Assert.Contains("code=", sender.Sent[0].Body);
        Assert.IsType<string>(controller.TempData["Success"]);
        Assert.Null(controller.TempData["Error"]);
        Assert.DoesNotContain(logger.Entries, e => e.Level >= LogLevel.Warning);
    }

    [Fact]
    public async Task ForgotPassword_WhenEmailThrows_DoesNotThrow_RedirectsToConfirmation_AndLogs()
    {
        using var env = CreateEnv();
        var userManager = env.Services.GetRequiredService<UserManager<AppUser>>();
        var user = new AppUser { UserName = "reset@test.vn", Email = "reset@test.vn", FullName = "Reset User", EmailConfirmed = true };
        Assert.True((await userManager.CreateAsync(user, "OldPass@123")).Succeeded);

        const string sensitiveDetail = "SMTP timeout: secret-reset-detail";
        var sender = new FailingEmailSender(new InvalidOperationException(sensitiveDetail));
        var logger = new CapturingLogger<AccountController>();
        var controller = BuildAccountController(env, sender, logger, requireConfirmedEmail: true);

        IActionResult? result = null;
        var ex = await Record.ExceptionAsync(async () =>
            result = await controller.ForgotPassword(new ForgotPasswordViewModel { Email = "reset@test.vn" }));
        Assert.Null(ex);

        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal("ForgotPasswordConfirmation", redirect.ActionName);
        Assert.Null(controller.TempData["Error"]);
        Assert.Null(controller.TempData["Success"]);

        var attempt = Assert.Single(sender.Attempts);
        var match = Regex.Match(attempt.Body, @"code=([^""&<]+)");
        Assert.True(match.Success);
        var tokenCode = Uri.UnescapeDataString(match.Groups[1].Value);

        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Warning);
        Assert.DoesNotContain(logger.Entries, e => e.Message.Contains("reset@test.vn", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(logger.Entries, e => e.Message.Contains(tokenCode));
        Assert.DoesNotContain(controller.TempData.Values, v => v?.ToString()?.Contains(tokenCode) == true);
        Assert.DoesNotContain(controller.TempData.Values, v => v?.ToString()?.Contains(sensitiveDetail) == true);
    }

    [Fact]
    public async Task ForgotPassword_UnknownEmail_WithFailingSender_ReturnsSameResponseWithoutLeaking()
    {
        using var env = CreateEnv();
        var sender = new FailingEmailSender();
        var logger = new CapturingLogger<AccountController>();
        var controller = BuildAccountController(env, sender, logger, requireConfirmedEmail: true);

        var result = await controller.ForgotPassword(new ForgotPasswordViewModel { Email = "missing@test.vn" });

        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal("ForgotPasswordConfirmation", redirect.ActionName);
        Assert.Empty(sender.Attempts);
        Assert.Empty(logger.Entries);
        Assert.Null(controller.TempData["Error"]);
        Assert.Null(controller.TempData["Success"]);
    }

    [Fact]
    public async Task ResendEmailConfirmation_WhenEmailThrows_DoesNotThrow_Logs_AndReturnsGenericInfo()
    {
        using var env = CreateEnv();
        var userManager = env.Services.GetRequiredService<UserManager<AppUser>>();
        var user = new AppUser { UserName = "pending@test.vn", Email = "pending@test.vn", FullName = "Pending User", EmailConfirmed = false };
        Assert.True((await userManager.CreateAsync(user, "Test@123")).Succeeded);

        const string sensitiveDetail = "SMTP auth failed: resend-secret-detail";
        var sender = new FailingEmailSender(new InvalidOperationException(sensitiveDetail));
        var logger = new CapturingLogger<AccountController>();
        var controller = BuildAccountController(env, sender, logger, requireConfirmedEmail: true);

        IActionResult? result = null;
        var ex = await Record.ExceptionAsync(async () =>
            result = await controller.ResendEmailConfirmation(new ResendEmailConfirmationViewModel { Email = "pending@test.vn" }));
        Assert.Null(ex);

        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal("Login", redirect.ActionName);
        var info = Assert.IsType<string>(controller.TempData["Info"]);
        Assert.False(string.IsNullOrWhiteSpace(info));
        Assert.DoesNotContain(sensitiveDetail, info);
        Assert.DoesNotContain("code=", info, StringComparison.OrdinalIgnoreCase);

        var attempt = Assert.Single(sender.Attempts);
        var match = Regex.Match(attempt.Body, @"code=([^""&<]+)");
        Assert.True(match.Success);
        var tokenCode = Uri.UnescapeDataString(match.Groups[1].Value);
        Assert.DoesNotContain(tokenCode, info);
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Warning);
        Assert.DoesNotContain(logger.Entries, e => e.Message.Contains("pending@test.vn", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(logger.Entries, e => e.Message.Contains(tokenCode));
    }

    [Fact]
    public async Task ResendEmailConfirmation_WorkingSender_SendsOnlyForUnconfirmedUser_NoEnumerationLeak()
    {
        using var env = CreateEnv();
        var userManager = env.Services.GetRequiredService<UserManager<AppUser>>();
        var pending = new AppUser { UserName = "pending2@test.vn", Email = "pending2@test.vn", FullName = "Pending Two", EmailConfirmed = false };
        var confirmed = new AppUser { UserName = "confirmed@test.vn", Email = "confirmed@test.vn", FullName = "Confirmed", EmailConfirmed = true };
        Assert.True((await userManager.CreateAsync(pending, "Test@123")).Succeeded);
        Assert.True((await userManager.CreateAsync(confirmed, "Test@123")).Succeeded);

        var sender = new CapturingEmailSender();
        var logger = new CapturingLogger<AccountController>();
        var controller = BuildAccountController(env, sender, logger, requireConfirmedEmail: true);

        var r1 = Assert.IsType<RedirectToActionResult>(
            await controller.ResendEmailConfirmation(new ResendEmailConfirmationViewModel { Email = "pending2@test.vn" }));
        var info1 = Assert.IsType<string>(controller.TempData["Info"]);
        Assert.Equal("Login", r1.ActionName);
        var sent = Assert.Single(sender.Sent);
        Assert.Equal("pending2@test.vn", sent.To);
        Assert.Contains("code=", sent.Body);

        var r2 = Assert.IsType<RedirectToActionResult>(
            await controller.ResendEmailConfirmation(new ResendEmailConfirmationViewModel { Email = "confirmed@test.vn" }));
        var info2 = Assert.IsType<string>(controller.TempData["Info"]);
        Assert.Equal("Login", r2.ActionName);
        Assert.Equal(info1, info2);
        Assert.Single(sender.Sent);

        var r3 = Assert.IsType<RedirectToActionResult>(
            await controller.ResendEmailConfirmation(new ResendEmailConfirmationViewModel { Email = "unknown@test.vn" }));
        var info3 = Assert.IsType<string>(controller.TempData["Info"]);
        Assert.Equal("Login", r3.ActionName);
        Assert.Equal(info1, info3);
        Assert.Single(sender.Sent);
        Assert.DoesNotContain(logger.Entries, e => e.Level >= LogLevel.Warning);
    }}

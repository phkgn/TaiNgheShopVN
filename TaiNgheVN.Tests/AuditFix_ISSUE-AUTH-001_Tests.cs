using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Core.Interfaces;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Web.Controllers;
using TaiNgheVN.Web.Services;

namespace TaiNgheVN.Tests;

/// <summary>
/// Regression tests for ISSUE-AUTH-001 (external OAuth login must not bypass 2FA).
/// The AUTH-001 bypass was removed by the AUTH-002 remediation (d28a9f1); these tests
/// lock in the full attack surface: unlinked email fallback for 2FA/non-2FA local users,
/// and the linked-login 2FA challenge using a real SignInManager.
/// </summary>
public class AuditFix_ISSUE_AUTH_001_Tests
{
    private sealed class CapturingEmailSender : IEmailSender
    {
        public List<(string To, string Subject, string Body)> Sent { get; } = new();

        public Task SendEmailAsync(string toEmail, string subject, string htmlBody)
        {
            Sent.Add((toEmail, subject, htmlBody));
            return Task.CompletedTask;
        }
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

    /// <summary>
    /// Captures every cookie-issuing sign-in made through the ASP.NET Core authentication
    /// service (i.e. Identity.Application for a full login, Identity.TwoFactorUserId for a
    /// pending 2FA challenge). Nothing is faked in Identity's SignInManager logic itself.
    /// </summary>
    private sealed class RecordingAuthenticationService : IAuthenticationService
    {
        public List<(string? Scheme, ClaimsPrincipal Principal, AuthenticationProperties? Properties)> SignInCalls { get; } = new();

        public Task<AuthenticateResult> AuthenticateAsync(HttpContext context, string? scheme)
            => Task.FromResult(AuthenticateResult.NoResult());

        public Task ChallengeAsync(HttpContext context, string? scheme, AuthenticationProperties? properties)
            => Task.CompletedTask;

        public Task ForbidAsync(HttpContext context, string? scheme, AuthenticationProperties? properties)
            => Task.CompletedTask;

        public Task SignInAsync(HttpContext context, string? scheme, ClaimsPrincipal principal, AuthenticationProperties? properties)
        {
            SignInCalls.Add((scheme, principal, properties));
            return Task.CompletedTask;
        }

        public Task SignOutAsync(HttpContext context, string? scheme, AuthenticationProperties? properties)
            => Task.CompletedTask;
    }

    /// <summary>
    /// Real SignInManager (including real ExternalLoginSignInAsync / 2FA enforcement);
    /// only the external-cookie read is supplied by the test fixture.
    /// </summary>
    private sealed class FakeExternalSignInManager : SignInManager<AppUser>
    {
        public ExternalLoginInfo? ExternalLoginInfo { get; set; }

        public FakeExternalSignInManager(
            UserManager<AppUser> userManager,
            IHttpContextAccessor contextAccessor,
            IUserClaimsPrincipalFactory<AppUser> claimsFactory,
            IOptions<IdentityOptions> optionsAccessor,
            ILogger<SignInManager<AppUser>> logger,
            IAuthenticationSchemeProvider schemes,
            IUserConfirmation<AppUser> confirmation)
            : base(userManager, contextAccessor, claimsFactory, optionsAccessor, logger, schemes, confirmation)
        {
        }

        public override Task<ExternalLoginInfo?> GetExternalLoginInfoAsync(string? expectedXsrf = null)
            => Task.FromResult(ExternalLoginInfo);
    }

    private sealed record DisposableEnv(
        SqliteConnection Connection,
        ServiceProvider Services,
        AppDbContext Db,
        RecordingAuthenticationService Auth) : IDisposable
    {
        public void Dispose()
        {
            Db.Dispose();
            Services.Dispose();
            Connection.Dispose();
        }
    }

    private static DisposableEnv CreateEnv(bool requireConfirmedEmail)
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();

        var auth = new RecordingAuthenticationService();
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
            o.SignIn.RequireConfirmedEmail = requireConfirmedEmail;
        })
        .AddEntityFrameworkStores<AppDbContext>()
        .AddDefaultTokenProviders();

        services.AddSingleton<IAuthenticationService>(auth);
        services.AddAuthentication();
        services.AddHttpContextAccessor();

        var sp = services.BuildServiceProvider();
        var db = sp.GetRequiredService<AppDbContext>();
        db.Database.EnsureCreated();
        var roleManager = sp.GetRequiredService<RoleManager<IdentityRole>>();
        Assert.True(roleManager.CreateAsync(new IdentityRole("Customer")).GetAwaiter().GetResult().Succeeded);
        return new DisposableEnv(connection, sp, db, auth);
    }

    private sealed record ControllerHarness(
        AccountController Controller,
        FakeExternalSignInManager SignInManager,
        CapturingEmailSender EmailSender,
        UserManager<AppUser> UserManager,
        AppDbContext Db);

    private static ControllerHarness BuildController(DisposableEnv env, bool requireConfirmedEmail)
    {
        if (!ReferenceEquals(env.Services.GetRequiredService<IAuthenticationService>(), env.Auth))
            throw new InvalidOperationException("RecordingAuthenticationService is not the active IAuthenticationService.");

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
        var signInManager = new FakeExternalSignInManager(
            userManager,
            accessor,
            env.Services.GetRequiredService<IUserClaimsPrincipalFactory<AppUser>>(),
            env.Services.GetRequiredService<IOptions<IdentityOptions>>(),
            NullLogger<SignInManager<AppUser>>.Instance,
            env.Services.GetRequiredService<IAuthenticationSchemeProvider>(),
            env.Services.GetRequiredService<IUserConfirmation<AppUser>>());

        var sender = new CapturingEmailSender();
        var controller = new AccountController(
            userManager,
            signInManager,
            env.Db,
            new DbCartService(accessor, env.Db),
            new StockService(env.Db),
            sender,
            config,
            NullLogger<AccountController>.Instance);

        var ctx = new ControllerContext { HttpContext = http };
        controller.ControllerContext = ctx;
        controller.TempData = new TempDataDictionary(http, new DummyTempDataProvider());
        controller.Url = new SimpleUrlHelper(ctx);

        return new ControllerHarness(controller, signInManager, sender, userManager, env.Db);
    }

    private static ExternalLoginInfo CreateExternalLoginInfo(
        string provider,
        string email,
        bool? emailVerified,
        string providerKey,
        string? name = "External User")
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, providerKey),
            new(ClaimTypes.Email, email),
            new(ClaimTypes.Name, name ?? email.Split('@')[0])
        };
        if (emailVerified.HasValue)
        {
            claims.Add(new Claim("email_verified", emailVerified.Value ? "true" : "false"));
        }
        var identity = new ClaimsIdentity(claims, "External");
        return new ExternalLoginInfo(new ClaimsPrincipal(identity), provider, providerKey, provider);
    }

    // -------------------------------------------------------------------------
    // 1. Existing 2FA-enabled local user matched by email but not linked
    //    externally: AUTH-001 attack. Callback must NOT issue any sign-in cookie
    //    (neither full Application nor pending 2FA), must show guidance and
    //    redirect to Login.
    // -------------------------------------------------------------------------
    [Theory]
    [InlineData("Google", true, true)]   // 2FA user, confirmed, verified provider email
    [InlineData("Google", true, false)]  // 2FA user, unconfirmed
    [InlineData("Facebook", false, true)] // 2FA user, Facebook has no email_verified claim
    public async Task ExternalLoginCallback_UnlinkedExisting2FAUser_NoSignInCookieIssued(
        string provider,
        bool providerEmailVerifiedClaim,
        bool emailConfirmed)
    {
        using var env = CreateEnv(requireConfirmedEmail: true);
        var h = BuildController(env, requireConfirmedEmail: true);
        const string email = "local.2fa@test.vn";
        const string providerKey = "unlinked-provider-key-1";

        var localUser = new AppUser
        {
            UserName = email,
            Email = email,
            FullName = "Local 2FA User",
            EmailConfirmed = emailConfirmed,
            MembershipPoints = 0
        };
        Assert.True((await h.UserManager.CreateAsync(localUser, "Owner@123")).Succeeded);
        Assert.True((await h.UserManager.SetTwoFactorEnabledAsync(localUser, true)).Succeeded);

        h.SignInManager.ExternalLoginInfo = CreateExternalLoginInfo(
            provider, email, providerEmailVerifiedClaim ? true : null, providerKey);

        var result = await h.Controller.ExternalLoginCallback(returnUrl: "/Account/Profile");

        // No full sign-in cookie and no pending 2FA sign-in cookie issued.
        Assert.Empty(env.Auth.SignInCalls);

        // Guidance shown, no success message.
        Assert.Null(h.Controller.TempData["Success"]);
        Assert.False(string.IsNullOrWhiteSpace(h.Controller.TempData["Error"]?.ToString()));

        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal(nameof(AccountController.Login), redirect.ActionName);
        Assert.NotNull(redirect.RouteValues);
        Assert.Equal("/Account/Profile", redirect.RouteValues!["returnUrl"]);
    }

    // -------------------------------------------------------------------------
    // 2. Fallback email-match rejection for 2FA and non-2FA local users: no
    //    auto-link, no EmailConfirmed mutation, 2FA state untouched, redirect
    //    to Login with guidance.
    // -------------------------------------------------------------------------
    [Theory]
    [InlineData("Google", true, true, true)]   // 2FA user, confirmed
    [InlineData("Google", true, true, false)]  // 2FA user, unconfirmed -> must stay false
    [InlineData("Google", true, false, true)]  // non-2FA local user, confirmed
    [InlineData("Google", true, false, false)] // non-2FA local user, unconfirmed
    [InlineData("Facebook", false, true, true)] // 2FA user, Facebook has no email_verified claim
    public async Task ExternalLoginCallback_UnlinkedExistingLocalUser_RejectedWithoutAutoLinkOrConfirmationChange(
        string provider,
        bool providerEmailVerifiedClaim,
        bool twoFactorEnabled,
        bool emailConfirmed)
    {
        using var env = CreateEnv(requireConfirmedEmail: true);
        var h = BuildController(env, requireConfirmedEmail: true);
        const string email = "local.user@test.vn";
        const string providerKey = "unlinked-provider-key-2";

        var localUser = new AppUser
        {
            UserName = email,
            Email = email,
            FullName = "Local User",
            EmailConfirmed = emailConfirmed,
            MembershipPoints = 0
        };
        Assert.True((await h.UserManager.CreateAsync(localUser, "Owner@123")).Succeeded);
        if (twoFactorEnabled)
        {
            Assert.True((await h.UserManager.SetTwoFactorEnabledAsync(localUser, true)).Succeeded);
        }
        var userId = localUser.Id;

        h.SignInManager.ExternalLoginInfo = CreateExternalLoginInfo(
            provider, email, providerEmailVerifiedClaim ? true : null, providerKey);

        var result = await h.Controller.ExternalLoginCallback(returnUrl: "/Account/Profile");

        // Persisted user unchanged: no auto-link, no EmailConfirmed flip, 2FA state untouched.
        var reloaded = await h.Db.Users.AsNoTracking().SingleAsync(u => u.Id == userId);
        Assert.Equal(email, reloaded.Email);
        Assert.Equal(emailConfirmed, reloaded.EmailConfirmed);
        Assert.Equal(twoFactorEnabled, await h.UserManager.GetTwoFactorEnabledAsync(reloaded));
        Assert.Empty(await h.UserManager.GetLoginsAsync(reloaded));
        Assert.Equal(0, await h.Db.UserLogins.AsNoTracking().CountAsync(l => l.UserId == userId));
        Assert.Equal(1, await h.Db.Users.AsNoTracking().CountAsync(u => u.Email == email));
        Assert.Empty(h.EmailSender.Sent);
        Assert.Empty(env.Auth.SignInCalls);

        // Guidance shown, no success message, redirect to Login.
        Assert.Null(h.Controller.TempData["Success"]);
        Assert.False(string.IsNullOrWhiteSpace(h.Controller.TempData["Error"]?.ToString()));

        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal(nameof(AccountController.Login), redirect.ActionName);
        Assert.NotNull(redirect.RouteValues);
        Assert.Equal("/Account/Profile", redirect.RouteValues!["returnUrl"]);
    }

    // -------------------------------------------------------------------------
    // 2. Linked external login for a 2FA-enabled user: real SignInManager must
    //    return RequiresTwoFactor, controller redirects to LoginWith2fa, and only
    //    the pending 2FA cookie is issued - never the full Application cookie.
    // -------------------------------------------------------------------------
    [Fact]
    public async Task ExternalLoginCallback_LinkedLogin_2FAEnabledUser_RequiresTwoFactor_NotFullSignIn()
    {
        using var env = CreateEnv(requireConfirmedEmail: true);
        var h = BuildController(env, requireConfirmedEmail: true);
        const string email = "linked.2fa@test.vn";
        const string providerKey = "google-linked-2fa-key";

        var user = new AppUser
        {
            UserName = email,
            Email = email,
            FullName = "Linked 2FA User",
            EmailConfirmed = true,
            MembershipPoints = 0
        };
        Assert.True((await h.UserManager.CreateAsync(user, "Owner@123")).Succeeded);
        Assert.True((await h.UserManager.SetTwoFactorEnabledAsync(user, true)).Succeeded);
        Assert.True((await h.UserManager.AddLoginAsync(user, new UserLoginInfo("Google", providerKey, "Google"))).Succeeded);

        h.SignInManager.ExternalLoginInfo = CreateExternalLoginInfo(
            "Google", email, emailVerified: true, providerKey: providerKey);

        var result = await h.Controller.ExternalLoginCallback(returnUrl: "/Orders/MyOrders");

        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal(nameof(AccountController.LoginWith2fa), redirect.ActionName);
        Assert.NotNull(redirect.RouteValues);
        Assert.Equal("/Orders/MyOrders", redirect.RouteValues!["returnUrl"]);
        Assert.False(Assert.IsType<bool>(redirect.RouteValues!["rememberMe"]));

        // Full login cookie must NOT be issued; only Identity.TwoFactorUserId pending cookie.
        Assert.DoesNotContain(env.Auth.SignInCalls, c => c.Scheme == IdentityConstants.ApplicationScheme);
        var pending = Assert.Single(env.Auth.SignInCalls);
        Assert.Equal(IdentityConstants.TwoFactorUserIdScheme, pending.Scheme);
        Assert.NotNull(pending.Principal);
        Assert.Null(h.Controller.TempData["Success"]);

        // Account state unchanged; 2FA remains enabled and the login link is untouched.
        var reloaded = await h.Db.Users.AsNoTracking().SingleAsync(u => u.Id == user.Id);
        Assert.True(await h.UserManager.GetTwoFactorEnabledAsync(reloaded));
        Assert.Single(await h.Db.UserLogins.AsNoTracking().Where(l => l.UserId == user.Id).ToListAsync());
    }

    // -------------------------------------------------------------------------
    // 3. Control: a linked external login for a non-2FA user still completes
    //    normally (Application cookie issued), proving the harness distinguishes
    //    full sign-in from the 2FA challenge in test 2.
    // -------------------------------------------------------------------------
    [Fact]
    public async Task ExternalLoginCallback_LinkedLogin_NonTwoFactorUser_SignsInWithApplicationScheme()
    {
        using var env = CreateEnv(requireConfirmedEmail: true);
        var h = BuildController(env, requireConfirmedEmail: true);
        const string email = "linked.no2fa@test.vn";
        const string providerKey = "google-linked-no2fa-key";

        var user = new AppUser
        {
            UserName = email,
            Email = email,
            FullName = "Linked Normal User",
            EmailConfirmed = true,
            MembershipPoints = 0
        };
        Assert.True((await h.UserManager.CreateAsync(user, "Owner@123")).Succeeded);
        Assert.True((await h.UserManager.AddLoginAsync(user, new UserLoginInfo("Google", providerKey, "Google"))).Succeeded);

        h.SignInManager.ExternalLoginInfo = CreateExternalLoginInfo(
            "Google", email, emailVerified: true, providerKey: providerKey);

        var result = await h.Controller.ExternalLoginCallback();

        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal("Index", redirect.ActionName);
        Assert.Equal("Products", redirect.ControllerName);
        Assert.NotNull(h.Controller.TempData["Success"]);

        var signIn = Assert.Single(env.Auth.SignInCalls);
        Assert.Equal(IdentityConstants.ApplicationScheme, signIn.Scheme);
        Assert.DoesNotContain(env.Auth.SignInCalls, c => c.Scheme == IdentityConstants.TwoFactorUserIdScheme);
    }
}

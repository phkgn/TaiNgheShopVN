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
using TaiNgheVN.Web.Models;
using TaiNgheVN.Web.Services;
using SignInResult = Microsoft.AspNetCore.Identity.SignInResult;

namespace TaiNgheVN.Tests;

public class AuditFix_ISSUE_AUTH_002_Tests
{
    private const string GoogleKey = "google-provider-key-1";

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

    private sealed class FakeSignInManager : SignInManager<AppUser>
    {
        public ExternalLoginInfo? ExternalLoginInfo { get; set; }
        public SignInResult ExternalResult { get; set; } = SignInResult.Failed;
        public List<(AppUser User, bool IsPersistent)> DirectSignIns { get; } = new();
        public List<(string Provider, string ProviderKey, bool BypassTwoFactor)> ExternalSignInCalls { get; } = new();

        public FakeSignInManager(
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

        public override Task<SignInResult> ExternalLoginSignInAsync(
            string loginProvider, string providerKey, bool isPersistent, bool bypassTwoFactor)
        {
            ExternalSignInCalls.Add((loginProvider, providerKey, bypassTwoFactor));
            return Task.FromResult(ExternalResult);
        }

        public override Task SignInAsync(
            AppUser user, AuthenticationProperties authenticationProperties, string? authenticationMethod = null)
        {
            DirectSignIns.Add((user, authenticationProperties.IsPersistent));
            return Task.CompletedTask;
        }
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

    private static DisposableEnv CreateEnv(bool requireConfirmedEmail)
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
            o.SignIn.RequireConfirmedEmail = requireConfirmedEmail;
        })
        .AddEntityFrameworkStores<AppDbContext>()
        .AddDefaultTokenProviders();
        services.AddAuthentication();
        services.AddHttpContextAccessor();

        var sp = services.BuildServiceProvider();
        var db = sp.GetRequiredService<AppDbContext>();
        db.Database.EnsureCreated();
        var roleManager = sp.GetRequiredService<RoleManager<IdentityRole>>();
        Assert.True(roleManager.CreateAsync(new IdentityRole("Customer")).GetAwaiter().GetResult().Succeeded);
        return new DisposableEnv(connection, sp, db);
    }

    private sealed record ControllerHarness(
        AccountController Controller,
        FakeSignInManager SignInManager,
        CapturingEmailSender EmailSender,
        UserManager<AppUser> UserManager,
        AppDbContext Db);

    private static ControllerHarness BuildController(DisposableEnv env, bool requireConfirmedEmail)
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
        var signInManager = new FakeSignInManager(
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
        string? name = "External User",
        string? providerKey = null)
    {
        providerKey ??= provider.Equals("Google", StringComparison.OrdinalIgnoreCase) ? GoogleKey : $"{provider.ToLowerInvariant()}-key-1";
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

    private static async Task<AppUser?> FindUserFreshAsync(AppDbContext db, string email)
    {
        return await db.Users.AsNoTracking().SingleOrDefaultAsync(u => u.Email == email);
    }

    // -------------------------------------------------------------------------
    // 1. Pre-hijack reproduction: attacker pre-registers victim email (unconfirmed),
    //    victim logs in with Google using the same email. Callback must NOT
    //    auto-confirm, auto-link, or auto-sign-in.
    // -------------------------------------------------------------------------
    [Fact]
    public async Task ExternalLoginCallback_ExistingUnconfirmedLocalUser_DoesNotAutoLinkAutoConfirmOrSignIn()
    {
        using var env = CreateEnv(requireConfirmedEmail: true);
        var h = BuildController(env, requireConfirmedEmail: true);
        const string victimEmail = "victim@test.vn";

        var preRegistered = new AppUser
        {
            UserName = victimEmail,
            Email = victimEmail,
            FullName = "Victim",
            EmailConfirmed = false,
            MembershipPoints = 0
        };
        Assert.True((await h.UserManager.CreateAsync(preRegistered, "Attacker@123")).Succeeded);

        h.SignInManager.ExternalResult = SignInResult.Failed;
        h.SignInManager.ExternalLoginInfo = CreateExternalLoginInfo("Google", victimEmail, emailVerified: true);

        var result = await h.Controller.ExternalLoginCallback();

        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal(nameof(AccountController.Login), redirect.ActionName);

        Assert.NotNull(h.Controller.TempData["Error"]);
        Assert.True(!string.IsNullOrWhiteSpace(h.Controller.TempData["Error"]?.ToString()));
        Assert.Null(h.Controller.TempData["Success"]);
        Assert.Empty(h.SignInManager.DirectSignIns);

        var reloaded = await FindUserFreshAsync(h.Db, victimEmail);
        Assert.NotNull(reloaded);
        Assert.False(reloaded!.EmailConfirmed);

        var storedUser = await h.UserManager.FindByEmailAsync(victimEmail);
        Assert.NotNull(storedUser);
        Assert.Empty(await h.UserManager.GetLoginsAsync(storedUser!));
        Assert.Equal(0, await h.Db.UserLogins.AsNoTracking().CountAsync(l => l.UserId == reloaded.Id));
    }

    // ---------------------------------------------------------------------
    // 2. Even for an already-confirmed local user, email match must never
    //    silently associate an external login or sign the caller in.
    // ---------------------------------------------------------------------
    [Fact]
    public async Task ExternalLoginCallback_ExistingConfirmedLocalUser_DoesNotSilentlyLinkOrSignIn()
    {
        using var env = CreateEnv(requireConfirmedEmail: true);
        var h = BuildController(env, requireConfirmedEmail: true);
        const string email = "confirmed@test.vn";

        var existing = new AppUser
        {
            UserName = email,
            Email = email,
            FullName = "Confirmed Local",
            EmailConfirmed = true,
            MembershipPoints = 0
        };
        Assert.True((await h.UserManager.CreateAsync(existing, "Owner@123")).Succeeded);

        h.SignInManager.ExternalResult = SignInResult.Failed;
        h.SignInManager.ExternalLoginInfo = CreateExternalLoginInfo("Google", email, emailVerified: true);

        var result = await h.Controller.ExternalLoginCallback();

        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal(nameof(AccountController.Login), redirect.ActionName);

        Assert.NotNull(h.Controller.TempData["Error"]);
        Assert.Null(h.Controller.TempData["Success"]);
        Assert.Empty(h.SignInManager.DirectSignIns);

        var reloaded = await FindUserFreshAsync(h.Db, email);
        Assert.NotNull(reloaded);
        Assert.True(reloaded!.EmailConfirmed);
        var storedUser = await h.UserManager.FindByEmailAsync(email);
        Assert.Empty(await h.UserManager.GetLoginsAsync(storedUser!));
    }

    // ---------------------------------------------------------------------
    // 3. Provider claims the email is NOT verified -> must fail closed.
    // ---------------------------------------------------------------------
    [Fact]
    public async Task ExternalLoginCallback_UnverifiedProviderEmail_RejectsAndCreatesNothing()
    {
        using var env = CreateEnv(requireConfirmedEmail: true);
        var h = BuildController(env, requireConfirmedEmail: true);
        const string email = "unverified@test.vn";

        h.SignInManager.ExternalResult = SignInResult.Failed;
        h.SignInManager.ExternalLoginInfo = CreateExternalLoginInfo("Google", email, emailVerified: false);

        var result = await h.Controller.ExternalLoginCallback();

        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal(nameof(AccountController.Login), redirect.ActionName);

        Assert.NotNull(h.Controller.TempData["Error"]);
        Assert.Null(h.Controller.TempData["Success"]);
        Assert.Empty(h.SignInManager.DirectSignIns);
        Assert.Null(await FindUserFreshAsync(h.Db, email));
        Assert.Empty(h.EmailSender.Sent);
    }

    // ---------------------------------------------------------------------
    // 4. Google principal without an email verification claim -> fail closed.
    // ---------------------------------------------------------------------
    [Fact]
    public async Task ExternalLoginCallback_GoogleMissingEmailVerificationClaim_RejectsAndCreatesNothing()
    {
        using var env = CreateEnv(requireConfirmedEmail: true);
        var h = BuildController(env, requireConfirmedEmail: true);
        const string email = "noclaim@test.vn";

        h.SignInManager.ExternalResult = SignInResult.Failed;
        h.SignInManager.ExternalLoginInfo = CreateExternalLoginInfo("Google", email, emailVerified: null);

        var result = await h.Controller.ExternalLoginCallback();

        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal(nameof(AccountController.Login), redirect.ActionName);

        Assert.NotNull(h.Controller.TempData["Error"]);
        Assert.Null(h.Controller.TempData["Success"]);
        Assert.Empty(h.SignInManager.DirectSignIns);
        Assert.Null(await FindUserFreshAsync(h.Db, email));
    }

    // ---------------------------------------------------------------------
    // 5. Brand-new external user in Production-like config
    //    (RequireConfirmedEmail=true): must NOT set EmailConfirmed=true and
    //    must NOT bypass email confirmation; sends confirmation link instead.
    // ---------------------------------------------------------------------
    [Fact]
    public async Task ExternalLoginCallback_NewUser_RequireConfirmedEmail_DoesNotAutoConfirmOrSignIn_AndSendsConfirmation()
    {
        using var env = CreateEnv(requireConfirmedEmail: true);
        var h = BuildController(env, requireConfirmedEmail: true);
        const string email = "newoauth@test.vn";

        h.SignInManager.ExternalResult = SignInResult.Failed;
        h.SignInManager.ExternalLoginInfo = CreateExternalLoginInfo("Google", email, emailVerified: true, name: "New OAuth User");

        var result = await h.Controller.ExternalLoginCallback();

        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal(nameof(AccountController.Login), redirect.ActionName);

        Assert.Null(h.Controller.TempData["Error"]);
        Assert.NotNull(h.Controller.TempData["Success"]);
        Assert.Empty(h.SignInManager.DirectSignIns);

        var created = await FindUserFreshAsync(h.Db, email);
        Assert.NotNull(created);
        Assert.False(created!.EmailConfirmed);

        var storedUser = await h.UserManager.FindByEmailAsync(email);
        Assert.NotNull(storedUser);
        Assert.Equal("Customer", Assert.Single(await h.UserManager.GetRolesAsync(storedUser!)));
        var login = Assert.Single(await h.UserManager.GetLoginsAsync(storedUser!));
        Assert.Equal("Google", login.LoginProvider);
        Assert.Equal(GoogleKey, login.ProviderKey);

        var sent = Assert.Single(h.EmailSender.Sent);
        Assert.Equal(email, sent.To);
        Assert.Contains("code=", sent.Body);
    }

    // ---------------------------------------------------------------------
    // 6. Brand-new external user when confirmation is NOT required: sign-in
    //    is allowed, but callback still must never set EmailConfirmed=true.
    // ---------------------------------------------------------------------
    [Fact]
    public async Task ExternalLoginCallback_NewUser_ConfirmationNotRequired_StillNeverSetsEmailConfirmed()
    {
        using var env = CreateEnv(requireConfirmedEmail: false);
        var h = BuildController(env, requireConfirmedEmail: false);
        const string email = "devoauth@test.vn";

        h.SignInManager.ExternalResult = SignInResult.Failed;
        h.SignInManager.ExternalLoginInfo = CreateExternalLoginInfo("Google", email, emailVerified: true);

        var result = await h.Controller.ExternalLoginCallback();

        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal("Index", redirect.ActionName);
        Assert.Equal("Products", redirect.ControllerName);

        Assert.Null(h.Controller.TempData["Error"]);
        Assert.Single(h.SignInManager.DirectSignIns);
        Assert.Equal(email, h.SignInManager.DirectSignIns[0].User.Email);

        var created = await FindUserFreshAsync(h.Db, email);
        Assert.NotNull(created);
        Assert.False(created!.EmailConfirmed);
        Assert.Empty(h.EmailSender.Sent);
    }

    // ---------------------------------------------------------------------
    // 7. Provider without verified-email claim (e.g. Facebook): new account
    //    creation is allowed only through email confirmation when required;
    //    no direct sign-in.
    // ---------------------------------------------------------------------
    [Fact]
    public async Task ExternalLoginCallback_NewFacebookUserWithoutClaim_RequiresEmailConfirmation()
    {
        using var env = CreateEnv(requireConfirmedEmail: true);
        var h = BuildController(env, requireConfirmedEmail: true);
        const string email = "fbuser@test.vn";

        h.SignInManager.ExternalResult = SignInResult.Failed;
        h.SignInManager.ExternalLoginInfo = CreateExternalLoginInfo("Facebook", email, emailVerified: null, name: "FB User");

        var result = await h.Controller.ExternalLoginCallback();

        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal(nameof(AccountController.Login), redirect.ActionName);

        Assert.Empty(h.SignInManager.DirectSignIns);
        var created = await FindUserFreshAsync(h.Db, email);
        Assert.NotNull(created);
        Assert.False(created!.EmailConfirmed);
        var sent = Assert.Single(h.EmailSender.Sent);
        Assert.Equal(email, sent.To);
        Assert.Contains("code=", sent.Body);
    }

    // ---------------------------------------------------------------------
    // 8. Existing linked login continues to use ExternalLoginSignInAsync with
    //    bypassTwoFactor:false (AUTH-001 stays distinct; no regression).
    // ---------------------------------------------------------------------
    [Fact]
    public async Task ExternalLoginCallback_ExistingLinkedLogin_StillUsesExternalLoginSignInWithTwoFactor()
    {
        using var env = CreateEnv(requireConfirmedEmail: true);
        var h = BuildController(env, requireConfirmedEmail: true);
        const string email = "linked@test.vn";

        var user = new AppUser
        {
            UserName = email,
            Email = email,
            FullName = "Linked User",
            EmailConfirmed = true,
            MembershipPoints = 0
        };
        Assert.True((await h.UserManager.CreateAsync(user, "Owner@123")).Succeeded);
        var info = CreateExternalLoginInfo("Google", email, emailVerified: true);
        Assert.True((await h.UserManager.AddLoginAsync(user, new UserLoginInfo("Google", GoogleKey, "Google"))).Succeeded);

        h.SignInManager.ExternalResult = SignInResult.Success;
        h.SignInManager.ExternalLoginInfo = info;

        var result = await h.Controller.ExternalLoginCallback();

        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal("Index", redirect.ActionName);
        Assert.Equal("Products", redirect.ControllerName);
        Assert.Empty(h.SignInManager.DirectSignIns);
        var call = Assert.Single(h.SignInManager.ExternalSignInCalls);
        Assert.Equal("Google", call.Provider);
        Assert.Equal(GoogleKey, call.ProviderKey);
        Assert.False(call.BypassTwoFactor);
    }

    // ---------------------------------------------------------------------
    // 9. Linked login rejected by PreSignInCheck (e.g. unconfirmed email under
    //    RequireConfirmedEmail) must not fall through to the email fallback and
    //    flip EmailConfirmed.
    // ---------------------------------------------------------------------
    [Fact]
    public async Task ExternalLoginCallback_LinkedLoginNotAllowed_RespectsConfirmationAndDoesNotFlipEmailConfirmed()
    {
        using var env = CreateEnv(requireConfirmedEmail: true);
        var h = BuildController(env, requireConfirmedEmail: true);
        const string email = "notallowed@test.vn";

        var user = new AppUser
        {
            UserName = email,
            Email = email,
            FullName = "NotAllowed User",
            EmailConfirmed = false,
            MembershipPoints = 0
        };
        Assert.True((await h.UserManager.CreateAsync(user, "Owner@123")).Succeeded);
        var info = CreateExternalLoginInfo("Google", email, emailVerified: true);
        Assert.True((await h.UserManager.AddLoginAsync(user, new UserLoginInfo("Google", GoogleKey, "Google"))).Succeeded);

        h.SignInManager.ExternalResult = SignInResult.NotAllowed;
        h.SignInManager.ExternalLoginInfo = info;

        var result = await h.Controller.ExternalLoginCallback();

        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal(nameof(AccountController.Login), redirect.ActionName);

        Assert.NotNull(h.Controller.TempData["Error"]);
        Assert.Null(h.Controller.TempData["Success"]);
        Assert.Empty(h.SignInManager.DirectSignIns);

        var reloaded = await FindUserFreshAsync(h.Db, email);
        Assert.NotNull(reloaded);
        Assert.False(reloaded!.EmailConfirmed);
    }
}

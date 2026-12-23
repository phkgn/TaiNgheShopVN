using System.Security.Claims;
using System.Security.Cryptography;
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
/// Regression tests for ISSUE-AUTH-005: sensitive 2FA changes (enrolling an authenticator,
/// exposing the enrollment secret/QR, resetting recovery codes) must require current-password
/// step-up confirmation just like DisableTwoFactor already does. All tests boot a real
/// SQLite file through EF Core migrations (Database.MigrateAsync), never EnsureCreated.
/// </summary>
public class AuditFix_ISSUE_AUTH_005_Tests : IAsyncLifetime
{
    private const string TestPassword = "Audit2fa@123";

    private string _dbPath = null!;
    private ServiceProvider _services = null!;
    private AppDbContext _db = null!;
    private UserManager<AppUser> _userManager = null!;
    private FakeSignInManager _signInManager = null!;

    public async Task InitializeAsync()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"tainghevn-auth005-{Guid.NewGuid():N}.db");
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<AppDbContext>(o => o.UseSqlite($"Data Source={_dbPath};Default Timeout=30"));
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
        services.AddAuthentication();
        services.AddHttpContextAccessor();

        _services = services.BuildServiceProvider();
        _db = _services.GetRequiredService<AppDbContext>();
        await _db.Database.MigrateAsync();

        _userManager = _services.GetRequiredService<UserManager<AppUser>>();
        var accessor = _services.GetRequiredService<IHttpContextAccessor>();
        accessor.HttpContext = new DefaultHttpContext { RequestServices = _services };
        _signInManager = new FakeSignInManager(
            _userManager,
            accessor,
            _services.GetRequiredService<IUserClaimsPrincipalFactory<AppUser>>(),
            _services.GetRequiredService<IOptions<IdentityOptions>>(),
            NullLogger<SignInManager<AppUser>>.Instance,
            _services.GetRequiredService<IAuthenticationSchemeProvider>(),
            _services.GetRequiredService<IUserConfirmation<AppUser>>());
    }

    public async Task DisposeAsync()
    {
        await _db.DisposeAsync();
        await _services.DisposeAsync();
        SqliteConnection.ClearAllPools();
        try
        {
            if (File.Exists(_dbPath)) File.Delete(_dbPath);
        }
        catch
        {
            // Best-effort cleanup of the throwaway test database.
        }
    }

    // -------------------------------------------------------------------------
    // Red tests: vulnerable behavior before password step-up is enforced
    // -------------------------------------------------------------------------

    [Fact]
    public async Task EnableAuthenticator_WithoutPassword_IsRejected_AndDoesNotEnable2faOrRotateStamp()
    {
        var user = await CreateUserAsync($"enable-nopw-{Guid.NewGuid():N}@tainghevn.test");
        Assert.True((await _userManager.ResetAuthenticatorKeyAsync(user)).Succeeded);
        var key = await _userManager.GetAuthenticatorKeyAsync(user);
        Assert.False(string.IsNullOrWhiteSpace(key));
        var beforeStamp = user.SecurityStamp;
        var harness = BuildController(user);

        var result = await harness.Controller.EnableAuthenticator(GenerateTotp(key!));

        Assert.IsType<RedirectToActionResult>(result);
        var reloaded = await _userManager.FindByIdAsync(user.Id);
        Assert.NotNull(reloaded);
        Assert.False(reloaded!.TwoFactorEnabled,
            "Enabling 2FA without current-password confirmation must be rejected.");
        Assert.Equal(beforeStamp, reloaded.SecurityStamp);
        Assert.False(harness.Controller.TempData.ContainsKey("RecoveryCodes"));
        Assert.True(harness.Controller.TempData.ContainsKey("Error"));
    }

    [Fact]
    public async Task ResetRecoveryCodes_WithoutPassword_IsRejected_AndDoesNotRotateStampOrReplaceCodes()
    {
        var user = await CreateUserAsync($"reset-nopw-{Guid.NewGuid():N}@tainghevn.test");
        Assert.True((await _userManager.SetTwoFactorEnabledAsync(user, true)).Succeeded);
        Assert.True((await _userManager.ResetAuthenticatorKeyAsync(user)).Succeeded);
        var initialCodes = (await _userManager.GenerateNewTwoFactorRecoveryCodesAsync(user, 8))!.ToList();
        Assert.Equal(8, initialCodes.Count);
        var tokenBefore = await GetRecoveryTokenAsync(user.Id);
        Assert.False(string.IsNullOrEmpty(tokenBefore));
        var beforeStamp = (await _userManager.FindByIdAsync(user.Id))!.SecurityStamp;
        var harness = BuildController(user);

        var result = await harness.Controller.ResetRecoveryCodes();

        Assert.IsType<RedirectToActionResult>(result);
        var reloaded = await _userManager.FindByIdAsync(user.Id);
        Assert.NotNull(reloaded);
        Assert.Equal(beforeStamp, reloaded!.SecurityStamp);
        Assert.Equal(tokenBefore, await GetRecoveryTokenAsync(user.Id));
        Assert.False(harness.Controller.TempData.ContainsKey("RecoveryCodes"));
        Assert.True(harness.Controller.TempData.ContainsKey("Error"));
    }

    [Fact]
    public async Task GetEnableAuthenticator_WithoutPasswordStepUp_DoesNotProvisionOrExposeSecret()
    {
        var user = await CreateUserAsync($"enable-get-{Guid.NewGuid():N}@tainghevn.test");
        var harness = BuildController(user);

        var result = await harness.Controller.EnableAuthenticator();

        var view = Assert.IsType<ViewResult>(result);
        var reloaded = await _userManager.FindByIdAsync(user.Id);
        Assert.NotNull(reloaded);
        Assert.True(string.IsNullOrEmpty(await _userManager.GetAuthenticatorKeyAsync(reloaded!)),
            "The authenticator secret must not be provisioned before password step-up.");
        Assert.Null(view.ViewData["SharedKey"]);
        Assert.Null(view.ViewData["QrDataUri"]);
        Assert.False(view.ViewData["StepUpVerified"] is true);
    }

    [Fact]
    public void TwoFactorViews_RequireCurrentPasswordForResetAndEnable()
    {
        var twoFactorView = File.ReadAllText(ResolveRepoFile(
            "TaiNgheVN.Web", "Views", "Account", "TwoFactor.cshtml"));
        var resetForm = ExtractForm(twoFactorView, "ResetRecoveryCodes");
        Assert.Contains("currentPassword", resetForm);
        Assert.Contains("AntiForgeryToken", resetForm);

        var enableView = File.ReadAllText(ResolveRepoFile(
            "TaiNgheVN.Web", "Views", "Account", "EnableAuthenticator.cshtml"));
        Assert.Contains("currentPassword", enableView);
        Assert.Contains("AntiForgeryToken", enableView);
    }

    // -------------------------------------------------------------------------
    // Fix coverage: current-password step-up for enable/reset/secret enrollment
    // -------------------------------------------------------------------------

    [Fact]
    public async Task EnableAuthenticator_WithWrongPassword_IsRejected_AndDoesNotEnable2faOrRotateStamp()
    {
        var user = await CreateUserAsync($"enable-wrongpw-{Guid.NewGuid():N}@tainghevn.test");
        Assert.True((await _userManager.ResetAuthenticatorKeyAsync(user)).Succeeded);
        var key = await _userManager.GetAuthenticatorKeyAsync(user);
        Assert.False(string.IsNullOrWhiteSpace(key));
        var beforeStamp = (await _userManager.FindByIdAsync(user.Id))!.SecurityStamp;
        var harness = BuildController(user);

        var result = await harness.Controller.EnableAuthenticator(GenerateTotp(key!), "WrongPass@123");

        Assert.IsType<RedirectToActionResult>(result);
        var reloaded = await _userManager.FindByIdAsync(user.Id);
        Assert.NotNull(reloaded);
        Assert.False(reloaded!.TwoFactorEnabled);
        Assert.Equal(beforeStamp, reloaded.SecurityStamp);
        Assert.Equal(0, await _userManager.CountRecoveryCodesAsync(reloaded));
        Assert.False(harness.Controller.TempData.ContainsKey("RecoveryCodes"));
        Assert.True(harness.Controller.TempData.ContainsKey("Error"));
    }

    [Fact]
    public async Task DisableTwoFactor_WithCorrectPassword_ClearsStoredRecoveryCodes()
    {
        var user = await CreateUserAsync($"disable-clears-{Guid.NewGuid():N}@tainghevn.test");
        Assert.True((await _userManager.SetTwoFactorEnabledAsync(user, true)).Succeeded);
        Assert.True((await _userManager.ResetAuthenticatorKeyAsync(user)).Succeeded);
        Assert.Equal(8, (await _userManager.GenerateNewTwoFactorRecoveryCodesAsync(user, 8))!.Count());
        Assert.Equal(8, await _userManager.CountRecoveryCodesAsync(user));
        var harness = BuildController(user);

        var result = await harness.Controller.DisableTwoFactor(TestPassword);

        Assert.IsType<RedirectToActionResult>(result);
        var reloaded = await _userManager.FindByIdAsync(user.Id);
        Assert.NotNull(reloaded);
        Assert.False(reloaded!.TwoFactorEnabled);
        Assert.Equal(0, await _userManager.CountRecoveryCodesAsync(reloaded));
        Assert.Null(await GetRecoveryTokenAsync(user.Id));
    }

    [Fact]
    public async Task EnableAuthenticator_WithCorrectPassword_Enables2fa_IssuesRecoveryCodes_AndRotatesStamp()
    {
        var user = await CreateUserAsync($"enable-ok-{Guid.NewGuid():N}@tainghevn.test");
        Assert.True((await _userManager.ResetAuthenticatorKeyAsync(user)).Succeeded);
        var key = await _userManager.GetAuthenticatorKeyAsync(user);
        Assert.False(string.IsNullOrWhiteSpace(key));
        var beforeStamp = (await _userManager.FindByIdAsync(user.Id))!.SecurityStamp;
        var harness = BuildController(user);

        var result = await harness.Controller.EnableAuthenticator(GenerateTotp(key!), TestPassword);

        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal(nameof(AccountController.ShowRecoveryCodes), redirect.ActionName);
        var reloaded = await _userManager.FindByIdAsync(user.Id);
        Assert.NotNull(reloaded);
        Assert.True(reloaded!.TwoFactorEnabled);
        Assert.NotEqual(beforeStamp, reloaded.SecurityStamp);
        Assert.Equal(8, await _userManager.CountRecoveryCodesAsync(reloaded));
        Assert.True(harness.Controller.TempData.ContainsKey("RecoveryCodes"));
        Assert.Equal("Đã bật xác thực 2 bước!", harness.Controller.TempData["Success"]);
    }

    [Fact]
    public async Task EnableAuthenticator_TwoStepPasswordConfirmation_RevealsSecret_ThenCodePostSucceeds()
    {
        var user = await CreateUserAsync($"enable-stepup-{Guid.NewGuid():N}@tainghevn.test");
        var harness = BuildController(user);

        // GET before confirming password must not reveal/provision the secret.
        var hidden = Assert.IsType<ViewResult>(await harness.Controller.EnableAuthenticator());
        Assert.False(hidden.ViewData["StepUpVerified"] is true);
        Assert.Null(hidden.ViewData["SharedKey"]);
        Assert.True(string.IsNullOrEmpty(
            await _userManager.GetAuthenticatorKeyAsync((await _userManager.FindByIdAsync(user.Id))!)));

        // Wrong password at the step-up step stays hidden.
        Assert.IsType<RedirectToActionResult>(
            await harness.Controller.ConfirmEnableAuthenticatorPassword("WrongPass@123"));
        Assert.True(harness.Controller.TempData.ContainsKey("Error"));
        var stillHidden = Assert.IsType<ViewResult>(await harness.Controller.EnableAuthenticator());
        Assert.False(stillHidden.ViewData["StepUpVerified"] is true);
        Assert.Null(stillHidden.ViewData["SharedKey"]);

        // Correct password unlocks the QR/secret for this session.
        Assert.IsType<RedirectToActionResult>(
            await harness.Controller.ConfirmEnableAuthenticatorPassword(TestPassword));
        var revealed = Assert.IsType<ViewResult>(await harness.Controller.EnableAuthenticator());
        Assert.True(revealed.ViewData["StepUpVerified"] is true);
        var key = revealed.ViewData["SharedKey"] as string;
        Assert.False(string.IsNullOrWhiteSpace(key));
        Assert.NotNull(revealed.ViewData["QrDataUri"]);
        var beforeStamp = (await _userManager.FindByIdAsync(user.Id))!.SecurityStamp;

        // The enrollment form only carries the TOTP code; the fresh step-up marker covers the password requirement.
        var enabled = await harness.Controller.EnableAuthenticator(GenerateTotp(key!));

        Assert.IsType<RedirectToActionResult>(enabled);
        var reloaded = await _userManager.FindByIdAsync(user.Id);
        Assert.NotNull(reloaded);
        Assert.True(reloaded!.TwoFactorEnabled);
        Assert.NotEqual(beforeStamp, reloaded.SecurityStamp);
        Assert.Equal(8, await _userManager.CountRecoveryCodesAsync(reloaded));
    }

    [Fact]
    public async Task ResetRecoveryCodes_WithWrongPassword_IsRejected_AndKeepsCodesAndStamp()
    {
        var user = await CreateUserAsync($"reset-wrongpw-{Guid.NewGuid():N}@tainghevn.test");
        Assert.True((await _userManager.SetTwoFactorEnabledAsync(user, true)).Succeeded);
        Assert.True((await _userManager.ResetAuthenticatorKeyAsync(user)).Succeeded);
        Assert.Equal(8, (await _userManager.GenerateNewTwoFactorRecoveryCodesAsync(user, 8))!.Count());
        var tokenBefore = await GetRecoveryTokenAsync(user.Id);
        Assert.False(string.IsNullOrEmpty(tokenBefore));
        var beforeStamp = (await _userManager.FindByIdAsync(user.Id))!.SecurityStamp;
        var harness = BuildController(user);

        var result = await harness.Controller.ResetRecoveryCodes("WrongPass@123");

        Assert.IsType<RedirectToActionResult>(result);
        var reloaded = await _userManager.FindByIdAsync(user.Id);
        Assert.NotNull(reloaded);
        Assert.Equal(beforeStamp, reloaded!.SecurityStamp);
        Assert.Equal(tokenBefore, await GetRecoveryTokenAsync(user.Id));
        Assert.False(harness.Controller.TempData.ContainsKey("RecoveryCodes"));
        Assert.True(harness.Controller.TempData.ContainsKey("Error"));
    }

    [Fact]
    public async Task ResetRecoveryCodes_WithCorrectPassword_ReplacesCodes_AndRotatesStamp()
    {
        var user = await CreateUserAsync($"reset-ok-{Guid.NewGuid():N}@tainghevn.test");
        Assert.True((await _userManager.SetTwoFactorEnabledAsync(user, true)).Succeeded);
        Assert.True((await _userManager.ResetAuthenticatorKeyAsync(user)).Succeeded);
        Assert.Equal(8, (await _userManager.GenerateNewTwoFactorRecoveryCodesAsync(user, 8))!.Count());
        var tokenBefore = await GetRecoveryTokenAsync(user.Id);
        Assert.False(string.IsNullOrEmpty(tokenBefore));
        var beforeStamp = (await _userManager.FindByIdAsync(user.Id))!.SecurityStamp;
        var harness = BuildController(user);

        var result = await harness.Controller.ResetRecoveryCodes(TestPassword);

        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal(nameof(AccountController.ShowRecoveryCodes), redirect.ActionName);
        var reloaded = await _userManager.FindByIdAsync(user.Id);
        Assert.NotNull(reloaded);
        Assert.Equal(8, await _userManager.CountRecoveryCodesAsync(reloaded!));
        var tokenAfter = await GetRecoveryTokenAsync(user.Id);
        Assert.False(string.IsNullOrEmpty(tokenAfter));
        Assert.NotEqual(tokenBefore, tokenAfter);
        Assert.NotEqual(beforeStamp, reloaded!.SecurityStamp);
        Assert.True(harness.Controller.TempData.ContainsKey("RecoveryCodes"));
        Assert.False(harness.Controller.TempData.ContainsKey("Error"));
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private async Task<AppUser> CreateUserAsync(string email)
    {
        var user = new AppUser
        {
            UserName = email,
            Email = email,
            FullName = "Audit 2FA User",
            EmailConfirmed = true
        };
        var created = await _userManager.CreateAsync(user, TestPassword);
        Assert.True(created.Succeeded, string.Join("; ", created.Errors.Select(e => e.Description)));
        Assert.False(string.IsNullOrEmpty(user.SecurityStamp));
        return user;
    }

    private async Task<string?> GetRecoveryTokenAsync(string userId) =>
        await _db.UserTokens.AsNoTracking()
            .Where(t => t.UserId == userId && t.Name == "RecoveryCodes")
            .Select(t => t.Value)
            .FirstOrDefaultAsync();

    private static string ExtractForm(string html, string actionName)
    {
        var actionIndex = html.IndexOf($"asp-action=\"{actionName}\"", StringComparison.Ordinal);
        Assert.True(actionIndex >= 0, $"Form for action '{actionName}' was not found in view.");
        var formStart = html.LastIndexOf("<form", actionIndex, StringComparison.Ordinal);
        Assert.True(formStart >= 0, $"Opening <form> for action '{actionName}' was not found in view.");
        var formEnd = html.IndexOf("</form>", actionIndex, StringComparison.Ordinal);
        Assert.True(formEnd > formStart, $"Closing </form> for action '{actionName}' was not found in view.");
        return html.Substring(formStart, formEnd - formStart);
    }

    private static string ResolveRepoFile(params string[] relativeSegments)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "TaiNgheVN.sln")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        var path = Path.Combine(new[] { dir!.FullName }.Concat(relativeSegments).ToArray());
        Assert.True(File.Exists(path), $"Expected repo file not found: {path}");
        return path;
    }

    private ControllerHarness BuildController(AppUser user)
    {
        var http = new DefaultHttpContext
        {
            Session = new FakeSession(),
            RequestServices = _services
        };
        _services.GetRequiredService<IHttpContextAccessor>().HttpContext = http;
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Site:BaseUrl"] = "https://tainghe.vn",
                ["Identity:RequireConfirmedEmail"] = "false"
            })
            .Build();
        var controller = new AccountController(
            _userManager,
            _signInManager,
            _db,
            new DbCartService(_services.GetRequiredService<IHttpContextAccessor>(), _db),
            new StockService(_db),
            new NoopEmailSender(),
            config,
            NullLogger<AccountController>.Instance);
        var ctx = new ControllerContext { HttpContext = http };
        controller.ControllerContext = ctx;
        controller.TempData = new TempDataDictionary(http, new DummyTempDataProvider());
        controller.Url = new SimpleUrlHelper(ctx);
        http.User = new ClaimsPrincipal(new ClaimsIdentity(
            new[] { new Claim(ClaimTypes.NameIdentifier, user.Id) }, "Test"));
        return new ControllerHarness(controller, http);
    }

    private sealed record ControllerHarness(AccountController Controller, DefaultHttpContext HttpContext);

    private sealed class FakeSignInManager : SignInManager<AppUser>
    {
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

        public override Task SignOutAsync() => Task.CompletedTask;
        public override Task RefreshSignInAsync(AppUser user) => Task.CompletedTask;
    }

    private sealed class NoopEmailSender : IEmailSender
    {
        public Task SendEmailAsync(string toEmail, string subject, string htmlBody) => Task.CompletedTask;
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
        public string? Action(UrlActionContext actionContext) => "/Account/ShowRecoveryCodes";
        public string Content(string? contentPath) => contentPath ?? "";
        public bool IsLocalUrl(string? url) => !string.IsNullOrEmpty(url) && url.StartsWith('/');
        public string? Link(string? routeName, object? values) => "/";
        public string? RouteUrl(UrlRouteContext routeContext) => "/";
    }

    // RFC 6238 TOTP (SHA1, 30s step, 6 digits) matching Identity's AuthenticatorTokenProvider.
    private static string GenerateTotp(string base32Key, DateTime? utcNow = null)
    {
        var key = Base32Decode(base32Key);
        var now = utcNow ?? DateTime.UtcNow;
        var counter = (long)(now - DateTime.UnixEpoch).TotalSeconds / 30;
        var counterBytes = BitConverter.GetBytes(counter);
        if (BitConverter.IsLittleEndian) Array.Reverse(counterBytes);
        using var hmac = new HMACSHA1(key);
        var hash = hmac.ComputeHash(counterBytes);
        var offset = hash[^1] & 0x0F;
        var binary = ((hash[offset] & 0x7F) << 24)
                     | (hash[offset + 1] << 16)
                     | (hash[offset + 2] << 8)
                     | hash[offset + 3];
        return (binary % 1_000_000).ToString("D6");
    }

    private static byte[] Base32Decode(string input)
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
        var cleaned = input.Trim().Replace(" ", "").Replace("-", "").TrimEnd('=').ToUpperInvariant();
        var output = new List<byte>();
        int buffer = 0, bitsLeft = 0;
        foreach (var ch in cleaned)
        {
            var value = alphabet.IndexOf(ch);
            if (value < 0) throw new FormatException($"Invalid base32 character '{ch}'.");
            buffer = (buffer << 5) | value;
            bitsLeft += 5;
            if (bitsLeft >= 8)
            {
                bitsLeft -= 8;
                output.Add((byte)((buffer >> bitsLeft) & 0xFF));
            }
        }
        return output.ToArray();
    }
}

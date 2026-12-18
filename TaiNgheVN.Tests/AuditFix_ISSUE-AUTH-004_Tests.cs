using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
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
/// Regression tests for ISSUE-AUTH-004: JWT tokens must be revocable.
/// Tokens embed the Identity SecurityStamp ("sst") and every Bearer validation re-checks it
/// (plus lockout/deletion) against the store. These tests boot the real TaiNgheVN.Web entry
/// point (real EF migrations) and drive real HTTP calls to /api/auth/token and /api/orders,
/// then verify that logout / 2FA / stamp mutations rotate the stamp so issued tokens fail.
/// </summary>
public class AuditFix_ISSUE_AUTH_004_Tests : IClassFixture<AuditFix_ISSUE_AUTH_004_Tests.WebHostFixture>
{
    private const string TestJwtKey = "audit-auth004-jwt-signing-key-at-least-32-chars!!";
    private const string TestPassword = "AuditUser@123";
    private const string ChangedPassword = "AuditUser@456";

    private readonly WebHostFixture _host;

    public AuditFix_ISSUE_AUTH_004_Tests(WebHostFixture host)
    {
        _host = host;
    }

    // -------------------------------------------------------------------------
    // E2E: real host, real migrations, real Identity + JwtBearer pipeline
    // -------------------------------------------------------------------------

    [Fact]
    public async Task SecurityStampRotation_RevokesIssuedToken_AndNewTokenStillWorks()
    {
        var email = $"stamp-{Guid.NewGuid():N}@tainghevn.test";
        string oldToken;

        using (var scope = _host.Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
            var user = await CreateUserAsync(users, email);
            oldToken = await GetTokenAsync(email, TestPassword);
            Assert.Equal(HttpStatusCode.OK, await GetOrdersStatusAsync(oldToken));

            var before = user.SecurityStamp;
            var stampResult = await users.UpdateSecurityStampAsync(user);
            Assert.True(stampResult.Succeeded);
            Assert.NotEqual(before, user.SecurityStamp);
        }

        // Same token must now be rejected -> 401. Before the fix it stays valid for 24h -> 200.
        Assert.Equal(HttpStatusCode.Unauthorized, await GetOrdersStatusAsync(oldToken));

        // Password login continues to issue a working token after rotation.
        var reissued = await GetTokenAsync(email, TestPassword);
        Assert.NotEqual(oldToken, reissued);
        Assert.Equal(HttpStatusCode.OK, await GetOrdersStatusAsync(reissued));
    }

    [Fact]
    public async Task PasswordChange_RevokesPreviouslyIssuedToken()
    {
        var email = $"pwd-{Guid.NewGuid():N}@tainghevn.test";
        string oldToken;

        using (var scope = _host.Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
            var user = await CreateUserAsync(users, email);
            oldToken = await GetTokenAsync(email, TestPassword);
            Assert.Equal(HttpStatusCode.OK, await GetOrdersStatusAsync(oldToken));

            var change = await users.ChangePasswordAsync(user, TestPassword, ChangedPassword);
            Assert.True(change.Succeeded, string.Join("; ", change.Errors.Select(e => e.Description)));
        }

        Assert.Equal(HttpStatusCode.Unauthorized, await GetOrdersStatusAsync(oldToken));

        var newToken = await GetTokenAsync(email, ChangedPassword);
        Assert.Equal(HttpStatusCode.OK, await GetOrdersStatusAsync(newToken));
    }

    [Fact]
    public async Task LockedAccount_TokenIsRejected()
    {
        var email = $"lock-{Guid.NewGuid():N}@tainghevn.test";
        string token;

        using (var scope = _host.Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
            var user = await CreateUserAsync(users, email);
            token = await GetTokenAsync(email, TestPassword);
            Assert.Equal(HttpStatusCode.OK, await GetOrdersStatusAsync(token));

            // Lock without touching the stamp: validator must reject locked accounts directly.
            Assert.True((await users.SetLockoutEnabledAsync(user, true)).Succeeded);
            Assert.True((await users.SetLockoutEndDateAsync(user, DateTimeOffset.UtcNow.AddYears(100))).Succeeded);
        }

        Assert.Equal(HttpStatusCode.Unauthorized, await GetOrdersStatusAsync(token));

        // Token endpoint must also refuse new tokens for a locked account.
        using var req = new HttpRequestMessage(HttpMethod.Post, "/api/auth/token")
        {
            Content = JsonContent(new { email, password = TestPassword })
        };
        using var resp = await _host.Client.SendAsync(req);
        Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
    }

    [Fact]
    public async Task DeletedAccount_TokenIsRejected()
    {
        var email = $"del-{Guid.NewGuid():N}@tainghevn.test";
        string token;

        using (var scope = _host.Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
            var user = await CreateUserAsync(users, email);
            token = await GetTokenAsync(email, TestPassword);
            Assert.Equal(HttpStatusCode.OK, await GetOrdersStatusAsync(token));
            Assert.True((await users.DeleteAsync(user)).Succeeded);
        }

        Assert.Equal(HttpStatusCode.Unauthorized, await GetOrdersStatusAsync(token));
    }

    [Fact]
    public async Task TokenEndpoint_InvalidPayload_Returns400Not500()
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "/api/auth/token")
        {
            Content = JsonContent(new { email = "", password = "" })
        };
        using var resp = await _host.Client.SendAsync(req);
        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
    }

    [Fact]
    public async Task LegacyTokenWithoutSecurityStampClaim_IsRejected()
    {
        var email = $"legacy-{Guid.NewGuid():N}@tainghevn.test";
        string legacyToken;

        using (var scope = _host.Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
            var user = await CreateUserAsync(users, email);

            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Jwt:Key"] = TestJwtKey,
                    ["Jwt:Issuer"] = "TaiNgheVN",
                    ["Jwt:Audience"] = "TaiNgheVN-Mobile"
                })
                .Build();
            var jwt = new JwtService(config);
            // 3-arg overload issues a token without the "sst" claim (pre-fix / legacy tokens).
            legacyToken = jwt.CreateToken(user.Id, email, new[] { "Customer" });
        }

        Assert.Equal(HttpStatusCode.Unauthorized, await GetOrdersStatusAsync(legacyToken));
    }

    // -------------------------------------------------------------------------
    // Sibling/domino sites: AccountController actions must rotate SecurityStamp
    // -------------------------------------------------------------------------

    [Fact]
    public async Task Logout_RotatesSecurityStamp_SoExistingTokensAreRevoked()
    {
        using var env = CreateIdentityEnv();
        var harness = BuildController(env);
        var user = await CreateUserAsync(harness.UserManager, $"logout-{Guid.NewGuid():N}@tainghevn.test");
        var before = user.SecurityStamp;

        harness.Controller.ControllerContext.HttpContext.User = new ClaimsPrincipal(
            new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, user.Id) }, "Test"));

        await harness.Controller.Logout();

        var reloaded = await harness.UserManager.FindByIdAsync(user.Id);
        Assert.NotNull(reloaded);
        Assert.NotEqual(before, reloaded!.SecurityStamp);
    }

    [Fact]
    public async Task EnableAuthenticator_RotatesSecurityStamp_SoExistingTokensAreRevoked()
    {
        using var env = CreateIdentityEnv();
        var harness = BuildController(env);
        var user = await CreateUserAsync(harness.UserManager, $"2fa-{Guid.NewGuid():N}@tainghevn.test");
        // Provision authenticator key first (GET EnableAuthenticator does this too).
        Assert.True((await harness.UserManager.ResetAuthenticatorKeyAsync(user)).Succeeded);
        var key = await harness.UserManager.GetAuthenticatorKeyAsync(user);
        Assert.False(string.IsNullOrWhiteSpace(key));
        var before = user.SecurityStamp;

        harness.Controller.ControllerContext.HttpContext.User = new ClaimsPrincipal(
            new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, user.Id) }, "Test"));

        // ISSUE-AUTH-005: enabling 2FA requires current-password step-up as well.
        var result = await harness.Controller.EnableAuthenticator(GenerateTotp(key!), TestPassword);
        Assert.IsType<RedirectToActionResult>(result);

        var reloaded = await harness.UserManager.FindByIdAsync(user.Id);
        Assert.NotNull(reloaded);
        Assert.True(reloaded!.TwoFactorEnabled);
        Assert.NotEqual(before, reloaded.SecurityStamp);
    }

    [Fact]
    public async Task DisableTwoFactor_RotatesSecurityStamp_SoExistingTokensAreRevoked()
    {
        using var env = CreateIdentityEnv();
        var harness = BuildController(env);
        var user = await CreateUserAsync(harness.UserManager, $"2faoff-{Guid.NewGuid():N}@tainghevn.test");
        Assert.True((await harness.UserManager.SetTwoFactorEnabledAsync(user, true)).Succeeded);
        Assert.True((await harness.UserManager.ResetAuthenticatorKeyAsync(user)).Succeeded);
        var before = user.SecurityStamp;

        harness.Controller.ControllerContext.HttpContext.User = new ClaimsPrincipal(
            new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, user.Id) }, "Test"));

        await harness.Controller.DisableTwoFactor(TestPassword);

        var reloaded = await harness.UserManager.FindByIdAsync(user.Id);
        Assert.NotNull(reloaded);
        Assert.False(reloaded!.TwoFactorEnabled);
        Assert.NotEqual(before, reloaded.SecurityStamp);
    }

    [Fact]
    public async Task ResetRecoveryCodes_RotatesSecurityStamp_SoExistingTokensAreRevoked()
    {
        using var env = CreateIdentityEnv();
        var harness = BuildController(env);
        var user = await CreateUserAsync(harness.UserManager, $"rc-{Guid.NewGuid():N}@tainghevn.test");
        Assert.True((await harness.UserManager.SetTwoFactorEnabledAsync(user, true)).Succeeded);
        var before = user.SecurityStamp;

        harness.Controller.ControllerContext.HttpContext.User = new ClaimsPrincipal(
            new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, user.Id) }, "Test"));

        // ISSUE-AUTH-005: resetting recovery codes requires current-password step-up as well.
        await harness.Controller.ResetRecoveryCodes(TestPassword);

        var reloaded = await harness.UserManager.FindByIdAsync(user.Id);
        Assert.NotNull(reloaded);
        Assert.NotEqual(before, reloaded!.SecurityStamp);
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static async Task<AppUser> CreateUserAsync(UserManager<AppUser> users, string email)
    {
        var user = new AppUser
        {
            UserName = email,
            Email = email,
            FullName = "Audit Auth User",
            EmailConfirmed = true
        };
        var created = await users.CreateAsync(user, TestPassword);
        Assert.True(created.Succeeded, string.Join("; ", created.Errors.Select(e => e.Description)));
        Assert.False(string.IsNullOrEmpty(user.SecurityStamp));
        return user;
    }

    private async Task<string> GetTokenAsync(string email, string password)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "/api/auth/token")
        {
            Content = JsonContent(new { email, password })
        };
        using var resp = await _host.Client.SendAsync(req);
        var body = await resp.Content.ReadAsStringAsync();
        Assert.True(resp.StatusCode == HttpStatusCode.OK, $"Token request failed: {(int)resp.StatusCode} {body}");
        using var doc = JsonDocument.Parse(body);
        var token = doc.RootElement.GetProperty("token").GetString();
        Assert.False(string.IsNullOrWhiteSpace(token));
        return token!;
    }

    private async Task<HttpStatusCode> GetOrdersStatusAsync(string token)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, "/api/orders");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var resp = await _host.Client.SendAsync(req);
        return resp.StatusCode;
    }

    private static StringContent JsonContent(object payload) =>
        new(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

    // Identity env backed by the same SQLite file the web host migrated on startup.
    private sealed record IdentityEnv(
        ServiceProvider Services,
        AppDbContext Db,
        UserManager<AppUser> UserManager,
        FakeSignInManager SignInManager) : IDisposable
    {
        public void Dispose()
        {
            Db.Dispose();
            Services.Dispose();
        }
    }

    private IdentityEnv CreateIdentityEnv()
    {
        var connectionString = $"Data Source={_host.DbPath};Default Timeout=30";
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<AppDbContext>(o => o.UseSqlite(connectionString));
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

        var sp = services.BuildServiceProvider();
        var db = sp.GetRequiredService<AppDbContext>();
        // Real migrations on the shared file (host already applied them); verifies snapshot stability.
        db.Database.Migrate();

        var userManager = sp.GetRequiredService<UserManager<AppUser>>();
        var accessor = sp.GetRequiredService<IHttpContextAccessor>();
        var http = new DefaultHttpContext { RequestServices = sp };
        accessor.HttpContext = http;
        var signInManager = new FakeSignInManager(
            userManager,
            accessor,
            sp.GetRequiredService<IUserClaimsPrincipalFactory<AppUser>>(),
            sp.GetRequiredService<IOptions<IdentityOptions>>(),
            NullLogger<SignInManager<AppUser>>.Instance,
            sp.GetRequiredService<IAuthenticationSchemeProvider>(),
            sp.GetRequiredService<IUserConfirmation<AppUser>>());

        return new IdentityEnv(sp, db, userManager, signInManager);
    }

    private static ControllerHarness BuildController(IdentityEnv env)
    {
        var http = new DefaultHttpContext
        {
            Session = new FakeSession(),
            RequestServices = env.Services
        };
        env.Services.GetRequiredService<IHttpContextAccessor>().HttpContext = http;
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Site:BaseUrl"] = "https://tainghe.vn",
                ["Identity:RequireConfirmedEmail"] = "false"
            })
            .Build();
        var controller = new AccountController(
            env.UserManager,
            env.SignInManager,
            env.Db,
            new DbCartService(env.Services.GetRequiredService<IHttpContextAccessor>(), env.Db),
            new StockService(env.Db),
            new NoopEmailSender(),
            config,
            NullLogger<AccountController>.Instance);
        var ctx = new ControllerContext { HttpContext = http };
        controller.ControllerContext = ctx;
        controller.TempData = new TempDataDictionary(http, new DummyTempDataProvider());
        controller.Url = new SimpleUrlHelper(ctx);
        return new ControllerHarness(controller, env.UserManager);
    }

    private sealed record ControllerHarness(AccountController Controller, UserManager<AppUser> UserManager);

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

    // -------------------------------------------------------------------------
    // Real TaiNgheVN.Web host (Production, throwaway SQLite migrated by Program.cs)
    // -------------------------------------------------------------------------

    public sealed class WebHostFixture : IAsyncLifetime
    {
        private Process? _process;
        private string? _tempDir;
        private Task<string>? _stdout;
        private Task<string>? _stderr;
        private readonly CancellationTokenSource _cts = new();

        public HttpClient Client { get; private set; } = null!;
        public ServiceProvider Services { get; private set; } = null!;
        public string DbPath { get; private set; } = null!;

        public async Task InitializeAsync()
        {
            var (process, tempDir, port, stdout, stderr) = Launch();
            _process = process;
            _tempDir = tempDir;
            _stdout = stdout;
            _stderr = stderr;
            DbPath = Path.Combine(tempDir, "audit-auth004.db");

            Client = new HttpClient(new SocketsHttpHandler
            {
                UseCookies = false,
                AllowAutoRedirect = false
            })
            {
                BaseAddress = new Uri($"http://127.0.0.1:{port}"),
                Timeout = TimeSpan.FromSeconds(15)
            };

            await WaitUntilReadyAsync();

            var services = new ServiceCollection();
            services.AddLogging();
            services.AddDbContext<AppDbContext>(o => o.UseSqlite($"Data Source={DbPath};Default Timeout=30"));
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
            Services = services.BuildServiceProvider();
        }

        public async Task DisposeAsync()
        {
            _cts.Cancel();
            Client?.Dispose();
            if (Services is not null) await Services.DisposeAsync();
            try
            {
                if (_process is not null && !_process.HasExited)
                {
                    _process.Kill(entireProcessTree: true);
                    await _process.WaitForExitAsync();
                }
            }
            catch
            {
                // Best-effort test cleanup only.
            }
            _process?.Dispose();
            _cts.Dispose();
            try
            {
                if (_stdout is not null && _stderr is not null)
                    await Task.WhenAll(_stdout, _stderr).WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch
            {
                // Output readers complete when process exits; ignore cleanup timeout.
            }
            TryDeleteDirectory(_tempDir);
        }

        private async Task WaitUntilReadyAsync()
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(45);
            while (DateTime.UtcNow < deadline)
            {
                if (_process!.HasExited)
                {
                    var outText = await _stdout!;
                    var errText = await _stderr!;
                    Assert.Fail($"TaiNgheVN.Web exited before becoming ready (exit={_process.ExitCode}). stdout={outText} stderr={errText}");
                }

                try
                {
                    using var resp = await Client.GetAsync("/health", _cts.Token);
                    if (resp.IsSuccessStatusCode) return;
                }
                catch (HttpRequestException)
                {
                    // Listener not bound yet.
                }
                catch (TaskCanceledException) when (!_cts.IsCancellationRequested)
                {
                    // Per-request timeout during cold start; retry until deadline.
                }

                await Task.Delay(100);
            }

            var remainingOut = await _stdout!;
            var remainingErr = await _stderr!;
            Assert.Fail($"TaiNgheVN.Web did not become healthy in time. stdout={remainingOut} stderr={remainingErr}");
        }

        private static (Process Process, string TempDir, int Port, Task<string> StdOut, Task<string> StdErr) Launch()
        {
            var repoRoot = FindRepoRoot();
            var config = new DirectoryInfo(AppContext.BaseDirectory).Parent?.Name ?? "Debug";
            var webProjectDir = Path.Combine(repoRoot, "TaiNgheVN.Web");
            var webDll = Path.Combine(webProjectDir, "bin", config, "net8.0", "TaiNgheVN.Web.dll");
            if (!File.Exists(webDll))
            {
                throw new InvalidOperationException(
                    $"Built web entry point not found at '{webDll}'. Run dotnet build TaiNgheVN.sln first.");
            }

            var tempDir = Path.Combine(Path.GetTempPath(), "tainghevn-auth004-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            var dbPath = Path.Combine(tempDir, "audit-auth004.db");
            var keysDir = Path.Combine(tempDir, "keys");
            Directory.CreateDirectory(keysDir);
            var port = GetFreeTcpPort();

            var psi = new ProcessStartInfo
            {
                FileName = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet",
                WorkingDirectory = webProjectDir,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add(webDll);

            void SetEnv(string key, string? value)
            {
                if (value is null) psi.Environment.Remove(key);
                else psi.Environment[key] = value;
            }

            SetEnv("ASPNETCORE_ENVIRONMENT", "Production");
            SetEnv("ASPNETCORE_URLS", $"http://127.0.0.1:{port}");
            SetEnv("DatabaseProvider", "Sqlite");
            SetEnv("ConnectionStrings__DefaultConnection", $"Data Source={dbPath.Replace('\\', '/')}");
            SetEnv("DataProtection__KeysPath", keysDir.Replace('\\', '/'));
            SetEnv("Email__Smtp__Username", "audit-test@example.invalid");
            SetEnv("Email__Smtp__Password", "audit-test-password");
            SetEnv("AllowedHosts", "*");
            SetEnv("Seed__EnableCatalogSeed", "false");
            SetEnv("Seed__AdminPassword", "AuditAdmin@123");
            SetEnv("RateLimiting__Enabled", "false");
            SetEnv("Jwt__Key", TestJwtKey);
            SetEnv("Jwt__Issuer", "TaiNgheVN");
            SetEnv("Jwt__Audience", "TaiNgheVN-Mobile");
            foreach (var key in psi.Environment.Keys.Where(k =>
                k.StartsWith("ForwardedHeaders__", StringComparison.OrdinalIgnoreCase)
                || string.Equals(k, "ASPNETCORE_FORWARDEDHEADERS_ENABLED", StringComparison.OrdinalIgnoreCase)
                || string.Equals(k, "FORWARDEDHEADERS_ENABLED", StringComparison.OrdinalIgnoreCase)).ToList())
            {
                psi.Environment.Remove(key);
            }

            var process = Process.Start(psi)
                ?? throw new InvalidOperationException("Failed to start TaiNgheVN.Web process.");
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            return (process, tempDir, port, stdout, stderr);
        }

        private static string FindRepoRoot()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "TaiNgheVN.sln")))
            {
                dir = dir.Parent;
            }
            return dir?.FullName ?? throw new InvalidOperationException("Could not locate TaiNgheVN.sln from test base directory.");
        }

        private static int GetFreeTcpPort()
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            return port;
        }

        private static void TryDeleteDirectory(string? path)
        {
            try
            {
                if (path is not null && Directory.Exists(path)) Directory.Delete(path, recursive: true);
            }
            catch
            {
                // Temporary test artifacts only; ignore if SQLite/OS still holds a handle.
            }
        }
    }
}

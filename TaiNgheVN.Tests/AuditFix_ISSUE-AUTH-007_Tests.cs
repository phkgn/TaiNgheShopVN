using System.Diagnostics;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Web.Services;

namespace TaiNgheVN.Tests;

/// <summary>
/// Regression tests for ISSUE-AUTH-007: when Jwt:Key is missing or shorter than 32 chars,
/// both /api/auth/token and [Authorize(AuthenticationSchemes = "Bearer")] /api/orders*
/// must fail closed with the same informative 503 JSON contract instead of throwing 500
/// because the "Bearer" scheme was never registered.
/// With a valid Jwt:Key the token + orders flow (200/401 + ownership) must keep working.
/// The host is the real TaiNgheVN.Web entry point, which applies real EF migrations.
/// </summary>
public class AuditFix_ISSUE_AUTH_007_MissingKeyTests : IClassFixture<AuditFix_ISSUE_AUTH_007_MissingKeyTests.MissingKeyHostFixture>
{
    private readonly MissingKeyHostFixture _host;

    public AuditFix_ISSUE_AUTH_007_MissingKeyTests(MissingKeyHostFixture host)
    {
        _host = host;
    }

    [Fact]
    public async Task MissingJwtKey_OrdersEndpoints_Return503JsonInsteadOf500()
    {
        const string tokenUrl = "/api/auth/token";
        using var tokenReq = new HttpRequestMessage(HttpMethod.Post, tokenUrl)
        {
            Content = JsonContent(new { email = "nobody@tainghevn.test", password = "AnyPass@123" })
        };
        using var tokenResp = await _host.Handle.Client.SendAsync(tokenReq);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, tokenResp.StatusCode);
        var tokenBody = await tokenResp.Content.ReadAsStringAsync();
        Assert.True(tokenResp.Content.Headers.ContentType?.MediaType == "application/json",
            $"Expected JSON content type, got '{tokenResp.Content.Headers.ContentType}' body={tokenBody}");
        using var tokenDoc = JsonDocument.Parse(tokenBody);
        var tokenMessage = tokenDoc.RootElement.GetProperty("message").GetString();
        Assert.False(string.IsNullOrWhiteSpace(tokenMessage));
        Assert.Contains("Jwt:Key", tokenMessage, StringComparison.Ordinal);

        // GET /api/orders (no credentials, arbitrary Bearer, and /{id}) must all fail closed
        // with the same JSON contract, never 500 "no authentication handler for scheme Bearer".
        foreach (var (url, bearer) in new[]
                 {
                     ("/api/orders", (string?)null),
                     ("/api/orders", "not-a-real-token"),
                     ("/api/orders/1", (string?)null)
                 })
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            if (bearer is not null)
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            using var resp = await _host.Handle.Client.SendAsync(req);
            var body = await resp.Content.ReadAsStringAsync();
            Assert.True(resp.StatusCode == HttpStatusCode.ServiceUnavailable,
                $"GET {url} (bearer={bearer ?? "none"}) expected 503, got {(int)resp.StatusCode}: {body}");
            Assert.True(resp.Content.Headers.ContentType?.MediaType == "application/json",
                $"GET {url} expected JSON content type, got '{resp.Content.Headers.ContentType}' body={body}");
            using var doc = JsonDocument.Parse(body);
            Assert.False(doc.RootElement.GetProperty("success").GetBoolean(), $"GET {url} body={body}");
            var message = doc.RootElement.GetProperty("message").GetString();
            Assert.False(string.IsNullOrWhiteSpace(message));
            Assert.Equal(tokenMessage, message);
        }

        Assert.True(tokenDoc.RootElement.TryGetProperty("success", out var tokenSuccess),
            $"POST {tokenUrl} must include success=false in the fail-closed JSON contract: {tokenBody}");
        Assert.False(tokenSuccess.GetBoolean(),
            $"POST {tokenUrl} must return success=false in the fail-closed JSON contract: {tokenBody}");
    }

    internal static StringContent JsonContent(object payload) =>
        new(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

    public sealed class MissingKeyHostFixture : IAsyncLifetime
    {
        private JwtHostHandle _handle = null!;
        public JwtHostHandle Handle => _handle;

        public async Task InitializeAsync() => _handle = await JwtHostHandle.StartAsync(jwtKey: null);
        public async Task DisposeAsync() => await _handle.DisposeAsync();
    }
}

public class AuditFix_ISSUE_AUTH_007_ShortKeyTests : IClassFixture<AuditFix_ISSUE_AUTH_007_ShortKeyTests.ShortKeyHostFixture>
{
    private readonly ShortKeyHostFixture _host;

    public AuditFix_ISSUE_AUTH_007_ShortKeyTests(ShortKeyHostFixture host)
    {
        _host = host;
    }

    [Fact]
    public async Task ShortJwtKey_OrdersEndpoint_Returns503JsonInsteadOf500()
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, "/api/orders");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "anything");
        using var resp = await _host.Handle.Client.SendAsync(req);
        var body = await resp.Content.ReadAsStringAsync();
        Assert.True(resp.StatusCode == HttpStatusCode.ServiceUnavailable,
            $"Expected 503 for short Jwt:Key, got {(int)resp.StatusCode}: {body}");
        using var doc = JsonDocument.Parse(body);
        Assert.False(doc.RootElement.GetProperty("success").GetBoolean());
        Assert.Contains("Jwt:Key", doc.RootElement.GetProperty("message").GetString(), StringComparison.Ordinal);
    }

    public sealed class ShortKeyHostFixture : IAsyncLifetime
    {
        private JwtHostHandle _handle = null!;
        public JwtHostHandle Handle => _handle;

        public async Task InitializeAsync() => _handle = await JwtHostHandle.StartAsync(jwtKey: "too-short-key");
        public async Task DisposeAsync() => await _handle.DisposeAsync();
    }
}

public class AuditFix_ISSUE_AUTH_007_ConfiguredKeyTests : IClassFixture<AuditFix_ISSUE_AUTH_007_ConfiguredKeyTests.ConfiguredKeyHostFixture>
{
    private const string TestJwtKey = "audit-auth007-jwt-signing-key-at-least-32-chars!!";
    private const string TestPassword = "AuditUser@123";

    private readonly ConfiguredKeyHostFixture _host;

    public AuditFix_ISSUE_AUTH_007_ConfiguredKeyTests(ConfiguredKeyHostFixture host)
    {
        _host = host;
    }

    [Fact]
    public async Task ValidJwtKey_TokenAndOrdersWork_InvalidExpiredTokensAre401_AndOwnershipIsEnforced()
    {
        var emailA = $"auth007-a-{Guid.NewGuid():N}@tainghevn.test";
        var emailB = $"auth007-b-{Guid.NewGuid():N}@tainghevn.test";
        string userIdA;
        string userIdB;
        int orderIdA;
        int orderIdB;

        using (var scope = _host.Handle.Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var userA = await CreateUserAsync(users, emailA);
            var userB = await CreateUserAsync(users, emailB);
            userIdA = userA.Id;
            userIdB = userB.Id;

            var orderA = NewOrder(userA.Id);
            var orderB = NewOrder(userB.Id);
            db.Orders.AddRange(orderA, orderB);
            await db.SaveChangesAsync();
            orderIdA = orderA.Id;
            orderIdB = orderB.Id;
        }

        var token = await GetTokenAsync(emailA, TestPassword);
        var parsed = new JwtSecurityTokenHandler().ReadJwtToken(token);
        Assert.Contains(parsed.Claims, c => c.Type == ClaimTypes.Role && c.Value == "Customer");
        Assert.Contains(parsed.Claims, c => c.Type == JwtRegisteredClaimNames.Sub && c.Value == userIdA);

        // Own orders list + detail work (200).
        using (var req = new HttpRequestMessage(HttpMethod.Get, "/api/orders"))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var resp = await _host.Handle.Client.SendAsync(req);
            var body = await resp.Content.ReadAsStringAsync();
            Assert.True(resp.StatusCode == HttpStatusCode.OK, $"Expected 200, got {(int)resp.StatusCode}: {body}");
            using var doc = JsonDocument.Parse(body);
            var ids = doc.RootElement.EnumerateArray().Select(e => e.GetProperty("id").GetInt32()).ToList();
            Assert.Contains(orderIdA, ids);
            Assert.DoesNotContain(orderIdB, ids);
        }
        using (var req = new HttpRequestMessage(HttpMethod.Get, $"/api/orders/{orderIdA}"))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var resp = await _host.Handle.Client.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        }
        // Another user's order is hidden (404), proving ownership survives the scheme handling.
        using (var req = new HttpRequestMessage(HttpMethod.Get, $"/api/orders/{orderIdB}"))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var resp = await _host.Handle.Client.SendAsync(req);
            Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
        }

        // Missing / invalid token -> 401 while the key is configured.
        using (var req = new HttpRequestMessage(HttpMethod.Get, "/api/orders"))
        using (var resp = await _host.Handle.Client.SendAsync(req))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
        }
        using (var req = new HttpRequestMessage(HttpMethod.Get, "/api/orders"))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "not.a.valid.jwt");
            using var resp = await _host.Handle.Client.SendAsync(req);
            Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
        }

        // Expired token signed with the configured key -> 401.
        var expired = CreateExpiredToken(userIdA, emailA);
        using (var req = new HttpRequestMessage(HttpMethod.Get, "/api/orders"))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", expired);
            using var resp = await _host.Handle.Client.SendAsync(req);
            Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
        }

        // Wrong password still rejected at the token endpoint.
        using (var req = new HttpRequestMessage(HttpMethod.Post, "/api/auth/token")
               {
                   Content = AuditFix_ISSUE_AUTH_007_MissingKeyTests.JsonContent(new { email = emailA, password = "WrongPass@123" })
               })
        using (var resp = await _host.Handle.Client.SendAsync(req))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
        }
    }

    private async Task<string> GetTokenAsync(string email, string password)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "/api/auth/token")
        {
            Content = AuditFix_ISSUE_AUTH_007_MissingKeyTests.JsonContent(new { email, password })
        };
        using var resp = await _host.Handle.Client.SendAsync(req);
        var body = await resp.Content.ReadAsStringAsync();
        Assert.True(resp.StatusCode == HttpStatusCode.OK, $"Token request failed: {(int)resp.StatusCode} {body}");
        using var doc = JsonDocument.Parse(body);
        var token = doc.RootElement.GetProperty("token").GetString();
        Assert.False(string.IsNullOrWhiteSpace(token));
        return token!;
    }

    private static string CreateExpiredToken(string userId, string email)
    {
        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(TestJwtKey));
        var creds = new SigningCredentials(key, SecurityAlgorithms.HmacSha256);
        var token = new JwtSecurityToken(
            issuer: "TaiNgheVN",
            audience: "TaiNgheVN-Mobile",
            claims: new[]
            {
                new Claim(JwtRegisteredClaimNames.Sub, userId),
                new Claim(JwtRegisteredClaimNames.Email, email),
                new Claim(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString())
            },
            notBefore: DateTime.UtcNow.AddMinutes(-10),
            expires: DateTime.UtcNow.AddMinutes(-5),
            signingCredentials: creds);
        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    private static async Task<AppUser> CreateUserAsync(UserManager<AppUser> users, string email)
    {
        var user = new AppUser
        {
            UserName = email,
            Email = email,
            FullName = "Audit Auth007 User",
            EmailConfirmed = true
        };
        var created = await users.CreateAsync(user, TestPassword);
        Assert.True(created.Succeeded, string.Join("; ", created.Errors.Select(e => e.Description)));
        Assert.True((await users.AddToRoleAsync(user, "Customer")).Succeeded);
        return user;
    }

    private static Order NewOrder(string userId) => new()
    {
        UserId = userId,
        OrderDate = DateTime.UtcNow,
        Total = 100_000,
        DiscountedTotal = 100_000,
        ShippingFee = 0,
        Status = OrderStatus.Pending,
        PaymentMethod = PaymentMethod.COD,
        PaymentStatus = PaymentStatus.Unpaid,
        ShippingName = "Audit Receiver",
        ShippingAddress = "123 Audit Street",
        ShippingPhone = "0900000000"
    };

    public sealed class ConfiguredKeyHostFixture : IAsyncLifetime
    {
        private JwtHostHandle _handle = null!;
        public JwtHostHandle Handle => _handle;

        public async Task InitializeAsync() => _handle = await JwtHostHandle.StartAsync(TestJwtKey);
        public async Task DisposeAsync() => await _handle.DisposeAsync();
    }
}

/// <summary>
/// Launches the real TaiNgheVN.Web entry point in Production with a throwaway SQLite file.
/// Program.cs applies the real EF migrations (Database.Migrate) before the /health probe succeeds.
/// </summary>
public sealed class JwtHostHandle : IAsyncDisposable
{
    private readonly Process _process;
    private readonly string _tempDir;
    private readonly Task<string> _stdout;
    private readonly Task<string> _stderr;
    private readonly CancellationTokenSource _cts = new();
    private ServiceProvider? _services;

    public HttpClient Client { get; }
    public string DbPath { get; }
    public ServiceProvider Services => _services!;

    private JwtHostHandle(Process process, string tempDir, int port, string dbPath, Task<string> stdout, Task<string> stderr)
    {
        _process = process;
        _tempDir = tempDir;
        _stdout = stdout;
        _stderr = stderr;
        DbPath = dbPath;
        Client = new HttpClient(new SocketsHttpHandler
        {
            UseCookies = false,
            AllowAutoRedirect = false
        })
        {
            BaseAddress = new Uri($"http://127.0.0.1:{port}"),
            Timeout = TimeSpan.FromSeconds(15)
        };
    }

    public static async Task<JwtHostHandle> StartAsync(string? jwtKey)
    {
        var (process, tempDir, port, stdout, stderr) = Launch(jwtKey);
        var dbPath = Path.Combine(tempDir, "audit-auth007.db");
        var handle = new JwtHostHandle(process, tempDir, port, dbPath, stdout, stderr);
        try
        {
            await handle.WaitUntilReadyAsync();
            handle._services = BuildIdentityServices(dbPath);
            using var scope = handle._services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.Database.MigrateAsync();
            return handle;
        }
        catch
        {
            await handle.DisposeAsync();
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        Client.Dispose();
        if (_services is not null) await _services.DisposeAsync();
        try
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
                await _process.WaitForExitAsync();
            }
        }
        catch
        {
            // Best-effort test cleanup only.
        }
        _process.Dispose();
        _cts.Dispose();
        try
        {
            await Task.WhenAll(_stdout, _stderr).WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch
        {
            // Process output readers finish when the process exits; ignore cleanup timeout.
        }
        SqliteConnection.ClearAllPools();
        TryDeleteDirectory(_tempDir);
    }

    private async Task WaitUntilReadyAsync()
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(45);
        while (DateTime.UtcNow < deadline)
        {
            if (_process.HasExited)
            {
                var outText = await _stdout;
                var errText = await _stderr;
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
        var remainingOut = await _stdout;
        var remainingErr = await _stderr;
        Assert.Fail($"TaiNgheVN.Web did not become healthy in time. stdout={remainingOut} stderr={remainingErr}");
    }

    private static ServiceProvider BuildIdentityServices(string dbPath)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<AppDbContext>(o => o.UseSqlite($"Data Source={dbPath};Default Timeout=30"));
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
        return services.BuildServiceProvider();
    }

    private static (Process Process, string TempDir, int Port, Task<string> StdOut, Task<string> StdErr) Launch(string? jwtKey)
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

        var tempDir = Path.Combine(Path.GetTempPath(), "tainghevn-auth007-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var dbPath = Path.Combine(tempDir, "audit-auth007.db");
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
        SetEnv("DOTNET_ENVIRONMENT", null);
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
        SetEnv("Jwt__Key", jwtKey);
        SetEnv("Jwt__Issuer", "TaiNgheVN");
        SetEnv("Jwt__Audience", "TaiNgheVN-Mobile");
        SetEnv("Jwt__ExpireMinutes", null);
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

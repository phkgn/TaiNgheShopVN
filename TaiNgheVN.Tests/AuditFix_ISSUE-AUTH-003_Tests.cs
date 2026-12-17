using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Configuration;
using TaiNgheVN.Web.Services;

namespace TaiNgheVN.Tests;

/// <summary>
/// ISSUE-AUTH-003: X-Forwarded-For spoofing must not bypass rate limiting.
/// These tests boot the real TaiNgheVN.Web entry point (Production + throwaway SQLite DB)
/// and drive real HTTP requests against Kestrel so ForwardedHeaders + rate limiter middleware
/// ordering and configuration are exercised end-to-end, not reimplemented in the test.
/// </summary>
public class AuditFix_ISSUE_AUTH_003_Tests
{
    private const string SpoofedClientA = "203.0.113.10";

    [Fact]
    public async Task DirectKestrel_SpoofedXForwardedFor_CannotBypassAuthRateLimit()
    {
        await using var host = await WebAppHost.StartAsync(new Dictionary<string, string?>());

        var responses = new List<HttpResponseMessage>();
        for (var i = 0; i < 21; i++)
        {
            using var req = BuildPost("/Account/Login");
            req.Headers.TryAddWithoutValidation("X-Forwarded-For", $"203.0.113.{i + 1}");
            responses.Add(await host.Client.SendAsync(req));
        }

        try
        {
            Assert.Contains(responses, r => r.StatusCode == HttpStatusCode.TooManyRequests);
            Assert.All(responses.Where(r => r.StatusCode != HttpStatusCode.TooManyRequests),
                r => Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode));
        }
        finally
        {
            foreach (var r in responses) r.Dispose();
        }
    }

    [Fact]
    public async Task DirectKestrel_SpoofedXForwardedFor_CannotBypassCheckoutRateLimit()
    {
        await using var host = await WebAppHost.StartAsync(new Dictionary<string, string?>());

        var responses = new List<HttpResponseMessage>();
        for (var i = 0; i < 31; i++)
        {
            using var req = BuildPost("/Checkout/PlaceOrder");
            req.Headers.TryAddWithoutValidation("X-Forwarded-For", $"198.51.100.{i + 1}");
            responses.Add(await host.Client.SendAsync(req));
        }

        try
        {
            Assert.Contains(responses, r => r.StatusCode == HttpStatusCode.TooManyRequests);
            Assert.All(responses, r => Assert.True((int)r.StatusCode < 500,
                $"Unexpected server error {r.StatusCode} during checkout rate-limit probe."));
        }
        finally
        {
            foreach (var r in responses) r.Dispose();
        }
    }

    [Fact]
    public async Task DirectKestrel_SpoofedXForwardedFor_CannotBypassGlobalRateLimit()
    {
        await using var host = await WebAppHost.StartAsync(new Dictionary<string, string?>());

        var responses = new List<HttpResponseMessage>();
        for (var i = 0; i < 401; i++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, "/health");
            req.Headers.TryAddWithoutValidation("X-Forwarded-For", $"192.0.2.{i % 200 + 1}");
            responses.Add(await host.Client.SendAsync(req));
        }

        try
        {
            // Global limit is 200/min. 401 requests guarantee at least one rejection even if the
            // fixed 1-minute window boundary is crossed mid-loop (max 400 allowed across 2 windows).
            Assert.Contains(responses, r => r.StatusCode == HttpStatusCode.TooManyRequests);
        }
        finally
        {
            foreach (var r in responses) r.Dispose();
        }
    }

    [Fact]
    public async Task TrustedConfiguredProxy_UsesResolvedClientIp_ForRateLimitPartition()
    {
        await using var host = await WebAppHost.StartAsync(new Dictionary<string, string?>
        {
            ["ForwardedHeaders__Enabled"] = "true",
            ["ForwardedHeaders__KnownProxies__0"] = "127.0.0.1"
        });

        // Legitimate proxy (loopback in this test) forwards the same real client IP: must hit 429.
        var sameClientResponses = new List<HttpResponseMessage>();
        for (var i = 0; i < 21; i++)
        {
            using var req = BuildPost("/Account/Login");
            req.Headers.TryAddWithoutValidation("X-Forwarded-For", SpoofedClientA);
            sameClientResponses.Add(await host.Client.SendAsync(req));
        }
        try
        {
            Assert.Contains(sameClientResponses, r => r.StatusCode == HttpStatusCode.TooManyRequests);
        }
        finally
        {
            foreach (var r in sameClientResponses) r.Dispose();
        }

        // Legitimate proxy forwards distinct real client IPs: each gets its own partition (no 429).
        var distinctClientResponses = new List<HttpResponseMessage>();
        for (var i = 0; i < 21; i++)
        {
            using var req = BuildPost("/Account/Login");
            req.Headers.TryAddWithoutValidation("X-Forwarded-For", $"198.51.100.{i + 1}");
            distinctClientResponses.Add(await host.Client.SendAsync(req));
        }
        try
        {
            Assert.All(distinctClientResponses, r => Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode));
        }
        finally
        {
            foreach (var r in distinctClientResponses) r.Dispose();
        }
    }

    [Fact]
    public async Task ConfiguredProxyNotMatchingPeer_IgnoresSpoofedXForwardedFor()
    {
        await using var host = await WebAppHost.StartAsync(new Dictionary<string, string?>
        {
            ["ForwardedHeaders__Enabled"] = "true",
            ["ForwardedHeaders__KnownProxies__0"] = "10.0.0.1"
        });

        // Peer is loopback, trusted list only has 10.0.0.1: XFF must be ignored and spoofing fail.
        var responses = new List<HttpResponseMessage>();
        for (var i = 0; i < 21; i++)
        {
            using var req = BuildPost("/Account/Login");
            req.Headers.TryAddWithoutValidation("X-Forwarded-For", $"203.0.113.{i + 1}");
            responses.Add(await host.Client.SendAsync(req));
        }
        try
        {
            Assert.Contains(responses, r => r.StatusCode == HttpStatusCode.TooManyRequests);
        }
        finally
        {
            foreach (var r in responses) r.Dispose();
        }
    }

    [Fact]
    public async Task AmbientAspNetCoreForwardedHeadersEnabled_WithConfigDisabled_CannotBypassAuthRateLimit()
    {
        await using var host = await WebAppHost.StartAsync(new Dictionary<string, string?>
        {
            ["ForwardedHeaders__Enabled"] = "false",
            ["ASPNETCORE_FORWARDEDHEADERS_ENABLED"] = "true"
        });

        var responses = new List<HttpResponseMessage>();
        for (var i = 0; i < 21; i++)
        {
            using var req = BuildPost("/Account/Login");
            req.Headers.TryAddWithoutValidation("X-Forwarded-For", $"203.0.113.{i + 1}");
            responses.Add(await host.Client.SendAsync(req));
        }

        try
        {
            Assert.Contains(responses, r => r.StatusCode == HttpStatusCode.TooManyRequests);
            Assert.All(responses.Where(r => r.StatusCode != HttpStatusCode.TooManyRequests),
                r => Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode));
        }
        finally
        {
            foreach (var r in responses) r.Dispose();
        }
    }

    [Fact]
    public async Task TrustedKnownNetworksRange_UsesResolvedClientIp_ForRateLimitPartition()
    {
        // 64.0.0.0/2 is a canonical non-octet CIDR that contains loopback 127.0.0.1 as the trusted peer.
        await using var host = await WebAppHost.StartAsync(new Dictionary<string, string?>
        {
            ["ForwardedHeaders__Enabled"] = "true",
            ["ForwardedHeaders__KnownNetworks__0"] = "64.0.0.0/2"
        });

        var sameClientResponses = new List<HttpResponseMessage>();
        for (var i = 0; i < 21; i++)
        {
            using var req = BuildPost("/Account/Login");
            req.Headers.TryAddWithoutValidation("X-Forwarded-For", SpoofedClientA);
            sameClientResponses.Add(await host.Client.SendAsync(req));
        }
        try
        {
            Assert.Contains(sameClientResponses, r => r.StatusCode == HttpStatusCode.TooManyRequests);
        }
        finally
        {
            foreach (var r in sameClientResponses) r.Dispose();
        }

        var distinctClientResponses = new List<HttpResponseMessage>();
        for (var i = 0; i < 21; i++)
        {
            using var req = BuildPost("/Account/Login");
            req.Headers.TryAddWithoutValidation("X-Forwarded-For", $"198.51.100.{i + 1}");
            distinctClientResponses.Add(await host.Client.SendAsync(req));
        }
        try
        {
            Assert.All(distinctClientResponses, r => Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode));
        }
        finally
        {
            foreach (var r in distinctClientResponses) r.Dispose();
        }
    }

    [Theory]
    [InlineData("172.16.0.0/12", 12)]
    [InlineData("10.1.2.128/25", 25)]
    [InlineData("192.168.4.0/22", 22)]
    [InlineData("fd12:3456:789a::/48", 48)]
    public void LoadForwardedHeadersOptions_AcceptsCanonicalCidrNetworks(string cidr, int expectedPrefixLength)
    {
        var config = BuildConfig(
            ("ForwardedHeaders:Enabled", "true"),
            ("ForwardedHeaders:KnownNetworks:0", cidr));

        var options = ClientIpSecurity.LoadForwardedHeadersOptions(config);

        Assert.NotNull(options);
        Assert.Single(options!.KnownNetworks);
        Assert.Equal(expectedPrefixLength, options.KnownNetworks[0].PrefixLength);
        Assert.Equal(ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto, options.ForwardedHeaders);
        Assert.Equal(1, options.ForwardLimit);
    }

    [Theory]
    [InlineData("10.1.2.1/24")]
    [InlineData("0.0.0.0/0")]
    [InlineData("::/0")]
    [InlineData("192.168.1.0/33")]
    [InlineData("fd00::/129")]
    [InlineData("192.168.1.0")]
    [InlineData("not-an-ip/24")]
    [InlineData("192.168.1.0/-1")]
    [InlineData("172.18.0.1/12")]
    public void LoadForwardedHeadersOptions_RejectsLoopholeOrNonCanonicalNetworks(string cidr)
    {
        var config = BuildConfig(
            ("ForwardedHeaders:Enabled", "true"),
            ("ForwardedHeaders:KnownNetworks:0", cidr));

        Assert.Throws<InvalidOperationException>(() => ClientIpSecurity.LoadForwardedHeadersOptions(config));
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(-1, false)]
    [InlineData(1, true)]
    [InlineData(3, true)]
    [InlineData(11, false)]
    public void LoadForwardedHeadersOptions_ValidatesForwardLimit(int forwardLimit, bool valid)
    {
        var config = BuildConfig(
            ("ForwardedHeaders:Enabled", "true"),
            ("ForwardedHeaders:KnownProxies:0", "10.0.0.1"),
            ("ForwardedHeaders:ForwardLimit", forwardLimit.ToString()));

        if (valid)
        {
            var options = ClientIpSecurity.LoadForwardedHeadersOptions(config);
            Assert.NotNull(options);
            Assert.Equal(forwardLimit, options!.ForwardLimit);
        }
        else
        {
            Assert.Throws<InvalidOperationException>(() => ClientIpSecurity.LoadForwardedHeadersOptions(config));
        }
    }

    [Fact]
    public async Task ForwardedHeaders_EnabledWithoutTrustedProxy_FailsClosedAtStartup()
    {
        var result = await WebAppHost.StartExpectingFailureAsync(new Dictionary<string, string?>
        {
            ["ForwardedHeaders__Enabled"] = "true"
        });

        Assert.NotEqual(0, result.ExitCode);
        var combined = result.StdOut + "\n" + result.StdErr;
        Assert.Contains("ForwardedHeaders", combined, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("KnownProxies", combined, StringComparison.OrdinalIgnoreCase);
    }

    private static HttpRequestMessage BuildPost(string path)
    {
        return new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new FormUrlEncodedContent(Array.Empty<KeyValuePair<string, string>>())
        };
    }

    private static IConfiguration BuildConfig(params (string Key, string? Value)[] values)
    {
        return new ConfigurationBuilder()
            .AddInMemoryCollection(values.ToDictionary(v => v.Key, v => v.Value))
            .Build();
    }

    private sealed class WebAppHost : IAsyncDisposable
    {
        private readonly Process _process;
        private readonly string _tempDir;
        private readonly Task<string> _stdout;
        private readonly Task<string> _stderr;
        private readonly CancellationTokenSource _cts = new();

        public HttpClient Client { get; }

        private WebAppHost(Process process, string tempDir, int port, Task<string> stdout, Task<string> stderr)
        {
            _process = process;
            _tempDir = tempDir;
            _stdout = stdout;
            _stderr = stderr;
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

        public static async Task<WebAppHost> StartAsync(Dictionary<string, string?> overrides)
        {
            var (process, tempDir, port, stdout, stderr) = Launch(overrides);
            var host = new WebAppHost(process, tempDir, port, stdout, stderr);
            try
            {
                await host.WaitUntilReadyAsync();
                return host;
            }
            catch
            {
                await host.DisposeAsync();
                throw;
            }
        }

        public static async Task<(int ExitCode, string StdOut, string StdErr)> StartExpectingFailureAsync(
            Dictionary<string, string?> overrides)
        {
            var (process, tempDir, _, stdout, stderr) = Launch(overrides);
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                try
                {
                    await process.WaitForExitAsync(timeout.Token);
                }
                catch (OperationCanceledException)
                {
                    if (!process.HasExited)
                    {
                        process.Kill(entireProcessTree: true);
                        await process.WaitForExitAsync();
                    }
                    var outText = await stdout;
                    var errText = await stderr;
                    Assert.Fail($"Expected startup failure for invalid ForwardedHeaders config, but process kept running. stdout={outText} stderr={errText}");
                }

                return (process.ExitCode, await stdout, await stderr);
            }
            finally
            {
                process.Dispose();
                TryDeleteDirectory(tempDir);
            }
        }

        private static (Process Process, string TempDir, int Port, Task<string> StdOut, Task<string> StdErr) Launch(
            Dictionary<string, string?> overrides)
        {
            var repoRoot = FindRepoRoot();
            var config = new DirectoryInfo(AppContext.BaseDirectory).Parent?.Name ?? "Debug";
            var webProjectDir = Path.Combine(repoRoot, "TaiNgheVN.Web");
            var webDll = Path.Combine(webProjectDir, "bin", config, "net8.0", "TaiNgheVN.Web.dll");
            if (!File.Exists(webDll))
            {
                throw new InvalidOperationException($"Built web entry point not found at '{webDll}'. Run dotnet build TaiNgheVN.sln first.");
            }

            var tempDir = Path.Combine(Path.GetTempPath(), "tainghevn-auth003-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            var dbPath = Path.Combine(tempDir, "audit-auth003.db");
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

            // Production avoids heavy Development demo seeding and exercises real fail-fast config paths.
            SetEnv("ASPNETCORE_ENVIRONMENT", "Production");
            SetEnv("ASPNETCORE_URLS", $"http://127.0.0.1:{port}");
            SetEnv("DatabaseProvider", "Sqlite");
            SetEnv("ConnectionStrings__DefaultConnection", $"Data Source={dbPath.Replace('\\', '/')}");
            SetEnv("DataProtection__KeysPath", keysDir.Replace('\\', '/'));
            SetEnv("Email__Smtp__Username", "audit-test@example.invalid");
            SetEnv("Email__Smtp__Password", "audit-test-password");
            SetEnv("AllowedHosts", "*");
            SetEnv("Seed__EnableCatalogSeed", "false");
            SetEnv("RateLimiting__Enabled", "true");
            // Ensure ambient developer machine settings cannot leak into the test host.
            foreach (var key in psi.Environment.Keys.Where(k =>
                k.StartsWith("ForwardedHeaders__", StringComparison.OrdinalIgnoreCase)
                || string.Equals(k, "ASPNETCORE_FORWARDEDHEADERS_ENABLED", StringComparison.OrdinalIgnoreCase)
                || string.Equals(k, "FORWARDEDHEADERS_ENABLED", StringComparison.OrdinalIgnoreCase)).ToList())
            {
                psi.Environment.Remove(key);
            }
            foreach (var kv in overrides)
            {
                SetEnv(kv.Key, kv.Value);
            }

            var process = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start TaiNgheVN.Web process.");
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            return (process, tempDir, port, stdout, stderr);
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

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            Client.Dispose();
            try
            {
                if (!_process.HasExited)
                {
                    _process.Kill(entireProcessTree: true);
                }
                await _process.WaitForExitAsync();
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
                // Output readers complete when process exits; ignore cleanup timeout.
            }
            TryDeleteDirectory(_tempDir);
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

        private static void TryDeleteDirectory(string path)
        {
            try
            {
                if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
            }
            catch
            {
                // Temporary test artifacts only; ignore if SQLite/OS still holds a handle.
            }
        }
    }
}

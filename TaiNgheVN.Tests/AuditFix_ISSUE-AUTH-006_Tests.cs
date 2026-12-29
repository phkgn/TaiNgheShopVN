using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using TaiNgheVN.Core.Models;
using TaiNgheVN.Web.Services;
using Xunit;

namespace TaiNgheVN.Tests;

/// <summary>
/// ISSUE-AUTH-006 regression suite.
/// Source contracts: no inline event handlers / inline style attributes / non-nonce inline scripts
/// in Razor + JS-generated markup; all scripts must be local (self-hosted) or carry SRI.
/// Production runtime: the real TaiNgheVN.Web host (Program.cs applies real EF migrations)
/// must send a CSP without 'unsafe-inline' and embed one matching per-request nonce in all
/// inline scripts. See docs/obsidian-audit/04-Issues-and-Drift/ISSUE-AUTH-006_csp-unsafe-inline.md.
/// </summary>
public class AuditFix_ISSUE_AUTH_006_SourceContractTests
{
    private static readonly Regex InlineHandlerAttribute = new(
        @"\son[a-z]+\s*=\s*[""']",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex InlineStyleAttribute = new(
        @"\sstyle\s*=\s*[""']",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ScriptTag = new(
        @"<script\b(?<attrs>[^>]*)>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "TaiNgheVN.sln")))
        {
            dir = dir.Parent;
        }
        return dir?.FullName ?? throw new InvalidOperationException("Could not locate TaiNgheVN.sln.");
    }

    private static string WebRoot => Path.Combine(RepoRoot(), "TaiNgheVN.Web");

    private static List<string> RazorFiles()
    {
        var binObj = new[] { $"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", $"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}" };
        return Directory.EnumerateFiles(WebRoot, "*.cshtml", SearchOption.AllDirectories)
            .Where(f => !binObj.Any(x => f.Contains(x, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static List<string> JsFiles()
    {
        var jsRoot = Path.Combine(WebRoot, "wwwroot", "js");
        return Directory.EnumerateFiles(jsRoot, "*.js", SearchOption.AllDirectories)
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static List<string> FindMatches(IEnumerable<string> files, Regex pattern)
    {
        var matches = new List<string>();
        foreach (var file in files)
        {
            var lines = File.ReadAllLines(file);
            for (var i = 0; i < lines.Length; i++)
            {
                if (pattern.IsMatch(lines[i]))
                {
                    matches.Add($"{Path.GetRelativePath(RepoRoot(), file)}:{i + 1}: {lines[i].Trim()}");
                }
            }
        }
        return matches;
    }

    [Fact]
    public void RazorMarkup_MustNotContainInlineEventHandlerAttributes()
    {
        var offenders = FindMatches(RazorFiles(), InlineHandlerAttribute);
        Assert.True(offenders.Count == 0,
            "Inline event handler attributes are blocked by a nonce CSP. Move to external/delegated listeners:\n"
            + string.Join("\n", offenders));
    }

    [Fact]
    public void RazorAndJsMarkup_MustNotContainInlineStyleAttributes()
    {
        var offenders = FindMatches(RazorFiles().Concat(JsFiles()), InlineStyleAttribute);
        Assert.True(offenders.Count == 0,
            "Inline style attributes are blocked when style-src has no 'unsafe-inline'. Use CSS classes:\n"
            + string.Join("\n", offenders));
    }

    [Fact]
    public void EveryInlineScriptTag_MustCarryANonceAttribute()
    {
        var offenders = new List<string>();
        var inlineCount = 0;
        foreach (var file in RazorFiles())
        {
            var text = File.ReadAllText(file);
            foreach (Match match in ScriptTag.Matches(text))
            {
                var attrs = match.Groups["attrs"].Value;
                if (Regex.IsMatch(attrs, @"\bsrc\s*=", RegexOptions.IgnoreCase)) continue;
                inlineCount++;
                if (!Regex.IsMatch(attrs, @"\bnonce\s*=\s*[""'][^""']+[""']", RegexOptions.IgnoreCase))
                {
                    var line = text.Take(match.Index).Count(c => c == '\n') + 1;
                    offenders.Add($"{Path.GetRelativePath(RepoRoot(), file)}:{line}: <script{attrs}>");
                }
            }
        }

        Assert.True(inlineCount > 0, "Expected at least one inline script block to verify nonce wiring.");
        Assert.True(offenders.Count == 0,
            "Every inline <script> must have a nonce attribute matching the per-request CSP:\n"
            + string.Join("\n", offenders));
    }

    [Fact]
    public void ExternalScripts_MustBeSelfHostedOrCarrySriIntegrity()
    {
        var problems = new List<string>();
        var foundLocal = 0;
        foreach (var file in RazorFiles())
        {
            var text = File.ReadAllText(file);
            foreach (Match match in ScriptTag.Matches(text))
            {
                var attrs = match.Groups["attrs"].Value;
                var srcMatch = Regex.Match(attrs, @"\bsrc\s*=\s*[""'](?<src>[^""']+)[""']", RegexOptions.IgnoreCase);
                if (!srcMatch.Success) continue;
                var src = srcMatch.Groups["src"].Value.Trim();
                if (Regex.IsMatch(src, @"^https?://", RegexOptions.IgnoreCase))
                {
                    var hasSri = Regex.IsMatch(attrs, @"\bintegrity\s*=\s*[""']sha(256|384|512)-[A-Za-z0-9+/=]+[""']", RegexOptions.IgnoreCase);
                    var hasCrossorigin = Regex.IsMatch(attrs, @"\bcrossorigin\s*=\s*[""']anonymous[""']", RegexOptions.IgnoreCase);
                    if (!hasSri || !hasCrossorigin)
                    {
                        var line = text.Take(match.Index).Count(c => c == '\n') + 1;
                        problems.Add($"{Path.GetRelativePath(RepoRoot(), file)}:{line}: remote script without SRI+crossorigin: {src}");
                    }
                    continue;
                }

                if (src.StartsWith("~/", StringComparison.Ordinal) || src.StartsWith("/", StringComparison.Ordinal))
                {
                    foundLocal++;
                    var relative = src.StartsWith("~/", StringComparison.Ordinal) ? src[2..] : src.TrimStart('/');
                    relative = relative.Split('?', '#')[0];
                    if (string.Equals(relative, "_framework/blazor.server.js", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    var full = Path.Combine(WebRoot, "wwwroot", relative.Replace('/', Path.DirectorySeparatorChar));
                    if (!File.Exists(full))
                    {
                        var line = text.Take(match.Index).Count(c => c == '\n') + 1;
                        problems.Add($"{Path.GetRelativePath(RepoRoot(), file)}:{line}: local script missing under wwwroot: {src}");
                    }
                }
            }
        }

        Assert.True(foundLocal > 0, "Expected local hosted script references to be verified.");
        Assert.True(problems.Count == 0, "External scripts must be self-hosted or carry SRI:\n" + string.Join("\n", problems));
    }
}

public class AuditFix_ISSUE_AUTH_006_ProductionCspTests : IClassFixture<CspHostFixture>
{
    private readonly CspHostFixture _host;

    public AuditFix_ISSUE_AUTH_006_ProductionCspTests(CspHostFixture host) => _host = host;

    private static Dictionary<string, string> ParseCsp(string header)
    {
        var directives = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rawPart in header.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var part = rawPart.Trim();
            if (part.Length == 0) continue;
            var space = part.IndexOf(' ');
            if (space < 0) directives[part] = string.Empty;
            else directives[part[..space]] = part[(space + 1)..].Trim();
        }
        return directives;
    }

    private static string GetCsp(HttpResponseMessage response)
    {
        Assert.True(response.Headers.TryGetValues("Content-Security-Policy", out var values),
            $"Missing Content-Security-Policy header (status {(int)response.StatusCode}).");
        var csp = values.FirstOrDefault() ?? string.Empty;
        Assert.False(string.IsNullOrWhiteSpace(csp), "Content-Security-Policy header was empty.");
        return csp;
    }

    private static void AssertHardenedCsp(string csp, out string nonce)
    {
        Assert.DoesNotContain("'unsafe-inline'", csp, StringComparison.OrdinalIgnoreCase);
        var directives = ParseCsp(csp);

        Assert.True(directives.TryGetValue("default-src", out var defaultSrc), "CSP missing default-src.");
        Assert.Contains("'self'", defaultSrc!);

        Assert.True(directives.TryGetValue("script-src", out var scriptSrc), "CSP missing script-src.");
        Assert.True(directives.TryGetValue("style-src", out var styleSrc), "CSP missing style-src.");
        Assert.True(directives.TryGetValue("img-src", out var imgSrc), "CSP missing img-src.");
        Assert.True(directives.TryGetValue("object-src", out var objectSrc), "CSP missing object-src.");

        var scriptNonceMatch = Regex.Match(scriptSrc!, @"'nonce-(?<nonce>[A-Za-z0-9+/_=-]+)'");
        Assert.True(scriptNonceMatch.Success, $"script-src must include a per-request nonce: {scriptSrc}");
        nonce = scriptNonceMatch.Groups["nonce"].Value;
        Assert.True(nonce.Length >= 20, $"CSP nonce is too short to be 128-bit random: '{nonce}'");
        Assert.Matches("^[A-Za-z0-9_-]+$", nonce);

        Assert.Contains("'self'", scriptSrc!);
        Assert.DoesNotMatch(@"https?://", scriptSrc!);
        Assert.Contains($"'nonce-{nonce}'", styleSrc!, StringComparison.Ordinal);
        Assert.DoesNotContain("'unsafe-inline'", styleSrc!, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("'none'", objectSrc!, StringComparison.OrdinalIgnoreCase);

        // img-src must allow the external VietQR QR image origin (Checkout/Success) but never
        // a blanket https: scheme or wildcard.
        var imgTokens = imgSrc!.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        Assert.Contains("'self'", imgTokens);
        Assert.Contains("data:", imgTokens, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("https://img.vietqr.io", imgTokens, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("https:", imgTokens, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("http:", imgTokens, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("*", imgTokens);
        Assert.All(
            imgTokens.Where(t => t.StartsWith("https://", StringComparison.OrdinalIgnoreCase)),
            origin => Assert.Equal("https://img.vietqr.io", origin, StringComparer.OrdinalIgnoreCase));

        Assert.True(directives.TryGetValue("frame-ancestors", out var frameAncestors), "CSP missing frame-ancestors.");
        Assert.Contains("'none'", frameAncestors!, StringComparison.OrdinalIgnoreCase);
        Assert.True(directives.TryGetValue("base-uri", out var baseUri), "CSP missing base-uri.");
        Assert.Contains("'self'", baseUri!);
        Assert.True(directives.TryGetValue("form-action", out var formAction), "CSP missing form-action.");
        Assert.Contains("'self'", formAction!);
    }

    private static List<string> GetInlineScriptTags(string html)
    {
        return Regex.Matches(html, @"<script\b(?<attrs>[^>]*)>", RegexOptions.IgnoreCase | RegexOptions.Singleline)
            .Select(m => m.Groups["attrs"].Value)
            .Where(attrs => !Regex.IsMatch(attrs, @"\bsrc\s*=", RegexOptions.IgnoreCase))
            .ToList();
    }

    private static void AssertInlineScriptsUseNonce(string html, string nonce)
    {
        var inlineTags = GetInlineScriptTags(html);
        Assert.NotEmpty(inlineTags);
        foreach (var attrs in inlineTags)
        {
            var nonceMatch = Regex.Match(attrs, @"\bnonce\s*=\s*""(?<nonce>[^""]+)""", RegexOptions.IgnoreCase);
            Assert.True(nonceMatch.Success, $"Inline script missing nonce attribute: <script{attrs}>");
            Assert.Equal(nonce, WebUtility.HtmlDecode(nonceMatch.Groups["nonce"].Value));
        }
    }

    [Fact]
    public async Task HomePage_CspHeader_HasNoUnsafeInline_PerRequestNonce_AndMatchesAllInlineScripts()
    {
        using var home = await _host.Client.GetAsync("/");
        Assert.Equal(HttpStatusCode.OK, home.StatusCode);
        var csp1 = GetCsp(home);
        AssertHardenedCsp(csp1, out var nonce1);
        var html1 = await home.Content.ReadAsStringAsync();
        AssertInlineScriptsUseNonce(html1, nonce1);

        using var login = await _host.Client.GetAsync("/Account/Login");
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var csp2 = GetCsp(login);
        AssertHardenedCsp(csp2, out var nonce2);
        var html2 = await login.Content.ReadAsStringAsync();
        AssertInlineScriptsUseNonce(html2, nonce2);

        Assert.NotEqual(nonce1, nonce2);
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/Account/Login")]
    [InlineData("/api/products")]
    [InlineData("/health")]
    [InlineData("/css/site.css")]
    [InlineData("/path-that-does-not-exist-auth006")]
    public async Task CspHeader_IsApplied_OnEveryResponse(string path)
    {
        using var response = await _host.Client.GetAsync(path);
        var csp = GetCsp(response);
        AssertHardenedCsp(csp, out _);
    }
}

public class AuditFix_ISSUE_AUTH_006_CspPolicyTests
{
    [Fact]
    public void ImgSrc_AllowsVietQrImageOriginBuiltForBankTransferCheckout_WithoutBlanketHttps()
    {
        var options = new VietQrOptions
        {
            BankId = "MB",
            BankName = "MBBank",
            AccountNo = "0338261851",
            AccountName = "PHAN GIA KHANG"
        };
        var qrUrl = options.BuildQrImageUrl(145, 2_515_000);
        var qrUri = new Uri(qrUrl, UriKind.Absolute);
        Assert.Equal(Uri.UriSchemeHttps, qrUri.Scheme);
        Assert.Equal("img.vietqr.io", qrUri.Host);

        var csp = CspPolicy.BuildHeader(CspNonce.Create(), new[] { "'self'" });
        var directives = csp.Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Select(part => part.Trim().Split(' ', 2))
            .ToDictionary(parts => parts[0], parts => parts.Length > 1 ? parts[1] : string.Empty, StringComparer.OrdinalIgnoreCase);
        Assert.True(directives.TryGetValue("img-src", out var imgSrc), "CSP missing img-src.");
        var imgTokens = imgSrc!.Split(' ', StringSplitOptions.RemoveEmptyEntries);

        // The exact origin used by Checkout/Success (VietQrOptions.BuildQrImageUrl) must be allowed.
        Assert.Contains(qrUri.GetLeftPart(UriPartial.Authority), imgTokens, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("'self'", imgTokens);
        Assert.Contains("data:", imgTokens, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("https:", imgTokens, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("*", imgTokens);
    }
}

/// <summary>
/// Launches the real TaiNgheVN.Web entry point in Production against a throwaway SQLite file.
/// Program.cs runs the real EF migration (db.Database.Migrate()) before /health becomes ready.
/// </summary>
public sealed class CspHostFixture : IAsyncLifetime
{
    private const string TestJwtKey = "audit-auth006-jwt-signing-key-at-least-32-chars!!";
    private Process? _process;
    private string? _tempDir;
    private Task<string>? _stdout;
    private Task<string>? _stderr;
    private readonly CancellationTokenSource _cts = new();
    public HttpClient Client { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        var repoRoot = RepoRoot();
        var config = new DirectoryInfo(AppContext.BaseDirectory).Parent?.Name ?? "Debug";
        var webProjectDir = Path.Combine(repoRoot, "TaiNgheVN.Web");
        var webDll = Path.Combine(webProjectDir, "bin", config, "net8.0", "TaiNgheVN.Web.dll");
        if (!File.Exists(webDll))
        {
            throw new InvalidOperationException(
                $"Built web entry point not found at '{webDll}'. Run dotnet build TaiNgheVN.sln first.");
        }

        _tempDir = Path.Combine(Path.GetTempPath(), "tainghevn-auth006-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        var dbPath = Path.Combine(_tempDir, "audit-auth006.db");
        var keysDir = Path.Combine(_tempDir, "keys");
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

        _process = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start TaiNgheVN.Web process.");
        _stdout = _process.StandardOutput.ReadToEndAsync();
        _stderr = _process.StandardError.ReadToEndAsync();

        Client = new HttpClient(new SocketsHttpHandler
        {
            UseCookies = false,
            AllowAutoRedirect = false
        })
        {
            BaseAddress = new Uri($"http://127.0.0.1:{port}"),
            Timeout = TimeSpan.FromSeconds(20)
        };

        await WaitUntilReadyAsync();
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

    public async Task DisposeAsync()
    {
        _cts.Cancel();
        Client?.Dispose();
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
            {
                await Task.WhenAll(_stdout, _stderr).WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
        catch
        {
            // Output readers complete when process exits.
        }
        SqliteConnection.ClearAllPools();
        TryDeleteDirectory(_tempDir);
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "TaiNgheVN.sln")))
        {
            dir = dir.Parent;
        }
        return dir?.FullName ?? throw new InvalidOperationException("Could not locate TaiNgheVN.sln.");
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
            // Temporary test artifacts only.
        }
    }
}

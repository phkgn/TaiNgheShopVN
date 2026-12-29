using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;

namespace TaiNgheVN.Tests;

public class BlazorIntegrationTests : IAsyncLifetime
{
    private const string AdminPassword = "Admin@123";
    private Process? _process;
    private string? _tempDir;
    private readonly CancellationTokenSource _cts = new();
    private Uri _baseUri = null!;

    public async Task InitializeAsync()
    {
        var repoRoot = RepoRoot();
        var config = new DirectoryInfo(AppContext.BaseDirectory).Parent?.Name ?? "Debug";
        var webProjectDir = Path.Combine(repoRoot, "TaiNgheVN.Web");
        var webDll = Path.Combine(webProjectDir, "bin", config, "net8.0", "TaiNgheVN.Web.dll");
        if (!File.Exists(webDll))
            throw new InvalidOperationException($"Built web entry point not found at '{webDll}'.");

        _tempDir = Path.Combine(Path.GetTempPath(), "tainghevn-blazor-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        var dbPath = Path.Combine(_tempDir, "blazor-test.db");
        var keysDir = Path.Combine(_tempDir, "keys");
        Directory.CreateDirectory(keysDir);
        var port = GetFreeTcpPort();
        _baseUri = new Uri($"http://127.0.0.1:{port}");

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

        psi.Environment["ASPNETCORE_ENVIRONMENT"] = "Development";
        psi.Environment.Remove("DOTNET_ENVIRONMENT");
        psi.Environment["ASPNETCORE_URLS"] = _baseUri.ToString().TrimEnd('/');
        psi.Environment["DatabaseProvider"] = "Sqlite";
        psi.Environment["ConnectionStrings__DefaultConnection"] = $"Data Source={dbPath.Replace('\\', '/')}";
        psi.Environment["DataProtection__KeysPath"] = keysDir.Replace('\\', '/');
        psi.Environment["Email__Smtp__Username"] = "blazor-test@example.invalid";
        psi.Environment["Email__Smtp__Password"] = "blazor-test-password";
        psi.Environment["AllowedHosts"] = "*";
        psi.Environment["Seed__EnableCatalogSeed"] = "false";
        psi.Environment["Seed__AdminPassword"] = AdminPassword;
        psi.Environment["RateLimiting__Enabled"] = "false";
        psi.Environment["Jwt__Key"] = "blazor-test-jwt-signing-key-at-least-32-chars!!";
        psi.Environment["Jwt__Issuer"] = "TaiNgheVN";
        psi.Environment["Jwt__Audience"] = "TaiNgheVN-Mobile";

        _process = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start TaiNgheVN.Web.");
        _ = _process.StandardOutput.ReadToEndAsync();
        _ = _process.StandardError.ReadToEndAsync();

        using var probe = new HttpClient { BaseAddress = _baseUri, Timeout = TimeSpan.FromSeconds(2) };
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            if (_process.HasExited)
                throw new InvalidOperationException($"TaiNgheVN.Web exited early with code {_process.ExitCode}.");
            try
            {
                var resp = await probe.GetAsync("/health", _cts.Token);
                if (resp.StatusCode == HttpStatusCode.OK) return;
            }
            catch { }
            await Task.Delay(250, _cts.Token);
        }

        throw new TimeoutException("Timed out waiting for TaiNgheVN.Web /health.");
    }

    public async Task DisposeAsync()
    {
        _cts.Cancel();
        if (_process is { HasExited: false })
        {
            try { _process.Kill(entireProcessTree: true); } catch { }
            try { await _process.WaitForExitAsync(); } catch { }
        }
        _process?.Dispose();
        _cts.Dispose();
        if (_tempDir is not null && Directory.Exists(_tempDir))
        {
            try { Directory.Delete(_tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task ComparePage_RendersBlazorComponentAndScript_WithCsp()
    {
        using var client = CreateClient();
        var resp = await client.GetAsync("/Compare");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        var html = await resp.Content.ReadAsStringAsync();
        Assert.Contains("So sánh sản phẩm", html);
        Assert.Contains("_framework/blazor.server.js", html);
        Assert.True(resp.Headers.TryGetValues("Content-Security-Policy", out var cspValues));
        var csp = string.Join(" ", cspValues);
        Assert.Contains("connect-src 'self' ws: wss:", csp);
    }

    [Fact]
    public async Task NonBlazorPages_DoNotLoadBlazorServerScript()
    {
        using var client = CreateClient();
        var homeResp = await client.GetAsync("/");
        Assert.Equal(HttpStatusCode.OK, homeResp.StatusCode);
        var homeHtml = await homeResp.Content.ReadAsStringAsync();
        Assert.DoesNotContain("_framework/blazor.server.js", homeHtml);

        var productsResp = await client.GetAsync("/Products");
        Assert.Equal(HttpStatusCode.OK, productsResp.StatusCode);
        var productsHtml = await productsResp.Content.ReadAsStringAsync();
        Assert.DoesNotContain("_framework/blazor.server.js", productsHtml);
    }

    [Fact]
    public async Task BlazorNegotiateEndpoint_IsMappedAndReturnsJson()
    {
        using var client = CreateClient();
        var resp = await client.PostAsync("/_blazor/negotiate?negotiateVersion=1", new StringContent(string.Empty));
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var body = await resp.Content.ReadAsStringAsync();
        Assert.Contains("connectionId", body);
    }

    [Fact]
    public async Task AdminBlazorPages_KeepStealth404ForAnonymous_AndRenderForAdmin()
    {
        using var anonClient = CreateClient();
        var anonInv = await anonClient.GetAsync("/Admin/Inventory");
        Assert.Equal(HttpStatusCode.NotFound, anonInv.StatusCode);

        var anonRev = await anonClient.GetAsync("/Admin/Reviews");
        Assert.Equal(HttpStatusCode.NotFound, anonRev.StatusCode);

        using var adminClient = CreateClient();
        await LoginAsAdminAsync(adminClient);

        var invResp = await adminClient.GetAsync("/Admin/Inventory");
        Assert.Equal(HttpStatusCode.OK, invResp.StatusCode);
        var invHtml = await invResp.Content.ReadAsStringAsync();
        Assert.Contains("Kho hàng", invHtml);
        Assert.Contains("Mọi loại biến động", invHtml);
        Assert.Contains("_framework/blazor.server.js", invHtml);

        var revResp = await adminClient.GetAsync("/Admin/Reviews");
        Assert.Equal(HttpStatusCode.OK, revResp.StatusCode);
        var revHtml = await revResp.Content.ReadAsStringAsync();
        Assert.Contains("Tất cả trạng thái", revHtml);
        Assert.Contains("_framework/blazor.server.js", revHtml);
    }

    private HttpClient CreateClient()
        => new(new SocketsHttpHandler
        {
            UseCookies = true,
            CookieContainer = new CookieContainer(),
            AllowAutoRedirect = true
        })
        {
            BaseAddress = _baseUri,
            Timeout = TimeSpan.FromSeconds(15)
        };

    private static async Task LoginAsAdminAsync(HttpClient client)
    {
        var getLogin = await client.GetAsync("/Account/Login");
        getLogin.EnsureSuccessStatusCode();
        var loginHtml = await getLogin.Content.ReadAsStringAsync();
        var match = Regex.Match(loginHtml, @"name=""__RequestVerificationToken""[^>]*value=""([^""]+)""");
        Assert.True(match.Success, "Could not extract antiforgery token from /Account/Login.");

        var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = match.Groups[1].Value,
            ["Email"] = "admin@tainghe.vn",
            ["Password"] = AdminPassword
        });
        var postLogin = await client.PostAsync("/Account/Login", form);
        postLogin.EnsureSuccessStatusCode();
        Assert.DoesNotContain("/Account/Login", postLogin.RequestMessage?.RequestUri?.AbsolutePath ?? string.Empty);
    }

    private static int GetFreeTcpPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "TaiNgheVN.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Could not locate TaiNgheVN.sln.");
    }
}

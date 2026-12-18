using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.ExceptionServices;
using Microsoft.Data.Sqlite;
using TaiNgheVN.Web.Services;

namespace TaiNgheVN.Tests;

/// <summary>
/// Regression tests for ISSUE-DB-010: a relative SQLite connection string must never be
/// resolved against the process working directory (which produced different DB files
/// depending on where the app was launched). Relative paths must resolve to one
/// deterministic absolute path (the TaiNgheVN.Web project root in a source layout,
/// the app base directory in published builds), while absolute paths and :memory:
/// stay untouched and malformed/missing connection strings fail fast.
/// </summary>
public class AuditFix_ISSUE_DB_010_Tests
{
    private const string ResolverTypeName = "TaiNgheVN.Web.Services.DatabaseConnectionResolver";

    private sealed record HostRunResult(bool Healthy, string StdOut, string StdErr, int? ExitCode);

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "TaiNgheVN.sln")))
        {
            dir = dir.Parent;
        }
        return dir?.FullName ?? throw new InvalidOperationException("Could not locate TaiNgheVN.sln from test base directory.");
    }

    private static Type ResolverType()
    {
        var type = typeof(SecurityGuards).Assembly.GetType(ResolverTypeName);
        Assert.NotNull(type);
        return type!;
    }

    private static string? InvokeResolver(string? connectionString, string appBaseDirectory)
    {
        var method = ResolverType().GetMethod(
            "ResolveSqliteConnectionString",
            BindingFlags.Public | BindingFlags.Static);
        Assert.NotNull(method);
        try
        {
            return (string?)method!.Invoke(null, new object?[] { connectionString, appBaseDirectory });
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw;
        }
    }

    private static string NewTempDir(string prefix)
    {
        var dir = Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void DeleteTempDir(string? dir)
    {
        if (string.IsNullOrEmpty(dir)) return;
        try
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
        catch
        {
            // Best-effort test cleanup only.
        }
    }

    private static void DeleteSqliteFiles(params string[] dbPaths)
    {
        SqliteConnection.ClearAllPools();
        foreach (var dbPath in dbPaths)
        {
            foreach (var suffix in new[] { "", "-journal", "-shm", "-wal" })
            {
                var file = dbPath + suffix;
                try
                {
                    if (File.Exists(file)) File.Delete(file);
                }
                catch
                {
                    // Best-effort test cleanup only.
                }
            }
        }
    }

    [Fact]
    public void Resolver_NormalizesRelativeDataSource_ToDeterministicProjectRoot_AndPreservesOptions()
    {
        var tempRoot = NewTempDir("tainghevn-db010-proj-");
        try
        {
            var projectDir = Path.Combine(tempRoot, "TaiNgheVN.Web");
            var binDir = Path.Combine(projectDir, "bin", "Debug", "net8.0");
            Directory.CreateDirectory(binDir);
            File.WriteAllText(
                Path.Combine(projectDir, "TaiNgheVN.Web.csproj"),
                "<Project Sdk=\"Microsoft.NET.Sdk.Web\"></Project>");

            var resolved = InvokeResolver("Data Source=TaiNgheVN.db;Default Timeout=45", binDir);
            Assert.False(string.IsNullOrWhiteSpace(resolved));

            var parsed = new SqliteConnectionStringBuilder(resolved);
            var expected = Path.GetFullPath(Path.Combine(projectDir, "TaiNgheVN.db"));
            Assert.True(Path.IsPathRooted(parsed.DataSource), $"Resolved Data Source must be absolute, got '{parsed.DataSource}'.");
            Assert.Equal(expected, parsed.DataSource);
            Assert.Equal(45, parsed.DefaultTimeout);

            // The resolver must not depend on the current working directory of the process.
            var previousCwd = Directory.GetCurrentDirectory();
            try
            {
                Directory.SetCurrentDirectory(tempRoot);
                var resolvedFromOtherCwd = InvokeResolver("Data Source=TaiNgheVN.db;Default Timeout=45", binDir);
                Assert.Equal(parsed.DataSource, new SqliteConnectionStringBuilder(resolvedFromOtherCwd).DataSource);
            }
            finally
            {
                Directory.SetCurrentDirectory(previousCwd);
            }
        }
        finally
        {
            DeleteTempDir(tempRoot);
        }
    }

    [Fact]
    public void Resolver_KeepsAbsoluteAndMemoryDataSources_AndFallsBackToAppBaseDirectory_AndRejectsMissingConfig()
    {
        var tempRoot = NewTempDir("tainghevn-db010-abs-");
        try
        {
            var projectDir = Path.Combine(tempRoot, "project");
            var binDir = Path.Combine(projectDir, "bin", "Debug", "net8.0");
            Directory.CreateDirectory(binDir);
            File.WriteAllText(
                Path.Combine(projectDir, "TaiNgheVN.Web.csproj"),
                "<Project Sdk=\"Microsoft.NET.Sdk.Web\"></Project>");

            var absoluteDb = Path.Combine(tempRoot, "absolute.db");
            var resolvedAbsolute = InvokeResolver($"Data Source={absoluteDb};Default Timeout=30", binDir);
            var parsedAbsolute = new SqliteConnectionStringBuilder(resolvedAbsolute);
            Assert.True(Path.IsPathRooted(parsedAbsolute.DataSource));
            Assert.Equal(Path.GetFullPath(absoluteDb), parsedAbsolute.DataSource);
            Assert.Equal(30, parsedAbsolute.DefaultTimeout);

            var resolvedMemory = InvokeResolver("Data Source=:memory:", binDir);
            Assert.Equal(":memory:", new SqliteConnectionStringBuilder(resolvedMemory).DataSource);

            // Published layout: no .csproj ancestor -> deterministic app base directory.
            var publishDir = Path.Combine(tempRoot, "publish");
            Directory.CreateDirectory(publishDir);
            var resolvedPublished = InvokeResolver("Data Source=TaiNgheVN.db", publishDir);
            Assert.Equal(
                Path.GetFullPath(Path.Combine(publishDir, "TaiNgheVN.db")),
                new SqliteConnectionStringBuilder(resolvedPublished).DataSource);

            Assert.Throws<InvalidOperationException>(() => InvokeResolver(null, binDir));
            Assert.Throws<InvalidOperationException>(() => InvokeResolver("   ", binDir));
            Assert.Throws<InvalidOperationException>(() => InvokeResolver("Data Source=", binDir));
        }
        finally
        {
            DeleteTempDir(tempRoot);
        }
    }

    [Fact]
    public async Task HostLaunchedFromDifferentWorkingDirectories_UsesSingleCanonicalWebProjectDatabase()
    {
        var repoRoot = FindRepoRoot();
        var webProjectDir = Path.Combine(repoRoot, "TaiNgheVN.Web");
        var relativeDbName = $"audit-db010-{Guid.NewGuid():N}.db";
        var canonicalDbPath = Path.GetFullPath(Path.Combine(webProjectDir, relativeDbName));
        var repoRootCwdDbPath = Path.GetFullPath(Path.Combine(repoRoot, relativeDbName));
        var arbitraryCwd = NewTempDir("tainghevn-db010-cwd-");
        var arbitraryCwdDbPath = Path.Combine(arbitraryCwd, relativeDbName);

        try
        {
            var runFromRepoRoot = await RunHostAsync(repoRoot, relativeDbName);
            Assert.True(
                runFromRepoRoot.Healthy,
                $"TaiNgheVN.Web did not become healthy from repo root CWD (exit={runFromRepoRoot.ExitCode}). " +
                $"stdout={runFromRepoRoot.StdOut} stderr={runFromRepoRoot.StdErr}");

            var runFromArbitraryCwd = await RunHostAsync(arbitraryCwd, relativeDbName);
            Assert.True(
                runFromArbitraryCwd.Healthy,
                $"TaiNgheVN.Web did not become healthy from arbitrary CWD (exit={runFromArbitraryCwd.ExitCode}). " +
                $"stdout={runFromArbitraryCwd.StdOut} stderr={runFromArbitraryCwd.StdErr}");

            Assert.True(
                File.Exists(canonicalDbPath),
                $"Relative connection string must resolve to canonical Web project DB '{canonicalDbPath}'.");
            Assert.False(
                File.Exists(repoRootCwdDbPath),
                $"Working-directory-relative DB must not be created at repo root '{repoRootCwdDbPath}'.");
            Assert.False(
                File.Exists(arbitraryCwdDbPath),
                $"Working-directory-relative DB must not be created in arbitrary CWD '{arbitraryCwdDbPath}'.");
            Assert.Contains(canonicalDbPath, runFromRepoRoot.StdOut);
            Assert.Contains(canonicalDbPath, runFromArbitraryCwd.StdOut);

            await using var conn = new SqliteConnection($"Data Source={canonicalDbPath};Mode=ReadOnly;Default Timeout=30");
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM __EFMigrationsHistory;";
            var applied = Convert.ToInt32(await cmd.ExecuteScalarAsync());
            Assert.True(applied > 0, "Canonical database must be migrated through EF migrations by startup.");
        }
        finally
        {
            DeleteSqliteFiles(canonicalDbPath, repoRootCwdDbPath, arbitraryCwdDbPath);
            DeleteTempDir(arbitraryCwd);
        }
    }

    private static async Task<HostRunResult> RunHostAsync(string workingDirectory, string relativeDbName)
    {
        var repoRoot = FindRepoRoot();
        var config = new DirectoryInfo(AppContext.BaseDirectory).Parent?.Name ?? "Debug";
        var webDll = Path.Combine(repoRoot, "TaiNgheVN.Web", "bin", config, "net8.0", "TaiNgheVN.Web.dll");
        Assert.True(
            File.Exists(webDll),
            $"Built web entry point not found at '{webDll}'. Run dotnet build TaiNgheVN.sln first.");

        var keysDir = NewTempDir("tainghevn-db010-keys-");
        var port = GetFreeTcpPort();
        var psi = new ProcessStartInfo
        {
            FileName = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet",
            WorkingDirectory = workingDirectory,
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
        SetEnv("ConnectionStrings__DefaultConnection", $"Data Source={relativeDbName}");
        SetEnv("DataProtection__KeysPath", keysDir.Replace('\\', '/'));
        SetEnv("Email__Smtp__Username", "audit-test@example.invalid");
        SetEnv("Email__Smtp__Password", "audit-test-password");
        SetEnv("AllowedHosts", "*");
        SetEnv("Seed__EnableCatalogSeed", "false");
        SetEnv("Seed__AdminPassword", "AuditAdmin@123");
        SetEnv("RateLimiting__Enabled", "false");
        SetEnv("Jwt__Key", "DEV-ONLY-TaiNgheVN-local-jwt-key-32chars!!");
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
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        var healthy = false;

        try
        {
            using var client = new HttpClient
            {
                BaseAddress = new Uri($"http://127.0.0.1:{port}"),
                Timeout = TimeSpan.FromSeconds(15)
            };
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(45);
            while (DateTime.UtcNow < deadline && !process.HasExited)
            {
                try
                {
                    using var resp = await client.GetAsync("/health");
                    if (resp.IsSuccessStatusCode)
                    {
                        healthy = true;
                        break;
                    }
                }
                catch (HttpRequestException)
                {
                    // Listener not bound yet.
                }
                catch (TaskCanceledException)
                {
                    // Per-request timeout during cold start; retry until deadline.
                }

                await Task.Delay(100);
            }
        }
        finally
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch { /* Best-effort test cleanup only. */ }
                try { await process.WaitForExitAsync(); }
                catch { /* Best-effort test cleanup only. */ }
            }
        }

        var stdout = await stdoutTask;
        var stderr = await stderrTask;
        var exitCode = process.HasExited ? process.ExitCode : (int?)null;
        process.Dispose();
        DeleteTempDir(keysDir);
        return new HostRunResult(healthy, stdout, stderr, exitCode);
    }

    private static int GetFreeTcpPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}

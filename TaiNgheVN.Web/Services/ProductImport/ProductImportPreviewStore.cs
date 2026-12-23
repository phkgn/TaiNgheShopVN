using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting;

namespace TaiNgheVN.Web.Services.ProductImport;

/// <summary>
/// Server-side one-time preview storage outside wwwroot. Each snapshot is owned by a user,
/// expires after the configured TTL and is deleted after confirm/cancel.
/// </summary>
public sealed class ProductImportPreviewStore
{
    private static readonly Regex TokenPattern = new("^[a-f0-9]{32}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    private readonly string _rootPath;
    private readonly Func<DateTime> _utcNow;

    public ProductImportPreviewStore(IWebHostEnvironment env)
        : this(Path.Combine(env.ContentRootPath, "App_Data", "product-import-previews"))
    {
    }

    public ProductImportPreviewStore(string rootPath, Func<DateTime>? utcNow = null)
    {
        _rootPath = Path.GetFullPath(rootPath);
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
    }

    public string RootPath => _rootPath;

    public async Task<string> CreateAsync(ProductImportSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        await CleanupExpiredAsync();
        Directory.CreateDirectory(_rootPath);

        var token = Guid.NewGuid().ToString("N");
        var dir = ResolveDirectory(token);
        Directory.CreateDirectory(dir);
        Directory.CreateDirectory(Path.Combine(dir, "images"));

        var now = _utcNow();
        snapshot.Token = token;
        snapshot.CreatedAtUtc = now;
        snapshot.ExpiresAtUtc = now.AddMinutes(ProductImportLimits.PreviewTtlMinutes);
        await SaveAsync(snapshot);
        return token;
    }

    public async Task<ProductImportSnapshot?> LoadAsync(string token, string userId)
    {
        if (!IsValidToken(token)) return null;
        var dir = ResolveDirectory(token);
        var file = Path.Combine(dir, "snapshot.json");
        if (!File.Exists(file)) return null;

        ProductImportSnapshot? snapshot;
        try
        {
            var json = await File.ReadAllTextAsync(file);
            snapshot = JsonSerializer.Deserialize<ProductImportSnapshot>(json, JsonOptions);
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return null;
        }

        if (snapshot is null) return null;
        if (!string.Equals(snapshot.UserId, userId, StringComparison.Ordinal))
            return null;
        if (_utcNow() > snapshot.ExpiresAtUtc)
        {
            await DeleteDirectoryQuietlyAsync(dir);
            return null;
        }
        return snapshot;
    }

    public async Task SaveAsync(ProductImportSnapshot snapshot)
    {
        if (!IsValidToken(snapshot.Token)) throw new InvalidOperationException("Preview token không hợp lệ.");
        var dir = ResolveDirectory(snapshot.Token);
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, "snapshot.json");
        var json = JsonSerializer.Serialize(snapshot);
        var temp = file + ".tmp";
        await File.WriteAllTextAsync(temp, json);
        File.Move(temp, file, overwrite: true);
    }

    public Task DeleteAsync(string token)
    {
        if (!IsValidToken(token)) return Task.CompletedTask;
        return DeleteDirectoryQuietlyAsync(ResolveDirectory(token));
    }

    public string GetSnapshotDirectory(string token)
        => ResolveDirectory(token);

    public string GetImagesDirectory(string token)
    {
        if (!IsValidToken(token)) throw new InvalidOperationException("Preview token không hợp lệ.");
        var dir = Path.Combine(ResolveDirectory(token), "images");
        Directory.CreateDirectory(dir);
        return dir;
    }

    public string? ResolveImagePath(string token, string tempFileName)
    {
        if (!IsValidToken(token)) return null;
        if (string.IsNullOrWhiteSpace(tempFileName) ||
            tempFileName.IndexOfAny(['/', '\\']) >= 0 ||
            tempFileName.Contains("..", StringComparison.Ordinal))
            return null;
        var imagesDir = Path.GetFullPath(Path.Combine(ResolveDirectory(token), "images"));
        var full = Path.GetFullPath(Path.Combine(imagesDir, tempFileName));
        if (!full.StartsWith(imagesDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            return null;
        return File.Exists(full) ? full : null;
    }

    public async Task CleanupExpiredAsync()
    {
        if (!Directory.Exists(_rootPath)) return;
        var now = _utcNow();
        foreach (var dir in Directory.EnumerateDirectories(_rootPath))
        {
            var name = Path.GetFileName(dir);
            if (!IsValidToken(name))
            {
                await DeleteDirectoryQuietlyAsync(dir);
                continue;
            }
            var file = Path.Combine(dir, "snapshot.json");
            if (!File.Exists(file))
            {
                await DeleteDirectoryQuietlyAsync(dir);
                continue;
            }
            try
            {
                var snapshot = JsonSerializer.Deserialize<ProductImportSnapshot>(
                    await File.ReadAllTextAsync(file), JsonOptions);
                if (snapshot is null || now > snapshot.ExpiresAtUtc)
                    await DeleteDirectoryQuietlyAsync(dir);
            }
            catch (Exception ex) when (ex is JsonException or IOException)
            {
                await DeleteDirectoryQuietlyAsync(dir);
            }
        }
    }

    private string ResolveDirectory(string token)
    {
        if (!IsValidToken(token)) throw new InvalidOperationException("Preview token không hợp lệ.");
        var full = Path.GetFullPath(Path.Combine(_rootPath, token));
        if (!full.StartsWith(_rootPath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Preview token không hợp lệ.");
        return full;
    }

    private static bool IsValidToken(string? token) => !string.IsNullOrEmpty(token) && TokenPattern.IsMatch(token);

    private static Task DeleteDirectoryQuietlyAsync(string dir)
    {
        try
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
        catch (IOException)
        {
            // Best-effort temp cleanup; expired snapshots are retried on next cleanup pass.
        }
        catch (UnauthorizedAccessException)
        {
            // Same as above.
        }
        return Task.CompletedTask;
    }
}

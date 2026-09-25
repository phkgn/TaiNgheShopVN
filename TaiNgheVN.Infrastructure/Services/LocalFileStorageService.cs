using Microsoft.AspNetCore.Hosting;
using TaiNgheVN.Core.Interfaces;
using TaiNgheVN.Core.Models;

namespace TaiNgheVN.Infrastructure.Services;

/// <summary>
/// Saves files to wwwroot/user-uploads on the local disk.
/// Swap this with CloudinaryStorageService (or any cloud provider) via DI.
/// </summary>
public class LocalFileStorageService : IFileStorageService
{
    private const string UploadRoot = "user-uploads";
    private const long MaxFileSizeBytes = 5 * 1024 * 1024; // 5 MB
    private static readonly HashSet<string> AllowedExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".jpg", ".jpeg", ".png", ".gif", ".webp" };

    private readonly string _webRootPath;

    public LocalFileStorageService(IWebHostEnvironment env)
    {
        _webRootPath = env.WebRootPath;
    }

    public async Task<string> SaveFileAsync(FileUploadData file, string folderName)
    {
        if (file is null || file.Length == 0)
            throw new ArgumentException("File is empty.", nameof(file));

        if (file.Length > MaxFileSizeBytes)
            throw new ArgumentException($"File quá lớn. Tối đa {MaxFileSizeBytes / 1024 / 1024} MB.", nameof(file));

        var extension = Path.GetExtension(file.FileName);
        if (!AllowedExtensions.Contains(extension))
            throw new ArgumentException($"Loại file không được hỗ trợ: {extension}. Chỉ chấp nhận: {string.Join(", ", AllowedExtensions)}", nameof(file));

        // Build: wwwroot/user-uploads/{folderName}
        var folderPath = Path.Combine(_webRootPath, UploadRoot, folderName);
        Directory.CreateDirectory(folderPath);

        // Unique file name to avoid collisions
        var fileName = $"{Guid.NewGuid():N}{extension}";
        var fullPath = Path.Combine(folderPath, fileName);

        await using var outStream = new FileStream(fullPath, FileMode.Create);
        await file.Content.CopyToAsync(outStream);

        // Return relative URL: /user-uploads/products/abc123.jpg
        return $"/{UploadRoot}/{folderName}/{fileName}";
    }

    public Task DeleteFileAsync(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            return Task.CompletedTask;

        // Resolve and validate path stays within the upload root
        var uploadRootFull = Path.GetFullPath(Path.Combine(_webRootPath, UploadRoot));
        var fullPath = Path.GetFullPath(Path.Combine(_webRootPath, filePath.TrimStart('/').Replace('/', Path.DirectorySeparatorChar)));

        // Guard against path traversal — only delete if within user-uploads
        if (!fullPath.StartsWith(uploadRootFull, StringComparison.OrdinalIgnoreCase))
            return Task.CompletedTask;

        if (File.Exists(fullPath))
            File.Delete(fullPath);

        return Task.CompletedTask;
    }
}

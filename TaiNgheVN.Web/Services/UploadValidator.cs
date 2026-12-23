using Microsoft.AspNetCore.Http;

namespace TaiNgheVN.Web.Services;

/// <summary>
/// Shared validation for image uploads before they reach local storage.
/// Storage still validates as a second line of defence; this keeps bad
/// requests as form validation errors instead of unhandled 500s.
/// </summary>
public static class UploadValidator
{
    public const long MaxBytes = 5 * 1024 * 1024;

    private static readonly string[] AllowedExtensions =
        [".jpg", ".jpeg", ".png", ".gif", ".webp"];

    public static string? Validate(IFormFile? file)
    {
        if (file is null || file.Length == 0) return null;

        if (file.Length > MaxBytes)
            return "File tải lên quá lớn. Tối đa 5 MB.";

        var extension = Path.GetExtension(file.FileName ?? string.Empty).ToLowerInvariant();
        if (!AllowedExtensions.Contains(extension))
            return "Định dạng file không được hỗ trợ. Chỉ chấp nhận JPG, PNG, GIF, WebP.";

        if (!HasValidImageSignature(file, extension))
            return "Nội dung file không khớp định dạng ảnh hợp lệ (JPG, PNG, GIF, WebP).";

        return null;
    }

    private static bool HasValidImageSignature(IFormFile file, string extension)
    {
        using var stream = file.OpenReadStream();
        return HasValidImageSignature(stream, extension);
    }

    /// <summary>
    /// Shared magic-byte check for both IFormFile uploads and ZIP entry streams.
    /// Restores stream position when seekable.
    /// </summary>
    public static bool HasValidImageSignature(Stream stream, string extension)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var originalPosition = stream.CanSeek ? stream.Position : 0;
        try
        {
            Span<byte> header = stackalloc byte[12];
            var totalRead = 0;
            while (totalRead < header.Length)
            {
                var read = stream.Read(header[totalRead..]);
                if (read == 0) break;
                totalRead += read;
            }

            return extension.ToLowerInvariant() switch
            {
                ".jpg" or ".jpeg" => totalRead >= 3
                    && header[0] == 0xFF && header[1] == 0xD8 && header[2] == 0xFF,
                ".png" => totalRead >= 4
                    && header[0] == 0x89 && header[1] == 0x50 && header[2] == 0x4E && header[3] == 0x47,
                ".gif" => totalRead >= 4
                    && header[0] == 0x47 && header[1] == 0x49 && header[2] == 0x46 && header[3] == 0x38,
                ".webp" => totalRead >= 12
                    && header[0] == 0x52 && header[1] == 0x49 && header[2] == 0x46 && header[3] == 0x46
                    && header[8] == 0x57 && header[9] == 0x45 && header[10] == 0x42 && header[11] == 0x50,
                _ => false
            };
        }
        finally
        {
            if (stream.CanSeek)
                stream.Position = originalPosition;
        }
    }

    public static string? ValidateMany(IFormFile? primary, IEnumerable<IFormFile>? gallery)
    {
        var error = Validate(primary);
        if (error is not null) return error;

        if (gallery is null) return null;
        foreach (var file in gallery)
        {
            error = Validate(file);
            if (error is not null) return error;
        }

        return null;
    }
}

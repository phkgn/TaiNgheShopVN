namespace TaiNgheVN.Core.Models;

/// <summary>
/// Framework-agnostic file upload data — keeps IFormFile out of the Core layer.
/// Controllers convert IFormFile → FileUploadData before passing to services.
/// </summary>
public class FileUploadData
{
    public required Stream Content { get; init; }
    public required string FileName { get; init; }
    public long Length { get; init; }
}

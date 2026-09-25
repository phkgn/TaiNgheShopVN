using TaiNgheVN.Core.Models;

namespace TaiNgheVN.Core.Interfaces;

/// <summary>
/// Abstraction for file storage — swap between local disk, Azure Blob, Cloudinary, etc.
/// Uses <see cref="FileUploadData"/> instead of IFormFile to keep Core free of ASP.NET Core dependencies.
/// </summary>
public interface IFileStorageService
{
    /// <summary>
    /// Save an uploaded file and return its relative URL path.
    /// </summary>
    /// <param name="file">Framework-agnostic upload data (stream + metadata).</param>
    /// <param name="folderName">Sub-folder under the upload root (e.g. "products").</param>
    /// <returns>Relative URL such as "/user-uploads/products/abc123.jpg".</returns>
    Task<string> SaveFileAsync(FileUploadData file, string folderName);

    /// <summary>
    /// Delete a previously saved file by its relative URL path.
    /// </summary>
    Task DeleteFileAsync(string filePath);
}

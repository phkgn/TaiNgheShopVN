using System.IO.Compression;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using TaiNgheVN.Web.Services.ProductImport;

namespace TaiNgheVN.Web.Services.ProductImport;

public sealed class ProductImportImageException : Exception
{
    public ProductImportImageException(string message) : base(message) { }
}

public sealed class ProductImportImagePlan
{
    public Dictionary<string, ImageImportEntry> MainByGroupKey { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, List<ImageImportEntry>> GalleryByGroupKey { get; } = new(StringComparer.Ordinal);
    public List<string> Warnings { get; } = new();

    public static string NewProductGroupKey(string productKey) => "new:" + productKey;
    public static string ExistingProductGroupKey(int productId) => "id:" + productId;
}

public static partial class ProductImportImageService
{
    private static readonly HashSet<string> AllowedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".gif", ".webp"
    };

    [GeneratedRegex(@"^(?<sku>.+)_gallery_(?<n>\d+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex GalleryNameRegex();

    public static async Task<List<ImageImportEntry>> ReadAndStageAsync(
        string snapshotDirectory,
        IFormFile? zipFile,
        IEnumerable<IFormFile>? directFiles,
        CancellationToken cancellationToken = default)
    {
        var imagesDir = Path.Combine(snapshotDirectory, "images");
        Directory.CreateDirectory(imagesDir);
        var entries = new List<ImageImportEntry>();
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var mainCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var galleryCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        long totalBytes = 0;
        var entryCount = 0;

        async Task AddImageAsync(string rawName, byte[] bytes)
        {
            var name = Path.GetFileName(rawName ?? string.Empty);
            if (string.IsNullOrWhiteSpace(name))
                throw new ProductImportImageException("Tên file ảnh không hợp lệ.");

            if (++entryCount > ProductImportLimits.MaxZipEntries)
                throw new ProductImportImageException($"Số lượng file ảnh vượt quá {ProductImportLimits.MaxZipEntries}.");

            var normalizedName = name.ToLowerInvariant();
            if (!seenNames.Add(normalizedName))
                throw new ProductImportImageException($"Tên file ảnh bị trùng trong lô upload: \"{name}\".");

            var extension = Path.GetExtension(name).ToLowerInvariant();
            if (!AllowedExtensions.Contains(extension))
                throw new ProductImportImageException($"Định dạng file ảnh không được hỗ trợ: \"{name}\". Chỉ nhận JPG, PNG, GIF, WebP.");

            if (bytes.Length == 0)
                throw new ProductImportImageException($"Ảnh \"{name}\" rỗng.");
            if (bytes.Length > ProductImportLimits.MaxImageBytes)
                throw new ProductImportImageException($"Ảnh \"{name}\" vượt quá 5MB.");

            using (var signatureStream = new MemoryStream(bytes, writable: false))
            {
                if (!UploadValidator.HasValidImageSignature(signatureStream, extension))
                    throw new ProductImportImageException($"Nội dung file ảnh \"{name}\" không khớp định dạng ảnh hợp lệ (JPG, PNG, GIF, WebP).");
            }

            var baseName = Path.GetFileNameWithoutExtension(name);
            string sku;
            bool isMain;
            var galleryOrder = 0;
            var match = GalleryNameRegex().Match(baseName);
            if (match.Success)
            {
                sku = match.Groups["sku"].Value.Trim();
                if (!int.TryParse(match.Groups["n"].Value, out galleryOrder) || galleryOrder < 1)
                    throw new ProductImportImageException($"Số thứ tự ảnh thư viện không hợp lệ trong tên file \"{name}\".");
                isMain = false;
            }
            else
            {
                sku = baseName.Trim();
                isMain = true;
            }

            if (sku.Length == 0)
                throw new ProductImportImageException($"Không xác định được SKU từ tên file ảnh \"{name}\".");

            var skuKey = ProductImportCatalog.NormalizeKey(sku);
            if (isMain)
            {
                var count = mainCounts.GetValueOrDefault(skuKey);
                if (count >= 1)
                    throw new ProductImportImageException($"SKU \"{sku}\" có nhiều hơn 1 ảnh chính. Chỉ nhận một file {{\"SKU\"}}.jpg/png/webp/gif.");
                mainCounts[skuKey] = count + 1;
            }
            else
            {
                var count = galleryCounts.GetValueOrDefault(skuKey);
                if (count >= ProductImportLimits.MaxGalleryImagesPerSku)
                    throw new ProductImportImageException($"SKU \"{sku}\" vượt quá tối đa {ProductImportLimits.MaxGalleryImagesPerSku} ảnh thư viện.");
                galleryCounts[skuKey] = count + 1;
            }

            totalBytes += bytes.Length;
            if (totalBytes > ProductImportLimits.MaxUncompressedBytes)
                throw new ProductImportImageException("Tổng dung lượng ảnh vượt quá giới hạn 200MB.");

            var id = Guid.NewGuid().ToString("N");
            var tempFileName = id + extension;
            await File.WriteAllBytesAsync(Path.Combine(imagesDir, tempFileName), bytes, cancellationToken);
            entries.Add(new ImageImportEntry
            {
                Id = id,
                OriginalName = name,
                TempFileName = tempFileName,
                Extension = extension,
                Sku = sku,
                IsMain = isMain,
                GalleryOrder = galleryOrder,
                Length = bytes.Length
            });
        }

        if (zipFile is not null && zipFile.Length > 0)
        {
            var zipTempPath = Path.Combine(snapshotDirectory, "_images.zip");
            try
            {
                await using (var output = new FileStream(zipTempPath, FileMode.Create, FileAccess.Write, FileShare.None))
                await using (var input = zipFile.OpenReadStream())
                {
                    var buffer = new byte[81920];
                    long zipBytes = 0;
                    while (true)
                    {
                        var read = await input.ReadAsync(buffer, cancellationToken);
                        if (read == 0) break;
                        zipBytes += read;
                        if (zipBytes > ProductImportLimits.MaxZipBytes)
                            throw new ProductImportImageException("File ZIP ảnh vượt quá giới hạn 100MB.");
                        await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                    }
                }

                try
                {
                    await using var zipStream = new FileStream(zipTempPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                    using var archive = new ZipArchive(zipStream, ZipArchiveMode.Read);
                    if (archive.Entries.Count > ProductImportLimits.MaxZipEntries)
                        throw new ProductImportImageException($"File ZIP có quá nhiều mục (tối đa {ProductImportLimits.MaxZipEntries}).");

                    foreach (var entry in archive.Entries)
                    {
                        var fullName = entry.FullName;
                        if (string.IsNullOrWhiteSpace(fullName)) continue;
                        if (fullName.Contains('/') || fullName.Contains('\\'))
                            throw new ProductImportImageException($"File ZIP không được chứa thư mục con: \"{fullName}\".");

                        using var entryStream = entry.Open();
                        using var ms = new MemoryStream();
                        var buffer = new byte[81920];
                        while (true)
                        {
                            var read = await entryStream.ReadAsync(buffer, cancellationToken);
                            if (read == 0) break;
                            if (ms.Length + read > ProductImportLimits.MaxImageBytes)
                                throw new ProductImportImageException($"Ảnh \"{fullName}\" vượt quá 5MB.");
                            ms.Write(buffer, 0, read);
                            if (ms.Length + totalBytes > ProductImportLimits.MaxUncompressedBytes)
                                throw new ProductImportImageException("Tổng dung lượng ảnh giải nén vượt quá giới hạn 200MB.");
                        }
                        await AddImageAsync(fullName, ms.ToArray());
                    }
                }
                catch (InvalidDataException)
                {
                    throw new ProductImportImageException("File ZIP ảnh không hợp lệ hoặc bị hỏng.");
                }
            }
            finally
            {
                try
                {
                    if (File.Exists(zipTempPath)) File.Delete(zipTempPath);
                }
                catch (IOException)
                {
                    // Temp cleanup is best effort; snapshot directory is deleted when preview ends.
                }
            }
        }

        if (directFiles is not null)
        {
            foreach (var file in directFiles)
            {
                if (file is null || file.Length == 0) continue;
                await using var stream = file.OpenReadStream();
                using var ms = new MemoryStream();
                var buffer = new byte[81920];
                while (true)
                {
                    var read = await stream.ReadAsync(buffer, cancellationToken);
                    if (read == 0) break;
                    if (ms.Length + read > ProductImportLimits.MaxImageBytes)
                        throw new ProductImportImageException($"Ảnh \"{file.FileName}\" vượt quá 5MB.");
                    ms.Write(buffer, 0, read);
                    if (ms.Length + totalBytes > ProductImportLimits.MaxUncompressedBytes)
                        throw new ProductImportImageException("Tổng dung lượng ảnh vượt quá giới hạn 200MB.");
                }
                await AddImageAsync(file.FileName, ms.ToArray());
            }
        }

        return entries;
    }

    public static ProductImportImagePlan MatchImages(
        IReadOnlyList<ImageImportEntry> entries,
        ProductImportValidationResult validation,
        ProductImportCatalog catalog)
    {
        var plan = new ProductImportImagePlan();
        var entriesBySku = entries
            .GroupBy(e => ProductImportCatalog.NormalizeKey(e.Sku), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
        var rowsBySku = validation.Rows
            .GroupBy(r => ProductImportCatalog.NormalizeKey(r.Sku), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

        // 1. New product must have at least one main image among its valid new SKUs.
        var newProductRowGroups = validation.Rows
            .Where(r => r.IsValid && r.Action == ImportRowAction.CreateProduct && r.NewProductKey is not null)
            .GroupBy(r => r.NewProductKey!, StringComparer.OrdinalIgnoreCase)
            .ToList();
        foreach (var group in newProductRowGroups)
        {
            var hasMain = group.Any(r =>
                entriesBySku.TryGetValue(ProductImportCatalog.NormalizeKey(r.Sku), out var skuEntries) &&
                skuEntries.Any(e => e.IsMain));
            if (hasMain) continue;

            var productName = group.First().TargetProductName ?? group.First().ProductName;
            foreach (var row in group)
            {
                row.Action = ImportRowAction.Error;
                row.Errors.Add($"Sản phẩm mới \"{productName}\" thiếu ảnh chính (đặt tên file theo dạng {{SKU}}.jpg/png/webp/gif).");
            }
            validation.NewProducts.Remove(group.Key);
        }

        // 2. Warn for images that do not match any valid newly-created SKU.
        var validNewRowsBySku = validation.Rows
            .Where(r => r.IsValid && r.Action is ImportRowAction.CreateProduct or ImportRowAction.CreateVariant)
            .GroupBy(r => ProductImportCatalog.NormalizeKey(r.Sku), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        foreach (var entry in entries)
        {
            var skuKey = ProductImportCatalog.NormalizeKey(entry.Sku);
            if (validNewRowsBySku.ContainsKey(skuKey)) continue;

            if (rowsBySku.TryGetValue(skuKey, out var skuRows) &&
                skuRows.Any(r => r.IsValid && r.Action == ImportRowAction.UpdateVariant))
            {
                plan.Warnings.Add($"Ảnh \"{entry.OriginalName}\" bị bỏ qua: chỉ áp dụng ảnh cho SKU tạo mới.");
            }
            else
            {
                plan.Warnings.Add($"Ảnh \"{entry.OriginalName}\" bị bỏ qua vì không khớp SKU hợp lệ nào trong file.");
            }
        }

        // 3. Assign images for newly created products.
        foreach (var group in newProductRowGroups.Where(g => validation.NewProducts.ContainsKey(g.Key)))
        {
            var rows = group.OrderBy(r => r.RowNumber).ToList();
            var groupKey = ProductImportImagePlan.NewProductGroupKey(group.Key);
            ImageImportEntry? main = null;
            var gallery = new List<ImageImportEntry>();

            foreach (var row in rows)
            {
                if (!entriesBySku.TryGetValue(ProductImportCatalog.NormalizeKey(row.Sku), out var skuEntries)) continue;
                foreach (var entry in skuEntries.Where(e => e.IsMain))
                {
                    if (main is null)
                    {
                        main = entry;
                        row.MainImageName = entry.OriginalName;
                    }
                    else
                    {
                        gallery.Add(entry);
                    }
                }
                gallery.AddRange(skuEntries.Where(e => !e.IsMain).OrderBy(e => e.GalleryOrder));
            }

            if (main is not null) plan.MainByGroupKey[groupKey] = main;
            if (gallery.Count > 0) plan.GalleryByGroupKey[groupKey] = gallery;
        }

        // 4. Assign images for new SKUs attached to existing products.
        var existingGroups = validation.Rows
            .Where(r => r.IsValid && r.Action == ImportRowAction.CreateVariant && r.ExistingProductId.HasValue)
            .GroupBy(r => r.ExistingProductId!.Value)
            .ToList();
        foreach (var group in existingGroups)
        {
            var product = catalog.ProductById.GetValueOrDefault(group.Key);
            if (product is null) continue;
            var groupKey = ProductImportImagePlan.ExistingProductGroupKey(group.Key);
            var hasProductMain = !string.IsNullOrWhiteSpace(product.ImageUrl);
            ImageImportEntry? main = null;
            var gallery = new List<ImageImportEntry>();

            foreach (var row in group.OrderBy(r => r.RowNumber))
            {
                if (!entriesBySku.TryGetValue(ProductImportCatalog.NormalizeKey(row.Sku), out var skuEntries)) continue;
                foreach (var entry in skuEntries.Where(e => e.IsMain))
                {
                    if (main is null && !hasProductMain)
                    {
                        main = entry;
                        row.MainImageName = entry.OriginalName;
                    }
                    else
                    {
                        gallery.Add(entry);
                    }
                }
                gallery.AddRange(skuEntries.Where(e => !e.IsMain).OrderBy(e => e.GalleryOrder));
            }

            if (main is not null) plan.MainByGroupKey[groupKey] = main;
            if (gallery.Count > 0) plan.GalleryByGroupKey[groupKey] = gallery;
        }

        return plan;
    }
}

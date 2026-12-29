using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Core.Interfaces;
using TaiNgheVN.Core.Models;
using TaiNgheVN.Infrastructure.Data;

namespace TaiNgheVN.Web.Services.ProductImport;

public sealed class ProductImportService
{
    private const string StalePreviewMessage =
        "Dữ liệu sản phẩm, danh mục hoặc tồn kho đã thay đổi sau khi xem trước. Vui lòng upload lại file để xem trước lần nữa.";

    private readonly AppDbContext _db;
    private readonly IFileStorageService _fileStorage;
    private readonly StockService _stock;
    private readonly AuditLogger _audit;
    private readonly ProductImportPreviewStore _previewStore;
    private readonly IHttpContextAccessor? _httpContextAccessor;
    private readonly ILogger<ProductImportService>? _logger;

    public ProductImportService(
        AppDbContext db,
        IFileStorageService fileStorage,
        StockService stock,
        AuditLogger audit,
        ProductImportPreviewStore previewStore,
        IHttpContextAccessor? httpContextAccessor = null,
        ILogger<ProductImportService>? logger = null)
    {
        _db = db;
        _fileStorage = fileStorage;
        _stock = stock;
        _audit = audit;
        _previewStore = previewStore;
        _httpContextAccessor = httpContextAccessor;
        _logger = logger;
    }

    public async Task<ProductImportPreviewCreateResult> CreatePreviewAsync(
        IFormFile? dataFile,
        IFormFile? imagesZip,
        IEnumerable<IFormFile>? imageFiles,
        string userId,
        bool isAdmin,
        CancellationToken cancellationToken = default)
    {
        if (dataFile is null || dataFile.Length == 0)
            return new ProductImportPreviewCreateResult { Ok = false, Error = "Vui lòng chọn file dữ liệu CSV hoặc XLSX." };
        if (dataFile.Length > ProductImportLimits.MaxDataFileBytes)
            return new ProductImportPreviewCreateResult { Ok = false, Error = "File dữ liệu vượt quá 2MB." };

        ParsedImportFile parsed;
        try
        {
            await using var dataStream = dataFile.OpenReadStream();
            parsed = ProductImportFileCodec.ParseDataFile(dataStream, dataFile.FileName);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Không đọc được file import sản phẩm.");
            return new ProductImportPreviewCreateResult { Ok = false, Error = "Không đọc được file dữ liệu. Vui lòng kiểm tra định dạng CSV/XLSX." };
        }

        if (parsed.FileError is not null)
            return new ProductImportPreviewCreateResult { Ok = false, Error = parsed.FileError };
        if (parsed.Rows.Count == 0)
            return new ProductImportPreviewCreateResult { Ok = false, Error = "File dữ liệu không có dòng nào." };

        var snapshot = new ProductImportSnapshot
        {
            UserId = userId,
            DataFileName = Path.GetFileName(dataFile.FileName ?? "data.csv"),
            Rows = parsed.Rows.ToList()
        };
        var token = await _previewStore.CreateAsync(snapshot);
        try
        {
            var images = await ProductImportImageService.ReadAndStageAsync(
                _previewStore.GetSnapshotDirectory(token), imagesZip, imageFiles, cancellationToken);
            snapshot.Images = images;

            var catalog = await ProductImportCatalog.LoadAsync(_db);
            var validation = ProductImportValidator.Validate(snapshot.Rows, catalog, isAdmin);
            ProductImportImageService.MatchImages(snapshot.Images, validation, catalog);
            snapshot.Fingerprint = catalog.Fingerprint;
            snapshot.PlanSignature = ComputePlanSignature(validation);
            await _previewStore.SaveAsync(snapshot);
            return new ProductImportPreviewCreateResult { Ok = true, Token = token };
        }
        catch (ProductImportImageException ex)
        {
            await _previewStore.DeleteAsync(token);
            return new ProductImportPreviewCreateResult { Ok = false, Error = ex.Message };
        }
        catch (Exception ex)
        {
            await _previewStore.DeleteAsync(token);
            _logger?.LogWarning(ex, "Không thể tạo preview import sản phẩm.");
            return new ProductImportPreviewCreateResult { Ok = false, Error = "Không thể xử lý file upload. Vui lòng thử lại." };
        }
    }

    public async Task<ProductImportPreviewInfo?> GetPreviewAsync(string token, string userId, bool isAdmin)
    {
        var snapshot = await _previewStore.LoadAsync(token, userId);
        if (snapshot is null) return null;

        var catalog = await ProductImportCatalog.LoadAsync(_db);
        var validation = ProductImportValidator.Validate(snapshot.Rows, catalog, isAdmin);
        var imagePlan = ProductImportImageService.MatchImages(snapshot.Images, validation, catalog);
        snapshot.Fingerprint = catalog.Fingerprint;
        snapshot.PlanSignature = ComputePlanSignature(validation);
        await _previewStore.SaveAsync(snapshot);

        return new ProductImportPreviewInfo
        {
            Token = token,
            DataFileName = snapshot.DataFileName,
            ExpiresAtUtc = snapshot.ExpiresAtUtc,
            Rows = validation.Rows,
            NewProducts = validation.NewProducts,
            Warnings = imagePlan.Warnings,
            Images = snapshot.Images
        };
    }

    public async Task<string?> GetPreviewImagePathAsync(string token, string userId, string entryId)
    {
        var snapshot = await _previewStore.LoadAsync(token, userId);
        if (snapshot is null) return null;
        var entry = snapshot.Images.FirstOrDefault(i => string.Equals(i.Id, entryId, StringComparison.Ordinal));
        if (entry is null) return null;
        return _previewStore.ResolveImagePath(token, entry.TempFileName);
    }

    public async Task CancelAsync(string token, string userId)
    {
        var snapshot = await _previewStore.LoadAsync(token, userId);
        if (snapshot is not null)
            await _previewStore.DeleteAsync(token);
    }

    public async Task<ProductImportConfirmResult> ConfirmAsync(string token, string userId, bool isAdmin, string performedBy)
    {
        var snapshot = await _previewStore.LoadAsync(token, userId);
        if (snapshot is null)
            return Fail("Phiên xem trước không tồn tại, đã hết hạn hoặc không thuộc tài khoản của bạn.");

        var newlySavedFiles = new List<string>();
        try
        {
            var preCatalog = await ProductImportCatalog.LoadAsync(_db);
            var preValidation = ProductImportValidator.Validate(snapshot.Rows, preCatalog, isAdmin);
            var preImagePlan = ProductImportImageService.MatchImages(snapshot.Images, preValidation, preCatalog);
            if (!string.Equals(preCatalog.Fingerprint, snapshot.Fingerprint, StringComparison.Ordinal) ||
                !string.Equals(ComputePlanSignature(preValidation), snapshot.PlanSignature, StringComparison.Ordinal))
            {
                await _previewStore.DeleteAsync(token);
                return Fail(StalePreviewMessage);
            }

            var preValidRows = preValidation.Rows.Where(r => r.IsValid).ToList();
            if (preValidRows.Count == 0)
            {
                await _previewStore.DeleteAsync(token);
                return Fail("Không có dòng hợp lệ nào để ghi. Vui lòng sửa các dòng lỗi và upload lại.");
            }

            var savedUrls = new Dictionary<string, string>(StringComparer.Ordinal);
            try
            {
                foreach (var entry in CollectAssignedEntries(preImagePlan, preValidRows))
                {
                    var path = _previewStore.ResolveImagePath(token, entry.TempFileName);
                    if (path is null)
                        throw new ProductImportImageException("File ảnh tạm không còn trong phiên xem trước. Vui lòng upload lại.");
                    await using var stream = File.OpenRead(path);
                    var url = await _fileStorage.SaveFileAsync(
                        new FileUploadData { Content = stream, FileName = entry.OriginalName, Length = entry.Length },
                        "products");
                    savedUrls[entry.Id] = url;
                    newlySavedFiles.Add(url);
                }
            }
            catch (Exception ex) when (ex is ProductImportImageException or ArgumentException or IOException)
            {
                await DeleteFilesBestEffortAsync(newlySavedFiles);
                await _previewStore.DeleteAsync(token);
                _logger?.LogWarning(ex, "Không thể lưu ảnh import sản phẩm.");
                return Fail(ex is ProductImportImageException
                    ? ex.Message
                    : "Không thể lưu ảnh sản phẩm. Vui lòng kiểm tra dung lượng/định dạng ảnh và thử lại.");
            }

            await using var transaction = _db.Database.IsRelational()
                ? await _db.Database.BeginTransactionAsync(IsolationLevel.Serializable)
                : null;
            try
            {
                var catalog = await ProductImportCatalog.LoadAsync(_db);
                var validation = ProductImportValidator.Validate(snapshot.Rows, catalog, isAdmin);
                var imagePlan = ProductImportImageService.MatchImages(snapshot.Images, validation, catalog);
                if (!string.Equals(catalog.Fingerprint, snapshot.Fingerprint, StringComparison.Ordinal) ||
                    !string.Equals(ComputePlanSignature(validation), snapshot.PlanSignature, StringComparison.Ordinal))
                {
                    await RollbackQuietlyAsync(transaction);
                    await DeleteFilesBestEffortAsync(newlySavedFiles);
                    await _previewStore.DeleteAsync(token);
                    return Fail(StalePreviewMessage);
                }

                var validRows = validation.Rows.Where(r => r.IsValid).ToList();
                if (validRows.Count == 0)
                {
                    await RollbackQuietlyAsync(transaction);
                    await DeleteFilesBestEffortAsync(newlySavedFiles);
                    await _previewStore.DeleteAsync(token);
                    return Fail("Không có dòng hợp lệ nào để ghi. Vui lòng sửa các dòng lỗi và upload lại.");
                }

                var affectedProductIds = await ApplyAsync(validation, imagePlan, savedUrls, snapshot.DataFileName, userId, performedBy);
                foreach (var productId in affectedProductIds)
                    _db.EnqueueProductSync(productId, VectorSyncAction.Upsert);
                await _db.SaveChangesAsync();
                if (transaction is not null) await transaction.CommitAsync();

                CatalogSuggestCache.Invalidate(_httpContextAccessor?.HttpContext);
                await _previewStore.DeleteAsync(token);

                var errorMap = validation.Rows
                    .Where(r => !r.IsValid)
                    .ToDictionary(r => r.RowNumber, r => string.Join(" ", r.Errors));
                var resultCsv = ProductImportFileCodec.BuildResultCsv(snapshot.Rows, errorMap);
                return new ProductImportConfirmResult
                {
                    Ok = true,
                    ResultCsv = resultCsv,
                    ResultFileName = $"product-import-result-{DateTime.Now:yyyyMMdd-HHmmss}.csv",
                    CreatedRows = validation.Rows.Count(r => r.IsValid && r.Action is ImportRowAction.CreateProduct or ImportRowAction.CreateVariant),
                    UpdatedRows = validation.Rows.Count(r => r.IsValid && r.Action == ImportRowAction.UpdateVariant),
                    SkippedRows = validation.Rows.Count(r => !r.IsValid),
                    AffectedProductIds = affectedProductIds
                };
            }
            catch (Exception ex)
            {
                await RollbackQuietlyAsync(transaction);
                _db.ChangeTracker.Clear();
                await DeleteFilesBestEffortAsync(newlySavedFiles);
                await _previewStore.DeleteAsync(token);
                _logger?.LogWarning(ex, "Không thể áp dụng import sản phẩm.");
                return Fail("Không thể lưu dữ liệu import. Vui lòng thử lại.");
            }
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Lỗi xác nhận import sản phẩm.");
            await DeleteFilesBestEffortAsync(newlySavedFiles);
            await _previewStore.DeleteAsync(token);
            return Fail("Không thể xác nhận import. Vui lòng thử lại.");
        }
    }

    private async Task<IReadOnlyList<int>> ApplyAsync(
        ProductImportValidationResult validation,
        ProductImportImagePlan imagePlan,
        IReadOnlyDictionary<string, string> savedUrls,
        string dataFileName,
        string userId,
        string performedBy)
    {
        var validRows = validation.Rows.Where(r => r.IsValid).ToList();
        var note = $"Nhập từ file {dataFileName}";

        var existingProductIds = validRows
            .Where(r => r.ExistingProductId.HasValue && r.Action is ImportRowAction.CreateVariant or ImportRowAction.UpdateVariant)
            .Select(r => r.ExistingProductId!.Value)
            .Distinct()
            .ToList();
        var trackedProducts = await _db.Products
            .Include(p => p.Variants)
            .Where(p => existingProductIds.Contains(p.Id))
            .ToDictionaryAsync(p => p.Id);

        var newProductMap = new Dictionary<string, Product>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in validRows
                     .Where(r => r.Action == ImportRowAction.CreateProduct && r.NewProductKey is not null)
                     .GroupBy(r => r.NewProductKey!, StringComparer.OrdinalIgnoreCase))
        {
            if (!validation.NewProducts.TryGetValue(group.Key, out var planned)) continue;
            var product = new Product
            {
                Name = planned.Name,
                Brand = planned.Brand,
                CategoryId = planned.CategoryId,
                Description = planned.Description,
                TechSpecsJson = planned.TechSpecsJson,
                Price = planned.Price,
                Stock = 0,
                SalePrice = null,
                SaleEndDate = null,
                ConcurrencyStamp = Guid.NewGuid().ToString()
            };
            _db.Products.Add(product);
            newProductMap[group.Key] = product;

            var groupKey = ProductImportImagePlan.NewProductGroupKey(group.Key);
            if (imagePlan.MainByGroupKey.TryGetValue(groupKey, out var main) &&
                savedUrls.TryGetValue(main.Id, out var mainUrl))
            {
                product.ImageUrl = mainUrl;
            }
        }

        var pendingStock = new List<(Product Product, ProductVariant Variant, int TargetStock)>();
        var createdVariants = new List<ProductVariant>();

        foreach (var row in validRows)
        {
            switch (row.Action)
            {
                case ImportRowAction.CreateProduct:
                {
                    if (row.NewProductKey is null || !newProductMap.TryGetValue(row.NewProductKey, out var product)) break;
                    var variant = BuildNewVariant(row, product);
                    product.Variants.Add(variant);
                    _db.ProductVariants.Add(variant);
                    createdVariants.Add(variant);
                    if (row.Stock > 0) pendingStock.Add((product, variant, row.Stock));
                    break;
                }
                case ImportRowAction.CreateVariant:
                {
                    if (!row.ExistingProductId.HasValue || !trackedProducts.TryGetValue(row.ExistingProductId.Value, out var product)) break;
                    if (!product.HasVariants && product.Stock > 0)
                    {
                        if (row.Stock <= 0)
                            throw new InvalidOperationException(
                                $"Sản phẩm \"{product.Name}\" đang có tồn kho {product.Stock} nhưng chưa có biến thể; cần phân bổ tồn kho cho biến thể mới trước khi import.");
                        // Chuyển tồn product-level sang variant-level qua StockService để StockLog ghi
                        // nhận -product.Stock ở VariantId = null (sau đó +row.Stock cho variant mới).
                        await _stock.AdjustAsync(product.Id, 0, 0, performedBy, userId,
                            $"{note} (chuyển tồn sản phẩm sang biến thể)");
                    }
                    var variant = BuildNewVariant(row, product);
                    product.Variants.Add(variant);
                    _db.ProductVariants.Add(variant);
                    createdVariants.Add(variant);
                    product.ConcurrencyStamp = Guid.NewGuid().ToString();
                    if (row.Stock > 0) pendingStock.Add((product, variant, row.Stock));
                    break;
                }
                case ImportRowAction.UpdateVariant:
                {
                    if (!row.ExistingProductId.HasValue || !trackedProducts.TryGetValue(row.ExistingProductId.Value, out var product)) break;
                    var variant = product.Variants.FirstOrDefault(v => v.Id == row.ExistingVariantId);
                    if (variant is null) throw new InvalidOperationException($"Không tìm thấy biến thể #{row.ExistingVariantId}.");
                    var changed = false;
                    if (!string.Equals(variant.Color, row.Color, StringComparison.Ordinal)) { variant.Color = row.Color; changed = true; }
                    if (!string.Equals(variant.OptionName, row.OptionName, StringComparison.Ordinal)) { variant.OptionName = row.OptionName; changed = true; }
                    if (!string.Equals(variant.PriceType, row.PriceType, StringComparison.OrdinalIgnoreCase)) { variant.PriceType = row.PriceType; changed = true; }
                    if (variant.Price != row.Price) { variant.Price = row.Price; changed = true; }
                    if (variant.ExtraPrice != row.ExtraPrice) { variant.ExtraPrice = row.ExtraPrice; changed = true; }
                    if (changed) product.ConcurrencyStamp = Guid.NewGuid().ToString();
                    if (row.StockChanged) pendingStock.Add((product, variant, row.Stock));
                    break;
                }
            }
        }

        // Add main-image fallback for existing products that have no main image yet.
        foreach (var group in validRows
                     .Where(r => r.Action == ImportRowAction.CreateVariant && r.ExistingProductId.HasValue)
                     .GroupBy(r => r.ExistingProductId!.Value))
        {
            if (!trackedProducts.TryGetValue(group.Key, out var product)) continue;
            var groupKey = ProductImportImagePlan.ExistingProductGroupKey(group.Key);
            if (string.IsNullOrWhiteSpace(product.ImageUrl) &&
                imagePlan.MainByGroupKey.TryGetValue(groupKey, out var main) &&
                savedUrls.TryGetValue(main.Id, out var mainUrl))
            {
                product.ImageUrl = mainUrl;
                product.ConcurrencyStamp = Guid.NewGuid().ToString();
            }
        }

        await _db.SaveChangesAsync();

        // New product gallery images need the generated product ids.
        var nextSortCache = new Dictionary<int, int>();
        async Task<int> NextSortOrderAsync(int productId)
        {
            if (!nextSortCache.TryGetValue(productId, out var next))
            {
                var max = await _db.ProductImages.Where(i => i.ProductId == productId).MaxAsync(i => (int?)i.SortOrder) ?? -1;
                next = max + 1;
            }
            nextSortCache[productId] = next + 1;
            return next;
        }

        foreach (var (key, product) in newProductMap)
        {
            var groupKey = ProductImportImagePlan.NewProductGroupKey(key);
            if (!imagePlan.GalleryByGroupKey.TryGetValue(groupKey, out var gallery)) continue;
            foreach (var entry in gallery)
            {
                if (!savedUrls.TryGetValue(entry.Id, out var url)) continue;
                _db.ProductImages.Add(new ProductImage
                {
                    ProductId = product.Id,
                    ImageUrl = url,
                    SortOrder = await NextSortOrderAsync(product.Id)
                });
            }
        }

        foreach (var group in validRows
                     .Where(r => r.Action == ImportRowAction.CreateVariant && r.ExistingProductId.HasValue)
                     .GroupBy(r => r.ExistingProductId!.Value))
        {
            var groupKey = ProductImportImagePlan.ExistingProductGroupKey(group.Key);
            if (!imagePlan.GalleryByGroupKey.TryGetValue(groupKey, out var gallery)) continue;
            foreach (var entry in gallery)
            {
                if (!savedUrls.TryGetValue(entry.Id, out var url)) continue;
                _db.ProductImages.Add(new ProductImage
                {
                    ProductId = group.Key,
                    ImageUrl = url,
                    SortOrder = await NextSortOrderAsync(group.Key)
                });
            }
        }

        if (newProductMap.Count > 0 || validRows.Any(r => r.Action == ImportRowAction.CreateVariant))
            await _db.SaveChangesAsync();

        foreach (var (product, variant, targetStock) in pendingStock)
            await _stock.AdjustAsync(product.Id, variant.Id, targetStock, performedBy, userId, note);

        var createdRows = validation.Rows.Count(r => r.IsValid && r.Action is ImportRowAction.CreateProduct or ImportRowAction.CreateVariant);
        var updatedCount = validation.Rows.Count(r => r.IsValid && r.Action == ImportRowAction.UpdateVariant);
        _audit.AddLog(
            "Import",
            "Product",
            "bulk",
            null,
            new
            {
                FileName = dataFileName,
                CreatedRows = createdRows,
                UpdatedRows = updatedCount,
                SkippedRows = validation.Rows.Count(r => !r.IsValid),
                CreatedProductIds = newProductMap.Values.Where(p => p.Id > 0).Select(p => p.Id).ToArray(),
                CreatedVariantIds = createdVariants.Where(v => v.Id > 0).Select(v => v.Id).ToArray()
            },
            userId,
            performedBy);
        await _db.SaveChangesAsync();

        return existingProductIds
            .Concat(newProductMap.Values.Where(p => p.Id > 0).Select(p => p.Id))
            .Distinct()
            .OrderBy(id => id)
            .ToList();
    }

    private static ProductVariant BuildNewVariant(ImportRowPlan row, Product product) => new()
    {
        Product = product,
        ProductId = product.Id,
        SKU = row.Sku,
        Color = row.Color,
        OptionName = row.OptionName,
        PriceType = row.PriceType,
        Price = row.Price,
        ExtraPrice = row.ExtraPrice,
        Stock = 0
    };

    private static IEnumerable<ImageImportEntry> CollectAssignedEntries(
        ProductImportImagePlan imagePlan,
        IReadOnlyList<ImportRowPlan> validRows)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in validRows)
        {
            if (row.Action == ImportRowAction.CreateProduct && row.NewProductKey is not null)
                keys.Add(ProductImportImagePlan.NewProductGroupKey(row.NewProductKey));
            else if (row.Action == ImportRowAction.CreateVariant && row.ExistingProductId.HasValue)
                keys.Add(ProductImportImagePlan.ExistingProductGroupKey(row.ExistingProductId.Value));
        }

        foreach (var key in keys)
        {
            if (imagePlan.MainByGroupKey.TryGetValue(key, out var main) && seen.Add(main.Id))
                yield return main;
            if (imagePlan.GalleryByGroupKey.TryGetValue(key, out var gallery))
            {
                foreach (var entry in gallery)
                {
                    if (seen.Add(entry.Id))
                        yield return entry;
                }
            }
        }
    }

    private static string ComputePlanSignature(ProductImportValidationResult validation)
    {
        var payload = new
        {
            Rows = validation.Rows.OrderBy(r => r.RowNumber).Select(r => new
            {
                r.RowNumber, r.Sku, r.Action, r.Errors, r.Warnings, r.ExistingProductId, r.ExistingVariantId,
                r.NewProductKey, r.TargetProductName, r.Color, r.OptionName, r.PriceType, r.Price, r.ExtraPrice,
                r.Stock, r.StockChanged, r.EffectivePrice, r.MainImageName
            }),
            NewProducts = validation.NewProducts
                .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                .Select(kv => new
                {
                    kv.Key, kv.Value.Name, kv.Value.Brand, kv.Value.CategoryId, kv.Value.Description,
                    kv.Value.TechSpecsJson, kv.Value.Price
                })
        };
        var json = JsonSerializer.Serialize(payload);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json)));
    }

    private async Task DeleteFilesBestEffortAsync(IEnumerable<string> urls)
    {
        foreach (var url in urls.Where(u => !string.IsNullOrWhiteSpace(u)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                await _fileStorage.DeleteFileAsync(url);
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Không thể xóa file import {FileUrl}.", url);
            }
        }
    }

    private static async Task RollbackQuietlyAsync(Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction? transaction)
    {
        if (transaction is null) return;
        try
        {
            await transaction.RollbackAsync();
        }
        catch
        {
            // Transaction may already be rolled back/disposed.
        }
    }

    private static ProductImportConfirmResult Fail(string error) => new() { Ok = false, Error = error };
}

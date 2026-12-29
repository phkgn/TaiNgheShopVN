using System.Text.Json.Serialization;

namespace TaiNgheVN.Web.Services.ProductImport;

public static class ProductImportLimits
{
    public const long MaxDataFileBytes = 2 * 1024 * 1024;
    public const int MaxDataRows = 1000;
    public const int MaxUsedRowsIncludingHeader = MaxDataRows + 1;
    public const int MaxUsedColumns = 30;

    public const long MaxZipBytes = 100L * 1024 * 1024;
    public const long MaxUncompressedBytes = 200L * 1024 * 1024;
    public const int MaxZipEntries = 1500;
    public const long MaxImageBytes = 5L * 1024 * 1024;
    public const int MaxGalleryImagesPerSku = 20;
    public const long MaxRequestBytes = 105L * 1024 * 1024;

    public const int PreviewTtlMinutes = 30;
}

public static class ProductImportColumns
{
    public const string Sku = "sku";
    public const string ProductName = "product_name";
    public const string Brand = "brand";
    public const string CategoryName = "category_name";
    public const string Description = "description";
    public const string TechSpecs = "tech_specs";
    public const string ProductPrice = "product_price";
    public const string Color = "color";
    public const string OptionName = "option_name";
    public const string PriceType = "price_type";
    public const string Price = "price";
    public const string ExtraPrice = "extra_price";
    public const string Stock = "stock";
    public const string Error = "error";

    public static readonly string[] Ordered =
    [
        Sku, ProductName, Brand, CategoryName, Description, TechSpecs, ProductPrice,
        Color, OptionName, PriceType, Price, ExtraPrice, Stock
    ];

    public static readonly HashSet<string> Known = new(Ordered, StringComparer.OrdinalIgnoreCase);

    public static string NormalizeHeader(string value) => (value ?? string.Empty).Trim().ToLowerInvariant();
}

public sealed class ParsedImportRow
{
    public int RowNumber { get; set; }

    /// <summary>Cell values keyed by normalized lowercase column name.</summary>
    public Dictionary<string, string> Cells { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public string? ParseError { get; set; }

    [JsonIgnore]
    public bool HasParseError => !string.IsNullOrWhiteSpace(ParseError);

    public string Get(string column)
        => Cells.TryGetValue(column, out var value) ? value ?? string.Empty : string.Empty;
}

public sealed record ParsedImportFile(IReadOnlyList<ParsedImportRow> Rows, string? FileError);

public sealed class ImageImportEntry
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string OriginalName { get; set; } = string.Empty;
    public string TempFileName { get; set; } = string.Empty;
    public string Extension { get; set; } = string.Empty;
    public string Sku { get; set; } = string.Empty;
    public bool IsMain { get; set; }
    public int GalleryOrder { get; set; }
    public long Length { get; set; }
}

public sealed class ProductImportSnapshot
{
    public string Token { get; set; } = string.Empty;
    public string UserId { get; set; } = string.Empty;
    public string DataFileName { get; set; } = string.Empty;
    public DateTime CreatedAtUtc { get; set; }
    public DateTime ExpiresAtUtc { get; set; }
    public string Fingerprint { get; set; } = string.Empty;
    public string PlanSignature { get; set; } = string.Empty;
    public List<ParsedImportRow> Rows { get; set; } = new();
    public List<ImageImportEntry> Images { get; set; } = new();
}

public sealed class ProductImportPreviewCreateResult
{
    public bool Ok { get; init; }
    public string? Token { get; init; }
    public string? Error { get; init; }
}

public sealed class ProductImportPreviewInfo
{
    public string Token { get; init; } = string.Empty;
    public string DataFileName { get; init; } = string.Empty;
    public DateTime ExpiresAtUtc { get; init; }
    public List<ImportRowPlan> Rows { get; init; } = new();
    public Dictionary<string, PlannedNewProduct> NewProducts { get; init; } = new();
    public List<string> Warnings { get; init; } = new();
    public List<ImageImportEntry> Images { get; init; } = new();
    public int CreateCount => Rows.Count(r => r.IsValid && r.Action is ImportRowAction.CreateProduct or ImportRowAction.CreateVariant);
    public int UpdateCount => Rows.Count(r => r.IsValid && r.Action == ImportRowAction.UpdateVariant);
    public int ErrorCount => Rows.Count(r => !r.IsValid);
}

public sealed class ProductImportConfirmResult
{
    public bool Ok { get; init; }
    public string? Error { get; init; }
    public byte[]? ResultCsv { get; init; }
    public string ResultFileName { get; init; } = "product-import-result.csv";
    public int CreatedRows { get; init; }
    public int UpdatedRows { get; init; }
    public int SkippedRows { get; init; }
    public IReadOnlyList<int> AffectedProductIds { get; init; } = Array.Empty<int>();
}

public enum ImportRowAction
{
    Error = 0,
    CreateProduct = 1,
    CreateVariant = 2,
    UpdateVariant = 3
}

public sealed class PlannedNewProduct
{
    public string Key { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Brand { get; set; }
    public int? CategoryId { get; set; }
    public string? Description { get; set; }
    public string? TechSpecsJson { get; set; }
    public long Price { get; set; }
}

public sealed class ImportRowPlan
{
    public int RowNumber { get; set; }
    public string Sku { get; set; } = string.Empty;
    public string ProductName { get; set; } = string.Empty;

    public ImportRowAction Action { get; set; } = ImportRowAction.Error;
    public List<string> Errors { get; set; } = new();
    public List<string> Warnings { get; set; } = new();

    public int? ExistingProductId { get; set; }
    public int? ExistingVariantId { get; set; }
    public string? NewProductKey { get; set; }
    public string? TargetProductName { get; set; }

    public string Color { get; set; } = string.Empty;
    public string OptionName { get; set; } = string.Empty;
    public string PriceType { get; set; } = "fixed";
    public long Price { get; set; }
    public long ExtraPrice { get; set; }
    public int Stock { get; set; }
    public bool StockChanged { get; set; }
    public long? EffectivePrice { get; set; }

    public string? MainImageName { get; set; }

    [JsonIgnore]
    public bool IsValid => Errors.Count == 0 && Action != ImportRowAction.Error;
}

public sealed class ProductImportValidationResult
{
    public string Fingerprint { get; set; } = string.Empty;
    public List<ImportRowPlan> Rows { get; set; } = new();
    public Dictionary<string, PlannedNewProduct> NewProducts { get; set; } = new();
}

using System.Text.Json;
using TaiNgheVN.Core.Entities;

namespace TaiNgheVN.Web.Services.ProductImport;

public static class ProductImportValidator
{
    private enum RowKind
    {
        None = 0,
        NewProductCandidate,
        ExistingProductNewVariant,
        ExistingVariant
    }

    private sealed class RowWork
    {
        public required ParsedImportRow Source { get; init; }
        public required ImportRowPlan Plan { get; init; }
        public RowKind Kind { get; set; }
        public Product? ExistingProduct { get; set; }
        public ProductVariant? ExistingVariant { get; set; }
        public string? NewProductKey { get; set; }
    }

    public static ProductImportValidationResult Validate(
        IReadOnlyList<ParsedImportRow> rows,
        ProductImportCatalog catalog,
        bool isAdmin)
    {
        var plans = new List<ImportRowPlan>();
        var works = new List<RowWork>();
        var seenSkus = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var row in rows)
        {
            var plan = new ImportRowPlan
            {
                RowNumber = row.RowNumber,
                Sku = row.Get(ProductImportColumns.Sku).Trim(),
                ProductName = row.Get(ProductImportColumns.ProductName).Trim()
            };
            var work = new RowWork { Source = row, Plan = plan };
            plans.Add(plan);
            works.Add(work);

            if (row.HasParseError)
            {
                AddError(plan, row.ParseError!);
                continue;
            }

            var skuKey = ProductImportCatalog.NormalizeKey(plan.Sku);
            if (skuKey.Length == 0)
            {
                AddError(plan, "SKU là bắt buộc.");
                continue;
            }
            if (plan.Sku.Length > 50)
            {
                AddError(plan, "SKU tối đa 50 ký tự.");
                continue;
            }
            if (!seenSkus.Add(skuKey))
            {
                AddError(plan, $"SKU \"{plan.Sku}\" bị trùng trong file.");
                continue;
            }

            if (catalog.VariantsBySku.TryGetValue(skuKey, out var matches))
            {
                if (matches.Count > 1)
                {
                    AddError(plan, $"SKU \"{plan.Sku}\" khớp nhiều biến thể trong hệ thống, cần xử lý tay.");
                    continue;
                }
                var (product, variant) = matches[0];
                work.Kind = RowKind.ExistingVariant;
                work.ExistingProduct = product;
                work.ExistingVariant = variant;
                plan.ProductName = string.IsNullOrWhiteSpace(plan.ProductName) ? product.Name : plan.ProductName;
                plan.TargetProductName = product.Name;
                continue;
            }

            if (string.IsNullOrWhiteSpace(plan.ProductName))
            {
                AddError(plan, "Tên sản phẩm là bắt buộc khi tạo SKU mới.");
                // Still run variant/product-price validation so the user sees every missing field at once.
                work.Kind = RowKind.NewProductCandidate;
                work.NewProductKey = $"__missing_name__{plan.RowNumber}";
                plan.NewProductKey = work.NewProductKey;
                continue;
            }
            if (plan.ProductName.Length > Product.NameMaxLength)
            {
                AddError(plan, $"Tên sản phẩm tối đa {Product.NameMaxLength} ký tự.");
            }

            var nameKey = ProductImportCatalog.NormalizeKey(plan.ProductName);
            if (catalog.ProductsByName.TryGetValue(nameKey, out var sameName))
            {
                if (sameName.Count > 1)
                {
                    AddError(plan, $"Có nhiều sản phẩm cùng tên \"{plan.ProductName}\" trong hệ thống, cần xử lý tay.");
                    continue;
                }
                var product = sameName[0];
                work.Kind = RowKind.ExistingProductNewVariant;
                work.ExistingProduct = product;
                plan.ProductName = product.Name;
                plan.TargetProductName = product.Name;
            }
            else
            {
                work.Kind = RowKind.NewProductCandidate;
                work.NewProductKey = nameKey;
                plan.NewProductKey = nameKey;
            }
        }

        var newProducts = new Dictionary<string, PlannedNewProduct>(StringComparer.OrdinalIgnoreCase);
        var newGroups = works
            .Where(w => w.Kind == RowKind.NewProductCandidate && !string.IsNullOrWhiteSpace(w.NewProductKey))
            .GroupBy(w => w.NewProductKey!, StringComparer.OrdinalIgnoreCase);
        foreach (var group in newGroups)
        {
            var planned = ResolveNewProductGroup(group.Key, group.ToList(), catalog);
            if (planned is not null)
            {
                newProducts[group.Key] = planned;
                foreach (var w in group)
                {
                    w.Plan.ProductName = planned.Name;
                    w.Plan.TargetProductName = planned.Name;
                }
            }
        }

        foreach (var work in works)
        {
            if (work.Kind == RowKind.None) continue;
            var plan = work.Plan;

            if (work.Kind is RowKind.ExistingVariant or RowKind.ExistingProductNewVariant && work.ExistingProduct is not null)
            {
                ValidateExistingProductFields(work, work.ExistingProduct, catalog);
            }

            ValidateVariantFields(work, newProducts, isAdmin);

            if (plan.Errors.Count > 0)
            {
                plan.Action = ImportRowAction.Error;
                continue;
            }

            plan.Action = work.Kind switch
            {
                RowKind.ExistingVariant => ImportRowAction.UpdateVariant,
                RowKind.ExistingProductNewVariant => ImportRowAction.CreateVariant,
                RowKind.NewProductCandidate => ImportRowAction.CreateProduct,
                _ => ImportRowAction.Error
            };
            if (work.ExistingVariant is not null)
            {
                plan.ExistingProductId = work.ExistingProduct?.Id;
                plan.ExistingVariantId = work.ExistingVariant.Id;
            }
            else if (work.ExistingProduct is not null)
            {
                plan.ExistingProductId = work.ExistingProduct.Id;
            }
        }

        return new ProductImportValidationResult
        {
            Fingerprint = catalog.Fingerprint,
            Rows = plans,
            NewProducts = newProducts
        };
    }

    private static PlannedNewProduct? ResolveNewProductGroup(
        string key,
        List<RowWork> group,
        ProductImportCatalog catalog)
    {
        var canonicalName = group.Select(w => w.Plan.ProductName)
            .FirstOrDefault(n => !string.IsNullOrWhiteSpace(n))?.Trim();
        if (string.IsNullOrWhiteSpace(canonicalName))
            canonicalName = key;

        string? brand = null;
        foreach (var work in group)
        {
            var raw = work.Source.Get(ProductImportColumns.Brand).Trim();
            if (raw.Length == 0) continue;
            if (raw.Length > Product.BrandMaxLength)
            {
                AddError(work.Plan, $"Thương hiệu tối đa {Product.BrandMaxLength} ký tự.");
                continue;
            }
            if (brand is null) brand = raw;
            else if (!ProductImportCatalog.NormalizeKey(raw)
                         .Equals(ProductImportCatalog.NormalizeKey(brand), StringComparison.OrdinalIgnoreCase))
                AddError(work.Plan, $"Thương hiệu \"{raw}\" khác với dòng đầu của sản phẩm \"{canonicalName}\".");
        }

        int? categoryId = null;
        foreach (var work in group)
        {
            var raw = work.Source.Get(ProductImportColumns.CategoryName).Trim();
            if (raw.Length == 0) continue;
            if (!catalog.CategoryIdByName.TryGetValue(ProductImportCatalog.NormalizeKey(raw), out var id))
            {
                AddError(work.Plan, $"Danh mục \"{raw}\" không tồn tại. Vui lòng dùng đúng tên trong sheet DanhMuc.");
                continue;
            }
            if (categoryId is null) categoryId = id;
            else if (categoryId != id)
                AddError(work.Plan, $"Danh mục \"{raw}\" khác với dòng đầu của sản phẩm \"{canonicalName}\".");
        }

        string? description = null;
        foreach (var work in group)
        {
            var raw = work.Source.Get(ProductImportColumns.Description);
            if (string.IsNullOrWhiteSpace(raw)) continue;
            if (raw.Length > Product.DescriptionMaxLength)
            {
                AddError(work.Plan, $"Mô tả sản phẩm tối đa {Product.DescriptionMaxLength} ký tự.");
                continue;
            }
            if (description is null) description = raw;
            else if (!string.Equals(raw, description, StringComparison.Ordinal))
                AddError(work.Plan, $"Mô tả sản phẩm khác với dòng đầu của sản phẩm \"{canonicalName}\".");
        }

        Dictionary<string, string>? canonicalSpecs = null;
        string? techSpecsJson = null;
        foreach (var work in group)
        {
            var raw = work.Source.Get(ProductImportColumns.TechSpecs).Trim();
            if (raw.Length == 0) continue;
            if (!ProductImportValueParser.TryParseTechSpecs(raw, out var specs, out var error))
            {
                AddError(work.Plan, error!);
                continue;
            }
            var json = ProductImportValueParser.SerializeTechSpecs(specs);
            if (json.Length > Product.TechSpecsJsonMaxLength)
            {
                AddError(work.Plan, $"Thông số kỹ thuật tối đa {Product.TechSpecsJsonMaxLength} ký tự sau khi chuyển JSON.");
                continue;
            }
            if (canonicalSpecs is null)
            {
                canonicalSpecs = specs;
                techSpecsJson = json;
            }
            else if (!ProductImportValueParser.TechSpecsEqual(canonicalSpecs, specs))
            {
                AddError(work.Plan, $"Thông số kỹ thuật khác với dòng đầu của sản phẩm \"{canonicalName}\".");
            }
        }

        long? productPrice = null;
        foreach (var work in group)
        {
            var raw = work.Source.Get(ProductImportColumns.ProductPrice).Trim();
            if (raw.Length == 0) continue;
            if (!ProductImportValueParser.TryParseAmount(raw, out var price) || price <= 0)
            {
                AddError(work.Plan, "Giá sản phẩm (product_price) phải là số lớn hơn 0.");
                continue;
            }
            if (productPrice is null) productPrice = price;
            else if (productPrice != price)
                AddError(work.Plan, $"Giá sản phẩm ({price}) khác với dòng đầu của sản phẩm \"{canonicalName}\".");
        }

        if (productPrice is null)
        {
            foreach (var work in group)
                AddError(work.Plan, "Giá sản phẩm (product_price) là bắt buộc khi tạo sản phẩm mới.");
            return null;
        }

        return new PlannedNewProduct
        {
            Key = key,
            Name = canonicalName,
            Brand = brand,
            CategoryId = categoryId,
            Description = description,
            TechSpecsJson = techSpecsJson,
            Price = productPrice.Value
        };
    }

    private static void ValidateExistingProductFields(RowWork work, Product existing, ProductImportCatalog catalog)
    {
        var plan = work.Plan;
        var source = work.Source;

        var rawName = source.Get(ProductImportColumns.ProductName).Trim();
        if (rawName.Length > 0 &&
            !ProductImportCatalog.NormalizeKey(rawName)
                .Equals(ProductImportCatalog.NormalizeKey(existing.Name), StringComparison.OrdinalIgnoreCase))
        {
            AddError(plan, $"Tên sản phẩm \"{rawName}\" không khớp sản phẩm hiện có \"{existing.Name}\".");
        }

        var rawBrand = source.Get(ProductImportColumns.Brand).Trim();
        if (rawBrand.Length > 0)
        {
            if (rawBrand.Length > Product.BrandMaxLength)
                AddError(plan, $"Thương hiệu tối đa {Product.BrandMaxLength} ký tự.");
            else if (string.IsNullOrWhiteSpace(existing.Brand) ||
                     !ProductImportCatalog.NormalizeKey(rawBrand)
                         .Equals(ProductImportCatalog.NormalizeKey(existing.Brand), StringComparison.OrdinalIgnoreCase))
                AddError(plan, $"Thương hiệu \"{rawBrand}\" khác thương hiệu hiện có của sản phẩm; vui lòng sửa qua form Sửa sản phẩm.");
        }

        var rawCategory = source.Get(ProductImportColumns.CategoryName).Trim();
        if (rawCategory.Length > 0)
        {
            if (!catalog.CategoryIdByName.TryGetValue(ProductImportCatalog.NormalizeKey(rawCategory), out var categoryId))
                AddError(plan, $"Danh mục \"{rawCategory}\" không tồn tại. Vui lòng dùng đúng tên trong sheet DanhMuc.");
            else if (existing.CategoryId != categoryId)
                AddError(plan, $"Danh mục \"{rawCategory}\" khác danh mục hiện có của sản phẩm; vui lòng sửa qua form Sửa sản phẩm.");
        }

        var rawDescription = source.Get(ProductImportColumns.Description);
        if (!string.IsNullOrWhiteSpace(rawDescription))
        {
            if (rawDescription.Length > Product.DescriptionMaxLength)
                AddError(plan, $"Mô tả sản phẩm tối đa {Product.DescriptionMaxLength} ký tự.");
            else if (!string.Equals(rawDescription, existing.Description ?? string.Empty, StringComparison.Ordinal))
                AddError(plan, "Mô tả sản phẩm khác mô tả hiện có; vui lòng sửa qua form Sửa sản phẩm.");
        }

        var rawSpecs = source.Get(ProductImportColumns.TechSpecs).Trim();
        if (rawSpecs.Length > 0)
        {
            if (!ProductImportValueParser.TryParseTechSpecs(rawSpecs, out var specs, out var error))
            {
                AddError(plan, error!);
            }
            else if (!ProductImportValueParser.TryParseTechSpecsJson(existing.TechSpecsJson, out var existingSpecs) ||
                     !ProductImportValueParser.TechSpecsEqual(specs, existingSpecs))
            {
                AddError(plan, "Thông số kỹ thuật khác thông số hiện có; vui lòng sửa qua form Sửa sản phẩm.");
            }
        }

        var rawProductPrice = source.Get(ProductImportColumns.ProductPrice).Trim();
        if (rawProductPrice.Length > 0)
        {
            if (!ProductImportValueParser.TryParseAmount(rawProductPrice, out var price) || price <= 0)
                AddError(plan, "Giá sản phẩm (product_price) phải là số lớn hơn 0.");
            else if (price != existing.Price)
                AddError(plan, $"Giá sản phẩm (product_price) khác giá hiện có ({existing.Price}); vui lòng sửa qua form Sửa sản phẩm.");
        }
    }

    private static void ValidateVariantFields(
        RowWork work,
        Dictionary<string, PlannedNewProduct> newProducts,
        bool isAdmin)
    {
        var plan = work.Plan;
        var source = work.Source;
        var existingVariant = work.ExistingVariant;
        var existingProduct = work.ExistingProduct;

        var rawColor = source.Get(ProductImportColumns.Color).Trim();
        if (rawColor.Length == 0 && existingVariant is not null)
        {
            plan.Color = existingVariant.Color;
        }
        else
        {
            plan.Color = rawColor;
            if (rawColor.Length == 0) AddError(plan, "Màu sắc là bắt buộc.");
            else if (rawColor.Length > 50) AddError(plan, "Màu sắc tối đa 50 ký tự.");
        }

        var rawOption = source.Get(ProductImportColumns.OptionName).Trim();
        if (rawOption.Length == 0 && existingVariant is not null)
        {
            plan.OptionName = existingVariant.OptionName;
        }
        else
        {
            plan.OptionName = rawOption;
            if (rawOption.Length == 0) AddError(plan, "Tên tùy chọn là bắt buộc.");
            else if (rawOption.Length > 100) AddError(plan, "Tên tùy chọn tối đa 100 ký tự.");
        }

        var rawPriceType = source.Get(ProductImportColumns.PriceType).Trim().ToLowerInvariant();
        string resolvedPriceType;
        if (rawPriceType.Length == 0)
        {
            resolvedPriceType = existingVariant is not null
                ? (existingVariant.PriceType ?? "fixed").Trim().ToLowerInvariant()
                : "fixed";
        }
        else if (rawPriceType is "fixed" or "base" or "extra")
        {
            resolvedPriceType = rawPriceType;
        }
        else
        {
            AddError(plan, "Kiểu giá không hợp lệ; chỉ nhận fixed, base hoặc extra.");
            resolvedPriceType = existingVariant is not null
                ? (existingVariant.PriceType ?? "fixed").Trim().ToLowerInvariant()
                : "fixed";
        }
        if (resolvedPriceType is not ("fixed" or "base" or "extra")) resolvedPriceType = "fixed";
        plan.PriceType = resolvedPriceType;

        var rawPrice = source.Get(ProductImportColumns.Price).Trim();
        long price = existingVariant?.Price ?? 0;
        if (rawPrice.Length > 0)
        {
            if (!ProductImportValueParser.TryParseAmount(rawPrice, out var parsedPrice) || parsedPrice < 0)
            {
                AddError(plan, "Giá bán không hợp lệ.");
            }
            else if (resolvedPriceType != "fixed")
            {
                AddError(plan, "Chỉ nhập price khi price_type=fixed.");
            }
            else if (parsedPrice <= 0)
            {
                AddError(plan, "Giá riêng phải lớn hơn 0.");
            }
            else
            {
                price = parsedPrice;
            }
        }
        else if (resolvedPriceType == "fixed")
        {
            if (existingVariant is null)
            {
                AddError(plan, "Giá bán (price) là bắt buộc khi price_type=fixed.");
                price = 0;
            }
            else if (existingVariant.Price <= 0)
            {
                AddError(plan, "Giá riêng phải lớn hơn 0.");
            }
            else
            {
                price = existingVariant.Price;
            }
        }
        else
        {
            price = existingVariant?.Price ?? 0;
        }
        plan.Price = price;

        var rawExtra = source.Get(ProductImportColumns.ExtraPrice).Trim();
        long extraPrice = existingVariant?.ExtraPrice ?? 0;
        if (rawExtra.Length > 0)
        {
            if (!ProductImportValueParser.TryParseAmount(rawExtra, out var parsedExtra))
            {
                AddError(plan, "Phụ thu (extra_price) không hợp lệ.");
            }
            else if (resolvedPriceType != "extra")
            {
                AddError(plan, "Chỉ nhập extra_price khi price_type=extra.");
            }
            else
            {
                extraPrice = parsedExtra;
            }
        }
        else if (resolvedPriceType == "extra")
        {
            if (existingVariant is null)
            {
                AddError(plan, "Phụ thu (extra_price) là bắt buộc khi price_type=extra.");
                extraPrice = 0;
            }
            else if (existingVariant.ExtraPrice < 0)
            {
                AddError(plan, "Phụ thu (extra_price) không hợp lệ.");
            }
            else
            {
                extraPrice = existingVariant.ExtraPrice;
            }
        }
        plan.ExtraPrice = extraPrice;

        var rawStock = source.Get(ProductImportColumns.Stock).Trim();
        var currentStock = existingVariant?.Stock ?? 0;
        var targetStock = currentStock;
        var stockParseFailed = false;
        if (rawStock.Length > 0)
        {
            if (!ProductImportValueParser.TryParseStock(rawStock, out var parsedStock))
            {
                stockParseFailed = true;
                AddError(plan, "Tồn kho phải là số nguyên không âm.");
            }
            else
            {
                targetStock = parsedStock;
            }
        }
        plan.Stock = targetStock;
        if (targetStock != currentStock)
        {
            if (!isAdmin)
                AddError(plan, "Chỉ Admin được điều chỉnh tồn kho. Vui lòng dùng màn hình Kho → Điều chỉnh tồn kho.");
            else
                plan.StockChanged = true;
        }
        // Plain product còn tồn product-level: tạo biến thể đầu tiên với stock 0 sẽ âm thầm xóa tồn
        // (Product còn variants thì EffectiveStock = SUM(variants)). Yêu cầu phân bổ tồn hoặc điều chỉnh về 0 trước.
        if (!stockParseFailed && existingProduct is not null && existingVariant is null
            && !existingProduct.HasVariants && existingProduct.Stock > 0 && targetStock == 0)
        {
            AddError(plan, $"Sản phẩm \"{existingProduct.Name}\" đang có tồn kho {existingProduct.Stock} nhưng chưa có biến thể. " +
                "Vui lòng phân bổ tồn kho cho biến thể mới (stock > 0) hoặc điều chỉnh tồn kho sản phẩm về 0 trước khi import.");
        }

        long productPrice = existingProduct?.Price
            ?? (plan.NewProductKey is not null && newProducts.TryGetValue(plan.NewProductKey, out var planned)
                ? planned.Price
                : 0);
        plan.EffectivePrice = resolvedPriceType switch
        {
            "base" => productPrice,
            "extra" => productPrice + extraPrice,
            _ => price
        };
    }

    private static void AddError(ImportRowPlan plan, string message)
    {
        if (!plan.Errors.Contains(message, StringComparer.Ordinal))
            plan.Errors.Add(message);
    }
}

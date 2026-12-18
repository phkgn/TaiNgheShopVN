using TaiNgheVN.Core.Entities;

namespace TaiNgheVN.Core.Pricing;

/// <summary>
/// Resolved view of one cart line against the current database product/variant state.
/// Used by session cart, DB cart, checkout and reorder so all paths share one price/stock source.
/// </summary>
public sealed record ResolvedCartLine(
    bool IsValid,
    string? Error,
    string ProductName,
    string? VariantInfo,
    long UnitPrice,
    string? ImageUrl,
    int AvailableStock);

/// <summary>
/// Single source of truth for cart line pricing and validation.
/// Prices always come from the current Product (sale window via CurrentPrice) and
/// ProductVariant.PriceType via <see cref="Product.GetVariantEffectivePrice"/>.
/// </summary>
public static class CartPricing
{
    public const string MissingProductName = "Sản phẩm không tồn tại";
    public const string MissingVariantInfo = "Biến thể không tồn tại";

    public static long ResolveUnitPrice(Product product, ProductVariant? variant)
        => variant is null ? product.CurrentPrice : product.GetVariantEffectivePrice(variant);

    public static ResolvedCartLine Resolve(Product? product, int variantId)
    {
        if (product is null)
            return new ResolvedCartLine(false, "Sản phẩm không tồn tại.", MissingProductName, null, 0, null, 0);

        if (variantId > 0)
        {
            var variant = product.Variants?.FirstOrDefault(v => v.Id == variantId);
            if (variant is null)
            {
                return new ResolvedCartLine(
                    false, "Biến thể không tồn tại.", product.Name, MissingVariantInfo, 0, product.ImageUrl, 0);
            }

            var price = ResolveUnitPrice(product, variant);
            var variantInfo = $"{variant.Color} - {variant.OptionName}";
            if (price <= 0)
            {
                return new ResolvedCartLine(
                    false, $"Giá sản phẩm \"{product.Name}\" không hợp lệ.", product.Name, variantInfo, 0, product.ImageUrl, variant.Stock);
            }

            return new ResolvedCartLine(
                true, null, product.Name, variantInfo, price, product.ImageUrl, variant.Stock);
        }

        // Sản phẩm có biến thể bắt buộc chọn biến thể; dòng VariantId=0 không hợp lệ.
        if (product.HasVariants)
        {
            return new ResolvedCartLine(
                false, "Vui lòng chọn biến thể sản phẩm.", product.Name, null, 0, product.ImageUrl, 0);
        }

        var basePrice = ResolveUnitPrice(product, null);
        if (basePrice <= 0)
        {
            return new ResolvedCartLine(
                false, $"Giá sản phẩm \"{product.Name}\" không hợp lệ.", product.Name, null, 0, product.ImageUrl, product.Stock);
        }

        return new ResolvedCartLine(
            true, null, product.Name, null, basePrice, product.ImageUrl, product.Stock);
    }
}

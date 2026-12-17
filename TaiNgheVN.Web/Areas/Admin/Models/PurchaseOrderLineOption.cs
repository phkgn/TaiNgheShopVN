using TaiNgheVN.Core.Entities;

namespace TaiNgheVN.Web.Areas.Admin.Models;

/// <summary>
/// Option dòng hàng cho form tạo phiếu nhập. Sản phẩm có biến thể chỉ được chọn
/// biến thể cụ thể; option "kho chung" (VariantId = 0) chỉ dành cho sản phẩm không có biến thể.
/// </summary>
public sealed record PurchaseOrderLineOption(int ProductId, int VariantId, string Label)
{
    public static List<PurchaseOrderLineOption> Build(IEnumerable<Product> products)
    {
        var options = new List<PurchaseOrderLineOption>();
        foreach (var product in products)
        {
            if (product.Variants is { Count: > 0 })
            {
                foreach (var variant in product.Variants)
                {
                    options.Add(new PurchaseOrderLineOption(
                        product.Id,
                        variant.Id,
                        $"{product.Name} ({variant.Color} / {variant.OptionName}) - kho {variant.Stock}"));
                }
            }
            else
            {
                options.Add(new PurchaseOrderLineOption(
                    product.Id,
                    0,
                    $"{product.Name} (kho chung) - kho {product.Stock}"));
            }
        }
        return options;
    }
}

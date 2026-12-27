using TaiNgheVN.Core.Entities;

namespace TaiNgheVN.Tests;

public class AuditFix_Wave5_StorefrontUi_Tests
{
    private static string ResolveRepoFile(params string[] relativePath)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "TaiNgheVN.sln")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        return Path.Combine(new[] { dir!.FullName }.Concat(relativePath).ToArray());
    }

    [Fact]
    public void DisplayDiscountPercentage_UsesDisplayedVariantDiscount_NotParentProductDiscount()
    {
        var product = new Product
        {
            Price = 1_000_000,
            SalePrice = 800_000,
            SaleEndDate = DateTime.UtcNow.AddDays(5)
        };
        product.Variants.Add(new ProductVariant
        {
            PriceType = "extra",
            ExtraPrice = 1_000_000,
            Stock = 5,
            SKU = "EXTRA-1",
            Product = product
        });

        Assert.Equal(20, product.DiscountPercentage);
        Assert.True(product.DisplayIsOnSale);
        Assert.Equal(1_800_000, product.DisplayPrice);
        Assert.Equal(2_000_000, product.DisplayOriginalPrice);
        Assert.Equal(10, product.DisplayDiscountPercentage);
    }

    [Fact]
    public void DisplayDiscountPercentage_FixedOnlyVariants_ReturnsZero()
    {
        var product = new Product
        {
            Price = 1_000_000,
            SalePrice = 800_000,
            SaleEndDate = DateTime.UtcNow.AddDays(5)
        };
        product.Variants.Add(new ProductVariant
        {
            PriceType = "fixed",
            Price = 900_000,
            Stock = 5,
            SKU = "FIXED-1",
            Product = product
        });

        Assert.True(product.IsOnSale);
        Assert.False(product.DisplayIsOnSale);
        Assert.Equal(0, product.DisplayDiscountPercentage);
    }

    [Fact]
    public void CheckoutSuccess_HasWorkingStatusCheckButton_AndProductNameSnapshotPreference()
    {
        var view = File.ReadAllText(ResolveRepoFile(
            "TaiNgheVN.Web", "Views", "Checkout", "Success.cshtml"));

        Assert.Contains(
            "<button type=\"button\" id=\"btnCheckPaymentStatus\" class=\"btn btn-outline-primary btn-sm\">Kiểm tra trạng thái ngay</button>",
            view);
        Assert.Contains("getElementById('btnCheckPaymentStatus')", view);
        Assert.Contains("checkStatusBtn.addEventListener('click', checkStatus)", view);
        Assert.Contains("showManualSyncError", view);
        Assert.Contains("Không thể kiểm tra trạng thái thanh toán. Vui lòng thử lại.", view);

        Assert.Contains(
            "!string.IsNullOrWhiteSpace(item.ProductName) ? item.ProductName : (item.Product?.Name ?? \"Sản phẩm\")",
            view);
    }

    [Fact]
    public void ProductsIndex_AjaxHandler_SyncsHeadingFilterChipsTitleAndHandlesPopstate()
    {
        var view = File.ReadAllText(ResolveRepoFile(
            "TaiNgheVN.Web", "Views", "Products", "Index.cshtml"));

        Assert.Contains("function syncPageChrome(doc, url)", view);
        Assert.Contains("syncPageChrome(doc, url);", view);
        Assert.Contains("doc.querySelector('.catalog-head')", view);
        Assert.Contains("document.querySelector('.catalog-head')", view);
        Assert.Contains("doc.querySelector('.catalog-active-filters')", view);
        Assert.Contains("document.querySelector('.catalog-active-filters')", view);
        Assert.Contains("document.title = doc.title", view);
        Assert.Contains("syncControlsFromUrl(url)", view);
        Assert.Contains("window.addEventListener('popstate'", view);
        Assert.Contains("fetchGrid(url, { skipHistory: true })", view);
    }
}

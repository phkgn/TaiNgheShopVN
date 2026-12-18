using TaiNgheVN.Core;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Core.Pricing;
using TaiNgheVN.Core.Security;
using TaiNgheVN.Core.Utilities;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using TaiNgheVN.Core.Validation;
using TaiNgheVN.Web.Controllers;

namespace TaiNgheVN.Tests;

public class HtmlSanitizerTests
{
    [Theory]
    [InlineData("<script>alert(1)</script>", "")]
    [InlineData("<p>Hello</p><script>alert(1)</script>", "<p>Hello</p>")]
    [InlineData("<img src=x onerror=alert(1)>", "<img src=\"x\">")]
    [InlineData("<svg/onload=alert(1)>", "")]
    [InlineData("<img/src=x onerror=alert(1)>", "<img src=\"x\">")]
    [InlineData("<a href=\"javascript:alert(1)\">x</a>", "<a>x</a>")]
    [InlineData("<a href=\"jav&#x09;ascript:alert(1)\">x</a>", "<a>x</a>")]
    [InlineData("<a href=\"https://example.com\" target=\"_blank\">x</a>", "<a href=\"https://example.com\" target=\"_blank\" rel=\"noopener noreferrer\">x</a>")]
    [InlineData("<iframe src=\"https://evil\">bad</iframe><p>ok</p>", "<p>ok</p>")]
    [InlineData("<object data=\"x\">bad</object>", "")]
    [InlineData("<embed src=\"x\">", "")]
    [InlineData("<p onclick=\"alert(1)\" style=\"color:red\">ok</p>", "<p>ok</p>")]
    [InlineData("<img src=\"data:image/svg+xml;base64,AAA\">", "<img>")]
    [InlineData("<scr<script>ipt>alert(1)</script>", "&lt;scr")]
    [InlineData("plain text 1 < 2", "plain text 1 &lt; 2")]
    public void Sanitize_BlocksXssVectors(string input, string expected)
    {
        Assert.Equal(expected, HtmlSanitizer.Sanitize(input));
    }

    [Fact]
    public void Sanitize_KeepsSafeMarkup()
    {
        var html = "<h3>Thông số</h3><p><strong>Pin</strong> 30 giờ &amp; sạc nhanh</p><ul><li>A</li></ul><img src=\"/user-uploads/x.png\" alt=\"Ảnh\" width=\"300\" loading=\"lazy\">";
        var result = HtmlSanitizer.Sanitize(html);
        Assert.Contains("<h3>Thông số</h3>", result);
        Assert.Contains("<strong>Pin</strong>", result);
        Assert.Contains("&amp;", result);
        Assert.Contains("<img src=\"/user-uploads/x.png\" alt=\"Ảnh\" width=\"300\" loading=\"lazy\">", result);
    }

    [Fact]
    public void Sanitize_NullOrEmpty_ReturnsEmpty()
    {
        Assert.Equal(string.Empty, HtmlSanitizer.Sanitize(null));
        Assert.Equal(string.Empty, HtmlSanitizer.Sanitize(""));
    }
}

public class VnPhoneTests
{
    [Theory]
    [InlineData("0901234567", true)]
    [InlineData("09012345678", true)]
    [InlineData("0901 234 567", true)]
    [InlineData("090-123-4567", true)]
    [InlineData("1", false)]
    [InlineData("12 34", false)]
    [InlineData("1234567890", false)]
    [InlineData("090123456", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsValid_MatchesVietnamRule(string? phone, bool expected)
        => Assert.Equal(expected, VnPhone.IsValid(phone));
}

public class OrderMathTests
{
    [Fact]
    public void RefundAmount_UsesProportionalDiscountedPrice()
    {
        // Order 129: Total 690k, Discounted 69k (90% off), item 690k x1 → refund đúng 69k (không phải 690k)
        Assert.Equal(69_000, OrderMath.RefundAmount(690_000, 1, 690_000, 69_000));
        // Order 107: Total 12,450,000, Discounted 11,205,000, item 4,290,000 x1 → 3,861,000
        Assert.Equal(3_861_000, OrderMath.RefundAmount(4_290_000, 1, 12_450_000, 11_205_000));
        Assert.Equal(0, OrderMath.RefundAmount(100_000, 1, 0, 0));
        Assert.Equal(0, OrderMath.RefundAmount(100_000, 0, 100_000, 100_000));
    }

    [Fact]
    public void RevokePoints_NeverExceedsEarned()
    {
        Assert.Equal(6, OrderMath.RevokePoints(6, 69_000, 69_000));
        Assert.True(OrderMath.RevokePoints(6, 690_000, 69_000) <= 6);
        Assert.Equal(0, OrderMath.RevokePoints(6, 0, 69_000));
        Assert.Equal(0, OrderMath.RevokePoints(0, 50, 100));
    }

    [Fact]
    public void DiscountHelpers_MatchCheckoutConvention()
    {
        Assert.Equal(50_000, OrderMath.MembershipDiscountAmount(1_000_000, 5));
        Assert.Equal(100_000, OrderMath.CouponDiscountAmount(1_000_000, 10));
        Assert.Equal(0, OrderMath.MembershipDiscountAmount(1_000_000, 0));
    }
}

public class ProductDisplayPricingTests
{
    private static Product VariantProduct(params ProductVariant[] variants)
    {
        var p = new Product { Id = 1, Price = 10_390_000, SalePrice = 9_990_000, SaleEndDate = DateTime.UtcNow.AddDays(10) };
        foreach (var v in variants)
        {
            v.Product = p;
            p.Variants.Add(v);
        }
        return p;
    }

    [Fact]
    public void FixedOnlyVariants_DoNotAdvertisePhantomSale()
    {
        var p = VariantProduct(
            new ProductVariant { Id = 13, PriceType = "fixed", Price = 10_390_000, Stock = 5, SKU = "A" },
            new ProductVariant { Id = 14, PriceType = "fixed", Price = 10_390_000, Stock = 5, SKU = "B" });
        Assert.True(p.IsOnSale); // sale sản phẩm vẫn active cho các ngữ cảnh khác
        Assert.Equal(10_390_000, p.DisplayPrice);
        Assert.False(p.DisplayIsOnSale);
        Assert.Equal(0, p.DisplayDiscountPercentage);
        Assert.Null(p.DisplayOriginalPrice);
    }

    [Fact]
    public void BaseVariants_FollowSaleAndAdvertiseDiscount()
    {
        var p = VariantProduct(
            new ProductVariant { Id = 1, PriceType = "base", Stock = 5, SKU = "A" });
        Assert.Equal(9_990_000, p.DisplayPrice);
        Assert.True(p.DisplayIsOnSale);
        Assert.Equal(p.DiscountPercentage, p.DisplayDiscountPercentage);
    }

    [Fact]
    public void MinVariantPrice_WorksEvenWithoutProductNavigationOnVariant()
    {
        var p = new Product { Price = 1_000_000, Variants = new List<ProductVariant>
        {
            new() { PriceType = "extra", Price = 0, ExtraPrice = 200_000 },
            new() { PriceType = "fixed", Price = 1_500_000 }
        } };
        Assert.Equal(1_200_000, p.MinVariantPrice);
        Assert.Equal(1_500_000, p.MaxVariantPrice);
        Assert.Equal(1_200_000, p.DisplayPrice);
    }

    [Fact]
    public void NonVariantProduct_DisplaySaleMatchesProductSale()
    {
        var p = new Product { Price = 1_000_000, SalePrice = 900_000 };
        Assert.True(p.DisplayIsOnSale);
        Assert.Equal(10, p.DisplayDiscountPercentage);
        Assert.Equal(1_000_000, p.DisplayOriginalPrice);
    }
}

public class CsvFormatTests
{
    [Theory]
    [InlineData("=1+1", "'=1+1")]
    [InlineData("+cmd", "'+cmd")]
    [InlineData("-2+3", "'-2+3")]
    [InlineData("@SUM(A1)", "'@SUM(A1)")]
    [InlineData("Normal \"Name\"", "Normal \"Name\"")]
    public void Escape_PreventsFormulaInjectionAndEscapesQuotes(string input, string expectedContent)
    {
        var escaped = CsvFormat.Escape(input);
        Assert.StartsWith("\"", escaped);
        Assert.EndsWith("\"", escaped);
        Assert.Contains(expectedContent.Contains('"') ? expectedContent.Replace("\"", "\"\"") : expectedContent, escaped);
    }
}

public class DateTimeExtensionsTests
{
    [Fact]
    public void AsUtc_TreatsUnspecifiedAsUtc_AndRoundTrips()
    {
        var unspecified = new DateTime(2027, 2, 15, 0, 0, 0, DateTimeKind.Unspecified);
        var utc = unspecified.AsUtc();
        Assert.Equal(DateTimeKind.Utc, utc.Kind);
        Assert.Equal(unspecified.Ticks, utc.Ticks);
        // 2027-02-15 00:00 UTC = 07:00 in Vietnam (UTC+7), independent of host timezone.
        Assert.Equal(new DateTime(2027, 2, 15, 7, 0, 0), unspecified.ToLocalFromUtc());
    }
}

public class ProductEditModelStateTests
{
    [Fact]
    public void RemoveVariantNavigationModelState_DropsOnlyImplicitProductNavigationErrors()
    {
        var ms = new ModelStateDictionary();
        // Lỗi implicit-required do navigation Product (nullable enabled) sinh ra khi bind Variants[i]
        ms.AddModelError("Variants[0].Product", "The Product field is required.");
        ms.AddModelError("Variants[1].Product", "The Product field is required.");
        ms.AddModelError("Variants[0].Product.Id", "The value 'x' is not valid.");
        // Lỗi dữ liệu người dùng nhập phải được giữ nguyên
        ms.AddModelError("Variants[0].Color", "Màu sắc là bắt buộc.");
        ms.AddModelError("Name", "Tên sản phẩm là bắt buộc.");

        ProductsController.RemoveVariantNavigationModelState(ms);

        Assert.False(ms.ContainsKey("Variants[0].Product"));
        Assert.False(ms.ContainsKey("Variants[1].Product"));
        Assert.False(ms.ContainsKey("Variants[0].Product.Id"));
        Assert.True(ms.ContainsKey("Variants[0].Color"));
        Assert.True(ms.ContainsKey("Name"));
        Assert.False(ms.IsValid);
    }

    [Fact]
    public void RemoveVariantNavigationModelState_ValidVariantProductFormBecomesValid()
    {
        var ms = new ModelStateDictionary();
        ms.AddModelError("Variants[0].Product", "The Product field is required.");
        ms.AddModelError("Variants[1].Product", "The Product field is required.");

        ProductsController.RemoveVariantNavigationModelState(ms);

        Assert.True(ms.IsValid); // valid variant-product edit is no longer blocked
    }
}

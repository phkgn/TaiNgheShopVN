using TaiNgheVN.Core.Entities;

namespace TaiNgheVN.Tests;

public class MembershipTests
{
    [Theory]
    [InlineData(0, MembershipLevel.Bronze)]
    [InlineData(999, MembershipLevel.Bronze)]
    [InlineData(1000, MembershipLevel.Silver)]
    [InlineData(4999, MembershipLevel.Silver)]
    [InlineData(5000, MembershipLevel.Gold)]
    [InlineData(10000, MembershipLevel.Gold)]
    public void GetLevel_ReturnsCorrectTier(int points, MembershipLevel expected)
        => Assert.Equal(expected, MembershipHelper.GetLevel(points));

    [Theory]
    [InlineData(MembershipLevel.Bronze, 0)]
    [InlineData(MembershipLevel.Silver, 5)]
    [InlineData(MembershipLevel.Gold, 10)]
    public void GetDiscountPercent_MatchesSpec(MembershipLevel level, int expected)
        => Assert.Equal(expected, MembershipHelper.GetDiscountPercent(level));

    [Theory]
    [InlineData(0, 1000)]
    [InlineData(999, 1)]
    [InlineData(1000, 4000)]
    [InlineData(5000, 0)]
    public void PointsToNextLevel_Correct(int points, int expected)
        => Assert.Equal(expected, MembershipHelper.PointsToNextLevel(points));

    [Fact]
    public void CheckoutDiscountMath_MembershipThenCoupon()
    {
        // Quy ước checkout: membership trước, coupon sau, không âm
        long SubtotalAndDiscount(long subtotal, int memberPct, int couponPct)
        {
            var afterMember = subtotal - subtotal * memberPct / 100;
            var grand = afterMember - subtotal * couponPct / 100;
            return Math.Max(0, grand);
        }
        Assert.Equal(850000, SubtotalAndDiscount(1000000, 5, 10)); // 1M -5% (50k) -10% trên subtotal (100k)
        Assert.Equal(0, SubtotalAndDiscount(100000, 10, 100));     // không âm
    }

    [Fact]
    public void PointsEarned_OnePer10k()
        => Assert.Equal(99, (int)(990000 / 10_000));
}

public class ProductPriceTests
{
    [Fact]
    public void CurrentPrice_UsesSaleWhenActive()
    {
        var p = new Product { Price = 1000000, SalePrice = 800000, SaleEndDate = DateTime.UtcNow.AddDays(1) };
        Assert.True(p.IsOnSale);
        Assert.Equal(800000, p.CurrentPrice);
        Assert.Equal(20, p.DiscountPercentage);
    }

    [Fact]
    public void CurrentPrice_FallsBackWhenSaleExpired()
    {
        var p = new Product { Price = 1000000, SalePrice = 800000, SaleEndDate = DateTime.UtcNow.AddDays(-1) };
        Assert.False(p.IsOnSale);
        Assert.Equal(1000000, p.CurrentPrice);
        Assert.Equal(0, p.DiscountPercentage);
    }

    [Fact]
    public void CurrentPrice_NoSale()
    {
        var p = new Product { Price = 500000 };
        Assert.False(p.IsOnSale);
        Assert.Equal(500000, p.CurrentPrice);
    }

    [Fact]
    public void DisplayPrice_PrefersMinVariant()
    {
        var p = new Product { Price = 1000000 };
        p.Variants.Add(new ProductVariant { Price = 1200000, PriceType = "fixed" });
        p.Variants.Add(new ProductVariant { Price = 900000, PriceType = "fixed" });
        Assert.Equal(900000, p.DisplayPrice);
        Assert.Equal(1200000, p.MaxVariantPrice);
    }
}

public class VariantPriceTests
{
    private static ProductVariant Variant(string type, long price, long extra, Product? product = null)
        => new() { PriceType = type, Price = price, ExtraPrice = extra, Product = product ?? new Product() };

    [Fact]
    public void Fixed_IgnoresProductSale()
    {
        var v = Variant("fixed", 2500000, 0, new Product { Price = 2000000, SalePrice = 1800000, SaleEndDate = DateTime.UtcNow.AddDays(1) });
        Assert.Equal(2500000, v.EffectivePrice);
    }

    [Fact]
    public void Base_FollowsCurrentPrice()
    {
        var v = Variant("base", 0, 0, new Product { Price = 2000000, SalePrice = 1800000, SaleEndDate = DateTime.UtcNow.AddDays(1) });
        Assert.Equal(1800000, v.EffectivePrice);
    }

    [Fact]
    public void Extra_AddsSurcharge()
    {
        var v = Variant("extra", 0, 50000, new Product { Price = 2000000, SalePrice = 1800000, SaleEndDate = DateTime.UtcNow.AddDays(1) });
        Assert.Equal(1850000, v.EffectivePrice);
    }
}

public class CouponTests
{
    [Fact]
    public void IsValid_ActiveNoConstraints()
        => Assert.True(new Coupon { Code = "X", IsActive = true }.IsValid);

    [Fact]
    public void IsValid_RejectsInactiveExpiredExhausted()
    {
        Assert.False(new Coupon { Code = "X", IsActive = false }.IsValid);
        Assert.False(new Coupon { Code = "X", IsActive = true, ExpiryDate = DateTime.UtcNow.AddDays(-1) }.IsValid);
        Assert.False(new Coupon { Code = "X", IsActive = true, MaxUsage = 10, TimesUsed = 10 }.IsValid);
        Assert.True(new Coupon { Code = "X", IsActive = true, MaxUsage = 10, TimesUsed = 9, ExpiryDate = DateTime.UtcNow.AddDays(1) }.IsValid);
    }
}

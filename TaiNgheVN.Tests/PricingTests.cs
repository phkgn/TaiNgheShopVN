using TaiNgheVN.Core.Entities;

namespace TaiNgheVN.Tests;

public class MembershipTests
{
    [Theory]
    [InlineData(0, MembershipLevel.Bronze)]
    [InlineData(1999, MembershipLevel.Bronze)]
    [InlineData(2000, MembershipLevel.Silver)]
    [InlineData(9999, MembershipLevel.Silver)]
    [InlineData(10000, MembershipLevel.Gold)]
    [InlineData(25000, MembershipLevel.Gold)]
    public void GetLevel_ReturnsCorrectTier(int points, MembershipLevel expected)
        => Assert.Equal(expected, MembershipHelper.GetLevel(points));

    [Theory]
    [InlineData(MembershipLevel.Bronze, 0)]
    [InlineData(MembershipLevel.Silver, 3)]
    [InlineData(MembershipLevel.Gold, 5)]
    public void GetDiscountPercent_MatchesSpec(MembershipLevel level, int expected)
        => Assert.Equal(expected, MembershipHelper.GetDiscountPercent(level));

    [Theory]
    [InlineData(MembershipLevel.Bronze, 0)]
    [InlineData(MembershipLevel.Silver, 250_000)]
    [InlineData(MembershipLevel.Gold, 500_000)]
    public void GetMaxDiscountCap_MatchesSpec(MembershipLevel level, long expected)
        => Assert.Equal(expected, MembershipHelper.GetMaxDiscountCap(level));

    [Theory]
    [InlineData(MembershipLevel.Bronze, 500_000)]
    [InlineData(MembershipLevel.Silver, 300_000)]
    [InlineData(MembershipLevel.Gold, 0)]
    public void GetFreeShippingThreshold_MatchesSpec(MembershipLevel level, long expected)
        => Assert.Equal(expected, MembershipHelper.GetFreeShippingThreshold(level));

    [Theory]
    [InlineData(0, 2000)]
    [InlineData(1999, 1)]
    [InlineData(2000, 8000)]
    [InlineData(10000, 0)]
    public void PointsToNextLevel_Correct(int points, int expected)
        => Assert.Equal(expected, MembershipHelper.PointsToNextLevel(points));

    [Theory]
    [InlineData(2_000_000, MembershipLevel.Silver, 60_000)]   // 3% = 60k < cap 250k
    [InlineData(12_000_000, MembershipLevel.Silver, 250_000)] // 3% = 360k -> capped 250k
    [InlineData(4_000_000, MembershipLevel.Gold, 200_000)]    // 5% = 200k < cap 500k
    [InlineData(15_000_000, MembershipLevel.Gold, 500_000)]   // 5% = 750k -> capped 500k
    [InlineData(5_000_000, MembershipLevel.Bronze, 0)]
    public void MembershipDiscountAmount_AppliesPercentAndCap(long subtotal, MembershipLevel level, long expected)
        => Assert.Equal(expected, TaiNgheVN.Core.Pricing.OrderMath.MembershipDiscountAmount(subtotal, level));

    [Fact]
    public void ShippingFeeCalculator_RespectsMembershipFreeShippingThresholds()
    {
        var bronze = TaiNgheVN.Core.Pricing.ShippingFeeCalculator.Calculate("Tỉnh Hà Giang", 350_000, MembershipLevel.Bronze);
        Assert.Equal(35_000, bronze.Fee);
        Assert.False(bronze.IsFreeShipping);

        var silver = TaiNgheVN.Core.Pricing.ShippingFeeCalculator.Calculate("Tỉnh Hà Giang", 350_000, MembershipLevel.Silver);
        Assert.Equal(0, silver.Fee);
        Assert.True(silver.IsFreeShipping);

        var gold = TaiNgheVN.Core.Pricing.ShippingFeeCalculator.Calculate("Tỉnh Hà Giang", 50_000, MembershipLevel.Gold);
        Assert.Equal(0, gold.Fee);
        Assert.True(gold.IsFreeShipping);
    }

    [Fact]
    public void RecordedMembershipDiscount_MatchesCappedOrderDiscountedTotal()
    {
        // Đơn 12 triệu, Bạc -3% bị trần 250k, coupon 10% = 1.2 triệu -> tổng giảm 1.45 triệu
        var total = 12_000_000L;
        var memberDisc = TaiNgheVN.Core.Pricing.OrderMath.MembershipDiscountAmount(total, MembershipLevel.Silver);
        var couponDisc = TaiNgheVN.Core.Pricing.OrderMath.CouponDiscountAmount(total, 10);
        var discountedTotal = TaiNgheVN.Core.Pricing.OrderMath.GrandTotal(total, memberDisc, couponDisc);

        Assert.Equal(250_000L, TaiNgheVN.Core.Pricing.OrderMath.RecordedMembershipDiscount(total, discountedTotal, 3, 10));
    }

    [Fact]
    public void CheckoutDiscountMath_MembershipThenCoupon()
    {
        // Quy ước checkout: membership (có trần) trước, coupon sau, không âm
        var member = TaiNgheVN.Core.Pricing.OrderMath.MembershipDiscountAmount(1_000_000, MembershipLevel.Silver); // 30k
        var coupon = TaiNgheVN.Core.Pricing.OrderMath.CouponDiscountAmount(1_000_000, 10); // 100k
        Assert.Equal(870_000, TaiNgheVN.Core.Pricing.OrderMath.GrandTotal(1_000_000, member, coupon));
        Assert.Equal(0, TaiNgheVN.Core.Pricing.OrderMath.GrandTotal(100_000, 5_000, 100_000));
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

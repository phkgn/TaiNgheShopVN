using Microsoft.AspNetCore.Mvc;
using TaiNgheVN.Core.Pricing;
using TaiNgheVN.Web.Controllers.Api;
using TaiNgheVN.Web.Services;

namespace TaiNgheVN.Tests;

public class VnLocationsAndShippingTests
{
    private static string ResolveLocationsJsonPath()
    {
        var baseDir = Path.Combine(AppContext.BaseDirectory, "Data", "vn-locations.json");
        if (File.Exists(baseDir)) return baseDir;

        // Fallback relative to test project bin/Debug/net8.0 -> repo root
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "TaiNgheVN.Web", "Data", "vn-locations.json");
            if (File.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        throw new FileNotFoundException("vn-locations.json not found for tests.");
    }

    [Theory]
    [InlineData("Thành phố Hồ Chí Minh", 300_000, 20_000, "1 ngày")]
    [InlineData("TP.HCM", 300_000, 20_000, "1 ngày")]
    [InlineData("Thành phố Hà Nội", 300_000, 20_000, "1–2 ngày")]
    [InlineData("Hà Nội", 300_000, 20_000, "1–2 ngày")]
    [InlineData("Thành phố Đà Nẵng", 300_000, 25_000, "2–3 ngày")]
    [InlineData("Tỉnh Bình Dương", 300_000, 25_000, "2–3 ngày")]
    [InlineData("Thành phố Cần Thơ", 300_000, 25_000, "2–3 ngày")]
    [InlineData("Tỉnh Nghệ An", 300_000, 30_000, "3–4 ngày")]
    [InlineData("Tỉnh Hà Giang", 300_000, 35_000, "4–5 ngày")]
    [InlineData("Tỉnh Lâm Đồng", 300_000, 35_000, "4–5 ngày")]
    [InlineData("", 300_000, 30_000, "2–4 ngày")]
    [InlineData(null, 300_000, 30_000, "2–4 ngày")]
    public void ShippingFeeCalculator_CalculatesRegionalTiers(string? province, long subtotal, long expectedFee, string expectedEta)
    {
        var quote = ShippingFeeCalculator.Calculate(province, subtotal);
        Assert.Equal(expectedFee, quote.Fee);
        Assert.Equal(expectedEta, quote.EstimatedDays);
        Assert.False(quote.IsFreeShipping);
    }

    [Theory]
    [InlineData("Thành phố Hồ Chí Minh", 500_000)]
    [InlineData("Tỉnh Hà Giang", 1_200_000)]
    [InlineData(null, 500_000)]
    public void ShippingFeeCalculator_FreeShippingAtOrAboveThreshold(string? province, long subtotal)
    {
        var quote = ShippingFeeCalculator.Calculate(province, subtotal);
        Assert.Equal(0, quote.Fee);
        Assert.True(quote.IsFreeShipping);
    }

    [Fact]
    public void VnLocationsService_LoadsAll63Provinces_WithPriorityCitiesFirst()
    {
        var svc = new VnLocationsService(ResolveLocationsJsonPath());
        var provinces = svc.GetProvinces();

        Assert.Equal(63, provinces.Count);
        Assert.Equal(79, provinces[0].Code); // Thành phố Hồ Chí Minh
        Assert.Equal(1, provinces[1].Code);  // Thành phố Hà Nội
        Assert.Equal(48, provinces[2].Code); // Thành phố Đà Nẵng
    }

    [Fact]
    public void VnLocationsService_ResolvesDistrictsWardsAndLegacyNames()
    {
        var svc = new VnLocationsService(ResolveLocationsJsonPath());

        var hcm = svc.MatchProvince("TP.HCM");
        Assert.NotNull(hcm);
        Assert.Equal("Thành phố Hồ Chí Minh", hcm!.Name);
        Assert.Equal("Thành phố Hà Nội", svc.CanonicalizeProvince("Hà Nội"));

        var districts = svc.GetDistricts(hcm.Code);
        Assert.NotNull(districts);
        Assert.Contains(districts!, d => d.Name == "Quận 1");

        var q1 = districts!.First(d => d.Name == "Quận 1");
        var wards = svc.GetWards(q1.Code);
        Assert.NotNull(wards);
        Assert.Contains(wards!, w => w.Name == "Phường Bến Nghé");

        Assert.Null(svc.GetDistricts(99999));
        Assert.Null(svc.GetWards(99999));
    }

    [Fact]
    public void LocationsApiController_ReturnsExpectedResponses()
    {
        var svc = new VnLocationsService(ResolveLocationsJsonPath());
        var controller = new LocationsApiController(svc);

        var provRes = Assert.IsType<OkObjectResult>(controller.Provinces());
        var provinces = Assert.IsAssignableFrom<IReadOnlyList<LocationOptionDto>>(provRes.Value);
        Assert.Equal(63, provinces.Count);

        Assert.IsType<OkObjectResult>(controller.Districts(79));
        Assert.IsType<NotFoundObjectResult>(controller.Districts(99999));
        Assert.IsType<NotFoundObjectResult>(controller.Wards(99999));

        var shipRes = Assert.IsType<OkObjectResult>(controller.ShippingFee("Tỉnh Hà Giang", "Thành phố Hà Giang", 200_000));
        Assert.NotNull(shipRes.Value);
    }

    [Theory]
    [InlineData("Thành phố Hồ Chí Minh", "Quận Tân Phú", 300_000, 15_000, "2–4 giờ")]
    [InlineData("Thành phố Hồ Chí Minh", "Quận Tân Bình", 300_000, 15_000, "2–4 giờ")]
    [InlineData("Thành phố Hồ Chí Minh", "Quận 1", 300_000, 20_000, "1 ngày")]
    [InlineData("Thành phố Hồ Chí Minh", "Huyện Bình Chánh", 300_000, 25_000, "1–2 ngày")]
    [InlineData("Thành phố Hồ Chí Minh", "Huyện Củ Chi", 300_000, 25_000, "1–2 ngày")]
    public void ShippingFeeCalculator_SplitsHcmTiersFromTanPhuWarehouse(string province, string district, long subtotal, long expectedFee, string expectedEta)
    {
        var quote = ShippingFeeCalculator.Calculate(province, district, subtotal);
        Assert.Equal(expectedFee, quote.Fee);
        Assert.Equal(expectedEta, quote.EstimatedDays);
    }

    [Theory]
    [InlineData(1_000_000, 10, 60_000, 60_000)]
    [InlineData(400_000, 10, 60_000, 40_000)]
    [InlineData(1_000_000, 10, 0, 100_000)]
    public void CouponDiscountAmount_AppliesMaxCap(long subtotal, int pct, long maxCap, long expected)
    {
        Assert.Equal(expected, OrderMath.CouponDiscountAmount(subtotal, pct, maxCap));
    }

    [Fact]
    public void GoodsPaidTotal_ExcludesShippingFeeFromRefundBase()
    {
        var order = new TaiNgheVN.Core.Entities.Order
        {
            Total = 400_000,
            CouponDiscountPercent = 10,
            CouponDiscountAmount = 40_000,
            ShippingFee = 25_000,
            DiscountedTotal = 385_000 // 360k hàng + 25k ship
        };
        Assert.Equal(360_000, OrderMath.GoodsPaidTotal(order));
        Assert.Equal(360_000, OrderMath.RefundAmount(400_000, 1, order.Total, OrderMath.GoodsPaidTotal(order)));
    }

    [Fact]
    public void StoreOptions_HasDefaultTanPhuAddress_AndValidInLocationsDataset()
    {
        var store = new TaiNgheVN.Core.Models.StoreOptions();
        Assert.Equal("31 Trịnh Đình Thảo, Quận Tân Phú, TP. Hồ Chí Minh", store.FullAddress);

        var svc = new VnLocationsService(ResolveLocationsJsonPath());
        var prov = svc.MatchProvince(store.Province);
        Assert.NotNull(prov);
        var districts = svc.GetDistricts(prov!.Code);
        Assert.NotNull(districts);
        Assert.Contains(districts!, d => d.Name == store.District);

        var quote = ShippingFeeCalculator.Calculate(store.Province, 300_000);
        Assert.Equal(20_000, quote.Fee);
    }
}

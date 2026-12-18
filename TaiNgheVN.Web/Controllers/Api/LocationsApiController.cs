using System.Globalization;
using Microsoft.AspNetCore.Mvc;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Core.Pricing;
using TaiNgheVN.Web.Services;

namespace TaiNgheVN.Web.Controllers.Api;

[ApiController]
[Route("api/locations")]
public class LocationsApiController : ControllerBase
{
    private readonly VnLocationsService _locations;

    public LocationsApiController(VnLocationsService locations)
    {
        _locations = locations;
    }

    /// <summary>Danh sách 63 Tỉnh/Thành phố Việt Nam.</summary>
    [HttpGet("provinces")]
    [ResponseCache(Duration = 86400, Location = ResponseCacheLocation.Any)]
    public IActionResult Provinces() => Ok(_locations.GetProvinces());

    /// <summary>Danh sách Quận/Huyện theo mã Tỉnh/Thành.</summary>
    [HttpGet("provinces/{provinceCode:int}/districts")]
    [ResponseCache(Duration = 86400, Location = ResponseCacheLocation.Any, VaryByQueryKeys = ["*"])]
    public IActionResult Districts(int provinceCode)
    {
        var list = _locations.GetDistricts(provinceCode);
        if (list is null) return NotFound(new { message = "Không tìm thấy Tỉnh/Thành phố." });
        return Ok(list);
    }

    /// <summary>Danh sách Phường/Xã theo mã Quận/Huyện.</summary>
    [HttpGet("districts/{districtCode:int}/wards")]
    [ResponseCache(Duration = 86400, Location = ResponseCacheLocation.Any, VaryByQueryKeys = ["*"])]
    public IActionResult Wards(int districtCode)
    {
        var list = _locations.GetWards(districtCode);
        if (list is null) return NotFound(new { message = "Không tìm thấy Quận/Huyện." });
        return Ok(list);
    }

    /// <summary>
    /// Tính phí vận chuyển dự kiến theo Tỉnh/Thành, Quận/Huyện (từ kho 31 Trịnh Đình Thảo, Q. Tân Phú),
    /// tạm tính đơn hàng và hạng thành viên (mặc định Bronze như Checkout cho khách chưa đăng nhập).
    /// </summary>
    [HttpGet("shipping-fee")]
    public IActionResult ShippingFee(
        [FromQuery] string? province,
        [FromQuery] string? district = null,
        [FromQuery] long subtotal = 0,
        [FromQuery] MembershipLevel membershipLevel = MembershipLevel.Bronze)
    {
        if (subtotal < 0)
            return BadRequest(new { success = false, message = "Tạm tính đơn hàng không được âm." });
        if (!Enum.IsDefined(typeof(MembershipLevel), membershipLevel))
            return BadRequest(new { success = false, message = "Hạng thành viên không hợp lệ." });

        var location = _locations.ResolveProvinceDistrict(province, district);
        if (!location.IsValid)
            return BadRequest(new { success = false, message = location.ErrorMessage ?? ShippingLocationMessages.ProvinceInvalid });
        var quote = ShippingFeeCalculator.Calculate(
            location.Province!.Name, location.District!.Name, subtotal, membershipLevel);
        var threshold = ShippingFeeCalculator.FreeShippingThresholdFor(membershipLevel);
        var vi = CultureInfo.GetCultureInfo("vi-VN");
        return Ok(new
        {
            fee = quote.Fee,
            feeFormatted = quote.IsFreeShipping ? "Miễn phí" : quote.Fee.ToString("N0", vi) + " ₫",
            province = location.Province.Name,
            district = location.District.Name,
            zone = quote.Zone,
            estimatedDays = quote.EstimatedDays,
            isFreeShipping = quote.IsFreeShipping,
            freeShippingThreshold = threshold,
            membershipLevel = membershipLevel.ToString()
        });
    }
}

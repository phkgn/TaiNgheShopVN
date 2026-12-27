using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TaiNgheVN.Core;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Core.Interfaces;
using TaiNgheVN.Infrastructure.Data;

namespace TaiNgheVN.Web.Controllers.Api;

[ApiController]
[Route("api/orders")]
[Authorize(AuthenticationSchemes = "Bearer")]
public class OrdersApiController : ControllerBase
{
    private readonly IOrderRepository _orders;
    private readonly AppDbContext _db;

    public OrdersApiController(IOrderRepository orders, AppDbContext db)
    {
        _orders = orders; _db = db;
    }

    private string UserId() => User.FindFirstValue(ClaimTypes.NameIdentifier)
        ?? User.FindFirstValue("sub") ?? "";

    /// <summary>Đơn hàng của tôi (cần Bearer token).</summary>
    [HttpGet]
    public async Task<IActionResult> Mine()
    {
        var uid = UserId();
        var list = await _db.Orders
            .Include(o => o.OrderItems).ThenInclude(i => i.Product)
            .Where(o => o.UserId == uid)
            .OrderByDescending(o => o.Id)
            .ToListAsync();
        return Ok(list.Select(o => new
        {
            o.Id, orderDate = o.OrderDate.AsUtc(), o.Total, o.ShippingFee, o.DiscountedTotal, o.CouponCode,
            shippingProvince = o.ShippingProvince,
            shippingDistrict = o.ShippingDistrict,
            shippingZone = o.ShippingZone,
            shippingEstimatedDays = o.ShippingEstimatedDays,
            membershipDiscountAmount = TaiNgheVN.Core.Pricing.OrderMath.EffectiveMembershipDiscount(o),
            couponDiscountAmount = TaiNgheVN.Core.Pricing.OrderMath.EffectiveCouponDiscount(o),
            o.RefundedAmount,
            netRevenue = TaiNgheVN.Core.Pricing.OrderMath.NetRevenue(o),
            status = o.Status.ToString(), payment = o.PaymentMethod.ToString(),
            paymentStatus = o.PaymentStatus.ToString(),
            paidAtUtc = o.PaidAtUtc?.AsUtc(),
            paidAmount = o.PaidAmount,
            providerTransactionId = o.ProviderTransactionId,
            providerOrderId = o.ProviderOrderId,
            items = o.OrderItems.Select(i => new
            {
                i.ProductId, name = !string.IsNullOrWhiteSpace(i.ProductName) ? i.ProductName : (i.Product?.Name ?? "Sản phẩm"), i.VariantInfo, i.Quantity, i.ReturnedQuantity, i.UnitPrice
            })
        }));
    }

    /// <summary>Chi tiết 1 đơn của tôi.</summary>
    [HttpGet("{id:int}")]
    public async Task<IActionResult> Details(int id)
    {
        var o = await _orders.GetByIdWithItemsAsync(id);
        if (o is null || o.UserId != UserId()) return NotFound(new { message = "Không tìm thấy đơn." });
        return Ok(new
        {
            o.Id, orderDate = o.OrderDate.AsUtc(), o.Total, o.ShippingFee, o.DiscountedTotal, o.DiscountPercent,
            membershipDiscountAmount = TaiNgheVN.Core.Pricing.OrderMath.EffectiveMembershipDiscount(o),
            o.CouponCode, o.CouponDiscountPercent,
            couponDiscountAmount = TaiNgheVN.Core.Pricing.OrderMath.EffectiveCouponDiscount(o),
            o.PointsEarned,
            // ISSUE-PRICING-006: true chỉ khi đơn đã Delivered có buyer + PointsEarned > 0
            // (đúng guard cộng điểm của Admin UpdateStatus); đơn chưa giao/hủy là dự kiến/0.
            pointsCredited = OrderPointsPresentation.IsCredited(o),
            o.RefundedAmount,
            netRevenue = TaiNgheVN.Core.Pricing.OrderMath.NetRevenue(o),
            status = o.Status.ToString(), payment = o.PaymentMethod.ToString(),
            paymentStatus = o.PaymentStatus.ToString(),
            paidAtUtc = o.PaidAtUtc?.AsUtc(),
            paidAmount = o.PaidAmount,
            providerTransactionId = o.ProviderTransactionId,
            providerOrderId = o.ProviderOrderId,
            o.ShippingName, o.ShippingAddress, o.ShippingPhone,
            shippingProvince = o.ShippingProvince,
            shippingDistrict = o.ShippingDistrict,
            shippingZone = o.ShippingZone,
            shippingEstimatedDays = o.ShippingEstimatedDays,
            items = o.OrderItems.Select(i => new
            {
                i.ProductId, name = !string.IsNullOrWhiteSpace(i.ProductName) ? i.ProductName : (i.Product?.Name ?? "Sản phẩm"), variantId = i.VariantId ?? 0, i.VariantInfo, i.Quantity, i.ReturnedQuantity, i.UnitPrice
            })
        });
    }
}

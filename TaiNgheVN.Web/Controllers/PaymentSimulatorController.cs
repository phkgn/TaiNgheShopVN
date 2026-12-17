using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Core.Interfaces;
using TaiNgheVN.Web.Services;

namespace TaiNgheVN.Web.Controllers;

/// <summary>
/// Simulates a bank payment gateway for offline development.
/// Shows a fake QR code page, then auto-redirects back after 3 seconds.
/// </summary>
[Authorize]
public class PaymentSimulatorController : Controller
{
    private readonly IOrderRepository _orders;
    private readonly UserManager<AppUser> _userManager;

    public PaymentSimulatorController(IOrderRepository orders, UserManager<AppUser> userManager)
    {
        _orders = orders;
        _userManager = userManager;
    }

    // GET: PaymentSimulator/BankGateway?orderId=1&amount=...&returnUrl=...
    public async Task<IActionResult> BankGateway(int orderId, long amount, string? returnUrl)
    {
        var order = await _orders.GetByIdWithItemsAsync(orderId);
        if (order is null) return NotFound();
        var user = await _userManager.GetUserAsync(User);
        if (user is null || order.UserId != user.Id) return NotFound();

        // Không tin amount/orderId/returnUrl từ query: hiển thị đúng số tiền của đơn
        // và chỉ cho quay lại PaymentCallback nội bộ.
        var expectedPath = Url.Action("PaymentCallback", "Checkout", new { orderId = order.Id }) ?? "/";
        var safeReturn = this.SafeLocalReturnUrl(returnUrl);
        if (string.IsNullOrEmpty(safeReturn) || !safeReturn.StartsWith(expectedPath, StringComparison.OrdinalIgnoreCase))
            safeReturn = expectedPath;

        ViewBag.OrderId = order.Id;
        ViewBag.Amount = order.DiscountedTotal;
        ViewBag.ReturnUrl = safeReturn;
        ViewBag.TransactionId = $"TXN-{DateTime.UtcNow:yyyyMMddHHmmss}-{Random.Shared.Next(10000, 99999)}";
        return View();
    }
}

using Microsoft.AspNetCore.Mvc;

namespace TaiNgheVN.Web.Controllers;

/// <summary>
/// Simulates a bank payment gateway for offline development.
/// Shows a fake QR code page, then auto-redirects back after 3 seconds.
/// </summary>
public class PaymentSimulatorController : Controller
{
    // GET: PaymentSimulator/BankGateway?orderId=1&amount=8490000&returnUrl=/Checkout/PaymentCallback
    public IActionResult BankGateway(int orderId, long amount, string returnUrl)
    {
        ViewBag.OrderId = orderId;
        ViewBag.Amount = amount;
        ViewBag.ReturnUrl = returnUrl;
        ViewBag.TransactionId = $"TXN-{DateTime.UtcNow:yyyyMMddHHmmss}-{Random.Shared.Next(10000, 99999)}";
        return View();
    }
}

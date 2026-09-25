using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Core.Interfaces;

namespace TaiNgheVN.Web.Controllers;

[Authorize]
public class OrdersController : Controller
{
    private readonly IOrderRepository _orderRepo;

    public OrdersController(IOrderRepository orderRepo)
    {
        _orderRepo = orderRepo;
    }

    [Authorize(Roles = "Admin,Manager")]
    public async Task<IActionResult> Index()
    {
        var orders = await _orderRepo.GetAllAsync();
        return View(orders);
    }

    // Accessible by any logged-in user — redirects to Account/OrderDetails
    public IActionResult Details(int id)
    {
        return RedirectToAction("OrderDetails", "Account", new { id });
    }
}

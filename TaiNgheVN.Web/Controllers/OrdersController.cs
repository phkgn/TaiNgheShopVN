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

    // Staff can view any order in the Admin area; customers stay on the owner-only Account view.
    public IActionResult Details(int id)
    {
        if (User.IsInRole("Admin") || User.IsInRole("Manager"))
            return RedirectToAction("Details", "Orders", new { area = "Admin", id });

        return RedirectToAction("OrderDetails", "Account", new { id });
    }
}

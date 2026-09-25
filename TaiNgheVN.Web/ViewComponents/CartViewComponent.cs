using Microsoft.AspNetCore.Mvc;
using TaiNgheVN.Core.Interfaces;

namespace TaiNgheVN.Web.ViewComponents;

/// <summary>
/// Renders a small cart icon with the current item count in the navbar.
/// Usage in Razor: @await Component.InvokeAsync("Cart")
/// </summary>
public class CartViewComponent : ViewComponent
{
    private readonly ICartService _cart;

    public CartViewComponent(ICartService cart)
    {
        _cart = cart;
    }

    public IViewComponentResult Invoke()
    {
        ViewBag.ItemCount = _cart.GetItemCount();
        return View();
    }
}

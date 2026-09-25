using System.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Core.Interfaces;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Web.Models;

namespace TaiNgheVN.Web.Controllers;

public class HomeController : Controller
{
    private readonly IProductRepository _productRepo;
    private readonly AppDbContext _db;

    public HomeController(IProductRepository productRepo, AppDbContext db)
    {
        _productRepo = productRepo;
        _db = db;
    }

    public async Task<IActionResult> Index()
    {
        var vm = new HomeViewModel
        {
            FeaturedProducts = (await _productRepo.GetInStockAsync()).Take(8),
            SaleProducts = await _productRepo.GetOnSaleAsync(4),
            Banners = await _db.Banners
                .Where(b => b.IsActive && (b.StartDate == null || b.StartDate <= DateTime.UtcNow) && (b.EndDate == null || b.EndDate > DateTime.UtcNow))
                .OrderBy(b => b.SortOrder)
                .ToListAsync(),
            Categories = await _db.Categories.OrderBy(c => c.SortOrder).ToListAsync()
        };
        return View(vm);
    }

    // POST: Home/Subscribe
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Subscribe(string email)
    {
        if (string.IsNullOrWhiteSpace(email) || !email.Contains('@'))
        {
            TempData["NewsletterError"] = "Email không hợp lệ.";
            return RedirectToAction(nameof(Index));
        }

        var exists = await _db.Subscribers.AnyAsync(s => s.Email == email);
        if (exists)
        {
            TempData["NewsletterSuccess"] = "Email này đã đăng ký nhận tin!";
            return RedirectToAction(nameof(Index));
        }

        _db.Subscribers.Add(new Subscriber { Email = email.Trim().ToLower() });
        await _db.SaveChangesAsync();
        TempData["NewsletterSuccess"] = "Đăng ký nhận tin thành công! 🎉";
        return RedirectToAction(nameof(Index));
    }

    public IActionResult About() => View();
    public IActionResult Faq() => View();
    public IActionResult ShippingPolicy() => View();
    public IActionResult ReturnPolicy() => View();
    public IActionResult Privacy() => View();

    [ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
    public IActionResult Error()
    {
        return View(new ErrorViewModel { RequestId = Activity.Current?.Id ?? HttpContext.TraceIdentifier });
    }
}

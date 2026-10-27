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
        var featured = (await _productRepo.GetInStockAsync()).Take(8).ToList();
        // Attach approved reviews for real ratings (avoid N+1 by single query)
        var featIds = featured.Select(p => p.Id).ToList();
        var featReviews = await _db.Reviews.Where(r => featIds.Contains(r.ProductId) && r.IsApproved).ToListAsync();
        foreach (var p in featured)
            p.Reviews = featReviews.Where(r => r.ProductId == p.Id).ToList();

        var sales = (await _productRepo.GetOnSaleAsync(4)).ToList();
        var saleIds = sales.Select(p => p.Id).ToList();
        var saleReviews = await _db.Reviews.Where(r => saleIds.Contains(r.ProductId) && r.IsApproved).ToListAsync();
        foreach (var p in sales)
            p.Reviews = saleReviews.Where(r => r.ProductId == p.Id).ToList();

        var categories = await _db.Categories.OrderBy(c => c.SortOrder).ToListAsync();
        var counts = await _db.Products.Where(p => p.Stock > 0 && p.CategoryId != null)
            .GroupBy(p => p.CategoryId).Select(g => new { id = g.Key, c = g.Count() }).ToListAsync();
        ViewBag.CategoryCounts = counts.ToDictionary(x => x.id!.Value, x => x.c);
        ViewBag.Brands = await _db.Products.Where(p => p.Brand != null).Select(p => p.Brand!).Distinct().OrderBy(b => b).Take(8).ToListAsync();

        var vm = new HomeViewModel
        {
            FeaturedProducts = featured,
            SaleProducts = sales,
            Banners = await _db.Banners
                .Where(b => b.IsActive && (b.StartDate == null || b.StartDate <= DateTime.UtcNow) && (b.EndDate == null || b.EndDate > DateTime.UtcNow))
                .OrderBy(b => b.SortOrder)
                .ToListAsync(),
            Categories = categories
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

    [HttpGet("/sitemap.xml")]
    public async Task<IActionResult> Sitemap()
    {
        var baseUrl = $"{Request.Scheme}://{Request.Host}";
        var urls = new List<string> { "", "/Home", "/Products", "/Home/About", "/Home/Faq", "/Home/ShippingPolicy", "/Home/ReturnPolicy", "/Home/Privacy" };
        var products = await _db.Products.Select(p => $"/Products/Details/{p.Id}").Take(500).ToListAsync();
        urls.AddRange(products);
        var xml = "<?xml version=\"1.0\" encoding=\"UTF-8\"?><urlset xmlns=\"http://www.sitemaps.org/schemas/sitemap/0.9\">"
            + string.Join("", urls.Select(u => $"<url><loc>{System.Security.SecurityElement.Escape(baseUrl + u)}</loc><changefreq>daily</changefreq></url>"))
            + "</urlset>";
        return Content(xml, "application/xml");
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

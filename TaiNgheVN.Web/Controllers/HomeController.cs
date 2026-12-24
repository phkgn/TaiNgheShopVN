using System.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Core.Interfaces;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Web.Models;
using TaiNgheVN.Web.Services;

namespace TaiNgheVN.Web.Controllers;

public class HomeController : Controller
{
    private readonly IProductRepository _productRepo;
    private readonly AppDbContext _db;
    private readonly IMemoryCache _cache;
    private readonly IConfiguration _config;
    private readonly TimeProvider _timeProvider;

    public HomeController(
        IProductRepository productRepo,
        AppDbContext db,
        IMemoryCache cache,
        IConfiguration config,
        TimeProvider? timeProvider = null)
    {
        _productRepo = productRepo;
        _db = db;
        _cache = cache;
        _config = config;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<IActionResult> Index()
    {
        // Cache trang chủ 5 phút (chỉ đọc). Muốn dùng Redis: đổi IMemoryCache
        // thành IDistributedCache (đã đăng ký sẵn trong Program.cs) + serialize.
        if (!_cache.TryGetValue(HomeCache.IndexKey, out (HomeViewModel vm, Dictionary<int, int> counts, List<string> brands)? cached) || cached is null)
        {
            var featured = (await _productRepo.GetInStockAsync(8)).ToList();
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
            var counts = await _db.Products.Where(p => p.IsActive).Where(Product.InStockExpression).Where(p => p.CategoryId != null)
                .GroupBy(p => p.CategoryId).Select(g => new { id = g.Key, c = g.Count() }).ToListAsync();
            var brands = await _db.Products.Where(p => p.IsActive && p.Brand != null).Select(p => p.Brand!).Distinct().OrderBy(b => b).Take(8).ToListAsync();
            // Banner.StartDate/EndDate được lưu dạng UTC instant theo ngày nghiệp vụ VN:
            // StartDate = 00:00 VN ngày bắt đầu; EndDate = 23:59:59.9999999 VN ngày kết thúc (inclusive).
            var nowUtc = _timeProvider.GetUtcNow().UtcDateTime;
            var banners = await _db.Banners
                .Where(b => b.IsActive
                    && (b.StartDate == null || b.StartDate <= nowUtc)
                    && (b.EndDate == null || b.EndDate >= nowUtc))
                .OrderBy(b => b.SortOrder)
                .ToListAsync();

            // Detach để cache an toàn qua nhiều request (tránh giữ DbContext tracking)
            foreach (var e in featured.Cast<object>().Concat(sales).Concat<object>(categories).Concat(banners))
                _db.Entry(e).State = EntityState.Detached;

            cached = (new HomeViewModel
            {
                FeaturedProducts = featured,
                SaleProducts = sales,
                Banners = banners,
                Categories = categories
            }, counts.ToDictionary(x => x.id!.Value, x => x.c), brands);
            _cache.Set(HomeCache.IndexKey, cached, TimeSpan.FromMinutes(5));
        }

        ViewBag.CategoryCounts = cached.Value.counts;
        ViewBag.Brands = cached.Value.brands;
        return View(cached.Value.vm);
    }

    // POST: Home/Subscribe
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Subscribe(string? email)
    {
        // Chuẩn hóa trước khi so trùng (tránh "An.Nguyen@gmail.com" lọt qua rồi trùng unique index → 500)
        var normalized = (email ?? string.Empty).Trim().ToLowerInvariant();
        if (normalized.Length == 0 || normalized.Length > Subscriber.EmailMaxLength
            || !System.Net.Mail.MailAddress.TryCreate(normalized, out var parsed)
            || !string.Equals(parsed.Address, normalized, StringComparison.OrdinalIgnoreCase))
        {
            TempData["Error"] = "Email không hợp lệ.";
            return RedirectToAction(nameof(Index));
        }

        // So trùng case-normalized để email cũ lưu khác hoa/thường không tạo bản ghi thứ hai.
        var exists = await _db.Subscribers.AnyAsync(s => s.Email.ToLower() == normalized);
        if (exists)
        {
            TempData["Success"] = "Email này đã đăng ký nhận tin!";
            return RedirectToAction(nameof(Index));
        }

        try
        {
            _db.Subscribers.Add(new Subscriber { Email = normalized });
            await _db.SaveChangesAsync();
            TempData["Success"] = "Đăng ký nhận tin thành công! 🎉";
        }
        catch (DbUpdateException)
        {
            // Request đồng thời có thể chèn trùng — coi như đã đăng ký thay vì 500
            _db.ChangeTracker.Clear();
            TempData["Success"] = "Email này đã đăng ký nhận tin!";
        }
        return RedirectToAction(nameof(Index));
    }

    [HttpGet("/sitemap.xml")]
    public async Task<IActionResult> Sitemap()
    {
        // Ưu tiên Site:BaseUrl cố định để tránh Host Header Injection khi sinh sitemap
        var configuredBase = _config["Site:BaseUrl"]?.Trim().TrimEnd('/');
        var baseUrl = !string.IsNullOrEmpty(configuredBase) ? configuredBase : $"{Request.Scheme}://{Request.Host}";
        var urls = new List<string> { "", "/Home", "/Products", "/Home/About", "/Home/Faq", "/Home/ShippingPolicy", "/Home/ReturnPolicy", "/Home/Privacy" };
        var products = await _db.Products.Where(p => p.IsActive).Select(p => $"/Products/Details/{p.Id}").Take(500).ToListAsync();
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
    public IActionResult Error(int? code)
    {
        return View(new ErrorViewModel
        {
            RequestId = Activity.Current?.Id ?? HttpContext.TraceIdentifier,
            StatusCode = code ?? 500
        });
    }
}

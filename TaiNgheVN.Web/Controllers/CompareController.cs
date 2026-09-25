using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using TaiNgheVN.Core.Interfaces;
using TaiNgheVN.Core.Entities;

namespace TaiNgheVN.Web.Controllers;

public class CompareController : Controller
{
    private const string CookieKey = "CompareProducts";
    private const int MaxCompareItems = 3;
    private readonly IProductRepository _productRepo;

    public CompareController(IProductRepository productRepo)
    {
        _productRepo = productRepo;
    }

    // GET: Compare
    public async Task<IActionResult> Index()
    {
        var ids = GetCompareIds();
        if (!ids.Any())
        {
            ViewBag.Empty = true;
            return View(new List<Product>());
        }

        var products = new List<Product>();
        foreach (var id in ids)
        {
            var p = await _productRepo.GetByIdAsync(id);
            if (p is not null) products.Add(p);
        }

        // Collect all unique spec keys across all products
        var allKeys = new List<string>();
        foreach (var p in products)
        {
            if (string.IsNullOrEmpty(p.TechSpecsJson)) continue;
            try
            {
                var dict = JsonSerializer.Deserialize<Dictionary<string, string>>(p.TechSpecsJson);
                if (dict is not null)
                {
                    foreach (var key in dict.Keys)
                    {
                        if (!allKeys.Contains(key)) allKeys.Add(key);
                    }
                }
            }
            catch { }
        }

        ViewBag.SpecKeys = allKeys;
        return View(products);
    }

    // POST: Compare/Add/5
    [HttpPost]
    public IActionResult Add(int id)
    {
        var ids = GetCompareIds();

        if (ids.Contains(id))
        {
            TempData["Info"] = "Sản phẩm đã có trong danh sách so sánh.";
            return RedirectBack();
        }

        if (ids.Count >= MaxCompareItems)
        {
            TempData["Error"] = $"Tối đa {MaxCompareItems} sản phẩm so sánh. Vui lòng xóa bớt trước khi thêm.";
            return RedirectBack();
        }

        ids.Add(id);
        SaveCompareIds(ids);
        TempData["Success"] = "Đã thêm vào so sánh!";
        return RedirectBack();
    }

    // POST: Compare/Remove/5
    [HttpPost]
    public IActionResult Remove(int id)
    {
        var ids = GetCompareIds();
        ids.Remove(id);
        SaveCompareIds(ids);
        TempData["Success"] = "Đã xóa khỏi so sánh.";
        return RedirectToAction(nameof(Index));
    }

    // POST: Compare/Clear
    [HttpPost]
    public IActionResult Clear()
    {
        Response.Cookies.Delete(CookieKey);
        TempData["Success"] = "Đã xóa toàn bộ danh sách so sánh.";
        return RedirectToAction(nameof(Index));
    }

    // ----- Helpers -----
    private List<int> GetCompareIds()
    {
        var cookie = Request.Cookies[CookieKey];
        if (string.IsNullOrEmpty(cookie)) return new List<int>();
        try
        {
            return JsonSerializer.Deserialize<List<int>>(cookie) ?? new List<int>();
        }
        catch
        {
            return new List<int>();
        }
    }

    private void SaveCompareIds(List<int> ids)
    {
        var json = JsonSerializer.Serialize(ids);
        Response.Cookies.Append(CookieKey, json, new CookieOptions
        {
            Expires = DateTimeOffset.UtcNow.AddDays(7),
            HttpOnly = false, // Accessible by JS for badge count
            SameSite = SameSiteMode.Lax,
            IsEssential = true
        });
    }

    private IActionResult RedirectBack()
    {
        var referer = Request.Headers.Referer.ToString();
        if (!string.IsNullOrEmpty(referer) && Url.IsLocalUrl(new Uri(referer).PathAndQuery))
            return Redirect(referer);
        return RedirectToAction("Index", "Products");
    }
}

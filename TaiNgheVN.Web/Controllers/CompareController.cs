using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using TaiNgheVN.Core.Interfaces;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Web.Services;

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
        var inStock = await _productRepo.GetInStockAsync() ?? Enumerable.Empty<Product>();
        ViewBag.SuggestedProducts = inStock
            .Where(p => !ids.Contains(p.Id))
            .Take(6)
            .ToList();

        if (!ids.Any())
        {
            ViewBag.Empty = true;
            return View(new List<Product>());
        }

        var products = new List<Product>();
        foreach (var id in ids)
        {
            var p = await _productRepo.GetByIdAsync(id);
            if (p is not null && p.IsActive) products.Add(p);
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
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Add(int id)
    {
        var product = id > 0 ? await _productRepo.GetByIdAsync(id) : null;
        if (product is null || !product.IsActive)
        {
            TempData["Error"] = "Không tìm thấy sản phẩm.";
            return RedirectBack();
        }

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

    // POST: Compare/ToggleJson
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> ToggleJson(int id)
    {
        var ids = GetCompareIds();

        if (ids.Contains(id))
        {
            ids.Remove(id);
            if (ids.Count == 0)
                Response.Cookies.Delete(CookieKey);
            else
                SaveCompareIds(ids);

            return Json(new
            {
                success = true,
                added = false,
                count = ids.Count,
                ids,
                message = "Đã xóa khỏi so sánh."
            });
        }

        var product = id > 0 ? await _productRepo.GetByIdAsync(id) : null;
        if (product is null || !product.IsActive)
        {
            return NotFound(new
            {
                success = false,
                count = ids.Count,
                ids,
                message = "Không tìm thấy sản phẩm."
            });
        }

        if (ids.Count >= MaxCompareItems)
        {
            return Json(new
            {
                success = false,
                limitReached = true,
                count = ids.Count,
                ids,
                message = $"Tối đa {MaxCompareItems} sản phẩm so sánh. Vui lòng xóa bớt trước khi thêm."
            });
        }

        ids.Add(id);
        SaveCompareIds(ids);
        return Json(new
        {
            success = true,
            added = true,
            count = ids.Count,
            ids,
            message = "Đã thêm vào so sánh!"
        });
    }

    // POST: Compare/ClearJson
    [HttpPost, ValidateAntiForgeryToken]
    public IActionResult ClearJson()
    {
        Response.Cookies.Delete(CookieKey);
        return Json(new
        {
            success = true,
            count = 0,
            ids = Array.Empty<int>(),
            message = "Đã xóa toàn bộ danh sách so sánh."
        });
    }

    // POST: Compare/Remove/5
    [HttpPost, ValidateAntiForgeryToken]
    public IActionResult Remove(int id)
    {
        var ids = GetCompareIds();
        ids.Remove(id);
        SaveCompareIds(ids);
        TempData["Success"] = "Đã xóa khỏi so sánh.";
        return RedirectToAction(nameof(Index));
    }

    // POST: Compare/Clear
    [HttpPost, ValidateAntiForgeryToken]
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
        => this.SafeRedirectBack("Index", "Products");
}

using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Web.Areas.Admin.Models;
using TaiNgheVN.Web.Services;
using TaiNgheVN.Web.Services.ProductImport;

namespace TaiNgheVN.Web.Areas.Admin.Controllers;

[Area("Admin")]
[Authorize(Roles = "Admin,Manager")]
public class ProductsController : Controller
{
    private readonly AppDbContext _db;
    private readonly ProductImportService? _importService;

    public ProductsController(AppDbContext db)
    {
        _db = db;
    }

    [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
    public ProductsController(AppDbContext db, ProductImportService importService)
    {
        _db = db;
        _importService = importService;
    }

    public async Task<IActionResult> Index(string? q, int? categoryId, string? filter, int page = 1)
    {
        const int pageSize = 15;

        var query = BuildFilterQuery(q, categoryId, filter)
            .Include(p => p.Category)
            .Include(p => p.Variants);

        var total = await query.CountAsync();
        var pager = AdminPagination.Create(page, total, pageSize);

        var items = await query
            .OrderByDescending(p => p.Id)
            .Skip(pager.Skip)
            .Take(pageSize)
            .ToListAsync();

        ViewBag.Categories = await _db.Categories.OrderBy(c => c.Name).ToListAsync();
        ViewBag.Query = q;
        ViewBag.CategoryId = categoryId;
        ViewBag.Filter = filter;
        ViewBag.Page = pager.Page;
        ViewBag.CurrentPage = pager.Page;
        ViewBag.TotalPages = pager.TotalPages;
        ViewBag.TotalCount = pager.TotalCount;
        var missingVariants = await LoadMissingVariantProductsAsync();
        ViewBag.ProductsWithoutVariants = missingVariants;
        ViewBag.ProductsWithoutVariantsCount = missingVariants.Count;

        return View(items);
    }

    private IQueryable<Product> BuildFilterQuery(string? q, int? categoryId, string? filter)
    {
        var query = _db.Products.AsQueryable();

        if (!string.IsNullOrWhiteSpace(q))
        {
            var term = q.Trim().ToLower();
            query = query.Where(p =>
                p.Name.ToLower().Contains(term)
                || (p.Brand != null && p.Brand.ToLower().Contains(term)));
        }

        if (categoryId.HasValue && categoryId.Value > 0)
            query = query.Where(p => p.CategoryId == categoryId.Value);

        var now = DateTime.UtcNow;
        return filter switch
        {
            "sale" => query.Where(Product.IsSaleApplicableAt(now)),
            "low" => query.Where(StockService.LowStockFilterExpression()),
            "out" => query.Where(Product.OutOfStockExpression),
            "novariant" => query.Where(p => !p.Variants.Any()),
            "inactive" => query.Where(p => !p.IsActive),
            _ => query
        };
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> ToggleActive(int id, string? q = null, int? categoryId = null, string? filter = null, int page = 1)
    {
        var product = await _db.Products.FirstOrDefaultAsync(p => p.Id == id);
        if (product is null) return NotFound();

        product.IsActive = !product.IsActive;
        product.ConcurrencyStamp = Guid.NewGuid().ToString();
        _db.EnqueueProductSync(product.Id, VectorSyncAction.Upsert);
        await _db.SaveChangesAsync();

        CatalogSuggestCache.Invalidate(HttpContext);
        HttpContext?.RequestServices?.GetService<IMemoryCache>()?.Remove(HomeCache.IndexKey);

        TempData["Success"] = product.IsActive
            ? $"Đã hiện lại sản phẩm \"{product.Name}\"."
            : $"Đã ẩn (ngừng bán) sản phẩm \"{product.Name}\".";
        return RedirectToAction(nameof(Index), new { q, categoryId, filter, page });
    }

    [HttpGet]
    public async Task<IActionResult> Import()
    {
        if (_importService is null) return NotFound();
        await PopulateImportViewAsync();
        return View();
    }

    [HttpPost, ValidateAntiForgeryToken]
    [RequestSizeLimit(ProductImportLimits.MaxRequestBytes)]
    [RequestFormLimits(MultipartBodyLengthLimit = ProductImportLimits.MaxRequestBytes, ValueCountLimit = 2000)]
    public async Task<IActionResult> Import(IFormFile? dataFile, IFormFile? imagesZip, List<IFormFile>? imageFiles)
    {
        if (_importService is null) return NotFound();

        var result = await _importService.CreatePreviewAsync(
            dataFile, imagesZip, imageFiles, CurrentUserId(), User.IsInRole("Admin"));
        if (!result.Ok || string.IsNullOrEmpty(result.Token))
        {
            TempData["Error"] = result.Error ?? "Không thể đọc file upload.";
            await PopulateImportViewAsync();
            return View("Import");
        }

        return RedirectToAction(nameof(ImportPreview), new { token = result.Token });
    }

    [HttpGet]
    public async Task<IActionResult> ImportPreview(string token)
    {
        if (_importService is null) return NotFound();
        var info = await _importService.GetPreviewAsync(token, CurrentUserId(), User.IsInRole("Admin"));
        if (info is null)
        {
            TempData["Error"] = "Phiên xem trước không tồn tại, đã hết hạn hoặc không thuộc tài khoản của bạn.";
            return RedirectToAction(nameof(Import));
        }
        return View(info);
    }

    [HttpGet]
    public async Task<IActionResult> ImportPreviewImage(string token, string id)
    {
        if (_importService is null) return NotFound();
        var path = await _importService.GetPreviewImagePathAsync(token, CurrentUserId(), id);
        if (string.IsNullOrEmpty(path)) return NotFound();

        Response.Headers.CacheControl = "private, no-store";
        var contentType = Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".png" => "image/png",
            ".gif" => "image/gif",
            ".webp" => "image/webp",
            _ => "image/jpeg"
        };
        return PhysicalFile(path, contentType);
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> ImportConfirm(string token)
    {
        if (_importService is null) return NotFound();
        var result = await _importService.ConfirmAsync(
            token, CurrentUserId(), User.IsInRole("Admin"), User.Identity?.Name ?? "Admin");
        if (!result.Ok)
        {
            TempData["Error"] = result.Error ?? "Không thể xác nhận import.";
            return RedirectToAction(nameof(Import));
        }

        return File(
            result.ResultCsv ?? Array.Empty<byte>(),
            "text/csv; charset=utf-8",
            result.ResultFileName);
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> ImportCancel(string token)
    {
        if (_importService is null) return NotFound();
        await _importService.CancelAsync(token, CurrentUserId());
        TempData["Success"] = "Đã hủy phiên xem trước nhập sản phẩm.";
        return RedirectToAction(nameof(Import));
    }

    [HttpGet]
    public async Task<IActionResult> Export(string format = "csv", string? q = null, int? categoryId = null, string? filter = null)
    {
        var products = await BuildFilterQuery(q, categoryId, filter)
            .Include(p => p.Category)
            .Include(p => p.Variants)
            .AsNoTracking()
            .Where(p => p.Variants.Any())
            .OrderBy(p => p.Id)
            .ToListAsync();

        var xlsx = string.Equals(format, "xlsx", StringComparison.OrdinalIgnoreCase);
        var bytes = ProductImportFileCodec.ExportProducts(products, xlsx);
        var extension = xlsx ? "xlsx" : "csv";
        var contentType = xlsx
            ? "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet"
            : "text/csv; charset=utf-8";
        return File(bytes, contentType, $"products-{DateTime.Now:yyyyMMdd-HHmmss}.{extension}");
    }

    [HttpGet]
    public async Task<IActionResult> ImportTemplate(string format = "xlsx")
    {
        var categories = await _db.Categories.AsNoTracking().OrderBy(c => c.Name).ToListAsync();
        var xlsx = !string.Equals(format, "csv", StringComparison.OrdinalIgnoreCase);
        var bytes = ProductImportFileCodec.ExportTemplate(categories, xlsx);
        return File(
            bytes,
            xlsx
                ? "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet"
                : "text/csv; charset=utf-8",
            xlsx ? "product-import-template.xlsx" : "product-import-template.csv");
    }

    private async Task PopulateImportViewAsync()
    {
        var missingVariants = await LoadMissingVariantProductsAsync();
        ViewBag.ProductsWithoutVariants = missingVariants;
        ViewBag.ProductsWithoutVariantsCount = missingVariants.Count;
        ViewBag.Categories = await _db.Categories.AsNoTracking().OrderBy(c => c.Name).ToListAsync();
    }

    private Task<List<MissingVariantProductItem>> LoadMissingVariantProductsAsync() =>
        _db.Products
            .AsNoTracking()
            .Where(p => !p.Variants.Any())
            .OrderBy(p => p.Name)
            .Select(p => new MissingVariantProductItem(p.Id, p.Name))
            .ToListAsync();

    private string CurrentUserId() => User.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty;
}

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Core.Interfaces;
using TaiNgheVN.Core.Models;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Web.Models;

namespace TaiNgheVN.Web.Controllers;

public class ProductsController : Controller
{
    private readonly IProductRepository _repo;
    private readonly IFileStorageService _fileStorage;
    private readonly AppDbContext _db;
    private readonly UserManager<AppUser> _userManager;
    private readonly Services.AuditLogger _audit;

    public ProductsController(IProductRepository repo, IFileStorageService fileStorage, AppDbContext db, UserManager<AppUser> userManager, Services.AuditLogger audit)
    {
        _repo = repo;
        _fileStorage = fileStorage;
        _db = db;
        _userManager = userManager;
        _audit = audit;
    }

    // GET: Products?keyword=&category=&sort=&page=&pageSize=
    public async Task<IActionResult> Index(string? keyword, int? category, long? minPrice, long? maxPrice, string? brand, string? sort, int page = 1, int pageSize = 9)
    {
        // Validate pageSize
        int[] allowedSizes = [9, 18, 27];
        if (!allowedSizes.Contains(pageSize) && pageSize != 0)
            pageSize = 9;

        // pageSize=0 means "All"
        int effectivePageSize = pageSize == 0 ? int.MaxValue : pageSize;
        var totalCount = await _repo.CountAsync(keyword, category, minPrice, maxPrice, brand);
        var products = await _repo.SearchAsync(keyword, category, minPrice, maxPrice, brand, sort, page, effectivePageSize);

        var wishlistIds = new List<int>();
        if (User.Identity?.IsAuthenticated == true)
        {
            var userId = _userManager.GetUserId(User);
            wishlistIds = await _db.WishlistItems
                .Where(w => w.UserId == userId)
                .Select(w => w.ProductId)
                .ToListAsync();
        }

        var vm = new ProductListViewModel
        {
            Products = products,
            Categories = await _db.Categories.OrderBy(c => c.SortOrder).ToListAsync(),
            Brands = await _repo.GetBrandsAsync(),
            WishlistIds = wishlistIds,
            Keyword = keyword,
            CategoryId = category,
            MinPrice = minPrice,
            MaxPrice = maxPrice,
            Brand = brand,
            Sort = sort,
            CurrentPage = page,
            PageSize = pageSize == 0 ? 0 : pageSize,
            TotalCount = totalCount,
            TotalPages = pageSize == 0 ? 1 : (int)Math.Ceiling((double)totalCount / pageSize)
        };

        return View(vm);
    }

    // GET: Products/Details/5
    public async Task<IActionResult> Details(int id)
    {
        var product = await _db.Products
            .Include(p => p.Category)
            .Include(p => p.Reviews).ThenInclude(r => r.User)
            .Include(p => p.Images.OrderBy(i => i.SortOrder))
            .Include(p => p.Variants)
            .FirstOrDefaultAsync(p => p.Id == id);
        if (product is null) return NotFound();

        var approvedReviews = product.Reviews.Where(r => r.IsApproved).OrderByDescending(r => r.CreatedDate).ToList();
        // Rating breakdown 5->1
        ViewBag.RatingBreakdown = Enumerable.Range(1, 5).ToDictionary(s => s, s => approvedReviews.Count(r => r.Rating == s));

        var userCanReview = false;
        var isInWishlist = false;
        var hasPurchased = false;
        if (User.Identity?.IsAuthenticated == true)
        {
            var userId = _userManager.GetUserId(User)!;
            var already = approvedReviews.Any(r => r.UserId == userId) || await _db.Reviews.AnyAsync(r => r.UserId == userId && r.ProductId == id);
            isInWishlist = await _db.WishlistItems.AnyAsync(w => w.UserId == userId && w.ProductId == id);
            // Chỉ khách đã mua (Confirmed trở đi) mới được đánh giá
            hasPurchased = await _db.Orders.AnyAsync(o => o.UserId == userId && o.Status != Core.Entities.OrderStatus.Pending && o.Status != Core.Entities.OrderStatus.Cancelled && o.OrderItems.Any(oi => oi.ProductId == id));
            userCanReview = !already && hasPurchased;
            ViewBag.HasPurchased = hasPurchased;
            // Verified user ids (đã mua) để gắn badge
            var buyerIds = await _db.Orders.Where(o => o.Status != Core.Entities.OrderStatus.Pending && o.Status != Core.Entities.OrderStatus.Cancelled && o.OrderItems.Any(oi => oi.ProductId == id)).Select(o => o.UserId).Distinct().ToListAsync();
            ViewBag.VerifiedBuyerIds = buyerIds;
        }

        var relatedProducts = await _repo.GetRelatedAsync(id, product.CategoryId);

        // Track recently viewed (cookie-based)
        TrackRecentlyViewed(id);

        var vm = new ProductDetailViewModel
        {
            Product = product,
            Reviews = approvedReviews,
            RelatedProducts = relatedProducts,
            GalleryImages = product.Images,
            AverageRating = approvedReviews.Any() ? approvedReviews.Average(r => r.Rating) : 0,
            ReviewCount = approvedReviews.Count,
            UserCanReview = userCanReview,
            IsInWishlist = isInWishlist
        };

        return View(vm);
    }

    // POST: Products/Review
    [HttpPost, ValidateAntiForgeryToken, Authorize]
    public async Task<IActionResult> AddReview(int productId, int rating, string? comment)
    {
        var userId = _userManager.GetUserId(User)!;
        var existing = await _db.Reviews.AnyAsync(r => r.UserId == userId && r.ProductId == productId);
        if (existing)
        {
            TempData["Error"] = "Bạn đã đánh giá sản phẩm này rồi.";
            return RedirectToAction(nameof(Details), new { id = productId });
        }
        var purchased = await _db.Orders.AnyAsync(o => o.UserId == userId && o.Status != Core.Entities.OrderStatus.Pending && o.Status != Core.Entities.OrderStatus.Cancelled && o.OrderItems.Any(oi => oi.ProductId == productId));
        if (!purchased)
        {
            TempData["Error"] = "Chỉ khách hàng đã mua sản phẩm mới có thể đánh giá.";
            return RedirectToAction(nameof(Details), new { id = productId });
        }

        var review = new Review
        {
            UserId = userId,
            ProductId = productId,
            Rating = Math.Clamp(rating, 1, 5),
            Comment = comment?.Trim(),
            IsApproved = true
        };

        _db.Reviews.Add(review);
        await _db.SaveChangesAsync();
        TempData["Success"] = "Cảm ơn bạn đã đánh giá!";
        return RedirectToAction(nameof(Details), new { id = productId });
    }

    // GET: Products/Create
    [Authorize(Roles = "Admin,Manager")]
    public async Task<IActionResult> Create()
    {
        ViewBag.Categories = await _db.Categories.OrderBy(c => c.SortOrder).ToListAsync();
        return View();
    }

    // POST: Products/Create
    [HttpPost, ValidateAntiForgeryToken]
    [Authorize(Roles = "Admin,Manager")]
    public async Task<IActionResult> Create(Product product, IFormFile? imageFile, List<IFormFile>? galleryFiles)
    {
        if (!ModelState.IsValid)
        {
            ViewBag.Categories = await _db.Categories.OrderBy(c => c.SortOrder).ToListAsync();
            return View(product);
        }

        if (imageFile is not null && imageFile.Length > 0)
        {
            await using var stream = imageFile.OpenReadStream();
            product.ImageUrl = await _fileStorage.SaveFileAsync(
                new FileUploadData { Content = stream, FileName = imageFile.FileName, Length = imageFile.Length },
                "products");
        }

        await _repo.AddAsync(product);
        await _repo.SaveChangesAsync();

        // Save gallery images
        if (galleryFiles is not null)
        {
            int sortOrder = 0;
            foreach (var file in galleryFiles.Where(f => f.Length > 0))
            {
                await using var stream = file.OpenReadStream();
                var url = await _fileStorage.SaveFileAsync(
                    new FileUploadData { Content = stream, FileName = file.FileName, Length = file.Length },
                    "products");
                _db.ProductImages.Add(new ProductImage { ProductId = product.Id, ImageUrl = url, SortOrder = sortOrder++ });
            }
            await _db.SaveChangesAsync();
        }

        TempData["Success"] = "Thêm sản phẩm thành công!";
        return RedirectToAction(nameof(Index));
    }

    // GET: Products/Edit/5
    [Authorize(Roles = "Admin,Manager")]
    public async Task<IActionResult> Edit(int id)
    {
        var product = await _db.Products
            .Include(p => p.Variants)
            .Include(p => p.Images.OrderBy(i => i.SortOrder))
            .FirstOrDefaultAsync(p => p.Id == id);
        if (product is null) return NotFound();
        ViewBag.Categories = await _db.Categories.OrderBy(c => c.SortOrder).ToListAsync();
        return View(product);
    }

    // POST: Products/Edit/5
    [HttpPost, ValidateAntiForgeryToken]
    [Authorize(Roles = "Admin,Manager")]
    public async Task<IActionResult> Edit(int id, Product product, IFormFile? imageFile, List<IFormFile>? galleryFiles)
    {
        if (id != product.Id) return BadRequest();
        if (!ModelState.IsValid)
        {
            ViewBag.Categories = await _db.Categories.OrderBy(c => c.SortOrder).ToListAsync();
            return View(product);
        }

        var existing = await _db.Products.Include(p => p.Variants).Include(p => p.Images).FirstOrDefaultAsync(p => p.Id == id);
        if (existing is null) return NotFound();

        _db.Entry(existing).Property(p => p.ConcurrencyStamp).OriginalValue = product.ConcurrencyStamp;

        var oldPrice = existing.Price; var oldSale = existing.SalePrice; var oldStock = existing.Stock; var oldName = existing.Name;
        existing.Name = product.Name;
        existing.Price = product.Price;
        existing.SalePrice = product.SalePrice;
        existing.SaleEndDate = product.SaleEndDate;
        existing.Brand = product.Brand;
        existing.Stock = product.Stock;
        existing.CategoryId = product.CategoryId;
        existing.TechSpecsJson = product.TechSpecsJson;
        existing.Description = product.Description;
        existing.ConcurrencyStamp = Guid.NewGuid().ToString();

        if (imageFile is not null && imageFile.Length > 0)
        {
            if (!string.IsNullOrEmpty(existing.ImageUrl))
                await _fileStorage.DeleteFileAsync(existing.ImageUrl);

            await using var stream = imageFile.OpenReadStream();
            existing.ImageUrl = await _fileStorage.SaveFileAsync(
                new FileUploadData { Content = stream, FileName = imageFile.FileName, Length = imageFile.Length },
                "products");
        }

        // ===== Handle Gallery Images =====
        // Delete gallery images marked for removal
        var deleteImageIds = Request.Form["DeleteGalleryIds"]
            .SelectMany(v => v?.Split(',', StringSplitOptions.RemoveEmptyEntries) ?? Array.Empty<string>())
            .Select(s => int.TryParse(s, out var gid) ? gid : 0)
            .Where(gid => gid > 0)
            .ToHashSet();

        if (deleteImageIds.Any())
        {
            var toDeleteImages = existing.Images.Where(i => deleteImageIds.Contains(i.Id)).ToList();
            foreach (var img in toDeleteImages)
            {
                await _fileStorage.DeleteFileAsync(img.ImageUrl);
                _db.ProductImages.Remove(img);
            }
        }

        // Add new gallery images
        if (galleryFiles is not null)
        {
            int maxSort = existing.Images.Any() ? existing.Images.Max(i => i.SortOrder) + 1 : 0;
            foreach (var file in galleryFiles.Where(f => f.Length > 0))
            {
                await using var stream = file.OpenReadStream();
                var url = await _fileStorage.SaveFileAsync(
                    new FileUploadData { Content = stream, FileName = file.FileName, Length = file.Length },
                    "products");
                _db.ProductImages.Add(new ProductImage { ProductId = existing.Id, ImageUrl = url, SortOrder = maxSort++ });
            }
        }

        // ===== Handle Variants =====
        var variantIds = Request.Form["Variants.Id"].Select(v => int.TryParse(v, out var vid) ? vid : 0).ToList();
        var variantColors = Request.Form["Variants.Color"].ToList();
        var variantOptions = Request.Form["Variants.OptionName"].ToList();
        var variantPriceTypes = Request.Form["Variants.PriceType"].ToList();
        var variantPrices = Request.Form["Variants.Price"].Select(v => long.TryParse(v, out var vp) ? vp : 0).ToList();
        var variantExtraPrices = Request.Form["Variants.ExtraPrice"].Select(v => long.TryParse(v, out var vp) ? vp : 0).ToList();
        var variantStocks = Request.Form["Variants.Stock"].Select(v => int.TryParse(v, out var vs) ? vs : 0).ToList();
        var variantSKUs = Request.Form["Variants.SKU"].ToList();

        // Build set of incoming variant IDs (existing ones being updated)
        var incomingExistingIds = variantIds.Where(vid => vid > 0).ToHashSet();

        // Delete variants not in the incoming form
        var toDelete = existing.Variants.Where(v => !incomingExistingIds.Contains(v.Id)).ToList();
        _db.ProductVariants.RemoveRange(toDelete);

        // Update existing + add new
        for (int i = 0; i < variantColors.Count; i++)
        {
            var vid = i < variantIds.Count ? variantIds[i] : 0;
            var color = i < variantColors.Count ? variantColors[i] : "Mặc định";
            var option = i < variantOptions.Count ? variantOptions[i] : "Mặc định";
            var priceType = i < variantPriceTypes.Count ? variantPriceTypes[i] : "fixed";
            var price = i < variantPrices.Count ? variantPrices[i] : existing.Price;
            var extraPrice = i < variantExtraPrices.Count ? variantExtraPrices[i] : 0;
            var stock = i < variantStocks.Count ? variantStocks[i] : 0;
            var sku = i < variantSKUs.Count ? variantSKUs[i] : $"SKU-{existing.Id}-{i}";

            if (vid > 0)
            {
                // Update existing
                var ev = existing.Variants.FirstOrDefault(v => v.Id == vid);
                if (ev != null)
                {
                    ev.Color = color;
                    ev.OptionName = option;
                    ev.PriceType = priceType;
                    ev.Price = price;
                    ev.ExtraPrice = extraPrice;
                    ev.Stock = stock;
                    ev.SKU = sku;
                }
            }
            else
            {
                // Add new
                existing.Variants.Add(new ProductVariant
                {
                    ProductId = existing.Id,
                    Color = color,
                    OptionName = option,
                    PriceType = priceType,
                    Price = price,
                    ExtraPrice = extraPrice,
                    Stock = stock,
                    SKU = sku
                });
            }
        }

        // Auto-sync: Product.Stock = sum of variant stocks if variants exist
        if (existing.Variants.Any())
        {
            existing.Stock = existing.Variants.Sum(v => v.Stock);
        }

        try
        {
            var oldSnap = new { Price = oldPrice, SalePrice = oldSale, Stock = oldStock, Name = oldName };
            await _repo.SaveChangesAsync();
            var newSnap = new { existing.Price, existing.SalePrice, existing.Stock, existing.Name };
            var uid = _userManager.GetUserId(User);
            await _audit.LogProductChangeAsync(existing.Id, oldSnap, newSnap, uid, User.Identity?.Name);
            TempData["Success"] = "Cập nhật sản phẩm thành công!";
            return RedirectToAction(nameof(Index));
        }
        catch (DbUpdateConcurrencyException)
        {
            TempData["Error"] = "Sản phẩm đã bị người khác chỉnh sửa. Vui lòng tải lại trang.";
            return RedirectToAction(nameof(Index));
        }
    }

    // GET: Products/Delete/5
    [Authorize(Roles = "Admin,Manager")]
    public async Task<IActionResult> Delete(int id)
    {
        var product = await _repo.GetByIdAsync(id);
        if (product is null) return NotFound();
        return View(product);
    }

    // POST: Products/Delete/5
    [HttpPost, ActionName("Delete"), ValidateAntiForgeryToken]
    [Authorize(Roles = "Admin,Manager")]
    public async Task<IActionResult> DeleteConfirmed(int id)
    {
        var product = await _repo.GetByIdAsync(id);
        if (product is null) return NotFound();

        if (await _repo.HasOrdersAsync(id))
        {
            TempData["Error"] = "Không thể xóa sản phẩm đã có đơn hàng.";
            return RedirectToAction(nameof(Index));
        }

        if (!string.IsNullOrEmpty(product.ImageUrl))
            await _fileStorage.DeleteFileAsync(product.ImageUrl);

        _repo.Delete(product);
        await _repo.SaveChangesAsync();
        TempData["Success"] = "Xóa sản phẩm thành công!";
        return RedirectToAction(nameof(Index));
    }

    // GET: Products/SearchSuggest?q=sony&limit=8 (JSON for live-search)
    // NOTE: không dùng ResponseCache middleware ở đây (không vary theo query) —
    // dùng IMemoryCache với key theo đúng query.
    [HttpGet]
    public async Task<IActionResult> SearchSuggest(string? q, int limit = 8, [FromServices] Microsoft.Extensions.Caching.Memory.IMemoryCache cache = null!)
    {
        if (string.IsNullOrWhiteSpace(q) || q.Trim().Length < 2)
            return Json(new List<object>());
        if (limit <= 0 || limit > 20) limit = 8;

        var keyword = q.Trim().ToLower();
        var cacheKey = $"suggest:{keyword}:{limit}";
        if (cache != null && cache.TryGetValue(cacheKey, out object? raw) && raw is List<object> cached)
            return Json(cached);

        var products = await _repo.SearchAsync(keyword, null, null, null, null, null, 1, limit);
        var result = products.Select(p => new
        {
            id = p.Id,
            name = p.Name,
            brand = p.Brand,
            price = p.Price,
            currentPrice = p.DisplayPrice,
            priceFormatted = p.DisplayPrice.ToString("N0") + "₫",
            // Chỉ gạch giá gốc khi giá hiển thị thực sự rẻ hơn giá niêm yết
            // (variant loại "fixed" không theo sale nên DisplayPrice có thể == Price)
            originalPriceFormatted = (p.IsOnSale && p.DisplayPrice < p.Price) ? p.Price.ToString("N0") + "₫" : (string?)null,
            isOnSale = p.IsOnSale && p.DisplayPrice < p.Price,
            discountPercentage = (p.IsOnSale && p.DisplayPrice < p.Price) ? (int)Math.Round((1.0 - (double)p.DisplayPrice / p.Price) * 100) : 0,
            hasVariants = p.Variants != null && p.Variants.Any(),
            imageUrl = p.ImageUrl,
            stock = p.Variants != null && p.Variants.Any() ? p.TotalVariantStock : p.Stock,
            url = Url.Action(nameof(Details), new { id = p.Id })
        }).ToList<object>();
        cache?.Set(cacheKey, result, TimeSpan.FromMinutes(2));
        return Json(result);
    }

    // GET: Products/QuickView/5 (lightweight partial for modal)
    [HttpGet]
    public async Task<IActionResult> QuickView(int id)
    {
        var product = await _db.Products
            .Include(p => p.Category)
            .Include(p => p.Reviews)
            .Include(p => p.Images.OrderBy(i => i.SortOrder))
            .Include(p => p.Variants)
            .FirstOrDefaultAsync(p => p.Id == id);
        if (product is null) return NotFound();

        var approvedCount = product.Reviews.Count(r => r.IsApproved);
        var avg = approvedCount > 0 ? product.Reviews.Where(r => r.IsApproved).Average(r => r.Rating) : 0;
        ViewBag.AvgRating = avg;
        ViewBag.ReviewCount = approvedCount;
        return PartialView("_QuickView", product);
    }

    // GET: Products/RecentlyViewed (JSON for AJAX)
    public async Task<IActionResult> RecentlyViewed()
    {
        var ids = GetRecentlyViewedIds();
        if (!ids.Any()) return Json(new List<object>());

        var products = await _db.Products
            .Where(p => ids.Contains(p.Id))
            .Select(p => new { p.Id, p.Name, p.Price, p.ImageUrl, p.SalePrice, p.SaleEndDate })
            .ToListAsync();

        return Json(products.OrderBy(p => ids.IndexOf(p.Id)));
    }

    // GET: Products/Variants/5 (JSON API for variant selection on Details page)
    [HttpGet]
    public async Task<IActionResult> Variants(int id)
    {
        var product = await _repo.GetByIdAsync(id);
        if (product is null) return NotFound();

        var currentPrice = product.CurrentPrice;

        var variants = await _db.ProductVariants
            .Where(v => v.ProductId == id)
            .ToListAsync();

        var result = variants.Select(v =>
        {
            // Calculate effective price based on PriceType
            long effectivePrice = v.PriceType switch
            {
                "base" => currentPrice,
                "extra" => currentPrice + v.ExtraPrice,
                _ => v.Price // "fixed"
            };

            return new
            {
                id = v.Id,
                color = v.Color,
                optionName = v.OptionName,
                price = effectivePrice,
                priceType = v.PriceType,
                stock = v.Stock,
                sku = v.SKU,
                priceFormatted = effectivePrice.ToString("N0") + "₫"
            };
        });

        return Json(result);
    }

    // POST: Products/DeleteGalleryImage (AJAX)
    [HttpPost]
    [Authorize(Roles = "Admin,Manager")]
    public async Task<IActionResult> DeleteGalleryImage(int imageId)
    {
        var img = await _db.ProductImages.FindAsync(imageId);
        if (img is null) return Json(new { success = false });

        await _fileStorage.DeleteFileAsync(img.ImageUrl);
        _db.ProductImages.Remove(img);
        await _db.SaveChangesAsync();
        return Json(new { success = true });
    }

    // ===== Private Helpers =====
    private void TrackRecentlyViewed(int productId)
    {
        var cookieKey = "recently_viewed";
        var ids = GetRecentlyViewedIds();
        ids.Remove(productId);
        ids.Insert(0, productId);
        if (ids.Count > 8) ids = ids.Take(8).ToList();

        Response.Cookies.Append(cookieKey, string.Join(",", ids), new CookieOptions
        {
            Expires = DateTimeOffset.UtcNow.AddDays(30),
            HttpOnly = false,
            IsEssential = true
        });
    }

    private List<int> GetRecentlyViewedIds()
    {
        var cookie = Request.Cookies["recently_viewed"];
        if (string.IsNullOrEmpty(cookie)) return new List<int>();
        return cookie.Split(',').Select(s => int.TryParse(s, out var id) ? id : 0).Where(id => id > 0).ToList();
    }
}

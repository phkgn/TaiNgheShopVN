using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using TaiNgheVN.Core;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Core.Interfaces;
using TaiNgheVN.Web.Services;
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
    private readonly StockService _stock;
    private readonly ILogger<ProductsController>? _logger;
    private readonly ProductSuggestionService? _suggest;
    private const string CategoryNotFoundMessage = "Danh mục không tồn tại hoặc đã bị xóa. Vui lòng chọn danh mục khác.";
    private const string DuplicateReviewMessage = "Bạn đã đánh giá sản phẩm này rồi.";

    public ProductsController(IProductRepository repo, IFileStorageService fileStorage, AppDbContext db, UserManager<AppUser> userManager, Services.AuditLogger audit)
        : this(repo, fileStorage, db, userManager, audit, new StockService(db), null)
    {
    }

    public ProductsController(IProductRepository repo, IFileStorageService fileStorage, AppDbContext db, UserManager<AppUser> userManager, Services.AuditLogger audit, StockService stock)
        : this(repo, fileStorage, db, userManager, audit, stock, null)
    {
    }

    [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
    public ProductsController(IProductRepository repo, IFileStorageService fileStorage, AppDbContext db, UserManager<AppUser> userManager, Services.AuditLogger audit, StockService stock, ILogger<ProductsController>? logger, ProductSuggestionService? suggest = null)
    {
        _repo = repo;
        _fileStorage = fileStorage;
        _db = db;
        _userManager = userManager;
        _audit = audit;
        _stock = stock;
        _logger = logger;
        _suggest = suggest;
    }

    // GET: Products?keyword=&category=&sort=&page=&pageSize=
    public async Task<IActionResult> Index(string? keyword, int? category, long? minPrice, long? maxPrice, string? brand, string? sort, int page = 1, int pageSize = 12)
    {
        // Chuẩn hóa sort một lần tại biên vào (SSOT) để count, danh sách và view dùng cùng semantics.
        sort = ProductSort.Normalize(sort);

        // Validate pageSize
        int[] allowedSizes = [12, 24, 36];
        if (!allowedSizes.Contains(pageSize) && pageSize != 0)
            pageSize = 12;

        // pageSize=0 means "All"
        int effectivePageSize = pageSize == 0 ? int.MaxValue : pageSize;
        var totalCount = await _repo.CountAsync(keyword, category, minPrice, maxPrice, brand, sort);
        var totalPages = pageSize == 0 ? 1 : (int)Math.Ceiling((double)totalCount / pageSize);
        if (page < 1) page = 1;
        if (totalPages > 0 && page > totalPages) page = totalPages;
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
            .Include(p => p.Variants.Where(v => v.IsActive))
            .FirstOrDefaultAsync(p => p.Id == id && p.IsActive);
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

        IEnumerable<Product> relatedProducts = _suggest is not null
            ? await _suggest.RecommendRelatedAsync(id, 4)
            : Array.Empty<Product>();
        if (!relatedProducts.Any())
            relatedProducts = await _repo.GetRelatedAsync(id, product.CategoryId);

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

        // ISSUE-STOCK-009: product phải tồn tại trước khi check mua/trùng hay ghi Review.
        // Cùng contract 404 với Details cho product không tồn tại, tránh FK violation
        // (Reviews.ProductId) ném DbUpdateException → HTTP 500 khi request bị sửa/cached/orphan.
        if (!await _db.Products.AsNoTracking().AnyAsync(p => p.Id == productId))
            return NotFound();

        // ISSUE-DB-016: Review.Comment is configured max 1000; SQLite does not enforce
        // EF metadata, so validate the trimmed comment explicitly before any DB write.
        var trimmedComment = string.IsNullOrWhiteSpace(comment) ? null : comment.Trim();
        if (trimmedComment is not null && trimmedComment.Length > Review.CommentMaxLength)
        {
            var message = $"Nhận xét tối đa {Review.CommentMaxLength} ký tự.";
            ModelState.AddModelError(nameof(comment), message);
            TempData["Error"] = message;
            return RedirectToAction(nameof(Details), new { id = productId });
        }

        var existing = await _db.Reviews.AnyAsync(r => r.UserId == userId && r.ProductId == productId);
        if (existing)
        {
            TempData["Error"] = DuplicateReviewMessage;
            return RedirectToAction(nameof(Details), new { id = productId });
        }
        var purchased = await _db.Orders.AnyAsync(o => o.UserId == userId && o.Status != Core.Entities.OrderStatus.Pending && o.Status != Core.Entities.OrderStatus.Cancelled && o.OrderItems.Any(oi => oi.ProductId == productId));
        if (!purchased)
        {
            TempData["Error"] = "Chỉ khách hàng đã mua sản phẩm mới có thể đánh giá.";
            return RedirectToAction(nameof(Details), new { id = productId });
        }
        if (rating < 1 || rating > 5)
        {
            TempData["Error"] = "Đánh giá phải từ 1 đến 5 sao.";
            return RedirectToAction(nameof(Details), new { id = productId });
        }

        var review = new Review
        {
            UserId = userId,
            ProductId = productId,
            Rating = rating,
            Comment = trimmedComment,
            // Đánh giá mới chờ Admin duyệt (Admin/Reviews) mới hiển thị trên storefront.
            IsApproved = false
        };

        _db.Reviews.Add(review);
        try
        {
            await _db.SaveChangesAsync();
        }
        catch (DbUpdateException ex) when (IsReviewUniqueConstraintViolation(ex))
        {
            // ISSUE-STOCK-008: hai request đồng thời có thể cùng vượt qua check AnyAsync;
            // unique index Reviews(UserId, ProductId) chặn bản ghi thứ hai. Map về thông báo
            // nghiệp vụ thay vì HTTP 500, đồng thời dọn tracked entity sau khi SaveChanges lỗi.
            _db.ChangeTracker.Clear();
            _logger?.LogWarning(ex, "Bỏ qua đánh giá trùng cho sản phẩm {ProductId} của người dùng {UserId}.", productId, userId);
            TempData["Error"] = DuplicateReviewMessage;
            return RedirectToAction(nameof(Details), new { id = productId });
        }
        TempData["Success"] = "Cảm ơn bạn đã đánh giá! Đánh giá sẽ hiển thị sau khi được duyệt.";
        return RedirectToAction(nameof(Details), new { id = productId });
    }

    // GET: Products/Create
    [Authorize(Roles = "Admin,Manager")]
    public async Task<IActionResult> Create()
    {
        ViewBag.Categories = await _db.Categories.OrderBy(c => c.SortOrder).ToListAsync();
        return View();
    }

    /// <summary>Lưu file upload với validate thân thiện (loại file / dung lượng) thay vì 500.</summary>
    private async Task<string?> TrySaveUploadAsync(IFormFile file, string folder)
    {
        const long maxBytes = 5 * 1024 * 1024;
        if (file.Length > maxBytes)
        {
            ModelState.AddModelError("", $"Ảnh \"{file.FileName}\" vượt quá 5MB.");
            return null;
        }
        try
        {
            await using var stream = file.OpenReadStream();
            return await _fileStorage.SaveFileAsync(
                new FileUploadData { Content = stream, FileName = file.FileName, Length = file.Length },
                folder);
        }
        catch (ArgumentException)
        {
            ModelState.AddModelError("", "Ảnh tải lên không hợp lệ. Vui lòng chọn file JPG, PNG, GIF hoặc WebP dưới 5MB.");
            return null;
        }
    }

    /// <summary>
    /// Xóa file trên đĩa theo kiểu best-effort sau khi DB đã commit (hoặc để dọn file mới
    /// khi DB rollback). Lỗi xóa file chỉ được log, không được che lỗi DB gốc.
    /// </summary>
    private async Task DeleteFilesBestEffortAsync(IEnumerable<string?> fileUrls)
    {
        foreach (var url in fileUrls
            .Where(u => !string.IsNullOrWhiteSpace(u))
            .Select(u => u!)
            .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                await _fileStorage.DeleteFileAsync(url);
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Không thể xóa file upload {FileUrl}.", url);
            }
        }
    }

    private async Task RollbackQuietlyAsync(IDbContextTransaction? transaction)
    {
        if (transaction is null) return;
        try
        {
            await transaction.RollbackAsync();
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Không thể rollback transaction khi dọn file upload.");
        }
    }

    /// <summary>
    /// ISSUE-CATALOG-015: CategoryId là nullable nhưng nếu có giá trị phải trỏ tới Category tồn tại.
    /// Kiểm tra trước mọi mutation DB/file/variant/stock để trả lỗi form thân thiện thay vì FK 500.
    /// </summary>
    private async Task ValidateCategoryExistsAsync(Product product)
    {
        if (!product.CategoryId.HasValue) return;
        var categoryId = product.CategoryId.Value;
        var exists = await _db.Categories.AsNoTracking().AnyAsync(c => c.Id == categoryId);
        if (!exists)
            AddModelErrorOnce(nameof(Product.CategoryId), CategoryNotFoundMessage);
    }

    // POST: Products/Create
    [HttpPost, ValidateAntiForgeryToken]
    [Authorize(Roles = "Admin,Manager")]
    public async Task<IActionResult> Create(Product product, IFormFile? imageFile, List<IFormFile>? galleryFiles)
    {
        ValidateProductMetadata(product);
        NormalizeAndValidateSale(product);
        await ValidateCategoryExistsAsync(product);

        var isAdmin = User.IsInRole("Admin");
        var initialStock = product.Stock;
        if (!isAdmin && initialStock != 0)
        {
            ModelState.AddModelError(nameof(Product.Stock), "Chỉ Admin được nhập tồn kho ban đầu khi tạo sản phẩm.");
        }

        if (!ModelState.IsValid)
        {
            ViewBag.Categories = await _db.Categories.OrderBy(c => c.SortOrder).ToListAsync();
            return View(product);
        }

        var uploadError = UploadValidator.ValidateMany(imageFile, galleryFiles);
        if (uploadError is not null)
        {
            ModelState.AddModelError(string.Empty, uploadError);
            ViewBag.Categories = await _db.Categories.OrderBy(c => c.SortOrder).ToListAsync();
            return View(product);
        }

        var newlySavedFiles = new List<string>();
        var savedGalleryUrls = new List<string>();

        // Perform file I/O BEFORE opening the SQLite write transaction so disk writes
        // never hold the global SQLite write lock.
        if (imageFile is not null && imageFile.Length > 0)
        {
            var mainUrl = await TrySaveUploadAsync(imageFile, "products");
            if (mainUrl is null)
            {
                ViewBag.Categories = await _db.Categories.OrderBy(c => c.SortOrder).ToListAsync();
                return View(product);
            }
            newlySavedFiles.Add(mainUrl);
            product.ImageUrl = mainUrl;
        }

        if (galleryFiles is not null)
        {
            foreach (var file in galleryFiles.Where(f => f.Length > 0))
            {
                var url = await TrySaveUploadAsync(file, "products");
                if (url is null)
                {
                    TempData["Error"] = "Một số ảnh bộ sưu tập không hợp lệ và đã bị bỏ qua.";
                    continue;
                }
                newlySavedFiles.Add(url);
                savedGalleryUrls.Add(url);
            }
        }

        var performedBy = User.Identity?.Name ?? "Admin";
        var userId = _userManager.GetUserId(User) ?? string.Empty;

        await using var transaction = _db.Database.IsRelational()
            ? await _db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable)
            : null;
        try
        {
            // Tồn ban đầu phải đi qua StockService để luôn có StockLog; lưu product với Stock = 0 trước.
            if (isAdmin && initialStock > 0) product.Stock = 0;
            await _repo.AddAsync(product);
            await _repo.SaveChangesAsync();

            if (isAdmin && initialStock > 0)
            {
                await _stock.AdjustAsync(product.Id, 0, initialStock, performedBy, userId,
                    "Tồn kho ban đầu khi tạo sản phẩm", invalidateCache: false);
                await _repo.SaveChangesAsync();
            }

            // Save gallery image records in the same DB transaction; files are cleaned up on failure.
            if (savedGalleryUrls.Count > 0)
            {
                int sortOrder = 0;
                foreach (var url in savedGalleryUrls)
                {
                    _db.ProductImages.Add(new ProductImage { ProductId = product.Id, ImageUrl = url, SortOrder = sortOrder++ });
                }
                await _db.SaveChangesAsync();
            }

            _db.EnqueueProductSync(product.Id, VectorSyncAction.Upsert);
            await _db.SaveChangesAsync();

            if (transaction is not null) await transaction.CommitAsync();
        }
        catch (DbUpdateException ex) when (IsForeignKeyConstraintViolation(ex))
        {
            // Race: Category bị xóa sau bước validate nhưng trước SaveChanges. Rollback +
            // dọn file mới, giữ form đã nhập và báo lỗi thân thiện thay vì 500.
            await RollbackQuietlyAsync(transaction);
            await DeleteFilesBestEffortAsync(newlySavedFiles);
            _db.ChangeTracker.Clear();
            product.Stock = initialStock;
            _logger?.LogWarning(ex, "Không thể tạo sản phẩm do vi phạm ràng buộc khóa ngoại.");
            AddModelErrorOnce(nameof(Product.CategoryId), CategoryNotFoundMessage);
            ViewBag.Categories = await _db.Categories.OrderBy(c => c.SortOrder).ToListAsync();
            return View(product);
        }
        catch
        {
            await RollbackQuietlyAsync(transaction);
            await DeleteFilesBestEffortAsync(newlySavedFiles);
            throw;
        }

        CatalogSuggestCache.Invalidate(HttpContext);
        TempData["Success"] = "Thêm sản phẩm thành công!";
        return RedirectToAction("Index", "Products", new { area = "Admin" });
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
        ViewBag.Categories = await _db.Categories.OrderBy(c => c.SortOrder).ToListAsync();
        ValidateProductMetadata(product);

        // Nạp bản đang lưu trước để phân biệt SaleEndDate lịch sử (giữ nguyên) với giá trị mới đổi.
        var existing = await _db.Products.Include(p => p.Variants).Include(p => p.Images).FirstOrDefaultAsync(p => p.Id == id);
        if (existing is null) return NotFound();

        // Concurrency sớm: mọi thay đổi tồn kho (checkout/PO/adjust/return) đều đổi ConcurrencyStamp,
        // nên form Edit cũ không được phép ghi đè tồn kho hoặc metadata đã thay đổi sau khi mở form.
        if (!string.Equals(product.ConcurrencyStamp, existing.ConcurrencyStamp, StringComparison.Ordinal))
        {
            TempData["Error"] = "Sản phẩm đã bị người khác chỉnh sửa. Vui lòng tải lại trang.";
            return RedirectToAction("Index", "Products", new { area = "Admin" });
        }

        if (product.Stock < 0)
            ModelState.AddModelError(nameof(Product.Stock), "Tồn kho không được âm.");
        NormalizeAndValidateSale(product, existing);
        await ValidateCategoryExistsAsync(product);

        // Variants được bind tự động qua tên field có index (Variants[0].Color...) vào product.Variants.
        // Validate tường minh ở server (không đọc raw Request.Form) để chặn dữ liệu xấu và
        // giữ nguyên bảng biến thể khi re-render do lỗi.
        var postedVariants = product.Variants?.ToList() ?? new List<ProductVariant>();
        var seenSkus = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < postedVariants.Count; i++)
        {
            var v = postedVariants[i];
            v.Color = (v.Color ?? string.Empty).Trim();
            v.OptionName = (v.OptionName ?? string.Empty).Trim();
            v.SKU = (v.SKU ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(v.Color)) ModelState.AddModelError(string.Empty, $"Biến thể #{i + 1}: màu sắc là bắt buộc.");
            else if (v.Color.Length > 50) ModelState.AddModelError(string.Empty, $"Biến thể #{i + 1}: màu sắc tối đa 50 ký tự.");
            if (string.IsNullOrWhiteSpace(v.OptionName)) ModelState.AddModelError(string.Empty, $"Biến thể #{i + 1}: tên tùy chọn là bắt buộc.");
            else if (v.OptionName.Length > 100) ModelState.AddModelError(string.Empty, $"Biến thể #{i + 1}: tên tùy chọn tối đa 100 ký tự.");
            if (string.IsNullOrWhiteSpace(v.SKU)) ModelState.AddModelError(string.Empty, $"Biến thể #{i + 1}: SKU là bắt buộc.");
            else if (v.SKU.Length > 50) ModelState.AddModelError(string.Empty, $"Biến thể #{i + 1}: SKU tối đa 50 ký tự.");
            else if (!seenSkus.Add(v.SKU)) ModelState.AddModelError(string.Empty, $"Biến thể #{i + 1}: SKU \"{v.SKU}\" bị trùng.");
            v.PriceType = string.IsNullOrWhiteSpace(v.PriceType) ? "fixed" : v.PriceType.Trim().ToLowerInvariant();
            if (v.PriceType is not ("fixed" or "base" or "extra"))
            {
                ModelState.AddModelError(string.Empty, $"Biến thể #{i + 1}: kiểu giá không hợp lệ.");
                v.PriceType = "fixed";
            }
            if (v.Price < 0) ModelState.AddModelError(string.Empty, $"Biến thể #{i + 1}: giá không được âm.");
            if (v.PriceType == "fixed" && v.Price <= 0) ModelState.AddModelError(string.Empty, $"Biến thể #{i + 1}: giá riêng phải lớn hơn 0.");
            if (v.ExtraPrice < 0) ModelState.AddModelError(string.Empty, $"Biến thể #{i + 1}: phụ thu không được âm.");
            if (v.Stock < 0) ModelState.AddModelError(string.Empty, $"Biến thể #{i + 1}: tồn kho không được âm.");
        }

        // ===== Kiểm tra quyền đổi tồn kho + bảo toàn tồn khi xóa biến thể (trước mọi mutation/file IO) =====
        var incomingExistingIds = postedVariants.Where(v => v.Id > 0).Select(v => v.Id).ToHashSet();
        var variantsToDelete = existing.Variants.Where(v => !incomingExistingIds.Contains(v.Id)).ToList();
        foreach (var dv in variantsToDelete)
        {
            if (dv.Stock > 0)
            {
                ModelState.AddModelError(string.Empty,
                    $"Không thể xóa biến thể \"{dv.Color} - {dv.OptionName}\" vì còn tồn kho {dv.Stock}. Vui lòng điều chỉnh tồn kho về 0 trước.");
            }
        }

        // ISSUE-DB-007: không xóa biến thể đã được OrderItem/PurchaseOrderItem tham chiếu
        // (FK Restrict ở DB chặn ở tầng cuối; guard này trả lỗi validation thay vì 500).
        if (variantsToDelete.Count > 0)
        {
            var deleteIds = variantsToDelete.Select(v => v.Id).ToList();
            var referencedByOrders = await _db.OrderItems.AsNoTracking()
                .Where(oi => oi.VariantId.HasValue && deleteIds.Contains(oi.VariantId.Value))
                .Select(oi => oi.VariantId!.Value)
                .Distinct()
                .ToListAsync();
            var referencedByPurchaseOrders = await _db.PurchaseOrderItems.AsNoTracking()
                .Where(pi => pi.VariantId.HasValue && deleteIds.Contains(pi.VariantId.Value))
                .Select(pi => pi.VariantId!.Value)
                .Distinct()
                .ToListAsync();
            var referencedVariantIds = referencedByOrders.Concat(referencedByPurchaseOrders).ToHashSet();
            foreach (var dv in variantsToDelete.Where(v => referencedVariantIds.Contains(v.Id)))
            {
                ModelState.AddModelError(string.Empty,
                    $"Không thể xóa biến thể \"{dv.Color} - {dv.OptionName}\" vì đã được tham chiếu bởi đơn hàng hoặc phiếu nhập kho.");
            }
        }

        var existingVariantById = existing.Variants.ToDictionary(v => v.Id);
        var postedExistingPairs = new List<(ProductVariant Existing, ProductVariant Posted)>();
        var postedNewVariants = new List<ProductVariant>();
        foreach (var pv in postedVariants)
        {
            if (pv.Id > 0)
            {
                if (existingVariantById.TryGetValue(pv.Id, out var ev))
                    postedExistingPairs.Add((ev, pv));
            }
            else
            {
                postedNewVariants.Add(pv);
            }
        }

        var hadVariants = existing.Variants.Count > 0;
        var newVariantsStockTotal = postedNewVariants.Sum(v => v.Stock);
        var stockChangeRequested =
            postedExistingPairs.Any(p => p.Posted.Stock != p.Existing.Stock)
            || postedNewVariants.Any(v => v.Stock != 0)
            || (!hadVariants && postedNewVariants.Count > 0 && newVariantsStockTotal != existing.Stock)
            || (!hadVariants && postedVariants.Count == 0 && product.Stock != existing.Stock);
        if (stockChangeRequested && !User.IsInRole("Admin"))
        {
            ModelState.AddModelError(string.Empty,
                "Chỉ Admin được điều chỉnh tồn kho. Vui lòng dùng màn hình Kho → Điều chỉnh tồn kho.");
        }

        if (!hadVariants && postedNewVariants.Count > 0 && existing.Stock > 0 && newVariantsStockTotal == 0)
        {
            ModelState.AddModelError(string.Empty,
                $"Sản phẩm đang có tồn kho {existing.Stock}. Vui lòng phân bổ tồn kho cho biến thể mới (tổng tồn biến thể > 0) hoặc điều chỉnh tồn kho sản phẩm về 0 tại Kho → Điều chỉnh tồn kho trước khi thêm biến thể.");
        }

        if (seenSkus.Count > 0)
        {
            var skuList = seenSkus.ToList();
            var dup = await _db.ProductVariants
                .Where(v => skuList.Contains(v.SKU) && v.ProductId != id)
                .Select(v => v.SKU)
                .FirstOrDefaultAsync();
            if (dup is not null) ModelState.AddModelError(string.Empty, $"SKU \"{dup}\" đã được dùng cho sản phẩm khác.");
        }

        // ProductVariant.Product là navigation non-nullable (nullable enabled) nên MVC implicit-required
        // validation thêm "The Product field is required." cho mỗi dòng Variants[i] bind từ form.
        // Đây không phải dữ liệu người dùng nhập và controller không dùng navigation này → xóa các lỗi
        // navigation trước khi kiểm tra ModelState (giữ nguyên validate tường minh phía trên).
        RemoveVariantNavigationModelState(ModelState);

        product.Variants = postedVariants;

        if (!ModelState.IsValid)
        {
            await PopulateEditImagesAsync(product);
            return View(product);
        }

        var uploadError = UploadValidator.ValidateMany(imageFile, galleryFiles);
        if (uploadError is not null)
        {
            ModelState.AddModelError(string.Empty, uploadError);
            await PopulateEditImagesAsync(product);
            return View(product);
        }

        var oldPrice = existing.Price; var oldSale = existing.SalePrice; var oldStock = existing.Stock; var oldName = existing.Name;
        var performedBy = User.Identity?.Name ?? "Admin";
        var userId = _userManager.GetUserId(User) ?? string.Empty;

        var newlySavedFiles = new List<string>();
        var filesToDeleteAfterCommit = new List<string>();
        string? newMainImageUrl = null;
        var savedGalleryUrls = new List<string>();

        // Perform file I/O BEFORE opening the SQLite write transaction so disk writes
        // never hold the global SQLite write lock.
        if (imageFile is not null && imageFile.Length > 0)
        {
            var newUrl = await TrySaveUploadAsync(imageFile, "products");
            if (newUrl is null)
            {
                TempData["Error"] = string.Join(" ", ModelState.Values.SelectMany(v => v.Errors).Select(e => e.ErrorMessage));
                return RedirectToAction(nameof(Edit), new { id });
            }
            newlySavedFiles.Add(newUrl);
            newMainImageUrl = newUrl;
        }

        if (galleryFiles is not null)
        {
            foreach (var file in galleryFiles.Where(f => f.Length > 0))
            {
                var url = await TrySaveUploadAsync(file, "products");
                if (url is null)
                {
                    TempData["Error"] = "Một số ảnh bộ sưu tập không hợp lệ và đã bị bỏ qua.";
                    continue;
                }
                newlySavedFiles.Add(url);
                savedGalleryUrls.Add(url);
            }
        }

        await using var transaction = _db.Database.IsRelational()
            ? await _db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable)
            : null;
        try
        {
            _db.Entry(existing).Property(p => p.ConcurrencyStamp).OriginalValue = product.ConcurrencyStamp;

            existing.Name = product.Name;
            existing.Price = product.Price;
            existing.SalePrice = product.SalePrice;
            existing.SaleEndDate = product.SaleEndDate;
            existing.Brand = product.Brand;
            existing.CategoryId = product.CategoryId;
            existing.TechSpecsJson = product.TechSpecsJson;
            existing.Description = product.Description;
            existing.IsActive = product.IsActive;
            existing.ConcurrencyStamp = Guid.NewGuid().ToString();

            if (newMainImageUrl is not null)
            {
                if (!string.IsNullOrEmpty(existing.ImageUrl)
                    && !string.Equals(existing.ImageUrl, newMainImageUrl, StringComparison.OrdinalIgnoreCase))
                    filesToDeleteAfterCommit.Add(existing.ImageUrl);
                existing.ImageUrl = newMainImageUrl;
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
                    if (!string.IsNullOrEmpty(img.ImageUrl))
                        filesToDeleteAfterCommit.Add(img.ImageUrl);
                    _db.ProductImages.Remove(img);
                }
            }

            // Add new gallery images (already uploaded to disk before transaction)
            if (savedGalleryUrls.Count > 0)
            {
                int maxSort = existing.Images.Any() ? existing.Images.Max(i => i.SortOrder) + 1 : 0;
                foreach (var url in savedGalleryUrls)
                {
                    _db.ProductImages.Add(new ProductImage { ProductId = existing.Id, ImageUrl = url, SortOrder = maxSort++ });
                }
            }

            // ===== Handle Variants (đã bind + validate ở trên) =====
            // SQL Server keeps UserCartItem.ProductId Cascade but makes UserCartItem.VariantId
            // NoAction (multiple cascade paths via ProductVariant), and makes StockLog.VariantId
            // NoAction as well (Product -> StockLog SET NULL vs Product -> ProductVariant CASCADE
            // -> StockLog SET NULL). SQLite cascades cart lines and sets StockLog.VariantId NULL.
            // Mirror that outcome explicitly inside this transaction for both providers.
            if (variantsToDelete.Count > 0)
            {
                var deletedVariantIds = variantsToDelete.Select(v => v.Id).ToList();
                var cartItemsForDeletedVariants = await _db.UserCartItems
                    .Where(ci => ci.VariantId.HasValue && deletedVariantIds.Contains(ci.VariantId.Value))
                    .ToListAsync();
                if (cartItemsForDeletedVariants.Count > 0)
                    _db.UserCartItems.RemoveRange(cartItemsForDeletedVariants);

                var stockLogsForDeletedVariants = await _db.StockLogs
                    .Where(s => s.VariantId.HasValue && deletedVariantIds.Contains(s.VariantId.Value))
                    .ToListAsync();
                foreach (var stockLog in stockLogsForDeletedVariants)
                    stockLog.VariantId = null;
            }

            // Delete variants not in the incoming form (đã chặn xóa variant còn tồn > 0 ở trên)
            foreach (var dv in variantsToDelete) existing.Variants.Remove(dv);
            _db.ProductVariants.RemoveRange(variantsToDelete);

            // Update existing metadata (không ghi đè Stock trực tiếp; stock đi qua StockService.AdjustAsync)
            foreach (var (ev, pv) in postedExistingPairs)
            {
                ev.Color = pv.Color;
                ev.OptionName = pv.OptionName;
                ev.PriceType = pv.PriceType;
                ev.Price = pv.Price;
                ev.ExtraPrice = pv.ExtraPrice;
                ev.SKU = pv.SKU;
            }

            var stockNote = $"Sửa sản phẩm \"{existing.Name}\"";

            // Plain product → first variants: chuyển tồn product-level sang variant-level qua
            // StockService trước khi thêm variant, để StockLog ghi nhận -existing.Stock ở
            // VariantId = null (sau đó +postedStock cho từng variant mới) thay vì âm thầm xóa tồn.
            if (!hadVariants && postedNewVariants.Count > 0 && existing.Stock > 0)
            {
                await _stock.AdjustAsync(existing.Id, 0, 0, performedBy, userId,
                    $"{stockNote} (chuyển tồn sản phẩm sang biến thể)");
            }

            // Add new variants with Stock = 0 trước; tồn ban đầu được áp dụng qua StockService sau SaveChanges.
            var addedVariants = new List<(ProductVariant Entity, int PostedStock)>();
            foreach (var pv in postedNewVariants)
            {
                var nv = new ProductVariant
                {
                    ProductId = existing.Id,
                    Color = pv.Color,
                    OptionName = pv.OptionName,
                    PriceType = pv.PriceType,
                    Price = pv.Price,
                    ExtraPrice = pv.ExtraPrice,
                    Stock = 0,
                    SKU = pv.SKU
                };
                existing.Variants.Add(nv);
                addedVariants.Add((nv, pv.Stock));
            }

            // Thay đổi tồn của variant hiện có: ghi StockLog Adjust + sync Product.Stock = SUM(variants)
            foreach (var (ev, pv) in postedExistingPairs)
            {
                if (pv.Stock != ev.Stock)
                    await _stock.AdjustAsync(existing.Id, ev.Id, pv.Stock, performedBy, userId, stockNote);
            }

            // Sản phẩm không có biến thể: đổi tồn product-level qua StockService (ghi StockLog)
            if (!hadVariants && postedVariants.Count == 0 && product.Stock != existing.Stock)
            {
                await _stock.AdjustAsync(existing.Id, 0, product.Stock, performedBy, userId, stockNote);
            }

            await _repo.SaveChangesAsync();

            // Variant mới đã có Id: áp dụng tồn ban đầu qua StockService để có StockLog + sync invariant
            foreach (var (nv, postedStock) in addedVariants)
            {
                if (postedStock > 0)
                    await _stock.AdjustAsync(existing.Id, nv.Id, postedStock, performedBy, userId, stockNote);
            }
            if (addedVariants.Count > 0)
                await _repo.SaveChangesAsync();

            // Audit cùng SaveChanges/transaction với Product + Variants + StockLog.
            var oldSnap = new { Price = oldPrice, SalePrice = oldSale, Stock = oldStock, Name = oldName };
            var newSnap = new { existing.Price, existing.SalePrice, existing.Stock, existing.Name };
            _audit.AddProductChange(existing.Id, oldSnap, newSnap, userId, User.Identity?.Name);
            await _repo.SaveChangesAsync();

            _db.EnqueueProductSync(existing.Id, VectorSyncAction.Upsert);
            await _db.SaveChangesAsync();

            if (transaction is not null) await transaction.CommitAsync();
        }
        catch (DbUpdateConcurrencyException)
        {
            await RollbackQuietlyAsync(transaction);
            await DeleteFilesBestEffortAsync(newlySavedFiles);
            _db.ChangeTracker.Clear();
            TempData["Error"] = "Sản phẩm đã bị người khác chỉnh sửa. Vui lòng tải lại trang.";
            return RedirectToAction("Index", "Products", new { area = "Admin" });
        }
        catch (DbUpdateException ex) when (IsForeignKeyConstraintViolation(ex))
        {
            // Race: Category bị xóa sau bước validate nhưng trước SaveChanges. Rollback +
            // dọn file mới, giữ dữ liệu form đã nhập và báo lỗi thân thiện thay vì 500.
            await RollbackQuietlyAsync(transaction);
            await DeleteFilesBestEffortAsync(newlySavedFiles);
            _db.ChangeTracker.Clear();
            _logger?.LogWarning(ex, "Không thể cập nhật sản phẩm {ProductId} do vi phạm ràng buộc khóa ngoại.", id);
            AddModelErrorOnce(nameof(Product.CategoryId), CategoryNotFoundMessage);
            ViewBag.Categories = await _db.Categories.OrderBy(c => c.SortOrder).ToListAsync();
            await PopulateEditImagesAsync(product);
            return View(product);
        }
        catch
        {
            await RollbackQuietlyAsync(transaction);
            await DeleteFilesBestEffortAsync(newlySavedFiles);
            throw;
        }

        await DeleteFilesBestEffortAsync(filesToDeleteAfterCommit);

        CatalogSuggestCache.Invalidate(HttpContext);
        TempData["Success"] = "Cập nhật sản phẩm thành công!";
        return RedirectToAction("Index", "Products", new { area = "Admin" });
    }

    /// <summary>
    /// Chuẩn hóa SaleEndDate từ input datetime-local (giờ cửa hàng UTC+7, Kind=Unspecified)
    /// sang UTC và validate SalePrice/SaleEndDate trước khi ghi DB. Khi Edit (existing != null),
    /// cửa sổ sale chỉ được kiểm tra cho giá trị SaleEndDate mới/đổi để không chặn việc sửa
    /// các trường khác của sản phẩm có sale đã hết hạn từ trước.
    /// </summary>
    private void NormalizeAndValidateSale(Product product, Product? existing = null)
    {
        var postedSaleEnd = product.SaleEndDate;
        var postedSaleEndKind = postedSaleEnd?.Kind;
        var saleEndNormalized = false;
        if (postedSaleEnd.HasValue)
        {
            try
            {
                product.SaleEndDate = postedSaleEnd.Value.StoreLocalToUtc();
                saleEndNormalized = true;
            }
            catch (ArgumentException)
            {
                AddModelErrorOnce(nameof(Product.SaleEndDate), "Ngày kết thúc khuyến mãi không hợp lệ.");
            }
        }

        // View Edit render SaleEndDate bằng datetime-local độ chính xác phút (yyyy-MM-ddTHH:mm).
        // Khi input local (Kind=Unspecified, phút tròn) trùng đúng phút đang hiển thị của UTC đã lưu,
        // giữ nguyên ticks UTC gốc: tránh cắt giây của dữ liệu cũ và tránh coi "không đổi" là đổi
        // (sale đã hết hạn sẽ không bị chặn khi admin chỉ sửa trường khác).
        // Giá trị Kind=Utc truyền trực tiếp theo code/test vẫn được giữ đúng ticks đã gửi.
        if (saleEndNormalized
            && postedSaleEndKind == DateTimeKind.Unspecified
            && postedSaleEnd!.Value.Ticks % TimeSpan.TicksPerMinute == 0
            && existing?.SaleEndDate is DateTime storedSaleEnd
            && product.SaleEndDate.HasValue
            && string.Equals(
                product.SaleEndDate.Value.FormatStoreLocalInput(),
                storedSaleEnd.FormatStoreLocalInput(),
                StringComparison.Ordinal))
        {
            product.SaleEndDate = storedSaleEnd.AsUtc();
        }

        foreach (var result in product.ValidateSalePrice())
        {
            var message = string.IsNullOrWhiteSpace(result.ErrorMessage)
                ? "Giá trị khuyến mãi không hợp lệ."
                : result.ErrorMessage!;
            var members = result.MemberNames.Any() ? result.MemberNames : new[] { nameof(Product.SalePrice) };
            foreach (var member in members)
                AddModelErrorOnce(member, message);
        }

        var storedEndUtc = existing?.SaleEndDate?.AsUtc();
        var saleEndDateChanged = existing is null
            || product.SaleEndDate.HasValue != storedEndUtc.HasValue
            || (product.SaleEndDate.HasValue
                && product.SaleEndDate.Value.Ticks != storedEndUtc!.Value.Ticks);

        if (product.SaleEndDate.HasValue && !product.SalePrice.HasValue)
        {
            // Cho phép dữ liệu cũ đã có SaleEndDate không kèm SalePrice nếu giữ nguyên khi Edit;
            // mọi trường hợp tạo mới/đổi SaleEndDate hoặc xóa SalePrice khỏi sale đang có đều bị chặn.
            var legacyUnchanged = existing is not null
                && !saleEndDateChanged
                && existing.SalePrice is null;
            if (!legacyUnchanged)
                AddModelErrorOnce(nameof(Product.SaleEndDate), "Chỉ được đặt ngày kết thúc khuyến mãi khi có giá khuyến mãi.");
        }

        if (product.SaleEndDate.HasValue && product.SalePrice.HasValue
            && saleEndDateChanged && product.SaleEndDate.Value <= DateTime.UtcNow)
        {
            AddModelErrorOnce(nameof(Product.SaleEndDate), "Ngày kết thúc khuyến mãi phải ở trong tương lai.");
        }
    }

    /// <summary>
    /// ISSUE-DB-016: chặn metadata sản phẩm vượt giới hạn khai báo (SQLite không ép
    /// [StringLength]/HasMaxLength) trước khi ghi DB/file. Trim các trường text cơ bản;
    /// TechSpecsJson/Description chỉ kiểm tra độ dài để giữ nguyên nội dung gốc.
    /// </summary>
    private void ValidateProductMetadata(Product product)
    {
        product.Name = (product.Name ?? string.Empty).Trim();
        product.Brand = string.IsNullOrWhiteSpace(product.Brand) ? null : product.Brand.Trim();
        product.ImageUrl = string.IsNullOrWhiteSpace(product.ImageUrl) ? null : product.ImageUrl.Trim();

        if (string.IsNullOrWhiteSpace(product.Name))
            AddModelErrorOnce(nameof(Product.Name), "Tên sản phẩm là bắt buộc.");
        else if (product.Name.Length > Product.NameMaxLength)
            AddModelErrorOnce(nameof(Product.Name), $"Tên sản phẩm tối đa {Product.NameMaxLength} ký tự.");

        if (product.Brand is not null && product.Brand.Length > Product.BrandMaxLength)
            AddModelErrorOnce(nameof(Product.Brand), $"Thương hiệu tối đa {Product.BrandMaxLength} ký tự.");

        if (product.ImageUrl is not null && product.ImageUrl.Length > Product.ImageUrlMaxLength)
            AddModelErrorOnce(nameof(Product.ImageUrl), $"Đường dẫn ảnh tối đa {Product.ImageUrlMaxLength} ký tự.");

        if (product.TechSpecsJson is not null && product.TechSpecsJson.Length > Product.TechSpecsJsonMaxLength)
            AddModelErrorOnce(nameof(Product.TechSpecsJson), $"Thông số kỹ thuật tối đa {Product.TechSpecsJsonMaxLength} ký tự.");

        if (product.Description is not null && product.Description.Length > Product.DescriptionMaxLength)
            AddModelErrorOnce(nameof(Product.Description), $"Mô tả sản phẩm tối đa {Product.DescriptionMaxLength} ký tự.");
    }

    private void AddModelErrorOnce(string key, string message)
    {
        if (ModelState.TryGetValue(key, out var entry)
            && entry.Errors.Any(e => e.ErrorMessage == message))
            return;
        ModelState.AddModelError(key, message);
    }

    /// <summary>
    /// Loại các ModelState entry sinh ra từ implicit-required của navigation Product trên
    /// ProductVariant (key dạng "Variants[i].Product" / "Variants[i].Product.*").
    /// Các lỗi validate dữ liệu người dùng nhập (Variants[i].Color, Name, Price...) được giữ nguyên.
    /// </summary>
    public static void RemoveVariantNavigationModelState(ModelStateDictionary modelState)
    {
        var keys = modelState.Keys
            .Where(k => k.StartsWith("Variants[", StringComparison.OrdinalIgnoreCase)
                && (k.EndsWith(".Product", StringComparison.OrdinalIgnoreCase)
                    || k.Contains(".Product.", StringComparison.OrdinalIgnoreCase)))
            .ToList();
        foreach (var key in keys) modelState.Remove(key);
    }

    private async Task PopulateEditImagesAsync(Product product)
    {
        if (product.Images.Count == 0 && product.Id > 0)
        {
            product.Images = await _db.ProductImages.Where(i => i.ProductId == product.Id).OrderBy(i => i.SortOrder).ToListAsync();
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

        // ISSUE-CATALOG-010 / ISSUE-DB-008: chặn mọi tham chiếu FK Restrict (OrderItems +
        // PurchaseOrderItems, kể cả VariantId) trước khi xóa để trả thông báo thân thiện.
        if (await _repo.HasReferencesAsync(id))
        {
            TempData["Error"] = "Không thể xóa sản phẩm đã có đơn hàng hoặc phiếu nhập kho.";
            return RedirectToAction("Index", "Products", new { area = "Admin" });
        }

        if (!User.IsInRole("Admin") && product.EffectiveStock > 0)
        {
            TempData["Error"] = $"Không thể xóa sản phẩm \"{product.Name}\" vì còn tồn kho {product.EffectiveStock}. Chỉ Admin hoặc sau khi điều chỉnh tồn kho về 0 mới được xóa.";
            return RedirectToAction("Index", "Products", new { area = "Admin" });
        }

        var filesToDelete = new List<string>();
        if (!string.IsNullOrEmpty(product.ImageUrl))
            filesToDelete.Add(product.ImageUrl);

        // DB rows cascade theo product; chỉ xóa file trên đĩa sau khi DB commit thành công.
        var galleryImages = await _db.ProductImages.Where(i => i.ProductId == id).ToListAsync();
        foreach (var img in galleryImages)
        {
            if (!string.IsNullOrEmpty(img.ImageUrl))
                filesToDelete.Add(img.ImageUrl);
        }

        await using var transaction = _db.Database.IsRelational()
            ? await _db.Database.BeginTransactionAsync()
            : null;
        try
        {
            // SQLite cascades UserCartItems on product/variant delete and sets StockLog.VariantId
            // NULL when a variant is deleted. SQL Server keeps UserCartItem.ProductId Cascade and
            // StockLog.ProductId SetNull, but UserCartItem.VariantId / StockLog.VariantId are
            // NoAction (multiple cascade paths via ProductVariant). Mirror the SQLite outcome
            // explicitly first inside the same transaction so both providers behave identically.
            var cartItems = await _db.UserCartItems
                .Where(ci => ci.ProductId == id
                    || (ci.VariantId.HasValue && _db.ProductVariants.Any(v => v.Id == ci.VariantId.Value && v.ProductId == id)))
                .ToListAsync();
            var variantStockLogs = await _db.StockLogs
                .Where(s => s.VariantId.HasValue
                    && _db.ProductVariants.Any(v => v.Id == s.VariantId.Value && v.ProductId == id))
                .ToListAsync();
            if (cartItems.Count > 0 || variantStockLogs.Count > 0)
            {
                if (cartItems.Count > 0)
                    _db.UserCartItems.RemoveRange(cartItems);
                foreach (var stockLog in variantStockLogs)
                    stockLog.VariantId = null;
                await _db.SaveChangesAsync();
            }

            _repo.Delete(product);
            _db.EnqueueProductSync(id, VectorSyncAction.Delete);
            await _repo.SaveChangesAsync();
            if (transaction is not null) await transaction.CommitAsync();
        }
        catch (DbUpdateException ex) when (IsForeignKeyConstraintViolation(ex))
        {
            // Race: tham chiếu Restrict được tạo sau bước kiểm tra guard. Không xóa file,
            // không invalidate cache và trả thông báo nghiệp vụ thay vì 500.
            if (transaction is not null) await transaction.RollbackAsync();
            _db.ChangeTracker.Clear();
            _logger?.LogWarning(ex, "Không thể xóa sản phẩm {ProductId} do tham chiếu FK Restrict.", id);
            TempData["Error"] = "Không thể xóa sản phẩm đã có đơn hàng hoặc phiếu nhập kho.";
            return RedirectToAction("Index", "Products", new { area = "Admin" });
        }
        CatalogSuggestCache.Invalidate(HttpContext);
        await DeleteFilesBestEffortAsync(filesToDelete);
        TempData["Success"] = "Xóa sản phẩm thành công!";
        return RedirectToAction("Index", "Products", new { area = "Admin" });
    }

    private static bool IsForeignKeyConstraintViolation(DbUpdateException ex)
    {
        for (Exception? current = ex; current is not null; current = current.InnerException)
        {
            if (current is SqliteException sqlite
                && sqlite.SqliteErrorCode == 19
                && sqlite.Message.Contains("FOREIGN KEY constraint failed", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            // SQL Server error 547 also covers CHECK constraints, so require the FK/reference wording.
            if (current is SqlException sqlServer
                && sqlServer.Number == 547
                && (sqlServer.Message.Contains("REFERENCE constraint", StringComparison.OrdinalIgnoreCase)
                    || sqlServer.Message.Contains("FOREIGN KEY constraint", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// ISSUE-STOCK-008: chỉ nhận đúng vi phạm unique index Reviews(UserId, ProductId)
    /// (SQLite: error 19 + UNIQUE constraint failed; SQL Server: 2601/2627 trên Reviews).
    /// Không nuốt FK hay lỗi DB khác.
    /// </summary>
    private static bool IsReviewUniqueConstraintViolation(DbUpdateException ex)
    {
        for (Exception? current = ex; current is not null; current = current.InnerException)
        {
            if (current is SqliteException sqlite
                && sqlite.SqliteErrorCode == 19
                && sqlite.Message.Contains("UNIQUE constraint failed", StringComparison.OrdinalIgnoreCase)
                && sqlite.Message.Contains("Reviews.UserId", StringComparison.OrdinalIgnoreCase)
                && sqlite.Message.Contains("Reviews.ProductId", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (current is SqlException sqlServer
                && (sqlServer.Number == 2601 || sqlServer.Number == 2627)
                && sqlServer.Message.Contains("Reviews", StringComparison.OrdinalIgnoreCase)
                && sqlServer.Message.Contains("UserId", StringComparison.OrdinalIgnoreCase)
                && sqlServer.Message.Contains("ProductId", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    // GET: Products/SearchSuggest?q=sony&limit=8 (JSON for live-search)
    // NOTE: không dùng ResponseCache middleware ở đây (không vary theo query) —
    // dùng IMemoryCache với key theo đúng query.
    [HttpGet]
    public async Task<IActionResult> SearchSuggest(string? q, int limit = 8, [FromServices] Microsoft.Extensions.Caching.Memory.IMemoryCache cache = null!)
    {
        // Dùng chung ngưỡng tối thiểu với semantic suggest/FE (SSOT: ProductSuggestionService.MinQueryLength).
        if (string.IsNullOrWhiteSpace(q) || q.Trim().Length < ProductSuggestionService.MinQueryLength)
            return Json(new List<object>());
        if (limit <= 0 || limit > 20) limit = 8;

        var keyword = q.Trim().ToLower();
        var cacheKey = $"suggest:{keyword}:{limit}";
        if (cache != null && cache.TryGetValue(cacheKey, out object? raw) && raw is List<object> cached)
            return Json(cached);

        var catalogSnapshot = cache is not null ? CatalogSuggestCache.Capture(cache) : default;
        var products = await _repo.SearchAsync(keyword, null, null, null, null, null, 1, limit);
        var result = products.Select(p => new
        {
            id = p.Id,
            name = p.Name,
            brand = p.Brand,
            price = p.Price,
            currentPrice = p.DisplayPrice,
            priceFormatted = p.DisplayPrice.ToString("N0") + "₫",
            // Chỉ gạch giá gốc khi sale thực sự áp dụng cho giá hiển thị
            // (variant "fixed" không theo sale sản phẩm).
            originalPriceFormatted = p.DisplayOriginalPrice.HasValue ? p.DisplayOriginalPrice.Value.ToString("N0") + "₫" : (string?)null,
            isOnSale = p.DisplayIsOnSale,
            discountPercentage = p.DisplayDiscountPercentage,
            hasVariants = p.Variants != null && p.Variants.Any(),
            imageUrl = p.ImageUrl,
            stock = p.EffectiveStock,
            url = Url.Action(nameof(Details), new { id = p.Id })
        }).ToList<object>();
        if (cache is not null)
            CatalogSuggestCache.SetIfCurrent(cache, catalogSnapshot, cacheKey, result, TimeSpan.FromMinutes(2));
        return Json(result);
    }

    // GET: Products/QuickView/5 (lightweight partial for modal)
    [HttpGet]
    public async Task<IActionResult> QuickView(int id, string? intent = null)
    {
        var product = await _db.Products
            .Include(p => p.Category)
            .Include(p => p.Reviews)
            .Include(p => p.Images.OrderBy(i => i.SortOrder))
            .Include(p => p.Variants.Where(v => v.IsActive))
            .FirstOrDefaultAsync(p => p.Id == id && p.IsActive);
        if (product is null) return NotFound();

        var approvedCount = product.Reviews.Count(r => r.IsApproved);
        var avg = approvedCount > 0 ? product.Reviews.Where(r => r.IsApproved).Average(r => r.Rating) : 0;
        ViewBag.AvgRating = avg;
        ViewBag.ReviewCount = approvedCount;
        ViewBag.Intent = string.Equals(intent, "buynow", StringComparison.OrdinalIgnoreCase)
            ? "buynow"
            : (string.Equals(intent, "add", StringComparison.OrdinalIgnoreCase) ? "add" : null);
        return PartialView("_QuickView", product);
    }

    // GET: Products/RecentlyViewed (JSON for AJAX)
    public async Task<IActionResult> RecentlyViewed()
    {
        var ids = GetRecentlyViewedIds();
        if (!ids.Any()) return Json(new List<object>());

        var products = await _db.Products
            .Where(p => p.IsActive && ids.Contains(p.Id))
            .Include(p => p.Variants.Where(v => v.IsActive))
            .ToListAsync();

        var result = products.OrderBy(p => ids.IndexOf(p.Id)).Select(p => new
        {
            id = p.Id,
            name = p.Name,
            price = p.Price,
            salePrice = p.SalePrice,
            // Giá hiển thị variant-aware + cờ sale đã tính theo biến thể (không quảng cáo giá ảo)
            displayPrice = p.DisplayPrice,
            originalPrice = p.DisplayOriginalPrice,
            isOnSale = p.DisplayIsOnSale,
            discountPercentage = p.DisplayDiscountPercentage,
            imageUrl = p.ImageUrl,
            // UTC rõ ràng (Kind=Utc → JSON có hậu tố Z) để FE parse đúng múi giờ
            saleEndDate = p.SaleEndDate.HasValue ? DateTime.SpecifyKind(p.SaleEndDate.Value, DateTimeKind.Utc) : (DateTime?)null
        });

        return Json(result);
    }

    // GET: Products/Variants/5 (JSON API for variant selection on Details page)
    [HttpGet]
    public async Task<IActionResult> Variants(int id)
    {
        var product = await _repo.GetByIdAsync(id);
        if (product is null || !product.IsActive) return NotFound(new { message = "Không tìm thấy sản phẩm." });

        var variants = await _db.ProductVariants
            .Where(v => v.ProductId == id && v.IsActive)
            .ToListAsync();

        var result = variants.Select(v =>
        {
            var effectivePrice = product.GetVariantEffectivePrice(v);
            var originalPrice = product.GetVariantOriginalPrice(v);
            var isOnSale = product.IsVariantOnSale(v);

            return new
            {
                id = v.Id,
                color = v.Color,
                optionName = v.OptionName,
                price = effectivePrice,
                priceType = v.PriceType,
                // Sale fields theo từng variant để Details cập nhật badge/giá gốc khi đổi variant
                originalPrice,
                isOnSale,
                discountPercentage = product.GetVariantDiscountPercentage(v),
                stock = v.Stock,
                sku = v.SKU,
                priceFormatted = effectivePrice.ToString("N0") + "₫"
            };
        });

        return Json(result);
    }

    // POST: Products/DeleteGalleryImage (AJAX)
    [HttpPost, ValidateAntiForgeryToken]
    [Authorize(Roles = "Admin,Manager")]
    public async Task<IActionResult> DeleteGalleryImage(int imageId)
    {
        var img = await _db.ProductImages.FindAsync(imageId);
        if (img is null) return Json(new { success = false });

        var fileUrl = img.ImageUrl;
        _db.ProductImages.Remove(img);
        await _db.SaveChangesAsync();
        CatalogSuggestCache.Invalidate(HttpContext);
        if (!string.IsNullOrEmpty(fileUrl))
            await DeleteFilesBestEffortAsync(new[] { fileUrl });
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

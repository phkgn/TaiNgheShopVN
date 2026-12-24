using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Core.Interfaces;
using TaiNgheVN.Core.Pricing;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Web.Services;

namespace TaiNgheVN.Web.Controllers;

public class CartController : Controller
{
    private readonly ICartService _cart;
    private readonly IProductRepository _productRepo;
    private readonly AppDbContext _db;

    public CartController(ICartService cart, IProductRepository productRepo, AppDbContext db)
    {
        _cart = cart;
        _productRepo = productRepo;
        _db = db;
    }

    // GET: Cart
    public async Task<IActionResult> Index()
    {
        var items = _cart.GetCart();
        var summaryService = CreateSummaryService();
        var membershipLevel = await summaryService.GetMembershipLevelAsync(User);
        var result = await summaryService.BuildAsync(items, membershipLevel);
        if (result.CouponCleared) TempData["Info"] = CartSummaryService.StaleCouponMessage;
        var summary = result.Summary;

        ViewBag.Total = summary.Subtotal;
        ViewBag.Summary = summary;
        ViewBag.MembershipDiscountPercent = summary.MembershipDiscountPercent;
        ViewBag.MembershipDiscountAmount = summary.MembershipDiscountAmount;
        ViewBag.CouponAmount = summary.CouponDiscountAmount;
        ViewBag.FinalTotal = summary.GoodsTotal;
        ViewBag.FreeShippingThreshold = MembershipHelper.GetFreeShippingThreshold(membershipLevel);
        ViewBag.CouponCode = summary.CouponCode;
        ViewBag.CouponDiscount = summary.CouponDiscountPercent;
        ViewBag.CouponMaxDiscount = summary.CouponMaxDiscountAmount;

        // Load available variants for each product in cart
        var productIds = items.Select(i => i.ProductId).Distinct().ToList();
        var variantsMap = new Dictionary<int, List<TaiNgheVN.Core.Entities.ProductVariant>>();
        if (productIds.Any())
        {
            var allVariants = await _db.ProductVariants
                .Include(v => v.Product)
                .Where(v => productIds.Contains(v.ProductId) && v.IsActive && v.Product.IsActive && v.Stock > 0)
                .ToListAsync();
            variantsMap = allVariants.GroupBy(v => v.ProductId)
                .ToDictionary(g => g.Key, g => g.ToList());
        }
        ViewBag.VariantsMap = variantsMap;
        var now = DateTime.UtcNow;
        ViewBag.AvailableCoupons = await _db.Coupons
            .Where(Coupon.IsUsableAt(now))
            .OrderByDescending(c => c.DiscountPercent).Take(5).ToListAsync();

        return View(items);
    }

    // GET: Cart/MiniCartJson — lightweight JSON for offcanvas (no HTML parse)
    [HttpGet]
    public IActionResult MiniCartJson()
    {
        return Json(BuildCartSummary());
    }

    private CartSummaryService CreateSummaryService()
        => new(_db, HttpContext.Session);

    private object BuildCartSummary()
    {
        var items = _cart.GetCart();
        var summaryService = CreateSummaryService();
        var membershipLevel = summaryService.GetMembershipLevel(User);
        var result = summaryService.Build(items, membershipLevel);
        if (result.CouponCleared) TempData["Info"] = CartSummaryService.StaleCouponMessage;
        return BuildCartJson(items, result.Summary, MembershipHelper.GetFreeShippingThreshold(membershipLevel));
    }

    private async Task<object> BuildCartSummaryAsync()
    {
        var items = _cart.GetCart();
        var summaryService = CreateSummaryService();
        var membershipLevel = await summaryService.GetMembershipLevelAsync(User);
        var result = await summaryService.BuildAsync(items, membershipLevel);
        if (result.CouponCleared) TempData["Info"] = CartSummaryService.StaleCouponMessage;
        return BuildCartJson(items, result.Summary, MembershipHelper.GetFreeShippingThreshold(membershipLevel));
    }

    private static object BuildCartJson(
        List<TaiNgheVN.Core.Models.CartItem> items,
        CartPricingSummary summary,
        long freeShippingThreshold = MembershipHelper.BronzeFreeShippingThreshold)
    {
        var finalTotal = summary.GoodsTotal;
        return new
        {
            success = true,
            items = items.Select(i => new
            {
                productId = i.ProductId,
                variantId = i.VariantId,
                productName = i.ProductName,
                variantInfo = i.VariantInfo,
                unitPrice = i.UnitPrice,
                unitPriceFormatted = i.UnitPrice.ToString("N0") + " ₫",
                quantity = i.Quantity,
                imageUrl = i.ImageUrl,
                subtotal = i.Subtotal,
                subtotalFormatted = i.Subtotal.ToString("N0") + " ₫"
            }).ToList(),
            itemCount = items.Sum(i => i.Quantity),
            subtotal = summary.Subtotal,
            subtotalFormatted = summary.Subtotal.ToString("N0") + " ₫",
            freeShippingThreshold,
            discountPercent = summary.MembershipDiscountPercent,
            discountAmount = summary.MembershipDiscountAmount,
            discountFormatted = summary.MembershipDiscountAmount.ToString("N0") + " ₫",
            membershipDiscountPercent = summary.MembershipDiscountPercent,
            membershipDiscountAmount = summary.MembershipDiscountAmount,
            membershipDiscountFormatted = summary.MembershipDiscountAmount.ToString("N0") + " ₫",
            couponCode = summary.CouponCode,
            couponDiscountPercent = summary.CouponDiscountPercent,
            couponMaxDiscount = summary.CouponMaxDiscountAmount,
            couponMaxDiscountAmount = summary.CouponMaxDiscountAmount,
            couponAmount = summary.CouponDiscountAmount,
            couponDiscountAmount = summary.CouponDiscountAmount,
            couponDiscountFormatted = summary.CouponDiscountAmount.ToString("N0") + " ₫",
            goodsTotal = summary.GoodsTotal,
            goodsTotalFormatted = summary.GoodsTotal.ToString("N0") + " ₫",
            shippingIncluded = false,
            finalTotal,
            finalTotalFormatted = finalTotal.ToString("N0") + " ₫"
        };
    }

    // Cart lines are keyed by (ProductId, VariantId) — unique index
    // (UserCartId, ProductId, VariantId) — so multiple variants of the same product
    // can coexist in one cart. Adding a variant only accumulates onto its own
    // (ProductId, VariantId) line in ICartService.AddItem; it never removes siblings.

    /// <summary>
    /// Kiểm tra lại mã giảm giá đang lưu trong session (còn active, chưa hết hạn,
    /// chưa hết lượt, đủ đơn tối thiểu). Nếu không còn hợp lệ thì xóa khỏi session.
    /// </summary>
    private async Task RevalidateSessionCouponAsync(long cartTotal)
    {
        var result = await CreateSummaryService().RevalidateSessionCouponAsync(cartTotal);
        if (result.Cleared) TempData["Info"] = CartSummaryService.StaleCouponMessage;
    }

    private static string InvalidUnitPriceMessage(Product product)
        => $"Giá sản phẩm \"{product.Name}\" không hợp lệ.";

    private const string InvalidQuantityMessage = "Số lượng phải là số nguyên lớn hơn 0.";

    private bool HasInvalidQuantity(int quantity)
        => quantity <= 0
           || (ModelState.TryGetValue(nameof(quantity), out var entry) && entry.Errors.Count > 0);

    private static (bool ok, string message, long unitPrice, string? variantInfo, int stock) ResolveLine(Product? product, int variantId)
    {
        // CartPricing.Resolve là SSOT: kiểm tra tồn tại sản phẩm/biến thể, bắt buộc chọn biến thể
        // khi sản phẩm có biến thể, và từ chối giá hiệu lực <= 0 (CurrentPrice cho sản phẩm không
        // biến thể, giá hiệu lực variant cho biến thể).
        var resolved = CartPricing.Resolve(product, variantId);
        if (!resolved.IsValid) return (false, resolved.Error ?? "Sản phẩm không hợp lệ.", 0, null, 0);
        return (true, "OK", resolved.UnitPrice, resolved.VariantInfo, resolved.AvailableStock);
    }

    private async Task<(bool ok, string message, long unitPrice, string? variantInfo, int stock)> ResolvePriceAsync(int productId, int variantId)
    {
        var product = await _productRepo.GetByIdAsync(productId);
        return ResolveLine(product, variantId);
    }

    // POST: Cart/AddJson (AJAX, returns JSON, keeps old Add for non-JS fallback)
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> AddJson(int productId, int variantId = 0, int quantity = 1)
    {
        if (HasInvalidQuantity(quantity))
            return BadRequest(new { success = false, message = InvalidQuantityMessage });
        var resolved = await ResolvePriceAsync(productId, variantId);
        if (!resolved.ok) return Json(new { success = false, message = resolved.message });
        var product = await _productRepo.GetByIdAsync(productId);
        var currentCart = _cart.GetCart();
        var existingQty = currentCart.FirstOrDefault(c => c.ProductId == productId && c.VariantId == variantId)?.Quantity ?? 0;
        // Dùng long để tránh tràn số nguyên (existingQty + int.MaxValue → số âm).
        if ((long)existingQty + quantity > resolved.stock)
            return Json(new { success = false, message = $"Không đủ hàng. Tồn kho: {resolved.stock}, trong giỏ: {existingQty}." });
        _cart.AddItem(productId, product!.Name, resolved.unitPrice, product.ImageUrl, quantity, variantId, resolved.variantInfo);
        var summary = await BuildCartSummaryAsync();
        return Json(new { success = true, message = "Đã thêm vào giỏ hàng.", cart = summary });
    }

    // POST: Cart/UpdateQuantityJson
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> UpdateQuantityJson(int productId, int quantity, int variantId = 0)
    {
        if (quantity <= 0)
        {
            _cart.RemoveItem(productId, variantId);
            return Json(new { success = true, message = "Đã xóa khỏi giỏ.", cart = await BuildCartSummaryAsync() });
        }
        var stockError = await CheckQuantityStockAsync(productId, variantId, quantity);
        if (stockError is not null)
            return Json(new { success = false, message = stockError });
        _cart.UpdateQuantity(productId, quantity, variantId);
        return Json(new { success = true, message = "Đã cập nhật số lượng.", cart = await BuildCartSummaryAsync() });
    }

    // Trả về thông báo lỗi nếu số lượng vượt tồn kho / biến thể không hợp lệ; null nếu ok.
    private async Task<string?> CheckQuantityStockAsync(int productId, int variantId, int quantity)
    {
        if (variantId > 0)
        {
            var variant = await _db.ProductVariants
                .Include(v => v.Product)
                .FirstOrDefaultAsync(v => v.Id == variantId && v.ProductId == productId);
            if (variant is null) return "Biến thể không tồn tại.";
            if (variant.Product is not null && !variant.Product.IsActive) return $"Sản phẩm \"{variant.Product.Name}\" đã ngừng kinh doanh.";
            if (!variant.IsActive) return "Biến thể đã ngừng kinh doanh.";
            if (quantity > variant.Stock) return $"Không đủ hàng. Tồn kho: {variant.Stock}.";
            return null;
        }
        var product = await _productRepo.GetByIdAsync(productId);
        if (product is null) return "Sản phẩm không tồn tại.";
        if (!product.IsActive) return $"Sản phẩm \"{product.Name}\" đã ngừng kinh doanh.";
        if (product.Variants.Count > 0) return "Vui lòng chọn biến thể sản phẩm.";
        if (quantity > product.Stock) return $"Không đủ hàng. Tồn kho: {product.Stock}.";
        return null;
    }

    // POST: Cart/RemoveJson
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> RemoveJson(int productId, int variantId = 0)
    {
        _cart.RemoveItem(productId, variantId);
        return Json(new { success = true, message = "Đã xóa sản phẩm.", cart = await BuildCartSummaryAsync() });
    }

    // POST: Cart/ClearJson
    [HttpPost, ValidateAntiForgeryToken]
    public IActionResult ClearJson()
    {
        _cart.ClearCart();
        CreateSummaryService().ClearSessionCoupon();
        return Json(new { success = true, message = "Đã xóa toàn bộ giỏ.", cart = BuildCartSummary() });
    }

    // POST: Cart/ApplyCouponJson
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> ApplyCouponJson(string code)
    {
        if (string.IsNullOrWhiteSpace(code))
            return Json(new { success = false, message = "Vui lòng nhập mã giảm giá." });
        var summaryService = CreateSummaryService();
        var total = _cart.GetTotal();
        var (coupon, error) = await summaryService.ResolveCouponAsync(code, total);
        if (coupon is null)
            return Json(new { success = false, message = error ?? CartSummaryService.InvalidCouponMessage });
        summaryService.SyncSessionCoupon(coupon);
        var capNote = coupon.MaxDiscountAmount > 0 ? $" (tối đa {coupon.MaxDiscountAmount:N0} ₫)" : "";
        return Json(new { success = true, message = $"Áp dụng mã \"{coupon.Code}\" thành công! Giảm {coupon.DiscountPercent}%{capNote}.", cart = await BuildCartSummaryAsync() });
    }

    // POST: Cart/RemoveCouponJson
    [HttpPost, ValidateAntiForgeryToken]
    public IActionResult RemoveCouponJson()
    {
        CreateSummaryService().ClearSessionCoupon();
        return Json(new { success = true, message = "Đã hủy mã giảm giá.", cart = BuildCartSummary() });
    }

    // POST: Cart/Add
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Add(int productId, int variantId = 0, int quantity = 1)
    {
        var product = await _productRepo.GetByIdAsync(productId);
        if (product is null)
        {
            TempData["Error"] = "Sản phẩm không tồn tại.";
            return RedirectToAction(nameof(Index));
        }
        if (!product.IsActive)
        {
            TempData["Error"] = $"Sản phẩm \"{product.Name}\" đã ngừng kinh doanh.";
            return RedirectToAction(nameof(Index));
        }

        if (HasInvalidQuantity(quantity))
        {
            TempData["Error"] = InvalidQuantityMessage;
            return RedirectBack();
        }

        var resolved = ResolveLine(product, variantId);
        if (!resolved.ok)
        {
            TempData["Error"] = resolved.message;
            // Sản phẩm có biến thể thì bắt buộc chọn biến thể (giữ điều hướng cũ về trang sản phẩm).
            if (variantId <= 0 && product.HasVariants)
                return RedirectToAction("Details", "Products", new { id = productId });
            return RedirectBack();
        }

        long unitPrice = resolved.unitPrice;
        string? variantInfo = resolved.variantInfo;
        int stockToCheck = resolved.stock;

        // Check stock (dùng long tránh tràn số) cho đúng dòng (ProductId, VariantId)
        var currentCart = _cart.GetCart();
        var existingQty = currentCart.FirstOrDefault(c => c.ProductId == productId && c.VariantId == variantId)?.Quantity ?? 0;
        if ((long)existingQty + quantity > stockToCheck)
        {
            TempData["Error"] = $"Không đủ hàng. Tồn kho: {stockToCheck}, trong giỏ: {existingQty}.";
            return RedirectBack();
        }

        _cart.AddItem(product.Id, product.Name, unitPrice, product.ImageUrl, quantity, variantId, variantInfo);
        await RevalidateSessionCouponAsync(_cart.GetTotal());
        var displayName = variantInfo != null ? $"{product.Name} ({variantInfo})" : product.Name;
        TempData["Success"] = $"Đã thêm \"{displayName}\" vào giỏ hàng.";
        return RedirectBack();
    }

    // POST: Cart/BuyNow - Add item and redirect to checkout
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> BuyNow(int productId, int variantId = 0, int quantity = 1)
    {
        var product = await _productRepo.GetByIdAsync(productId);
        if (product is null)
        {
            TempData["Error"] = "Sản phẩm không tồn tại.";
            return RedirectToAction("Details", "Products", new { id = productId });
        }

        if (HasInvalidQuantity(quantity))
        {
            TempData["Error"] = InvalidQuantityMessage;
            return RedirectToAction("Details", "Products", new { id = productId });
        }

        var resolved = ResolveLine(product, variantId);
        if (!resolved.ok)
        {
            TempData["Error"] = resolved.message;
            return RedirectToAction("Details", "Products", new { id = productId });
        }

        long unitPrice = resolved.unitPrice;
        string? variantInfo = resolved.variantInfo;
        int stockToCheck = resolved.stock;

        // Check stock (dùng long tránh tràn số) cho đúng dòng (ProductId, VariantId)
        var currentCart = _cart.GetCart();
        var existingQty = currentCart.FirstOrDefault(c => c.ProductId == productId && c.VariantId == variantId)?.Quantity ?? 0;
        if ((long)existingQty + quantity > stockToCheck)
        {
            TempData["Error"] = $"Không đủ hàng. Tồn kho: {stockToCheck}.";
            return RedirectToAction("Details", "Products", new { id = productId });
        }

        _cart.AddItem(product.Id, product.Name, unitPrice, product.ImageUrl, quantity, variantId, variantInfo);
        await RevalidateSessionCouponAsync(_cart.GetTotal());

        // Redirect to checkout instead of back
        return RedirectToAction("Index", "Checkout");
    }

    // POST: Cart/Remove
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Remove(int productId, int variantId = 0)
    {
        _cart.RemoveItem(productId, variantId);
        await RevalidateSessionCouponAsync(_cart.GetTotal());
        TempData["Success"] = "Đã xóa sản phẩm khỏi giỏ hàng.";
        return RedirectToAction(nameof(Index));
    }

    // POST: Cart/ChangeVariant
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> ChangeVariant(int productId, int oldVariantId, int newVariantId)
    {
        if (oldVariantId == newVariantId)
            return RedirectToAction(nameof(Index));

        var product = await _productRepo.GetByIdAsync(productId);
        if (product is null)
        {
            TempData["Error"] = "Sản phẩm không tồn tại.";
            return RedirectToAction(nameof(Index));
        }
        if (!product.IsActive)
        {
            TempData["Error"] = $"Sản phẩm \"{product.Name}\" đã ngừng kinh doanh.";
            return RedirectToAction(nameof(Index));
        }

        // Get original cart item to preserve quantity
        var cart = _cart.GetCart();
        var oldItem = cart.FirstOrDefault(c => c.ProductId == productId && c.VariantId == oldVariantId);
        if (oldItem is null)
        {
            TempData["Error"] = "Không tìm thấy sản phẩm trong giỏ.";
            return RedirectToAction(nameof(Index));
        }

        int quantity = oldItem.Quantity;

        if (newVariantId > 0)
        {
            // Switching to a variant
            var newVariant = await _db.ProductVariants
                .Include(v => v.Product)
                .FirstOrDefaultAsync(v => v.Id == newVariantId && v.ProductId == productId);
            if (newVariant is null)
            {
                TempData["Error"] = "Biến thể không tồn tại.";
                return RedirectToAction(nameof(Index));
            }
            if (!newVariant.IsActive)
            {
                TempData["Error"] = "Biến thể đã ngừng kinh doanh.";
                return RedirectToAction(nameof(Index));
            }

            long unitPrice = CartPricing.ResolveUnitPrice(product, newVariant);
            if (unitPrice <= 0)
            {
                TempData["Error"] = InvalidUnitPriceMessage(product);
                return RedirectToAction(nameof(Index));
            }

            // Check if new variant already exists in cart
            var existingNewItem = cart.FirstOrDefault(c => c.ProductId == productId && c.VariantId == newVariantId);
            int existingQty = existingNewItem?.Quantity ?? 0;

            if ((long)existingQty + quantity > newVariant.Stock)
            {
                TempData["Error"] = $"Không đủ hàng cho biến thể mới. Tồn kho: {newVariant.Stock}, trong giỏ: {existingQty}.";
                return RedirectToAction(nameof(Index));
            }

            string variantInfo = $"{newVariant.Color} - {newVariant.OptionName}";

            // Remove old, add new
            _cart.RemoveItem(productId, oldVariantId);
            _cart.AddItem(product.Id, product.Name, unitPrice, product.ImageUrl, quantity, newVariantId, variantInfo);

            TempData["Success"] = $"Đã đổi sang biến thể \"{variantInfo}\".";
        }
        else
        {
            // Switching to base product (no variant) — chỉ hợp lệ khi sản phẩm không có biến thể.
            if (await _db.ProductVariants.AnyAsync(v => v.ProductId == productId))
            {
                TempData["Error"] = "Vui lòng chọn biến thể sản phẩm.";
                return RedirectToAction(nameof(Index));
            }
            var basePrice = CartPricing.ResolveUnitPrice(product, null);
            if (basePrice <= 0)
            {
                TempData["Error"] = InvalidUnitPriceMessage(product);
                return RedirectToAction(nameof(Index));
            }
            if (quantity > product.Stock)
            {
                TempData["Error"] = $"Không đủ hàng. Tồn kho: {product.Stock}.";
                return RedirectToAction(nameof(Index));
            }

            _cart.RemoveItem(productId, oldVariantId);
            _cart.AddItem(productId, product.Name, basePrice, product.ImageUrl, quantity);

            TempData["Success"] = "Đã đổi về sản phẩm gốc (không có biến thể).";
        }

        await RevalidateSessionCouponAsync(_cart.GetTotal());
        return RedirectToAction(nameof(Index));
    }

    // POST: Cart/ChangeVariantJson
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> ChangeVariantJson(int productId, int oldVariantId, int newVariantId)
    {
        if (oldVariantId == newVariantId)
            return Json(new { success = true, message = "Không đổi.", merged = false, activeVariantId = newVariantId, cart = await BuildCartSummaryAsync() });
        var product = await _productRepo.GetByIdAsync(productId);
        if (product is null) return Json(new { success = false, message = "Sản phẩm không tồn tại." });
        if (!product.IsActive) return Json(new { success = false, message = $"Sản phẩm \"{product.Name}\" đã ngừng kinh doanh." });
        var cart = _cart.GetCart();
        var oldItem = cart.FirstOrDefault(c => c.ProductId == productId && c.VariantId == oldVariantId);
        if (oldItem is null) return Json(new { success = false, message = "Không tìm thấy sản phẩm trong giỏ." });
        int qty = oldItem.Quantity;
        bool merged = false;
        if (newVariantId > 0)
        {
            var nv = await _db.ProductVariants.Include(v => v.Product).FirstOrDefaultAsync(v => v.Id == newVariantId && v.ProductId == productId);
            if (nv is null) return Json(new { success = false, message = "Biến thể không tồn tại." });
            if (!nv.IsActive) return Json(new { success = false, message = "Biến thể đã ngừng kinh doanh." });
            long price = CartPricing.ResolveUnitPrice(product, nv);
            if (price <= 0) return Json(new { success = false, message = InvalidUnitPriceMessage(product) });
            var existingQty = cart.FirstOrDefault(c => c.ProductId == productId && c.VariantId == newVariantId)?.Quantity ?? 0;
            if ((long)existingQty + qty > nv.Stock)
                return Json(new { success = false, message = $"Không đủ hàng cho biến thể mới. Tồn kho: {nv.Stock}." });
            merged = existingQty > 0;
            _cart.RemoveItem(productId, oldVariantId);
            _cart.AddItem(productId, product.Name, price, product.ImageUrl, qty, newVariantId, $"{nv.Color} - {nv.OptionName}");
        }
        else
        {
            // Không cho đổi về "không biến thể" nếu sản phẩm có biến thể (tránh mua giá gốc/sale rẻ hơn).
            if (await _db.ProductVariants.AnyAsync(v => v.ProductId == productId))
                return Json(new { success = false, message = "Vui lòng chọn biến thể sản phẩm." });
            var basePrice = CartPricing.ResolveUnitPrice(product, null);
            if (basePrice <= 0) return Json(new { success = false, message = InvalidUnitPriceMessage(product) });
            if (qty > product.Stock) return Json(new { success = false, message = $"Không đủ hàng. Tồn kho: {product.Stock}." });
            merged = cart.Any(c => c.ProductId == productId && c.VariantId == 0);
            _cart.RemoveItem(productId, oldVariantId);
            _cart.AddItem(productId, product.Name, basePrice, product.ImageUrl, qty);
        }
        return Json(new { success = true, message = "Đã đổi biến thể.", merged, activeVariantId = newVariantId, cart = await BuildCartSummaryAsync() });
    }

    // POST: Cart/UpdateQuantity
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> UpdateQuantity(int productId, int quantity, int variantId = 0)
    {
        if (quantity <= 0)
        {
            _cart.RemoveItem(productId, variantId);
            await RevalidateSessionCouponAsync(_cart.GetTotal());
            return RedirectToAction(nameof(Index));
        }

        // Check stock for the specific variant or product
        var stockError = await CheckQuantityStockAsync(productId, variantId, quantity);
        if (stockError is not null)
        {
            TempData["Error"] = stockError;
            return RedirectToAction(nameof(Index));
        }

        _cart.UpdateQuantity(productId, quantity, variantId);
        await RevalidateSessionCouponAsync(_cart.GetTotal());
        return RedirectToAction(nameof(Index));
    }

    // POST: Cart/Clear
    [HttpPost, ValidateAntiForgeryToken]
    public IActionResult Clear()
    {
        _cart.ClearCart();
        CreateSummaryService().ClearSessionCoupon();
        TempData["Success"] = "Đã xóa toàn bộ giỏ hàng.";
        return RedirectToAction(nameof(Index));
    }

    // POST: Cart/ApplyCoupon
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> ApplyCoupon(string code)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            TempData["Error"] = "Vui lòng nhập mã giảm giá.";
            return RedirectToAction(nameof(Index));
        }

        var summaryService = CreateSummaryService();
        var cartTotal = _cart.GetTotal();
        var (coupon, error) = await summaryService.ResolveCouponAsync(code, cartTotal);
        if (coupon is null)
        {
            var message = error ?? CartSummaryService.InvalidCouponMessage;
            if (message.StartsWith("Đơn tối thiểu", StringComparison.Ordinal))
                message = message.Replace("Đơn tối thiểu", "Đơn hàng tối thiểu").Replace("để dùng mã này.", "để sử dụng mã này.");
            TempData["Error"] = message;
            return RedirectToAction(nameof(Index));
        }

        summaryService.SyncSessionCoupon(coupon);
        var capNote = coupon.MaxDiscountAmount > 0 ? $" (tối đa {coupon.MaxDiscountAmount:N0} ₫)" : "";
        TempData["Success"] = $"Áp dụng mã \"{coupon.Code}\" thành công! Giảm {coupon.DiscountPercent}%{capNote}.";
        return RedirectToAction(nameof(Index));
    }

    // POST: Cart/RemoveCoupon
    [HttpPost, ValidateAntiForgeryToken]
    public IActionResult RemoveCoupon()
    {
        CreateSummaryService().ClearSessionCoupon();
        TempData["Success"] = "Đã hủy mã giảm giá.";
        return RedirectToAction(nameof(Index));
    }

    private IActionResult RedirectBack()
        => this.SafeRedirectBack(nameof(Index), "Cart");
}

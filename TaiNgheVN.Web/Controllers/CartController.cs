using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TaiNgheVN.Core.Interfaces;
using TaiNgheVN.Infrastructure.Data;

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
        ViewBag.Total = _cart.GetTotal();
        ViewBag.CouponCode = HttpContext.Session.GetString("CouponCode");
        ViewBag.CouponDiscount = HttpContext.Session.GetInt32("CouponDiscount") ?? 0;

        // Load available variants for each product in cart
        var productIds = items.Select(i => i.ProductId).Distinct().ToList();
        var variantsMap = new Dictionary<int, List<TaiNgheVN.Core.Entities.ProductVariant>>();
        if (productIds.Any())
        {
            var allVariants = await _db.ProductVariants
                .Include(v => v.Product)
                .Where(v => productIds.Contains(v.ProductId) && v.Stock > 0)
                .ToListAsync();
            variantsMap = allVariants.GroupBy(v => v.ProductId)
                .ToDictionary(g => g.Key, g => g.ToList());
        }
        ViewBag.VariantsMap = variantsMap;
        var now = DateTime.UtcNow;
        ViewBag.AvailableCoupons = await _db.Coupons
            .Where(c => c.IsActive && (!c.ExpiryDate.HasValue || c.ExpiryDate > now) && (c.MaxUsage == 0 || c.TimesUsed < c.MaxUsage))
            .OrderByDescending(c => c.DiscountPercent).Take(5).ToListAsync();

        return View(items);
    }

    // GET: Cart/MiniCartJson — lightweight JSON for offcanvas (no HTML parse)
    [HttpGet]
    public IActionResult MiniCartJson()
    {
        return Json(BuildCartSummary());
    }

    private object BuildCartSummary()
    {
        var items = _cart.GetCart();
        var subtotal = _cart.GetTotal();
        var couponCode = HttpContext.Session.GetString("CouponCode");
        var couponPct = HttpContext.Session.GetInt32("CouponDiscount") ?? 0;
        var couponAmount = subtotal * couponPct / 100;
        var finalTotal = subtotal - couponAmount;
        if (finalTotal < 0) finalTotal = 0;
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
            subtotal,
            subtotalFormatted = subtotal.ToString("N0") + " ₫",
            couponCode,
            couponDiscountPercent = couponPct,
            couponAmount,
            finalTotal,
            finalTotalFormatted = finalTotal.ToString("N0") + " ₫"
        };
    }

    private async Task<(bool ok, string message, long unitPrice, string? variantInfo, int stock)> ResolvePriceAsync(int productId, int variantId)
    {
        var product = await _productRepo.GetByIdAsync(productId);
        if (product is null) return (false, "Sản phẩm không tồn tại.", 0, null, 0);
        if (variantId > 0)
        {
            var variant = await _db.ProductVariants.FirstOrDefaultAsync(v => v.Id == variantId && v.ProductId == productId);
            if (variant is null) return (false, "Biến thể không tồn tại.", 0, null, 0);
            long price = variant.PriceType switch
            {
                "base" => product.CurrentPrice,
                "extra" => product.CurrentPrice + variant.ExtraPrice,
                _ => variant.Price
            };
            return (true, "OK", price, $"{variant.Color} - {variant.OptionName}", variant.Stock);
        }
        return (true, "OK", product.CurrentPrice, null, product.Stock);
    }

    // POST: Cart/AddJson (AJAX, returns JSON, keeps old Add for non-JS fallback)
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> AddJson(int productId, int variantId = 0, int quantity = 1)
    {
        if (quantity <= 0) quantity = 1;
        var resolved = await ResolvePriceAsync(productId, variantId);
        if (!resolved.ok) return Json(new { success = false, message = resolved.message });
        var product = await _productRepo.GetByIdAsync(productId);
        var currentCart = _cart.GetCart();
        var existingQty = currentCart.FirstOrDefault(c => c.ProductId == productId && c.VariantId == variantId)?.Quantity ?? 0;
        if (existingQty + quantity > resolved.stock)
            return Json(new { success = false, message = $"Không đủ hàng. Tồn kho: {resolved.stock}, trong giỏ: {existingQty}." });
        _cart.AddItem(productId, product!.Name, resolved.unitPrice, product.ImageUrl, quantity, variantId, resolved.variantInfo);
        var summary = BuildCartSummary();
        return Json(new { success = true, message = "Đã thêm vào giỏ hàng.", cart = summary });
    }

    // POST: Cart/UpdateQuantityJson
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> UpdateQuantityJson(int productId, int quantity, int variantId = 0)
    {
        if (quantity <= 0)
        {
            _cart.RemoveItem(productId, variantId);
            return Json(new { success = true, message = "Đã xóa khỏi giỏ.", cart = BuildCartSummary() });
        }
        if (variantId > 0)
        {
            var variant = await _db.ProductVariants.FirstOrDefaultAsync(v => v.Id == variantId);
            if (variant is not null && quantity > variant.Stock)
                return Json(new { success = false, message = $"Không đủ hàng. Tồn kho: {variant.Stock}." });
        }
        else
        {
            var product = await _productRepo.GetByIdAsync(productId);
            if (product is not null && quantity > product.Stock)
                return Json(new { success = false, message = $"Không đủ hàng. Tồn kho: {product.Stock}." });
        }
        _cart.UpdateQuantity(productId, quantity, variantId);
        return Json(new { success = true, message = "Đã cập nhật số lượng.", cart = BuildCartSummary() });
    }

    // POST: Cart/RemoveJson
    [HttpPost, ValidateAntiForgeryToken]
    public IActionResult RemoveJson(int productId, int variantId = 0)
    {
        _cart.RemoveItem(productId, variantId);
        return Json(new { success = true, message = "Đã xóa sản phẩm.", cart = BuildCartSummary() });
    }

    // POST: Cart/ClearJson
    [HttpPost, ValidateAntiForgeryToken]
    public IActionResult ClearJson()
    {
        _cart.ClearCart();
        HttpContext.Session.Remove("CouponCode");
        HttpContext.Session.Remove("CouponDiscount");
        return Json(new { success = true, message = "Đã xóa toàn bộ giỏ.", cart = BuildCartSummary() });
    }

    // POST: Cart/ApplyCouponJson
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> ApplyCouponJson(string code)
    {
        if (string.IsNullOrWhiteSpace(code))
            return Json(new { success = false, message = "Vui lòng nhập mã giảm giá." });
        var coupon = await _db.Coupons.FirstOrDefaultAsync(c => c.Code == code.Trim().ToUpper());
        if (coupon is null) return Json(new { success = false, message = "Mã giảm giá không tồn tại." });
        if (!coupon.IsActive) return Json(new { success = false, message = "Mã giảm giá đã bị vô hiệu hóa." });
        if (coupon.ExpiryDate.HasValue && coupon.ExpiryDate <= DateTime.UtcNow)
            return Json(new { success = false, message = "Mã giảm giá đã hết hạn." });
        if (coupon.MaxUsage > 0 && coupon.TimesUsed >= coupon.MaxUsage)
            return Json(new { success = false, message = "Mã giảm giá đã hết lượt sử dụng." });
        var total = _cart.GetTotal();
        if (total < coupon.MinOrderAmount)
            return Json(new { success = false, message = $"Đơn tối thiểu {coupon.MinOrderAmount:N0} ₫ để dùng mã này." });
        HttpContext.Session.SetString("CouponCode", coupon.Code);
        HttpContext.Session.SetInt32("CouponDiscount", coupon.DiscountPercent);
        return Json(new { success = true, message = $"Áp dụng mã \"{coupon.Code}\" thành công! Giảm {coupon.DiscountPercent}%.", cart = BuildCartSummary() });
    }

    // POST: Cart/RemoveCouponJson
    [HttpPost, ValidateAntiForgeryToken]
    public IActionResult RemoveCouponJson()
    {
        HttpContext.Session.Remove("CouponCode");
        HttpContext.Session.Remove("CouponDiscount");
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

        if (quantity <= 0) quantity = 1;

        long unitPrice;
        string? variantInfo = null;
        int stockToCheck;

        if (variantId > 0)
        {
            // Load specific variant
            var variant = await _db.ProductVariants.FirstOrDefaultAsync(v => v.Id == variantId && v.ProductId == productId);
            if (variant is null)
            {
                TempData["Error"] = "Biến thể không tồn tại.";
                return RedirectBack();
            }

            // Calculate effective price based on PriceType
            unitPrice = variant.PriceType switch
            {
                "base" => product.CurrentPrice,
                "extra" => product.CurrentPrice + variant.ExtraPrice,
                _ => variant.Price // "fixed"
            };
            variantInfo = $"{variant.Color} - {variant.OptionName}";
            stockToCheck = variant.Stock;
        }
        else
        {
            unitPrice = product.CurrentPrice;
            stockToCheck = product.Stock;
        }

        // Check stock
        var currentCart = _cart.GetCart();
        var existingQty = currentCart.FirstOrDefault(c => c.ProductId == productId && c.VariantId == variantId)?.Quantity ?? 0;
        if (existingQty + quantity > stockToCheck)
        {
            TempData["Error"] = $"Không đủ hàng. Tồn kho: {stockToCheck}, trong giỏ: {existingQty}.";
            return RedirectBack();
        }

        _cart.AddItem(product.Id, product.Name, unitPrice, product.ImageUrl, quantity, variantId, variantInfo);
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

        if (quantity <= 0) quantity = 1;

        long unitPrice;
        string? variantInfo = null;
        int stockToCheck;

        if (variantId > 0)
        {
            var variant = await _db.ProductVariants.FirstOrDefaultAsync(v => v.Id == variantId && v.ProductId == productId);
            if (variant is null)
            {
                TempData["Error"] = "Biến thể không tồn tại.";
                return RedirectToAction("Details", "Products", new { id = productId });
            }

            unitPrice = variant.PriceType switch
            {
                "base" => product.CurrentPrice,
                "extra" => product.CurrentPrice + variant.ExtraPrice,
                _ => variant.Price
            };
            variantInfo = $"{variant.Color} - {variant.OptionName}";
            stockToCheck = variant.Stock;
        }
        else
        {
            unitPrice = product.CurrentPrice;
            stockToCheck = product.Stock;
        }

        // Check stock
        var currentCart = _cart.GetCart();
        var existingQty = currentCart.FirstOrDefault(c => c.ProductId == productId && c.VariantId == variantId)?.Quantity ?? 0;
        if (existingQty + quantity > stockToCheck)
        {
            TempData["Error"] = $"Không đủ hàng. Tồn kho: {stockToCheck}.";
            return RedirectToAction("Details", "Products", new { id = productId });
        }

        _cart.AddItem(product.Id, product.Name, unitPrice, product.ImageUrl, quantity, variantId, variantInfo);
        
        // Redirect to checkout instead of back
        return RedirectToAction("Index", "Checkout");
    }

    // POST: Cart/Remove
    [HttpPost, ValidateAntiForgeryToken]
    public IActionResult Remove(int productId, int variantId = 0)
    {
        _cart.RemoveItem(productId, variantId);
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

            // Check if new variant already exists in cart
            var existingNewItem = cart.FirstOrDefault(c => c.ProductId == productId && c.VariantId == newVariantId);
            int existingQty = existingNewItem?.Quantity ?? 0;

            if (existingQty + quantity > newVariant.Stock)
            {
                TempData["Error"] = $"Không đủ hàng cho biến thể mới. Tồn kho: {newVariant.Stock}, trong giỏ: {existingQty}.";
                return RedirectToAction(nameof(Index));
            }

            long unitPrice = newVariant.PriceType switch
            {
                "base" => product.CurrentPrice,
                "extra" => product.CurrentPrice + newVariant.ExtraPrice,
                _ => newVariant.Price
            };
            string variantInfo = $"{newVariant.Color} - {newVariant.OptionName}";

            // Remove old, add new
            _cart.RemoveItem(productId, oldVariantId);
            _cart.AddItem(product.Id, product.Name, unitPrice, product.ImageUrl, quantity, newVariantId, variantInfo);

            TempData["Success"] = $"Đã đổi sang biến thể \"{variantInfo}\".";
        }
        else
        {
            // Switching to base product (no variant)
            if (quantity > product.Stock)
            {
                TempData["Error"] = $"Không đủ hàng. Tồn kho: {product.Stock}.";
                return RedirectToAction(nameof(Index));
            }

            _cart.RemoveItem(productId, oldVariantId);
            _cart.AddItem(product.Id, product.Name, product.CurrentPrice, product.ImageUrl, quantity);

            TempData["Success"] = "Đã đổi về sản phẩm gốc (không có biến thể).";
        }

        return RedirectToAction(nameof(Index));
    }

    // POST: Cart/ChangeVariantJson
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> ChangeVariantJson(int productId, int oldVariantId, int newVariantId)
    {
        if (oldVariantId == newVariantId)
            return Json(new { success = true, message = "Không đổi.", cart = BuildCartSummary() });
        var product = await _productRepo.GetByIdAsync(productId);
        if (product is null) return Json(new { success = false, message = "Sản phẩm không tồn tại." });
        var cart = _cart.GetCart();
        var oldItem = cart.FirstOrDefault(c => c.ProductId == productId && c.VariantId == oldVariantId);
        if (oldItem is null) return Json(new { success = false, message = "Không tìm thấy sản phẩm trong giỏ." });
        int qty = oldItem.Quantity;
        if (newVariantId > 0)
        {
            var nv = await _db.ProductVariants.Include(v => v.Product).FirstOrDefaultAsync(v => v.Id == newVariantId && v.ProductId == productId);
            if (nv is null) return Json(new { success = false, message = "Biến thể không tồn tại." });
            var existingQty = cart.FirstOrDefault(c => c.ProductId == productId && c.VariantId == newVariantId)?.Quantity ?? 0;
            if (existingQty + qty > nv.Stock)
                return Json(new { success = false, message = $"Không đủ hàng cho biến thể mới. Tồn kho: {nv.Stock}." });
            long price = nv.PriceType switch { "base" => product.CurrentPrice, "extra" => product.CurrentPrice + nv.ExtraPrice, _ => nv.Price };
            _cart.RemoveItem(productId, oldVariantId);
            _cart.AddItem(productId, product.Name, price, product.ImageUrl, qty, newVariantId, $"{nv.Color} - {nv.OptionName}");
        }
        else
        {
            if (qty > product.Stock) return Json(new { success = false, message = $"Không đủ hàng. Tồn kho: {product.Stock}." });
            _cart.RemoveItem(productId, oldVariantId);
            _cart.AddItem(productId, product.Name, product.CurrentPrice, product.ImageUrl, qty);
        }
        return Json(new { success = true, message = "Đã đổi biến thể.", cart = BuildCartSummary() });
    }

    // POST: Cart/UpdateQuantity
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> UpdateQuantity(int productId, int quantity, int variantId = 0)
    {
        if (quantity <= 0)
        {
            _cart.RemoveItem(productId, variantId);
            return RedirectToAction(nameof(Index));
        }

        // Check stock for the specific variant or product
        if (variantId > 0)
        {
            var variant = await _db.ProductVariants.FirstOrDefaultAsync(v => v.Id == variantId);
            if (variant is not null && quantity > variant.Stock)
            {
                TempData["Error"] = $"Không đủ hàng. Tồn kho: {variant.Stock}.";
                return RedirectToAction(nameof(Index));
            }
        }
        else
        {
            var product = await _productRepo.GetByIdAsync(productId);
            if (product is not null && quantity > product.Stock)
            {
                TempData["Error"] = $"Không đủ hàng. Tồn kho: {product.Stock}.";
                return RedirectToAction(nameof(Index));
            }
        }

        _cart.UpdateQuantity(productId, quantity, variantId);
        return RedirectToAction(nameof(Index));
    }

    // POST: Cart/Clear
    [HttpPost, ValidateAntiForgeryToken]
    public IActionResult Clear()
    {
        _cart.ClearCart();
        HttpContext.Session.Remove("CouponCode");
        HttpContext.Session.Remove("CouponDiscount");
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

        var coupon = await _db.Coupons
            .FirstOrDefaultAsync(c => c.Code == code.Trim().ToUpper());

        if (coupon is null)
        {
            TempData["Error"] = "Mã giảm giá không tồn tại.";
            return RedirectToAction(nameof(Index));
        }

        if (!coupon.IsActive)
        {
            TempData["Error"] = "Mã giảm giá đã bị vô hiệu hóa.";
            return RedirectToAction(nameof(Index));
        }

        if (coupon.ExpiryDate.HasValue && coupon.ExpiryDate <= DateTime.UtcNow)
        {
            TempData["Error"] = "Mã giảm giá đã hết hạn.";
            return RedirectToAction(nameof(Index));
        }

        if (coupon.MaxUsage > 0 && coupon.TimesUsed >= coupon.MaxUsage)
        {
            TempData["Error"] = "Mã giảm giá đã hết lượt sử dụng.";
            return RedirectToAction(nameof(Index));
        }

        var cartTotal = _cart.GetTotal();
        if (cartTotal < coupon.MinOrderAmount)
        {
            TempData["Error"] = $"Đơn hàng tối thiểu {coupon.MinOrderAmount:N0} ₫ để sử dụng mã này.";
            return RedirectToAction(nameof(Index));
        }

        // Store coupon in session
        HttpContext.Session.SetString("CouponCode", coupon.Code);
        HttpContext.Session.SetInt32("CouponDiscount", coupon.DiscountPercent);
        TempData["Success"] = $"Áp dụng mã \"{coupon.Code}\" thành công! Giảm {coupon.DiscountPercent}%.";
        return RedirectToAction(nameof(Index));
    }

    // POST: Cart/RemoveCoupon
    [HttpPost, ValidateAntiForgeryToken]
    public IActionResult RemoveCoupon()
    {
        HttpContext.Session.Remove("CouponCode");
        HttpContext.Session.Remove("CouponDiscount");
        TempData["Success"] = "Đã hủy mã giảm giá.";
        return RedirectToAction(nameof(Index));
    }

    private IActionResult RedirectBack()
    {
        var referer = Request.Headers.Referer.ToString();
        if (!string.IsNullOrEmpty(referer) && Url.IsLocalUrl(new Uri(referer).PathAndQuery))
            return Redirect(referer);
        return RedirectToAction(nameof(Index));
    }
}

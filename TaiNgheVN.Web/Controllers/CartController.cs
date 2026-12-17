using System.Security.Claims;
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
        var cartTotal = _cart.GetTotal();
        await RevalidateSessionCouponAsync(cartTotal);
        ViewBag.Total = cartTotal;
        var freeShipThreshold = MembershipHelper.BronzeFreeShippingThreshold;
        if (User?.Identity?.IsAuthenticated == true)
        {
            var uid = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (!string.IsNullOrEmpty(uid))
            {
                var pts = await _db.Users.Where(u => u.Id == uid).Select(u => (int?)u.MembershipPoints).FirstOrDefaultAsync();
                if (pts.HasValue)
                {
                    freeShipThreshold = MembershipHelper.GetFreeShippingThreshold(MembershipHelper.GetLevel(pts.Value));
                }
            }
        }
        ViewBag.FreeShippingThreshold = freeShipThreshold;
        ViewBag.CouponCode = HttpContext.Session.GetString("CouponCode");
        ViewBag.CouponDiscount = HttpContext.Session.GetInt32("CouponDiscount") ?? 0;
        ViewBag.CouponMaxDiscount = long.TryParse(HttpContext.Session.GetString("CouponMaxDiscount"), out var maxDisc) ? maxDisc : 0L;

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
        var couponMax = long.TryParse(HttpContext.Session.GetString("CouponMaxDiscount"), out var maxDisc) ? maxDisc : 0L;
        var couponAmount = OrderMath.CouponDiscountAmount(subtotal, couponPct, couponMax);
        var finalTotal = OrderMath.GrandTotal(subtotal, 0, couponAmount);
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
            couponMaxDiscount = couponMax,
            couponAmount,
            finalTotal,
            finalTotalFormatted = finalTotal.ToString("N0") + " ₫"
        };
    }

    // The cart table has a unique (UserId, ProductId) constraint, so a product can
    // only sit in the cart with one variant at a time. Replacing the old variant
    // avoids a 500 when a customer adds another variant of the same product.
    // LƯU Ý: chỉ gọi sau khi đã kiểm tra tồn kho thành công (tránh xóa giỏ cũ khi add lỗi).
    private void RemoveConflictingVariant(int productId, int variantId)
    {
        var conflict = _cart.GetCart().FirstOrDefault(c => c.ProductId == productId && c.VariantId != variantId);
        if (conflict is not null)
        {
            _cart.RemoveItem(productId, conflict.VariantId);
        }
    }

    /// <summary>
    /// Kiểm tra lại mã giảm giá đang lưu trong session (còn active, chưa hết hạn,
    /// chưa hết lượt, đủ đơn tối thiểu). Nếu không còn hợp lệ thì xóa khỏi session.
    /// </summary>
    private async Task RevalidateSessionCouponAsync(long cartTotal)
    {
        var code = HttpContext.Session.GetString("CouponCode");
        if (string.IsNullOrWhiteSpace(code)) return;

        var coupon = await _db.Coupons.FirstOrDefaultAsync(c => c.Code == code);
        var valid = coupon is not null
            && coupon.IsActive
            && (!coupon.ExpiryDate.HasValue || coupon.ExpiryDate > DateTime.UtcNow)
            && (coupon.MaxUsage == 0 || coupon.TimesUsed < coupon.MaxUsage)
            && cartTotal >= coupon.MinOrderAmount;

        if (valid)
        {
            HttpContext.Session.SetInt32("CouponDiscount", coupon!.DiscountPercent);
            HttpContext.Session.SetString("CouponMaxDiscount", coupon.MaxDiscountAmount.ToString());
        }
        else
        {
            HttpContext.Session.Remove("CouponCode");
            HttpContext.Session.Remove("CouponDiscount");
            HttpContext.Session.Remove("CouponMaxDiscount");
            TempData["Info"] = "Mã giảm giá không còn hiệu lực và đã được hủy.";
        }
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
        // Sản phẩm có biến thể thì bắt buộc chọn biến thể; nếu không sẽ mua nhầm
        // giá/tồn kho của sản phẩm gốc (vd. giá sale thấp hơn giá biến thể).
        if (await _db.ProductVariants.AnyAsync(v => v.ProductId == productId))
            return (false, "Vui lòng chọn biến thể sản phẩm.", 0, null, 0);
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
        // Dùng long để tránh tràn số nguyên (existingQty + int.MaxValue → số âm).
        if ((long)existingQty + quantity > resolved.stock)
            return Json(new { success = false, message = $"Không đủ hàng. Tồn kho: {resolved.stock}, trong giỏ: {existingQty}." });
        // Chỉ thay thế biến thể cũ sau khi đã chắc chắn thêm được (không xóa giỏ khi lỗi).
        RemoveConflictingVariant(productId, variantId);
        _cart.AddItem(productId, product!.Name, resolved.unitPrice, product.ImageUrl, quantity, variantId, resolved.variantInfo);
        await RevalidateSessionCouponAsync(_cart.GetTotal());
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
            await RevalidateSessionCouponAsync(_cart.GetTotal());
            return Json(new { success = true, message = "Đã xóa khỏi giỏ.", cart = BuildCartSummary() });
        }
        var stockError = await CheckQuantityStockAsync(productId, variantId, quantity);
        if (stockError is not null)
            return Json(new { success = false, message = stockError });
        _cart.UpdateQuantity(productId, quantity, variantId);
        await RevalidateSessionCouponAsync(_cart.GetTotal());
        return Json(new { success = true, message = "Đã cập nhật số lượng.", cart = BuildCartSummary() });
    }

    // Trả về thông báo lỗi nếu số lượng vượt tồn kho / biến thể không hợp lệ; null nếu ok.
    private async Task<string?> CheckQuantityStockAsync(int productId, int variantId, int quantity)
    {
        if (variantId > 0)
        {
            var variant = await _db.ProductVariants.FirstOrDefaultAsync(v => v.Id == variantId && v.ProductId == productId);
            if (variant is null) return "Biến thể không tồn tại.";
            if (quantity > variant.Stock) return $"Không đủ hàng. Tồn kho: {variant.Stock}.";
            return null;
        }
        var product = await _productRepo.GetByIdAsync(productId);
        if (product is null) return "Sản phẩm không tồn tại.";
        if (product.Variants.Count > 0) return "Vui lòng chọn biến thể sản phẩm.";
        if (quantity > product.Stock) return $"Không đủ hàng. Tồn kho: {product.Stock}.";
        return null;
    }

    // POST: Cart/RemoveJson
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> RemoveJson(int productId, int variantId = 0)
    {
        _cart.RemoveItem(productId, variantId);
        await RevalidateSessionCouponAsync(_cart.GetTotal());
        return Json(new { success = true, message = "Đã xóa sản phẩm.", cart = BuildCartSummary() });
    }

    // POST: Cart/ClearJson
    [HttpPost, ValidateAntiForgeryToken]
    public IActionResult ClearJson()
    {
        _cart.ClearCart();
        HttpContext.Session.Remove("CouponCode");
        HttpContext.Session.Remove("CouponDiscount");
        HttpContext.Session.Remove("CouponMaxDiscount");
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
        HttpContext.Session.SetString("CouponMaxDiscount", coupon.MaxDiscountAmount.ToString());
        var capNote = coupon.MaxDiscountAmount > 0 ? $" (tối đa {coupon.MaxDiscountAmount:N0} ₫)" : "";
        return Json(new { success = true, message = $"Áp dụng mã \"{coupon.Code}\" thành công! Giảm {coupon.DiscountPercent}%{capNote}.", cart = BuildCartSummary() });
    }

    // POST: Cart/RemoveCouponJson
    [HttpPost, ValidateAntiForgeryToken]
    public IActionResult RemoveCouponJson()
    {
        HttpContext.Session.Remove("CouponCode");
        HttpContext.Session.Remove("CouponDiscount");
        HttpContext.Session.Remove("CouponMaxDiscount");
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

        // Sản phẩm có biến thể thì bắt buộc chọn biến thể (tránh mua nhầm giá/tồn kho gốc).
        if (variantId <= 0 && await _db.ProductVariants.AnyAsync(v => v.ProductId == productId))
        {
            TempData["Error"] = "Vui lòng chọn biến thể sản phẩm.";
            return RedirectToAction("Details", "Products", new { id = productId });
        }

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

        // Check stock (dùng long tránh tràn số) TRƯỚC khi xóa biến thể cũ khỏi giỏ
        var currentCart = _cart.GetCart();
        var existingQty = currentCart.FirstOrDefault(c => c.ProductId == productId && c.VariantId == variantId)?.Quantity ?? 0;
        if ((long)existingQty + quantity > stockToCheck)
        {
            TempData["Error"] = $"Không đủ hàng. Tồn kho: {stockToCheck}, trong giỏ: {existingQty}.";
            return RedirectBack();
        }
        RemoveConflictingVariant(productId, variantId);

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

        if (quantity <= 0) quantity = 1;

        // Sản phẩm có biến thể thì bắt buộc chọn biến thể (tránh mua nhầm giá/tồn kho gốc).
        if (variantId <= 0 && await _db.ProductVariants.AnyAsync(v => v.ProductId == productId))
        {
            TempData["Error"] = "Vui lòng chọn biến thể sản phẩm.";
            return RedirectToAction("Details", "Products", new { id = productId });
        }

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

        // Check stock (dùng long tránh tràn số) TRƯỚC khi xóa biến thể cũ khỏi giỏ
        var currentCart = _cart.GetCart();
        var existingQty = currentCart.FirstOrDefault(c => c.ProductId == productId && c.VariantId == variantId)?.Quantity ?? 0;
        if ((long)existingQty + quantity > stockToCheck)
        {
            TempData["Error"] = $"Không đủ hàng. Tồn kho: {stockToCheck}.";
            return RedirectToAction("Details", "Products", new { id = productId });
        }
        RemoveConflictingVariant(productId, variantId);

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

            if ((long)existingQty + quantity > newVariant.Stock)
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
            // Switching to base product (no variant) — chỉ hợp lệ khi sản phẩm không có biến thể.
            if (await _db.ProductVariants.AnyAsync(v => v.ProductId == productId))
            {
                TempData["Error"] = "Vui lòng chọn biến thể sản phẩm.";
                return RedirectToAction(nameof(Index));
            }
            if (quantity > product.Stock)
            {
                TempData["Error"] = $"Không đủ hàng. Tồn kho: {product.Stock}.";
                return RedirectToAction(nameof(Index));
            }

            _cart.RemoveItem(productId, oldVariantId);
            _cart.AddItem(productId, product.Name, product.CurrentPrice, product.ImageUrl, quantity);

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
            if ((long)existingQty + qty > nv.Stock)
                return Json(new { success = false, message = $"Không đủ hàng cho biến thể mới. Tồn kho: {nv.Stock}." });
            long price = nv.PriceType switch { "base" => product.CurrentPrice, "extra" => product.CurrentPrice + nv.ExtraPrice, _ => nv.Price };
            _cart.RemoveItem(productId, oldVariantId);
            _cart.AddItem(productId, product.Name, price, product.ImageUrl, qty, newVariantId, $"{nv.Color} - {nv.OptionName}");
        }
        else
        {
            // Không cho đổi về "không biến thể" nếu sản phẩm có biến thể (tránh mua giá gốc/sale rẻ hơn).
            if (await _db.ProductVariants.AnyAsync(v => v.ProductId == productId))
                return Json(new { success = false, message = "Vui lòng chọn biến thể sản phẩm." });
            if (qty > product.Stock) return Json(new { success = false, message = $"Không đủ hàng. Tồn kho: {product.Stock}." });
            _cart.RemoveItem(productId, oldVariantId);
            _cart.AddItem(productId, product.Name, product.CurrentPrice, product.ImageUrl, qty);
        }
        await RevalidateSessionCouponAsync(_cart.GetTotal());
        return Json(new { success = true, message = "Đã đổi biến thể.", cart = BuildCartSummary() });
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
        HttpContext.Session.Remove("CouponCode");
        HttpContext.Session.Remove("CouponDiscount");
        HttpContext.Session.Remove("CouponMaxDiscount");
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
        HttpContext.Session.SetString("CouponMaxDiscount", coupon.MaxDiscountAmount.ToString());
        var capNote = coupon.MaxDiscountAmount > 0 ? $" (tối đa {coupon.MaxDiscountAmount:N0} ₫)" : "";
        TempData["Success"] = $"Áp dụng mã \"{coupon.Code}\" thành công! Giảm {coupon.DiscountPercent}%{capNote}.";
        return RedirectToAction(nameof(Index));
    }

    // POST: Cart/RemoveCoupon
    [HttpPost, ValidateAntiForgeryToken]
    public IActionResult RemoveCoupon()
    {
        HttpContext.Session.Remove("CouponCode");
        HttpContext.Session.Remove("CouponDiscount");
        HttpContext.Session.Remove("CouponMaxDiscount");
        TempData["Success"] = "Đã hủy mã giảm giá.";
        return RedirectToAction(nameof(Index));
    }

    private IActionResult RedirectBack()
        => this.SafeRedirectBack(nameof(Index), "Cart");
}

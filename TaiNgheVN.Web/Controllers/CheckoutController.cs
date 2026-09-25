using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Core.Interfaces;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Web.Hubs;
using TaiNgheVN.Web.Models;

namespace TaiNgheVN.Web.Controllers;

[Authorize]
public class CheckoutController : Controller
{
    private readonly IProductRepository _productRepo;
    private readonly IOrderRepository _orderRepo;
    private readonly ICartService _cart;
    private readonly AppDbContext _db;
    private readonly UserManager<AppUser> _userManager;
    private readonly Core.Interfaces.IEmailSender _emailSender;
    private readonly IHubContext<AdminHub> _adminHub;

    public CheckoutController(
        IProductRepository productRepo,
        IOrderRepository orderRepo,
        ICartService cart,
        AppDbContext db,
        UserManager<AppUser> userManager,
        Core.Interfaces.IEmailSender emailSender,
        IHubContext<AdminHub> adminHub)
    {
        _productRepo = productRepo;
        _orderRepo = orderRepo;
        _cart = cart;
        _db = db;
        _userManager = userManager;
        _emailSender = emailSender;
        _adminHub = adminHub;
    }

    // GET: Checkout — Review Cart + Shipping + Payment form
    public async Task<IActionResult> Index()
    {
        var items = _cart.GetCart();
        if (items.Count == 0)
        {
            TempData["Error"] = "Giỏ hàng trống. Vui lòng thêm sản phẩm trước khi đặt hàng.";
            return RedirectToAction("Index", "Cart");
        }

        var user = await _userManager.GetUserAsync(User);
        var discountPercent = user?.DiscountPercent ?? 0;
        var subtotal = items.Sum(i => i.Subtotal);
        var membershipDiscountAmount = subtotal * discountPercent / 100;

        // Coupon from session
        var couponCode = HttpContext.Session.GetString("CouponCode");
        var couponDiscountPercent = HttpContext.Session.GetInt32("CouponDiscount") ?? 0;
        var couponDiscountAmount = subtotal * couponDiscountPercent / 100;

        var grandTotal = subtotal - membershipDiscountAmount - couponDiscountAmount;
        if (grandTotal < 0) grandTotal = 0;

        var vm = new CheckoutViewModel
        {
            Items = items,
            Subtotal = subtotal,
            DiscountPercent = discountPercent,
            DiscountAmount = membershipDiscountAmount,
            CouponCode = couponCode,
            CouponDiscountPercent = couponDiscountPercent,
            CouponDiscountAmount = couponDiscountAmount,
            GrandTotal = grandTotal,
            MembershipLevel = user is not null ? MembershipHelper.GetDisplayName(user.MembershipLevel) : null,
            MembershipBadgeClass = user is not null ? MembershipHelper.GetBadgeClass(user.MembershipLevel) : null,
            // Auto-fill shipping from user profile
            ShippingName = user?.FullName ?? string.Empty,
            ShippingAddress = user?.Address ?? string.Empty,
            ShippingPhone = user?.PhoneNumber ?? string.Empty,
            PaymentMethod = PaymentMethod.COD
        };

        return View(vm);
    }

    // POST: Checkout/PlaceOrder
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> PlaceOrder(CheckoutViewModel vm)
    {
        var items = _cart.GetCart();
        if (items.Count == 0)
        {
            TempData["Error"] = "Giỏ hàng trống.";
            return RedirectToAction("Index", "Cart");
        }

        // Re-populate read-only fields for re-display on validation failure
        var user = await _userManager.GetUserAsync(User);
        if (user is null) return RedirectToAction("Login", "Account");

        var discountPercent = user.DiscountPercent;
        var subtotal = items.Sum(i => i.Subtotal);
        var membershipDiscountAmount = subtotal * discountPercent / 100;

        // Coupon from session
        var couponCode = HttpContext.Session.GetString("CouponCode");
        var couponDiscountPercent = HttpContext.Session.GetInt32("CouponDiscount") ?? 0;
        var couponDiscountAmount = subtotal * couponDiscountPercent / 100;

        var grandTotal = subtotal - membershipDiscountAmount - couponDiscountAmount;
        if (grandTotal < 0) grandTotal = 0;

        vm.Items = items;
        vm.Subtotal = subtotal;
        vm.DiscountPercent = discountPercent;
        vm.DiscountAmount = membershipDiscountAmount;
        vm.CouponCode = couponCode;
        vm.CouponDiscountPercent = couponDiscountPercent;
        vm.CouponDiscountAmount = couponDiscountAmount;
        vm.GrandTotal = grandTotal;
        vm.MembershipLevel = MembershipHelper.GetDisplayName(user.MembershipLevel);
        vm.MembershipBadgeClass = MembershipHelper.GetBadgeClass(user.MembershipLevel);

        // Validate only shipping + payment fields
        if (!ModelState.IsValid)
        {
            return View(nameof(Index), vm);
        }

        // ---- Validate stock for every item ----
        var orderItems = new List<OrderItem>();
        var productsToUpdate = new List<(Product product, int qty, int variantId)>();

        foreach (var cartItem in items)
        {
            var product = await _db.Products.Include(p => p.Variants).FirstOrDefaultAsync(p => p.Id == cartItem.ProductId);
            if (product is null)
            {
                TempData["Error"] = $"Sản phẩm \"{cartItem.ProductName}\" không còn tồn tại.";
                return View(nameof(Index), vm);
            }

            // Check variant stock or product stock
            if (cartItem.VariantId > 0)
            {
                var variant = product.Variants.FirstOrDefault(v => v.Id == cartItem.VariantId);
                if (variant is null || variant.Stock < cartItem.Quantity)
                {
                    var available = variant?.Stock ?? 0;
                    TempData["Error"] = $"\"{product.Name} ({cartItem.VariantInfo})\" không đủ hàng. Tồn kho: {available}.";
                    return View(nameof(Index), vm);
                }
            }
            else if (product.Stock < cartItem.Quantity)
            {
                TempData["Error"] = $"\"{product.Name}\" không đủ hàng. Tồn kho: {product.Stock}.";
                return View(nameof(Index), vm);
            }

            productsToUpdate.Add((product, cartItem.Quantity, cartItem.VariantId));
            orderItems.Add(new OrderItem
            {
                ProductId = product.Id,
                VariantId = cartItem.VariantId,
                VariantInfo = cartItem.VariantInfo,
                Quantity = cartItem.Quantity,
                UnitPrice = cartItem.UnitPrice
            });
        }

        // Calculate points earned: 1 point per 10,000 VND
        var pointsEarned = (int)(grandTotal / 10_000);

        var order = new Order
        {
            OrderDate = DateTime.UtcNow,
            Status = OrderStatus.Pending,
            Total = subtotal,
            DiscountedTotal = grandTotal,
            DiscountPercent = discountPercent,
            CouponCode = couponCode,
            CouponDiscountPercent = couponDiscountPercent,
            PointsEarned = pointsEarned,
            UserId = user.Id,
            ShippingName = vm.ShippingName,
            ShippingAddress = vm.ShippingAddress,
            ShippingPhone = vm.ShippingPhone,
            PaymentMethod = vm.PaymentMethod,
            OrderItems = orderItems
        };

        // ---- Atomic stock update inside a transaction ----
        await using var transaction = await _db.Database.BeginTransactionAsync();
        try
        {
            // Re-check stock after building order & deduct from variant + sync product stock
            foreach (var (product, qty, variantId) in productsToUpdate)
            {
                // Reload product with variants
                await _db.Entry(product).ReloadAsync();
                await _db.Entry(product).Collection(p => p.Variants).LoadAsync();

                if (variantId > 0)
                {
                    var variant = product.Variants.FirstOrDefault(v => v.Id == variantId);
                    if (variant is null || variant.Stock < qty)
                    {
                        await transaction.RollbackAsync();
                        TempData["Error"] = $"\"{product.Name}\" đã hết hàng trong lúc xử lý. Vui lòng thử lại.";
                        return View(nameof(Index), vm);
                    }
                    variant.Stock -= qty;
                    // Sync product total stock = sum of all variant stocks
                    product.Stock = product.Variants.Sum(v => v.Stock);
                }
                else
                {
                    if (product.Stock < qty)
                    {
                        await transaction.RollbackAsync();
                        TempData["Error"] = $"\"{product.Name}\" đã hết hàng trong lúc xử lý. Vui lòng thử lại.";
                        return View(nameof(Index), vm);
                    }
                    product.Stock -= qty;
                }
            }

            order.Status = OrderStatus.Confirmed;

            // Award membership points
            user.MembershipPoints += pointsEarned;
            await _userManager.UpdateAsync(user);

            // Increment coupon usage
            if (!string.IsNullOrEmpty(couponCode))
            {
                var coupon = await _db.Coupons.FirstOrDefaultAsync(c => c.Code == couponCode);
                if (coupon is not null)
                {
                    coupon.TimesUsed++;
                }
            }

            await _orderRepo.AddAsync(order);
            await _db.SaveChangesAsync();
            await transaction.CommitAsync();
        }
        catch
        {
            await transaction.RollbackAsync();
            TempData["Error"] = "Đã xảy ra lỗi khi xử lý đơn hàng. Vui lòng thử lại.";
            return View(nameof(Index), vm);
        }

        // Clear cart & coupon after successful order
        _cart.ClearCart();
        HttpContext.Session.Remove("CouponCode");
        HttpContext.Session.Remove("CouponDiscount");

        // Notify admin via SignalR
        try
        {
            var notification = new
            {
                orderId = order.Id,
                customerName = vm.ShippingName,
                total = grandTotal,
                totalFormatted = grandTotal.ToString("N0") + " ₫",
                itemCount = orderItems.Count,
                paymentMethod = vm.PaymentMethod.ToString(),
                time = DateTime.Now.ToString("HH:mm dd/MM")
            };
            
            await _adminHub.Clients.Group("Admins").SendAsync("NewOrder", notification);
            Console.WriteLine($"[SignalR] Notification sent for order #{order.Id}");
        }
        catch (Exception ex)
        {
            // Log but don't fail the order
            Console.WriteLine($"[SignalR ERROR] Notification failed: {ex.Message}");
            Console.WriteLine($"[SignalR ERROR] Stack trace: {ex.StackTrace}");
        }

        // Send order confirmation email (saved to file in dev)
        var itemsHtml = string.Join("", orderItems.Select(oi =>
        {
            var cartMatch = items.FirstOrDefault(i => i.ProductId == oi.ProductId && i.VariantId == oi.VariantId);
            var name = cartMatch?.ProductName ?? "SP";
            var variantLabel = !string.IsNullOrEmpty(oi.VariantInfo) ? $" <small>({oi.VariantInfo})</small>" : "";
            return $"<tr><td>{name}{variantLabel}</td><td align='center'>{oi.Quantity}</td><td align='right'>{oi.UnitPrice:N0} ₫</td></tr>";
        }));
        var emailHtml = $"""
        <h2>Xác nhận đơn hàng #{order.Id}</h2>
        <p>Xin chào <strong>{vm.ShippingName}</strong>,</p>
        <p>Đơn hàng của bạn đã được đặt thành công!</p>
        <table border="1" cellpadding="8" cellspacing="0" style="border-collapse:collapse; width:100%;">
            <tr style="background:#f0f0f0;"><th>Sản phẩm</th><th>SL</th><th>Đơn giá</th></tr>
            {itemsHtml}
        </table>
        <p><strong>Tạm tính:</strong> {subtotal:N0} ₫</p>
        <p><strong>Tổng thanh toán:</strong> {grandTotal:N0} ₫</p>
        <p><strong>Thanh toán:</strong> {(vm.PaymentMethod == PaymentMethod.COD ? "COD" : "Chuyển khoản")}</p>
        <p>Giao đến: {vm.ShippingAddress} — SĐT: {vm.ShippingPhone}</p>
        <hr/><p style="color:#888; font-size:12px;">TaiNgheVN — Email tự động, vui lòng không trả lời.</p>
        """;
        await _emailSender.SendEmailAsync(user.Email!, $"Đơn hàng #{order.Id} đã được xác nhận", emailHtml);

        // BankTransfer → redirect to simulated bank payment page
        if (vm.PaymentMethod == PaymentMethod.BankTransfer)
        {
            var callbackUrl = Url.Action("PaymentCallback", "Checkout", new { orderId = order.Id }, Request.Scheme);
            return RedirectToAction("BankGateway", "PaymentSimulator",
                new { orderId = order.Id, amount = grandTotal, returnUrl = callbackUrl });
        }

        return RedirectToAction(nameof(Success), new { orderId = order.Id });
    }

    // GET: Checkout/PaymentCallback?orderId=1&status=Success&txnId=...
    public IActionResult PaymentCallback(int orderId, string status, string? txnId)
    {
        if (status == "Success")
        {
            TempData["Success"] = $"Thanh toán thành công! Mã giao dịch: {txnId}";
            return RedirectToAction(nameof(Success), new { orderId });
        }

        TempData["Error"] = "Thanh toán bị huỷ hoặc thất bại. Đơn hàng đã được tạo, bạn có thể thanh toán lại.";
        return RedirectToAction(nameof(Success), new { orderId });
    }

    // GET: Checkout/Success?orderId=1
    public async Task<IActionResult> Success(int orderId)
    {
        var order = await _orderRepo.GetByIdWithItemsAsync(orderId);
        if (order is null) return NotFound();

        // Ensure user can only see their own order
        var user = await _userManager.GetUserAsync(User);
        if (user is null || order.UserId != user.Id)
            return Forbid();

        ViewBag.PointsEarned = order.PointsEarned;
        ViewBag.NewMembershipLevel = MembershipHelper.GetDisplayName(user.MembershipLevel);
        ViewBag.TotalPoints = user.MembershipPoints;
        return View(order);
    }
}

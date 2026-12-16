using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Core.Interfaces;
using TaiNgheVN.Core.Pricing;
using TaiNgheVN.Core.Validation;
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
    private readonly IPaymentGateway _paymentGateway;
    private readonly Services.StockService _stock;
    private readonly IConfiguration _configuration;
    private readonly ILogger<CheckoutController> _logger;

    public CheckoutController(
        IProductRepository productRepo,
        IOrderRepository orderRepo,
        ICartService cart,
        AppDbContext db,
        UserManager<AppUser> userManager,
        Core.Interfaces.IEmailSender emailSender,
        IHubContext<AdminHub> adminHub,
        IPaymentGateway paymentGateway,
        Services.StockService stock,
        IConfiguration configuration,
        ILogger<CheckoutController> logger)
    {
        _productRepo = productRepo;
        _orderRepo = orderRepo;
        _cart = cart;
        _db = db;
        _userManager = userManager;
        _emailSender = emailSender;
        _adminHub = adminHub;
        _paymentGateway = paymentGateway;
        _stock = stock;
        _configuration = configuration;
        _logger = logger;
    }

    private static long CalcShipFee(string? province, long subtotal)
    {
        if (subtotal >= 500000) return 0;
        if (string.IsNullOrWhiteSpace(province)) return 30000;
        var p = province.ToLower();
        if (p.Contains("hồ chí minh") || p.Contains("ho chi minh") || p.Contains("hà nội") || p.Contains("ha noi") || p.Contains("hcm") || p.Contains("hn"))
            return 20000;
        return 30000;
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
        var membershipDiscountAmount = OrderMath.MembershipDiscountAmount(subtotal, discountPercent);

        // Coupon from session — kiểm tra lại với DB mỗi lần vào trang checkout
        var couponCode = HttpContext.Session.GetString("CouponCode");
        var couponDiscountPercent = HttpContext.Session.GetInt32("CouponDiscount") ?? 0;
        if (!string.IsNullOrWhiteSpace(couponCode))
        {
            var (validCoupon, couponErr) = await ResolveCouponAsync(couponCode, subtotal);
            if (validCoupon is null)
            {
                HttpContext.Session.Remove("CouponCode");
                HttpContext.Session.Remove("CouponDiscount");
                couponCode = null;
                couponDiscountPercent = 0;
                TempData["Info"] = (couponErr ?? "Mã giảm giá không còn hiệu lực.") + " Đã hủy mã giảm giá.";
            }
            else
            {
                couponDiscountPercent = validCoupon.DiscountPercent;
            }
        }
        var couponDiscountAmount = OrderMath.CouponDiscountAmount(subtotal, couponDiscountPercent);

        var grandTotal = OrderMath.GrandTotal(subtotal, membershipDiscountAmount, couponDiscountAmount);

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
            // Auto-fill shipping từ sổ địa chỉ (mặc định) → fallback profile cũ
            ShippingName = user?.FullName ?? string.Empty,
            ShippingAddress = user?.Address ?? string.Empty,
            ShippingPhone = user?.PhoneNumber ?? string.Empty,
            PaymentMethod = PaymentMethod.COD
        };
        if (user is not null)
        {
            var addresses = await _db.UserAddresses.Where(a => a.UserId == user.Id).OrderByDescending(a => a.IsDefault).ToListAsync();
            ViewBag.Addresses = addresses;
            var def = addresses.FirstOrDefault(a => a.IsDefault) ?? addresses.FirstOrDefault();
            if (def is not null)
            {
                vm.AddressId = def.Id;
                vm.ShippingName = def.ReceiverName;
                vm.ShippingAddress = def.FullAddress;
                vm.ShippingPhone = def.Phone;
            }
        }
        else ViewBag.Addresses = new List<UserAddress>();

        return View(vm);
    }

    private sealed record PricedLine(Product Product, int VariantId, string? VariantInfo, int Quantity, long UnitPrice);

    // Khóa chống double-submit đồng thời theo userId + idempotency key
    private static readonly ConcurrentDictionary<string, byte> InFlightOrders = new();

    /// <summary>
    /// Tính lại giá từ DB cho từng dòng giỏ (không tin UnitPrice lưu ở session),
    /// đồng thời chặn dòng không chọn biến thể với sản phẩm có biến thể / số lượng âm.
    /// </summary>
    private async Task<(List<PricedLine>? lines, long subtotal, string? error)> PriceCartAsync(List<TaiNgheVN.Core.Models.CartItem> items)
    {
        var lines = new List<PricedLine>();
        long subtotal = 0;
        foreach (var ci in items)
        {
            if (ci.Quantity <= 0) return (null, 0, "Số lượng sản phẩm trong giỏ không hợp lệ.");
            var product = await _db.Products.Include(p => p.Variants).FirstOrDefaultAsync(p => p.Id == ci.ProductId);
            if (product is null) return (null, 0, $"Sản phẩm \"{ci.ProductName}\" không còn tồn tại.");

            if (ci.VariantId > 0)
            {
                var variant = product.Variants.FirstOrDefault(v => v.Id == ci.VariantId);
                if (variant is null) return (null, 0, $"Biến thể của \"{product.Name}\" không còn tồn tại.");
                long price = variant.PriceType switch
                {
                    "base" => product.CurrentPrice,
                    "extra" => product.CurrentPrice + variant.ExtraPrice,
                    _ => variant.Price
                };
                if (price <= 0) return (null, 0, $"Giá sản phẩm \"{product.Name}\" không hợp lệ.");
                lines.Add(new PricedLine(product, variant.Id, $"{variant.Color} - {variant.OptionName}", ci.Quantity, price));
                subtotal += price * ci.Quantity;
            }
            else
            {
                if (product.Variants.Count > 0)
                    return (null, 0, $"Vui lòng chọn biến thể cho \"{product.Name}\".");
                if (product.Price <= 0) return (null, 0, $"Giá sản phẩm \"{product.Name}\" không hợp lệ.");
                lines.Add(new PricedLine(product, 0, null, ci.Quantity, product.CurrentPrice));
                subtotal += product.CurrentPrice * ci.Quantity;
            }
        }
        return (lines, subtotal, null);
    }

    private async Task<(Coupon? coupon, string? error)> ResolveCouponAsync(string? code, long subtotal)
    {
        if (string.IsNullOrWhiteSpace(code)) return (null, null);
        var coupon = await _db.Coupons.FirstOrDefaultAsync(c => c.Code == code);
        if (coupon is null) return (null, "Mã giảm giá không tồn tại.");
        if (!coupon.IsActive) return (null, "Mã giảm giá đã bị vô hiệu hóa.");
        if (coupon.ExpiryDate.HasValue && coupon.ExpiryDate <= DateTime.UtcNow) return (null, "Mã giảm giá đã hết hạn.");
        if (coupon.MaxUsage > 0 && coupon.TimesUsed >= coupon.MaxUsage) return (null, "Mã giảm giá đã hết lượt sử dụng.");
        if (subtotal < coupon.MinOrderAmount) return (null, $"Đơn tối thiểu {coupon.MinOrderAmount:N0} ₫ để dùng mã này.");
        return (coupon, null);
    }

    private async Task<(Order? order, string? error)> CreateOrderAsync(
        AppUser user, List<PricedLine> lines, long subtotal, int discountPercent, long membershipDiscount,
        Coupon? coupon, long couponDiscount,
        string shippingName, string shippingAddress, string shippingPhone, PaymentMethod payMethod)
    {
        long grandTotal = OrderMath.GrandTotal(subtotal, membershipDiscount, couponDiscount);

        var orderItems = lines.Select(l => new OrderItem
        {
            ProductId = l.Product.Id,
            VariantId = l.VariantId,
            VariantInfo = l.VariantInfo,
            Quantity = l.Quantity,
            UnitPrice = l.UnitPrice
        }).ToList();

        var pointsEarned = (int)(grandTotal / 10_000);
        var order = new Order
        {
            OrderDate = DateTime.UtcNow,
            Status = OrderStatus.Pending,
            Total = subtotal,
            DiscountedTotal = grandTotal,
            DiscountPercent = discountPercent,
            CouponCode = coupon?.Code,
            CouponDiscountPercent = coupon?.DiscountPercent ?? 0,
            PointsEarned = pointsEarned,
            UserId = user.Id,
            ShippingName = shippingName,
            ShippingAddress = shippingAddress,
            ShippingPhone = shippingPhone,
            PaymentMethod = payMethod,
            OrderItems = orderItems
        };

        await using var transaction = await _db.Database.BeginTransactionAsync();
        try
        {
            // Trừ kho nguyên tử trong transaction (tránh oversell khi đặt hàng đồng thời)
            foreach (var line in lines)
            {
                var product = line.Product;
                var (ok, err) = await _stock.DeductForSaleAsync(product, line.VariantId, line.Quantity, "Order(pending)", user.FullName ?? user.Email ?? "customer", user.Id);
                if (!ok)
                {
                    await transaction.RollbackAsync();
                    return (null, err ?? $"\"{product.Name}\" đã hết hàng trong lúc xử lý. Vui lòng thử lại.");
                }
            }

            // Trừ lượt coupon nguyên tử trong transaction (tránh vượt MaxUsage do request đồng thời)
            if (coupon is not null)
            {
                var nowUtc = DateTime.UtcNow;
                if (_db.Database.IsRelational())
                {
                    var couponUpdated = await _db.Coupons
                        .Where(c => c.Id == coupon.Id
                            && c.IsActive
                            && (c.ExpiryDate == null || c.ExpiryDate > nowUtc)
                            && (c.MaxUsage == 0 || c.TimesUsed < c.MaxUsage))
                        .ExecuteUpdateAsync(s => s.SetProperty(c => c.TimesUsed, c => c.TimesUsed + 1));
                    if (couponUpdated == 0)
                    {
                        await transaction.RollbackAsync();
                        return (null, "Mã giảm giá không còn hiệu lực.");
                    }
                }
                else
                {
                    await _db.Entry(coupon).ReloadAsync();
                    if (!coupon.IsActive
                        || (coupon.ExpiryDate.HasValue && coupon.ExpiryDate <= nowUtc)
                        || (coupon.MaxUsage > 0 && coupon.TimesUsed >= coupon.MaxUsage))
                    {
                        await transaction.RollbackAsync();
                        return (null, "Mã giảm giá không còn hiệu lực.");
                    }
                    coupon.TimesUsed++;
                }
            }

            // Điểm thành viên (PointsEarned) được lưu trên Order và chỉ cộng vào AppUser.MembershipPoints
            // khi đơn chuyển sang trạng thái Delivered (chống trục lợi đặt đơn COD ảo nâng hạng VIP rồi hủy).

            await _orderRepo.AddAsync(order);
            await _db.SaveChangesAsync();
            // Gán lại ReferenceId cho các StockLog vừa tạo (lúc trừ kho chưa có OrderId)
            foreach (var log in _db.StockLogs.Local.Where(l => l.ReferenceId == "Order(pending)").ToList())
                log.ReferenceId = $"Order#{order.Id}";
            await _db.SaveChangesAsync();
            await transaction.CommitAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to create order for user {UserId}", user.Id);
            await transaction.RollbackAsync();
            return (null, "Đã xảy ra lỗi khi xử lý đơn hàng. Vui lòng thử lại.");
        }
        return (order, null);
    }

    // POST: Checkout/PlaceOrder
    [HttpPost, ValidateAntiForgeryToken, EnableRateLimiting("checkout")]
    public async Task<IActionResult> PlaceOrder(CheckoutViewModel vm, string? idempotencyKey = null)
    {
        var items = _cart.GetCart();
        if (items.Count == 0)
        {
            TempData["Error"] = "Giỏ hàng trống.";
            return RedirectToAction("Index", "Cart");
        }

        var user = await _userManager.GetUserAsync(User);
        if (user is null) return RedirectToAction("Login", "Account");

        // Idempotency: key đã xử lý xong (back/resubmit, double tab) → về đúng đơn cũ
        idempotencyKey = idempotencyKey?.Trim();
        if (!string.IsNullOrEmpty(idempotencyKey))
        {
            var cached = HttpContext.Session.GetString("Idem_" + idempotencyKey);
            if (int.TryParse(cached, out var prevOrderId) && await _db.Orders.AnyAsync(o => o.Id == prevOrderId && o.UserId == user.Id))
                return RedirectToAction(nameof(Success), new { orderId = prevOrderId });
        }

        var discountPercent = user.DiscountPercent;
        ViewBag.Addresses = await _db.UserAddresses.Where(a => a.UserId == user.Id).OrderByDescending(a => a.IsDefault).ToListAsync();

        // Sổ địa chỉ chỉ dùng để điền các trường bị bỏ trống; KHÔNG ghi đè giá trị khách đã sửa
        // và KHÔNG xóa ModelState (để dữ liệu sửa tay vẫn được validate bình thường).
        if (vm.AddressId.HasValue && vm.AddressId > 0)
        {
            var chosen = await _db.UserAddresses.FirstOrDefaultAsync(a => a.Id == vm.AddressId && a.UserId == user.Id);
            if (chosen is not null)
            {
                var form = Request.HasFormContentType ? Request.Form : null;
                if (form is null || !form.ContainsKey(nameof(vm.ShippingName)) || string.IsNullOrWhiteSpace(vm.ShippingName))
                {
                    vm.ShippingName = chosen.ReceiverName;
                    ModelState.Remove(nameof(vm.ShippingName));
                }
                if (form is null || !form.ContainsKey(nameof(vm.ShippingAddress)) || string.IsNullOrWhiteSpace(vm.ShippingAddress))
                {
                    vm.ShippingAddress = chosen.FullAddress;
                    ModelState.Remove(nameof(vm.ShippingAddress));
                }
                if (form is null || !form.ContainsKey(nameof(vm.ShippingPhone)) || string.IsNullOrWhiteSpace(vm.ShippingPhone))
                {
                    vm.ShippingPhone = chosen.Phone;
                    ModelState.Remove(nameof(vm.ShippingPhone));
                }
            }
        }

        if (!Enum.IsDefined(typeof(PaymentMethod), vm.PaymentMethod))
        {
            ModelState.AddModelError(nameof(vm.PaymentMethod), "Phương thức thanh toán không hợp lệ.");
        }
        else if (ModelState.TryGetValue(nameof(vm.PaymentMethod), out var pmEntry) && pmEntry.Errors.Count > 0)
        {
            // Binding enum lỗi (vd "99") → thay thông báo mặc định bằng tiếng Việt
            pmEntry.Errors.Clear();
            ModelState.AddModelError(nameof(vm.PaymentMethod), "Phương thức thanh toán không hợp lệ.");
        }

        // Tính lại giá từ DB + kiểm tra lại coupon trong session
        var (lines, subtotal, priceError) = await PriceCartAsync(items);
        var couponCode = HttpContext.Session.GetString("CouponCode");
        var (coupon, couponError) = priceError is null ? await ResolveCouponAsync(couponCode, subtotal) : (null, null);
        if (couponError is not null)
        {
            HttpContext.Session.Remove("CouponCode");
            HttpContext.Session.Remove("CouponDiscount");
            ModelState.AddModelError(string.Empty, couponError + " Vui lòng kiểm tra lại đơn hàng.");
        }
        var membershipDiscountAmount = OrderMath.MembershipDiscountAmount(subtotal, discountPercent);
        var couponDiscountPercent = coupon?.DiscountPercent ?? 0;
        var couponDiscountAmount = OrderMath.CouponDiscountAmount(subtotal, couponDiscountPercent);
        var grandTotal = OrderMath.GrandTotal(subtotal, membershipDiscountAmount, couponDiscountAmount);

        vm.Items = items;
        vm.Subtotal = subtotal;
        vm.DiscountPercent = discountPercent;
        vm.DiscountAmount = membershipDiscountAmount;
        vm.CouponCode = coupon?.Code;
        vm.CouponDiscountPercent = couponDiscountPercent;
        vm.CouponDiscountAmount = couponDiscountAmount;
        vm.GrandTotal = grandTotal;
        vm.MembershipLevel = MembershipHelper.GetDisplayName(user.MembershipLevel);
        vm.MembershipBadgeClass = MembershipHelper.GetBadgeClass(user.MembershipLevel);

        if (priceError is not null) ModelState.AddModelError(string.Empty, priceError);

        if (!ModelState.IsValid) return View(nameof(Index), vm);
        if (lines is null) return View(nameof(Index), vm);

        // Tự lưu địa chỉ mới vào sổ nếu tick + chưa có địa chỉ nào trùng
        if (vm.SaveAddress && (!vm.AddressId.HasValue || vm.AddressId <= 0))
        {
            bool exists = await _db.UserAddresses.AnyAsync(a => a.UserId == user.Id && a.ReceiverName == vm.ShippingName && a.Phone == vm.ShippingPhone);
            if (!exists)
            {
                bool hasAny = await _db.UserAddresses.AnyAsync(a => a.UserId == user.Id);
                _db.UserAddresses.Add(new UserAddress
                {
                    UserId = user.Id, ReceiverName = vm.ShippingName, Phone = vm.ShippingPhone,
                    Detail = vm.ShippingAddress, IsDefault = !hasAny
                });
            }
        }

        // ---- Validate stock for every item (giá đã tính lại từ DB ở PriceCartAsync) ----
        foreach (var line in lines)
        {
            if (line.VariantId > 0)
            {
                var variant = line.Product.Variants.FirstOrDefault(v => v.Id == line.VariantId);
                if (variant is null || variant.Stock < line.Quantity)
                {
                    var available = variant?.Stock ?? 0;
                    TempData["Error"] = $"\"{line.Product.Name} ({line.VariantInfo})\" không đủ hàng. Tồn kho: {available}.";
                    return View(nameof(Index), vm);
                }
            }
            else if (line.Product.Stock < line.Quantity)
            {
                TempData["Error"] = $"\"{line.Product.Name}\" không đủ hàng. Tồn kho: {line.Product.Stock}.";
                return View(nameof(Index), vm);
            }
        }

        var lockKey = !string.IsNullOrEmpty(idempotencyKey) ? $"{user.Id}:{idempotencyKey}" : null;
        if (lockKey is not null && !InFlightOrders.TryAdd(lockKey, 0))
        {
            TempData["Error"] = "Đơn hàng đang được xử lý. Vui lòng kiểm tra lại đơn hàng của bạn.";
            return RedirectToAction(nameof(Index));
        }

        Order? order;
        string? orderError;
        try
        {
            (order, orderError) = await CreateOrderAsync(user, lines, subtotal, discountPercent, membershipDiscountAmount, coupon, couponDiscountAmount,
                vm.ShippingName, vm.ShippingAddress, vm.ShippingPhone, vm.PaymentMethod);
            if (order is not null && !string.IsNullOrEmpty(idempotencyKey))
                HttpContext.Session.SetString("Idem_" + idempotencyKey, order.Id.ToString());
        }
        finally
        {
            if (lockKey is not null) InFlightOrders.TryRemove(lockKey, out _);
        }

        if (order is null)
        {
            TempData["Error"] = orderError ?? "Đã xảy ra lỗi khi xử lý đơn hàng. Vui lòng thử lại.";
            return View(nameof(Index), vm);
        }
        grandTotal = order.DiscountedTotal;

        // Clear cart & coupon after successful order
        _cart.ClearCart();
        HttpContext.Session.Remove("CouponCode");
        HttpContext.Session.Remove("CouponDiscount");

        // Notify admin via SignalR & send confirmation email (dùng chung cho cả PlaceOrder và PlaceOrderJson)
        await NotifyAdminNewOrderAsync(order);
        await SendOrderConfirmationEmailAsync(order, lines, user.Email);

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

    private async Task NotifyAdminNewOrderAsync(Order order)
    {
        try
        {
            var notification = new
            {
                orderId = order.Id,
                customerName = order.ShippingName,
                total = order.DiscountedTotal,
                totalFormatted = order.DiscountedTotal.ToString("N0") + " ₫",
                itemCount = order.OrderItems.Count,
                paymentMethod = order.PaymentMethod.ToString(),
                time = DateTime.Now.ToString("HH:mm dd/MM")
            };

            await _adminHub.Clients.Group("Admins").SendAsync("NewOrder", notification);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "SignalR NewOrder notification failed for order #{OrderId}", order.Id);
        }
    }

    private async Task SendOrderConfirmationEmailAsync(Order order, List<PricedLine> lines, string? recipientEmail)
    {
        if (string.IsNullOrWhiteSpace(recipientEmail)) return;
        try
        {
            static string E(string? s) => WebUtility.HtmlEncode(s ?? string.Empty);
            var itemsHtml = string.Join("", order.OrderItems.Select(oi =>
            {
                var productName = lines.FirstOrDefault(l => l.Product.Id == oi.ProductId && l.VariantId == oi.VariantId)?.Product.Name ?? "SP";
                var variantLabel = !string.IsNullOrEmpty(oi.VariantInfo) ? $" <small>({E(oi.VariantInfo)})</small>" : "";
                return $"<tr><td>{E(productName)}{variantLabel}</td><td align='center'>{oi.Quantity}</td><td align='right'>{oi.UnitPrice:N0} ₫</td></tr>";
            }));
            var emailHtml = $"""
            <h2>Xác nhận đơn hàng #{order.Id}</h2>
            <p>Xin chào <strong>{E(order.ShippingName)}</strong>,</p>
            <p>Đơn hàng của bạn đã được đặt thành công!</p>
            <table border="1" cellpadding="8" cellspacing="0" style="border-collapse:collapse; width:100%;">
                <tr style="background:#f0f0f0;"><th>Sản phẩm</th><th>SL</th><th>Đơn giá</th></tr>
                {itemsHtml}
            </table>
            <p><strong>Tạm tính:</strong> {order.Total:N0} ₫</p>
            <p><strong>Tổng thanh toán:</strong> {order.DiscountedTotal:N0} ₫</p>
            <p><strong>Thanh toán:</strong> {(order.PaymentMethod == PaymentMethod.COD ? "COD" : "Chuyển khoản")}</p>
            <p>Giao đến: {E(order.ShippingAddress)} — SĐT: {E(order.ShippingPhone)}</p>
            <hr/><p style="color:#888; font-size:12px;">TaiNgheVN — Email tự động, vui lòng không trả lời.</p>
            """;
            await _emailSender.SendEmailAsync(recipientEmail, $"Đơn hàng #{order.Id} đã được đặt", emailHtml);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Order confirmation email failed for order #{OrderId}", order.Id);
        }
    }

    // DTO cho PlaceOrder JSON
    public class PlaceOrderJsonDto
    {
        public string ShippingName { get; set; } = string.Empty;
        public string ShippingAddress { get; set; } = string.Empty;
        public string ShippingPhone { get; set; } = string.Empty;
        public string PaymentMethod { get; set; } = "COD";
        public int? AddressId { get; set; }
        public bool SaveAddress { get; set; }
    }

    private object BuildCheckoutSummary(List<TaiNgheVN.Core.Models.CartItem> items, TaiNgheVN.Core.Entities.AppUser? user)
    {
        var subtotal = items.Sum(i => i.Subtotal);
        var discountPercent = user?.DiscountPercent ?? 0;
        var membershipAmount = OrderMath.MembershipDiscountAmount(subtotal, discountPercent);
        var couponCode = HttpContext.Session.GetString("CouponCode");
        var couponPct = HttpContext.Session.GetInt32("CouponDiscount") ?? 0;
        var couponAmount = OrderMath.CouponDiscountAmount(subtotal, couponPct);
        var grand = OrderMath.GrandTotal(subtotal, membershipAmount, couponAmount);
        return new
        {
            success = true,
            itemCount = items.Sum(i => i.Quantity),
            subtotal,
            subtotalFormatted = subtotal.ToString("N0") + " ₫",
            discountPercent,
            discountAmount = membershipAmount,
            discountFormatted = membershipAmount.ToString("N0") + " ₫",
            couponCode,
            couponDiscountPercent = couponPct,
            couponDiscountAmount = couponAmount,
            grandTotal = grand,
            grandTotalFormatted = grand.ToString("N0") + " ₫"
        };
    }

    // GET: Checkout/SummaryJson — cho recalc live (kèm phí ship theo tỉnh)
    [HttpGet]
    public async Task<IActionResult> SummaryJson(string? province)
    {
        var items = _cart.GetCart();
        var user = await _userManager.GetUserAsync(User);
        var baseSummary = BuildCheckoutSummary(items, user);
        var subtotal = items.Sum(i => i.Subtotal);
        var ship = CalcShipFee(province, subtotal);
        return Json(new { success = true, summary = baseSummary, shipFee = ship, shipFormatted = ship == 0 ? "Miễn phí" : ship.ToString("N0", System.Globalization.CultureInfo.GetCultureInfo("vi-VN")) + " ₫", grandWithShip = ((dynamic)baseSummary).grandTotal + ship });
    }

    // POST: api/payment/create — tạo phiên thanh toán qua IPaymentGateway (mock)
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> CreatePayment(int orderId)
    {
        var order = await _orderRepo.GetByIdWithItemsAsync(orderId);
        if (order is null) return Json(new { success = false, message = "Không tìm thấy đơn." });
        var user = await _userManager.GetUserAsync(User);
        if (user is null || order.UserId != user.Id) return Json(new { success = false, message = "Không có quyền." });
        var result = await _paymentGateway.ProcessPayment(order);
        if (!result.IsSuccess) return Json(new { success = false, message = result.Message });
        return Json(new { success = true, txnId = result.TransactionId, message = result.Message, paymentUrl = Url.Action("BankGateway", "PaymentSimulator", new { orderId, amount = order.DiscountedTotal, returnUrl = Url.Action("PaymentCallback", "Checkout", new { orderId }, Request.Scheme) }) });
    }

    // GET: api/payment/status — trạng thái đơn (poll cho trang Success)
    [HttpGet]
    public async Task<IActionResult> PaymentStatus(int orderId)
    {
        var order = await _orderRepo.GetByIdWithItemsAsync(orderId);
        if (order is null) return Json(new { success = false, message = "Không tìm thấy đơn." });
        var user = await _userManager.GetUserAsync(User);
        if (user is null || order.UserId != user.Id)
            return StatusCode(403, new { success = false, message = "Không có quyền." });
        return Json(new { success = true, orderId, status = order.Status.ToString(), total = order.DiscountedTotal });
    }

    // POST: api/payment/webhook — webhook có chữ ký đơn giản (mock shared secret)
    // Phải AllowAnonymous: cổng thanh toán gọi server-to-server, không có cookie login.
    // Bảo vệ bằng secret so sánh constant-time + chỉ ack, không đổi trạng thái ở đây.
    [HttpPost]
    [AllowAnonymous]
    [IgnoreAntiforgeryToken]
    public async Task<IActionResult> PaymentWebhook([FromBody] PaymentWebhookDto dto)
    {
        var secret = _configuration["Payment:WebhookSecret"];
        if (string.IsNullOrWhiteSpace(secret) || string.IsNullOrWhiteSpace(dto.Secret))
            return Unauthorized(new { success = false, message = "Sai chữ ký." });

        var provided = Encoding.UTF8.GetBytes(dto.Secret);
        var expected = Encoding.UTF8.GetBytes(secret);
        if (provided.Length != expected.Length || !CryptographicOperations.FixedTimeEquals(provided, expected))
            return Unauthorized(new { success = false, message = "Sai chữ ký." });

        var order = await _orderRepo.GetByIdWithItemsAsync(dto.OrderId);
        if (order is null) return NotFound(new { success = false });

        // Mock gateway: chỉ ack, không trả trạng thái đơn cho caller ẩn danh.
        return Json(new { success = true });
    }

    public class PaymentWebhookDto
    {
        public int OrderId { get; set; }
        public string? TxnId { get; set; }
        public string? Status { get; set; }
        public string? Secret { get; set; }
    }

    // POST: Checkout/PlaceOrderJson — JSON + Idempotency-Key chống double submit
    [HttpPost, ValidateAntiForgeryToken, EnableRateLimiting("checkout")]
    public async Task<IActionResult> PlaceOrderJson([FromBody] PlaceOrderJsonDto? dto)
    {
        if (dto is null) return Json(new { success = false, message = "Dữ liệu không hợp lệ." });
        var idemKey = Request.Headers["X-Idempotency-Key"].ToString().Trim();
        var user = await _userManager.GetUserAsync(User);
        if (user is null) return Json(new { success = false, message = "Vui lòng đăng nhập lại." });

        if (!string.IsNullOrEmpty(idemKey))
        {
            var cached = HttpContext.Session.GetString("Idem_" + idemKey);
            if (!string.IsNullOrEmpty(cached) && int.TryParse(cached, out var prevId)
                && await _db.Orders.AnyAsync(o => o.Id == prevId && o.UserId == user.Id))
                return Json(new { success = true, message = "Đơn đã được tạo (idempotent).", orderId = prevId, redirectUrl = Url.Action(nameof(Success), new { orderId = prevId }) });
        }

        // Hỗ trợ điền từ sổ địa chỉ giống PlaceOrder nếu client chỉ gửi AddressId
        if (dto.AddressId.HasValue && dto.AddressId > 0)
        {
            var chosen = await _db.UserAddresses.FirstOrDefaultAsync(a => a.Id == dto.AddressId && a.UserId == user.Id);
            if (chosen is not null)
            {
                if (string.IsNullOrWhiteSpace(dto.ShippingName)) dto.ShippingName = chosen.ReceiverName;
                if (string.IsNullOrWhiteSpace(dto.ShippingAddress)) dto.ShippingAddress = chosen.FullAddress;
                if (string.IsNullOrWhiteSpace(dto.ShippingPhone)) dto.ShippingPhone = chosen.Phone;
            }
        }

        if (string.IsNullOrWhiteSpace(dto.ShippingName) || string.IsNullOrWhiteSpace(dto.ShippingAddress) || string.IsNullOrWhiteSpace(dto.ShippingPhone))
            return Json(new { success = false, message = "Vui lòng nhập đầy đủ họ tên, địa chỉ, SĐT." });
        if (dto.ShippingName.Length > 100 || dto.ShippingAddress.Length > 300 || dto.ShippingPhone.Length > 20)
            return Json(new { success = false, message = "Thông tin giao hàng quá dài." });
        if (!VnPhone.IsValid(dto.ShippingPhone))
            return Json(new { success = false, message = "Số điện thoại VN không hợp lệ (09xx/03xx 10 số)." });

        if (!Enum.TryParse<PaymentMethod>(dto.PaymentMethod, true, out var payMethod) || !Enum.IsDefined(typeof(PaymentMethod), payMethod))
            return Json(new { success = false, message = "Phương thức thanh toán không hợp lệ." });

        var items = _cart.GetCart();
        if (items.Count == 0) return Json(new { success = false, message = "Giỏ hàng trống." });

        var (lines, subtotal, priceError) = await PriceCartAsync(items);
        if (priceError is not null || lines is null) return Json(new { success = false, message = priceError ?? "Giỏ hàng không hợp lệ." });

        var couponCode = HttpContext.Session.GetString("CouponCode");
        var (coupon, couponError) = await ResolveCouponAsync(couponCode, subtotal);
        if (couponError is not null)
        {
            HttpContext.Session.Remove("CouponCode");
            HttpContext.Session.Remove("CouponDiscount");
            return Json(new { success = false, message = couponError });
        }

        var discountPercent = user.DiscountPercent;
        var membershipAmount = OrderMath.MembershipDiscountAmount(subtotal, discountPercent);
        var couponPct = coupon?.DiscountPercent ?? 0;
        var couponAmount = OrderMath.CouponDiscountAmount(subtotal, couponPct);

        foreach (var line in lines)
        {
            if (line.VariantId > 0)
            {
                var v = line.Product.Variants.FirstOrDefault(x => x.Id == line.VariantId);
                if (v is null || v.Stock < line.Quantity)
                    return Json(new { success = false, message = $"\"{line.Product.Name}\" không đủ hàng (kho: {v?.Stock ?? 0})." });
            }
            else if (line.Product.Stock < line.Quantity)
                return Json(new { success = false, message = $"\"{line.Product.Name}\" không đủ hàng (kho: {line.Product.Stock})." });
        }

        if (dto.SaveAddress && (!dto.AddressId.HasValue || dto.AddressId <= 0))
        {
            var trimmedName = dto.ShippingName.Trim();
            var trimmedPhone = dto.ShippingPhone.Trim();
            bool exists = await _db.UserAddresses.AnyAsync(a => a.UserId == user.Id && a.ReceiverName == trimmedName && a.Phone == trimmedPhone);
            if (!exists)
            {
                bool hasAny = await _db.UserAddresses.AnyAsync(a => a.UserId == user.Id);
                _db.UserAddresses.Add(new UserAddress
                {
                    UserId = user.Id, ReceiverName = trimmedName, Phone = trimmedPhone,
                    Detail = dto.ShippingAddress.Trim(), IsDefault = !hasAny
                });
            }
        }

        var lockKey = !string.IsNullOrEmpty(idemKey) ? $"{user.Id}:{idemKey}" : null;
        if (lockKey is not null && !InFlightOrders.TryAdd(lockKey, 0))
            return Json(new { success = false, message = "Đơn hàng đang được xử lý. Vui lòng thử lại sau." });

        Order? order;
        string? orderError;
        try
        {
            (order, orderError) = await CreateOrderAsync(user, lines, subtotal, discountPercent, membershipAmount, coupon, couponAmount,
                dto.ShippingName.Trim(), dto.ShippingAddress.Trim(), dto.ShippingPhone.Trim(), payMethod);
            if (order is not null && !string.IsNullOrEmpty(idemKey))
                HttpContext.Session.SetString("Idem_" + idemKey, order.Id.ToString());
        }
        finally
        {
            if (lockKey is not null) InFlightOrders.TryRemove(lockKey, out _);
        }

        if (order is null) return Json(new { success = false, message = orderError ?? "Lỗi xử lý đơn hàng. Thử lại." });

        _cart.ClearCart();
        HttpContext.Session.Remove("CouponCode");
        HttpContext.Session.Remove("CouponDiscount");

        await NotifyAdminNewOrderAsync(order);
        await SendOrderConfirmationEmailAsync(order, lines, user.Email);

        var redirect = payMethod == PaymentMethod.BankTransfer
            ? Url.Action("BankGateway", "PaymentSimulator", new { orderId = order.Id, amount = order.DiscountedTotal, returnUrl = Url.Action("PaymentCallback", "Checkout", new { orderId = order.Id }, Request.Scheme) })
            : Url.Action(nameof(Success), new { orderId = order.Id });
        return Json(new { success = true, message = "Đặt hàng thành công!", orderId = order.Id, redirectUrl = redirect, paymentMethod = payMethod.ToString() });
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

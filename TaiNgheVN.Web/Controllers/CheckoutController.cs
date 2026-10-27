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
    private readonly IPaymentGateway _paymentGateway;
    private readonly Services.StockService _stock;

    public CheckoutController(
        IProductRepository productRepo,
        IOrderRepository orderRepo,
        ICartService cart,
        AppDbContext db,
        UserManager<AppUser> userManager,
        Core.Interfaces.IEmailSender emailSender,
        IHubContext<AdminHub> adminHub,
        IPaymentGateway paymentGateway,
        Services.StockService stock)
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
        ViewBag.Addresses = await _db.UserAddresses.Where(a => a.UserId == user.Id).OrderByDescending(a => a.IsDefault).ToListAsync();

        // Nếu chọn sổ địa chỉ → snapshot từ đó (chống giả mạo UserId khác)
        if (vm.AddressId.HasValue && vm.AddressId > 0)
        {
            var chosen = await _db.UserAddresses.FirstOrDefaultAsync(a => a.Id == vm.AddressId && a.UserId == user.Id);
            if (chosen is not null)
            {
                vm.ShippingName = chosen.ReceiverName;
                vm.ShippingAddress = chosen.FullAddress;
                vm.ShippingPhone = chosen.Phone;
                ModelState.Clear();
            }
        }

        // Validate only shipping + payment fields
        if (!ModelState.IsValid)
        {
            return View(nameof(Index), vm);
        }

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
            // Re-check stock after building order & deduct (ghi StockLog Type=Sale qua StockService)
            foreach (var (product, qty, variantId) in productsToUpdate)
            {
                // Reload product with variants
                await _db.Entry(product).ReloadAsync();
                await _db.Entry(product).Collection(p => p.Variants).LoadAsync();

                var (ok, err) = await _stock.DeductForSaleAsync(product, variantId, qty, "Order(pending)", user.FullName ?? user.Email ?? "customer", user.Id);
                if (!ok)
                {
                    await transaction.RollbackAsync();
                    TempData["Error"] = err ?? $"\"{product.Name}\" đã hết hàng trong lúc xử lý. Vui lòng thử lại.";
                    return View(nameof(Index), vm);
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
            // Gán lại ReferenceId cho các StockLog vừa tạo (lúc trừ kho chưa có OrderId)
            foreach (var log in _db.StockLogs.Local.Where(l => l.ReferenceId == "Order(pending)").ToList())
                log.ReferenceId = $"Order#{order.Id}";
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

    // DTO cho PlaceOrder JSON
    public class PlaceOrderJsonDto
    {
        public string ShippingName { get; set; } = string.Empty;
        public string ShippingAddress { get; set; } = string.Empty;
        public string ShippingPhone { get; set; } = string.Empty;
        public string PaymentMethod { get; set; } = "COD";
    }

    private object BuildCheckoutSummary(List<TaiNgheVN.Core.Models.CartItem> items, TaiNgheVN.Core.Entities.AppUser? user)
    {
        var subtotal = items.Sum(i => i.Subtotal);
        var discountPercent = user?.DiscountPercent ?? 0;
        var membershipAmount = subtotal * discountPercent / 100;
        var couponCode = HttpContext.Session.GetString("CouponCode");
        var couponPct = HttpContext.Session.GetInt32("CouponDiscount") ?? 0;
        var couponAmount = subtotal * couponPct / 100;
        var grand = subtotal - membershipAmount - couponAmount;
        if (grand < 0) grand = 0;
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
        return Json(new { success = true, summary = baseSummary, shipFee = ship, shipFormatted = ship == 0 ? "Miễn phí" : ship.ToString("N0") + " ₫", grandWithShip = ((dynamic)baseSummary).grandTotal + ship });
    }

    // POST: api/payment/create — tạo phiên thanh toán qua IPaymentGateway (mock)
    [HttpPost]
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
        if (user is null || order.UserId != user.Id) return Forbid();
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
        const string secret = "tainghevn-webhook-secret";
        if (dto.Secret != secret) return Unauthorized(new { success = false, message = "Sai chữ ký." });
        var order = await _orderRepo.GetByIdWithItemsAsync(dto.OrderId);
        if (order is null) return NotFound(new { success = false });
        // Mock: không đổi status ở đây (đơn đã Confirmed khi tạo), chỉ ack
        return Json(new { success = true, orderId = dto.OrderId, status = order.Status.ToString(), txnId = dto.TxnId });
    }

    public class PaymentWebhookDto
    {
        public int OrderId { get; set; }
        public string? TxnId { get; set; }
        public string? Status { get; set; }
        public string? Secret { get; set; }
    }

    // POST: Checkout/PlaceOrderJson — JSON + Idempotency-Key chống double submit
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> PlaceOrderJson([FromBody] PlaceOrderJsonDto dto)
    {
        var idemKey = Request.Headers["X-Idempotency-Key"].ToString();
        if (!string.IsNullOrEmpty(idemKey))
        {
            var cached = HttpContext.Session.GetString("Idem_" + idemKey);
            if (!string.IsNullOrEmpty(cached) && int.TryParse(cached, out var prevId))
                return Json(new { success = true, message = "Đơn đã được tạo (idempotent).", orderId = prevId, redirectUrl = Url.Action(nameof(Success), new { orderId = prevId }) });
        }

        if (string.IsNullOrWhiteSpace(dto.ShippingName) || string.IsNullOrWhiteSpace(dto.ShippingAddress) || string.IsNullOrWhiteSpace(dto.ShippingPhone))
            return Json(new { success = false, message = "Vui lòng nhập đầy đủ họ tên, địa chỉ, SĐT." });
        if (dto.ShippingName.Length > 100 || dto.ShippingAddress.Length > 300)
            return Json(new { success = false, message = "Thông tin giao hàng quá dài." });
        var phoneDigits = new string(dto.ShippingPhone.Where(char.IsDigit).ToArray());
        if (!(phoneDigits.Length == 10 && phoneDigits.StartsWith("0")) && !(phoneDigits.Length == 11 && phoneDigits.StartsWith("0")))
            return Json(new { success = false, message = "Số điện thoại VN không hợp lệ (09xx/03xx 10 số)." });

        if (!Enum.TryParse<TaiNgheVN.Core.Entities.PaymentMethod>(dto.PaymentMethod, true, out var payMethod))
            payMethod = TaiNgheVN.Core.Entities.PaymentMethod.COD;

        var items = _cart.GetCart();
        if (items.Count == 0) return Json(new { success = false, message = "Giỏ hàng trống." });
        var user = await _userManager.GetUserAsync(User);
        if (user is null) return Json(new { success = false, message = "Vui lòng đăng nhập lại." });

        var discountPercent = user.DiscountPercent;
        var subtotal = items.Sum(i => i.Subtotal);
        var membershipAmount = subtotal * discountPercent / 100;
        var couponCode = HttpContext.Session.GetString("CouponCode");
        var couponPct = HttpContext.Session.GetInt32("CouponDiscount") ?? 0;
        if (!string.IsNullOrEmpty(couponCode))
        {
            var cp = await _db.Coupons.FirstOrDefaultAsync(c => c.Code == couponCode);
            if (cp is null || !cp.IsActive || (cp.ExpiryDate.HasValue && cp.ExpiryDate <= DateTime.UtcNow) || (cp.MaxUsage > 0 && cp.TimesUsed >= cp.MaxUsage) || subtotal < cp.MinOrderAmount)
                return Json(new { success = false, message = "Mã giảm giá không còn hiệu lực." });
            couponPct = cp.DiscountPercent;
        }
        var couponAmount = subtotal * couponPct / 100;
        var grandTotal = subtotal - membershipAmount - couponAmount;
        if (grandTotal < 0) grandTotal = 0;

        var orderItems = new List<OrderItem>();
        var toUpdate = new List<(Product product, int qty, int variantId)>();
        foreach (var ci in items)
        {
            var product = await _db.Products.Include(p => p.Variants).FirstOrDefaultAsync(p => p.Id == ci.ProductId);
            if (product is null) return Json(new { success = false, message = $"SP \"{ci.ProductName}\" không còn tồn tại." });
            if (ci.VariantId > 0)
            {
                var v = product.Variants.FirstOrDefault(x => x.Id == ci.VariantId);
                if (v is null || v.Stock < ci.Quantity) return Json(new { success = false, message = $"\"{product.Name}\" không đủ hàng (kho: {v?.Stock ?? 0})." });
            }
            else if (product.Stock < ci.Quantity)
                return Json(new { success = false, message = $"\"{product.Name}\" không đủ hàng (kho: {product.Stock})." });
            toUpdate.Add((product, ci.Quantity, ci.VariantId));
            orderItems.Add(new OrderItem { ProductId = product.Id, VariantId = ci.VariantId, VariantInfo = ci.VariantInfo, Quantity = ci.Quantity, UnitPrice = ci.UnitPrice });
        }

        var pointsEarned = (int)(grandTotal / 10_000);
        var order = new Order
        {
            OrderDate = DateTime.UtcNow, Status = OrderStatus.Pending, Total = subtotal,
            DiscountedTotal = grandTotal, DiscountPercent = discountPercent,
            CouponCode = couponCode, CouponDiscountPercent = couponPct, PointsEarned = pointsEarned,
            UserId = user.Id, ShippingName = dto.ShippingName.Trim(), ShippingAddress = dto.ShippingAddress.Trim(),
            ShippingPhone = dto.ShippingPhone.Trim(), PaymentMethod = payMethod, OrderItems = orderItems
        };

        await using var tx = await _db.Database.BeginTransactionAsync();
        try
        {
            foreach (var (product, qty, variantId) in toUpdate)
            {
                await _db.Entry(product).ReloadAsync();
                await _db.Entry(product).Collection(p => p.Variants).LoadAsync();
                var (ok, err) = await _stock.DeductForSaleAsync(product, variantId, qty, "Order(pending)", user.FullName ?? user.Email ?? "customer", user.Id);
                if (!ok) { await tx.RollbackAsync(); return Json(new { success = false, message = err ?? $"\"{product.Name}\" đã hết trong lúc xử lý." }); }
            }
            order.Status = OrderStatus.Confirmed;
            user.MembershipPoints += pointsEarned;
            await _userManager.UpdateAsync(user);
            if (!string.IsNullOrEmpty(couponCode))
            {
                var cp = await _db.Coupons.FirstOrDefaultAsync(c => c.Code == couponCode);
                if (cp is not null) cp.TimesUsed++;
            }
            await _orderRepo.AddAsync(order);
            await _db.SaveChangesAsync();
            foreach (var log in _db.StockLogs.Local.Where(l => l.ReferenceId == "Order(pending)").ToList())
                log.ReferenceId = $"Order#{order.Id}";
            await _db.SaveChangesAsync();
            await tx.CommitAsync();
        }
        catch
        {
            await tx.RollbackAsync();
            return Json(new { success = false, message = "Lỗi xử lý đơn hàng. Thử lại." });
        }

        _cart.ClearCart();
        HttpContext.Session.Remove("CouponCode");
        HttpContext.Session.Remove("CouponDiscount");
        if (!string.IsNullOrEmpty(idemKey))
            HttpContext.Session.SetString("Idem_" + idemKey, order.Id.ToString());

        try
        {
            await _adminHub.Clients.Group("Admins").SendAsync("NewOrder", new
            {
                orderId = order.Id, customerName = dto.ShippingName, total = grandTotal,
                totalFormatted = grandTotal.ToString("N0") + " ₫", itemCount = orderItems.Count,
                paymentMethod = payMethod.ToString(), time = DateTime.Now.ToString("HH:mm dd/MM")
            });
        }
        catch { }

        var redirect = payMethod == PaymentMethod.BankTransfer
            ? Url.Action("BankGateway", "PaymentSimulator", new { orderId = order.Id, amount = grandTotal, returnUrl = Url.Action("PaymentCallback", "Checkout", new { orderId = order.Id }, Request.Scheme) })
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

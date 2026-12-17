using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using QRCoder;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Core.Interfaces;
using TaiNgheVN.Core.Models;
using TaiNgheVN.Core.Pricing;
using TaiNgheVN.Core.Validation;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Infrastructure.Services;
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
    private readonly IMoMoPaymentService _momoPayment;
    private readonly MoMoOptions _momoOptions;
    private readonly VietQrOptions _vietQrOptions;
    private readonly Services.StockService _stock;
    private readonly IConfiguration _configuration;
    private readonly ILogger<CheckoutController> _logger;
    private readonly IWebHostEnvironment _env;

    public CheckoutController(
        IProductRepository productRepo,
        IOrderRepository orderRepo,
        ICartService cart,
        AppDbContext db,
        UserManager<AppUser> userManager,
        Core.Interfaces.IEmailSender emailSender,
        IHubContext<AdminHub> adminHub,
        IPaymentGateway paymentGateway,
        IMoMoPaymentService momoPayment,
        IOptions<MoMoOptions> momoOptions,
        Services.StockService stock,
        IConfiguration configuration,
        ILogger<CheckoutController> logger,
        IWebHostEnvironment env,
        IOptions<VietQrOptions>? vietQrOptions = null)
    {
        _productRepo = productRepo;
        _orderRepo = orderRepo;
        _cart = cart;
        _db = db;
        _userManager = userManager;
        _emailSender = emailSender;
        _adminHub = adminHub;
        _paymentGateway = paymentGateway;
        _momoPayment = momoPayment;
        _momoOptions = momoOptions.Value;
        _vietQrOptions = vietQrOptions?.Value ?? new VietQrOptions();
        _stock = stock;
        _configuration = configuration;
        _logger = logger;
        _env = env;
    }

    private static string ComposeShippingAddress(string? detail, string? ward, string? district, string? province)
    {
        var parts = new[] { detail, ward, district, province }
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s!.Trim());
        return string.Join(", ", parts);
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
        var membershipLevel = user?.MembershipLevel ?? MembershipLevel.Bronze;
        var discountPercent = user?.DiscountPercent ?? 0;
        var subtotal = items.Sum(i => i.Subtotal);
        var membershipDiscountAmount = OrderMath.MembershipDiscountAmount(subtotal, membershipLevel);

        // Coupon from session — kiểm tra lại với DB mỗi lần vào trang checkout
        var couponCode = HttpContext.Session.GetString("CouponCode");
        var couponDiscountPercent = HttpContext.Session.GetInt32("CouponDiscount") ?? 0;
        var couponMaxDiscount = long.TryParse(HttpContext.Session.GetString("CouponMaxDiscount"), out var maxDisc) ? maxDisc : 0L;
        if (!string.IsNullOrWhiteSpace(couponCode))
        {
            var (validCoupon, couponErr) = await ResolveCouponAsync(couponCode, subtotal);
            if (validCoupon is null)
            {
                HttpContext.Session.Remove("CouponCode");
                HttpContext.Session.Remove("CouponDiscount");
                HttpContext.Session.Remove("CouponMaxDiscount");
                couponCode = null;
                couponDiscountPercent = 0;
                couponMaxDiscount = 0;
                TempData["Info"] = (couponErr ?? "Mã giảm giá không còn hiệu lực.") + " Đã hủy mã giảm giá.";
            }
            else
            {
                couponDiscountPercent = validCoupon.DiscountPercent;
                couponMaxDiscount = validCoupon.MaxDiscountAmount;
                HttpContext.Session.SetInt32("CouponDiscount", couponDiscountPercent);
                HttpContext.Session.SetString("CouponMaxDiscount", couponMaxDiscount.ToString());
            }
        }
        var couponDiscountAmount = OrderMath.CouponDiscountAmount(subtotal, couponDiscountPercent, couponMaxDiscount);

        var vm = new CheckoutViewModel
        {
            Items = items,
            Subtotal = subtotal,
            DiscountPercent = discountPercent,
            DiscountAmount = membershipDiscountAmount,
            CouponCode = couponCode,
            CouponDiscountPercent = couponDiscountPercent,
            CouponMaxDiscountAmount = couponMaxDiscount,
            CouponDiscountAmount = couponDiscountAmount,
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
                vm.ShippingProvince = def.Province;
                vm.ShippingDistrict = def.District;
                vm.ShippingWard = def.Ward;
                vm.ShippingDetail = def.Detail;
                vm.ShippingAddress = def.FullAddress;
                vm.ShippingPhone = def.Phone;
            }
            else if (!string.IsNullOrWhiteSpace(vm.ShippingAddress))
            {
                vm.ShippingDetail = vm.ShippingAddress;
            }
        }
        else ViewBag.Addresses = new List<UserAddress>();

        var shipQuote = ShippingFeeCalculator.Calculate(vm.ShippingProvince, vm.ShippingDistrict, subtotal, membershipLevel);
        vm.ShippingFee = shipQuote.Fee;
        vm.ShippingZone = shipQuote.Zone;
        vm.ShippingEstimatedDays = shipQuote.EstimatedDays;
        vm.GrandTotal = OrderMath.GrandTotalWithShipping(subtotal, membershipDiscountAmount, couponDiscountAmount, shipQuote.Fee);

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
        Coupon? coupon, long couponDiscount, long shippingFee,
        string shippingName, string shippingAddress, string shippingPhone, PaymentMethod payMethod)
    {
        long goodsTotal = OrderMath.GrandTotal(subtotal, membershipDiscount, couponDiscount);
        long finalShippingFee = Math.Max(0L, shippingFee);
        long grandTotal = goodsTotal + finalShippingFee;

        var orderItems = lines.Select(l => new OrderItem
        {
            ProductId = l.Product.Id,
            VariantId = l.VariantId,
            VariantInfo = l.VariantInfo,
            Quantity = l.Quantity,
            UnitPrice = l.UnitPrice
        }).ToList();

        // Tích điểm chỉ tính trên tiền hàng sau giảm (không tích điểm trên phí vận chuyển)
        var pointsEarned = (int)(goodsTotal / 10_000);
        var order = new Order
        {
            OrderDate = DateTime.UtcNow,
            Status = OrderStatus.Pending,
            Total = subtotal,
            DiscountedTotal = grandTotal,
            DiscountPercent = discountPercent,
            MembershipDiscountAmount = membershipDiscount,
            CouponCode = coupon?.Code,
            CouponDiscountPercent = coupon?.DiscountPercent ?? 0,
            CouponDiscountAmount = couponDiscount,
            ShippingFee = finalShippingFee,
            PointsEarned = pointsEarned,
            UserId = user.Id,
            ShippingName = shippingName,
            ShippingAddress = shippingAddress,
            ShippingPhone = shippingPhone,
            PaymentMethod = payMethod,
            PaymentStatus = PaymentStatusHelper.InitialStatus(payMethod),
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
                if (string.IsNullOrWhiteSpace(vm.ShippingProvince)) vm.ShippingProvince = chosen.Province;
                if (string.IsNullOrWhiteSpace(vm.ShippingDistrict)) vm.ShippingDistrict = chosen.District;
                if (string.IsNullOrWhiteSpace(vm.ShippingWard)) vm.ShippingWard = chosen.Ward;
                if (string.IsNullOrWhiteSpace(vm.ShippingDetail)) vm.ShippingDetail = chosen.Detail;
                if (form is null || !form.ContainsKey(nameof(vm.ShippingPhone)) || string.IsNullOrWhiteSpace(vm.ShippingPhone))
                {
                    vm.ShippingPhone = chosen.Phone;
                    ModelState.Remove(nameof(vm.ShippingPhone));
                }
            }
        }

        // Nếu client gửi địa chỉ theo cấu trúc Tỉnh/Quận/Phường/Chi tiết mà chưa gộp ShippingAddress
        var composedAddress = ComposeShippingAddress(vm.ShippingDetail, vm.ShippingWard, vm.ShippingDistrict, vm.ShippingProvince);
        if (string.IsNullOrWhiteSpace(vm.ShippingAddress) && !string.IsNullOrWhiteSpace(composedAddress))
        {
            vm.ShippingAddress = composedAddress;
            ModelState.Remove(nameof(vm.ShippingAddress));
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

        // BankTransfer chỉ khả dụng khi đã cấu hình VietQR; ngoài Development tuyệt đối không
        // fallback sang PaymentSimulator và phải fail-fast TRƯỚC khi tạo đơn/trừ kho.
        if (vm.PaymentMethod == PaymentMethod.BankTransfer && !_vietQrOptions.IsConfigured && !_env.IsDevelopment())
        {
            ModelState.AddModelError(nameof(vm.PaymentMethod),
                "Chuyển khoản ngân hàng (VietQR) chưa được cấu hình. Vui lòng chọn phương thức thanh toán khác.");
        }

        // Tính lại giá từ DB + kiểm tra lại coupon trong session
        var (lines, subtotal, priceError) = await PriceCartAsync(items);
        var couponCode = HttpContext.Session.GetString("CouponCode");
        var (coupon, couponError) = priceError is null ? await ResolveCouponAsync(couponCode, subtotal) : (null, null);
        if (couponError is not null)
        {
            HttpContext.Session.Remove("CouponCode");
            HttpContext.Session.Remove("CouponDiscount");
            HttpContext.Session.Remove("CouponMaxDiscount");
            ModelState.AddModelError(string.Empty, couponError + " Vui lòng kiểm tra lại đơn hàng.");
        }
        var membershipDiscountAmount = OrderMath.MembershipDiscountAmount(subtotal, user.MembershipLevel);
        var couponDiscountPercent = coupon?.DiscountPercent ?? 0;
        var couponMaxDiscountAmount = coupon?.MaxDiscountAmount ?? 0;
        var couponDiscountAmount = OrderMath.CouponDiscountAmount(subtotal, couponDiscountPercent, couponMaxDiscountAmount);
        var shipQuote = ShippingFeeCalculator.Calculate(vm.ShippingProvince, vm.ShippingDistrict, subtotal, user.MembershipLevel);
        var grandTotal = OrderMath.GrandTotalWithShipping(subtotal, membershipDiscountAmount, couponDiscountAmount, shipQuote.Fee);

        vm.Items = items;
        vm.Subtotal = subtotal;
        vm.DiscountPercent = discountPercent;
        vm.DiscountAmount = membershipDiscountAmount;
        vm.CouponCode = coupon?.Code;
        vm.CouponDiscountPercent = couponDiscountPercent;
        vm.CouponMaxDiscountAmount = couponMaxDiscountAmount;
        vm.CouponDiscountAmount = couponDiscountAmount;
        vm.ShippingFee = shipQuote.Fee;
        vm.ShippingZone = shipQuote.Zone;
        vm.ShippingEstimatedDays = shipQuote.EstimatedDays;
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
                    UserId = user.Id,
                    ReceiverName = vm.ShippingName.Trim(),
                    Phone = vm.ShippingPhone.Trim(),
                    Province = string.IsNullOrWhiteSpace(vm.ShippingProvince) ? null : vm.ShippingProvince.Trim(),
                    District = string.IsNullOrWhiteSpace(vm.ShippingDistrict) ? null : vm.ShippingDistrict.Trim(),
                    Ward = string.IsNullOrWhiteSpace(vm.ShippingWard) ? null : vm.ShippingWard.Trim(),
                    Detail = !string.IsNullOrWhiteSpace(vm.ShippingDetail) ? vm.ShippingDetail.Trim() : vm.ShippingAddress.Trim(),
                    IsDefault = !hasAny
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
                shipQuote.Fee, vm.ShippingName, vm.ShippingAddress, vm.ShippingPhone, vm.PaymentMethod);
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
        HttpContext.Session.Remove("CouponMaxDiscount");

        // Notify admin via SignalR & send confirmation email (dùng chung cho cả PlaceOrder và PlaceOrderJson)
        await NotifyAdminNewOrderAsync(order);
        await SendOrderConfirmationEmailAsync(order, lines, user.Email);

        // MoMo Sandbox → tạo giao dịch, lưu PayUrl/QR vào Session và chuyển về trang Success
        // để hiện QR + mở cổng ở tab mới + auto-poll (tránh phải chờ màn hình redirect chậm của MoMo)
        if (vm.PaymentMethod == PaymentMethod.MoMo)
        {
            var (redirectUrl, ipnUrl) = BuildMoMoCallbackUrls();
            var momoResult = await _momoPayment.CreatePaymentAsync(order, redirectUrl, ipnUrl, HttpContext.RequestAborted);
            if (momoResult.IsSuccess && !string.IsNullOrWhiteSpace(momoResult.PayUrl))
            {
                StoreMoMoSession(order.Id, momoResult);
                await PersistMoMoProviderOrderIdAsync(order, momoResult.MoMoOrderId, HttpContext.RequestAborted);
                return RedirectToAction(nameof(Success), new { orderId = order.Id });
            }

            TempData["Error"] = $"{momoResult.Message} Đơn hàng #{order.Id} đã được tạo, bạn có thể thử thanh toán lại.";
            return RedirectToAction(nameof(Success), new { orderId = order.Id });
        }

        // BankTransfer → nếu đã cấu hình VietQR thì hiện thẳng mã QR thật trên trang Success;
        // chỉ ở Development và chưa cấu hình mới dùng cổng mô phỏng (môi trường thật đã fail-fast ở trên).
        if (vm.PaymentMethod == PaymentMethod.BankTransfer)
        {
            if (_vietQrOptions.IsConfigured)
            {
                return RedirectToAction(nameof(Success), new { orderId = order.Id });
            }
            if (_env.IsDevelopment())
            {
                var callbackUrl = Url.Action("PaymentCallback", "Checkout", new { orderId = order.Id }, Request.Scheme);
                return RedirectToAction("BankGateway", "PaymentSimulator",
                    new { orderId = order.Id, amount = grandTotal, returnUrl = callbackUrl });
            }
            return RedirectToAction(nameof(Success), new { orderId = order.Id });
        }

        return RedirectToAction(nameof(Success), new { orderId = order.Id });
    }

    private sealed record MoMoSessionInfo(string PayUrl, string QrCodeUrl, string Deeplink, string MoMoOrderId);

    private static readonly ConcurrentDictionary<int, string> LatestMoMoOrderIds = new();
    private static readonly ConcurrentDictionary<int, DateTimeOffset> LastMoMoQueryAt = new();

    private void StoreMoMoSession(int orderId, MoMoCreatePaymentResult result)
    {
        var payload = new MoMoSessionInfo(result.PayUrl, result.QrCodeUrl, result.DeepLink, result.MoMoOrderId);
        HttpContext.Session.SetString($"MoMoPay_{orderId}", JsonSerializer.Serialize(payload));
        if (!string.IsNullOrWhiteSpace(result.MoMoOrderId))
            LatestMoMoOrderIds[orderId] = result.MoMoOrderId;
    }

    /// <summary>
    /// Lưu ProviderOrderId (mã đơn phía MoMo) vào DB để đối soát không phụ thuộc Session/static.
    /// </summary>
    private async Task PersistMoMoProviderOrderIdAsync(Order order, string? momoOrderId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(momoOrderId) || order.Id <= 0) return;
        var normalized = momoOrderId.Trim();
        if (normalized.Length > 100) normalized = normalized[..100];

        var conflict = await _db.Orders.AnyAsync(o => o.Id != order.Id && o.ProviderOrderId == normalized, cancellationToken);
        if (conflict)
        {
            _logger.LogWarning("MoMo orderId {MoMoOrderId} already persisted for another order; skipping for order #{OrderId}",
                normalized, order.Id);
            return;
        }

        var previous = order.ProviderOrderId;
        order.ProviderOrderId = normalized;
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex)
        {
            _logger.LogWarning(ex, "Failed to persist MoMo provider orderId for order #{OrderId}", order.Id);
            order.ProviderOrderId = previous;
            _db.Entry(order).Property(o => o.ProviderOrderId).IsModified = false;
        }
    }

    private string? ResolveMoMoOrderId(int orderId)
    {
        var session = ReadMoMoSession(orderId);
        if (!string.IsNullOrWhiteSpace(session?.MoMoOrderId))
            return session.MoMoOrderId;
        return LatestMoMoOrderIds.TryGetValue(orderId, out var momoOrderId) ? momoOrderId : null;
    }

    /// <summary>
    /// Chủ động truy vấn MoMo v2 (/api/query) khi đơn đang Pending (xác nhận thanh toán ngay lập tức
    /// trên localhost hoặc khi khách đóng tab MoMo trước khi redirect về), và đối soát thanh toán muộn
    /// cho đơn đã Cancelled (ghi orphan OrderLog + cảnh báo, không resurrect đơn).
    /// </summary>
    private async Task<bool> TrySyncMoMoOrderStatusAsync(Order order, CancellationToken cancellationToken = default)
    {
        var isPending = order.Status == OrderStatus.Pending;
        var isCancelled = order.Status == OrderStatus.Cancelled;
        if (order.PaymentMethod != PaymentMethod.MoMo || (!isPending && !isCancelled))
            return false;

        var momoOrderId = ResolveMoMoOrderId(order.Id);
        if (string.IsNullOrWhiteSpace(momoOrderId))
            return false;

        if (isCancelled)
        {
            // Đơn đã hủy và đã có bản ghi orphan → không gọi MoMo query lặp lại.
            var alreadyRecorded = await _db.OrderLogs.AnyAsync(
                l => l.OrderId == order.Id && l.PerformedBy.Contains("(orphan)"),
                cancellationToken);
            if (alreadyRecorded)
                return false;
        }

        var now = DateTimeOffset.UtcNow;
        if (LastMoMoQueryAt.TryGetValue(order.Id, out var lastAt) && (now - lastAt).TotalSeconds < 2)
            return false;
        LastMoMoQueryAt[order.Id] = now;

        var query = await _momoPayment.QueryPaymentAsync(momoOrderId, cancellationToken);
        if (!query.IsPaid)
            return false;

        if (query.Amount != order.DiscountedTotal)
        {
            _logger.LogWarning("MoMoQuery amount mismatch for order #{OrderId}: query={QueryAmount}, order={OrderAmount}",
                order.Id, query.Amount, order.DiscountedTotal);
            return false;
        }

        // Nạp lại entity tracked từ _db để cập nhật an toàn
        var tracked = await _db.Orders.FirstOrDefaultAsync(o => o.Id == order.Id, cancellationToken);
        if (tracked is null) return false;

        var confirmed = await ConfirmMoMoOrderIfPendingAsync(tracked, query.TransId, momoOrderId, "MoMo Query", cancellationToken);
        if (confirmed)
        {
            order.Status = tracked.Status;
            order.PaymentStatus = tracked.PaymentStatus;
            order.PaidAtUtc = tracked.PaidAtUtc;
            order.PaidAmount = tracked.PaidAmount;
            order.ProviderTransactionId = tracked.ProviderTransactionId;
            order.ProviderOrderId = tracked.ProviderOrderId;
            HttpContext.Session.Remove($"MoMoPay_{order.Id}");
            LatestMoMoOrderIds.TryRemove(order.Id, out _);
            LastMoMoQueryAt.TryRemove(order.Id, out _);
        }
        return confirmed;
    }

    private MoMoSessionInfo? ReadMoMoSession(int orderId)
    {
        var raw = HttpContext.Session.GetString($"MoMoPay_{orderId}");
        if (string.IsNullOrWhiteSpace(raw)) return null;
        try { return JsonSerializer.Deserialize<MoMoSessionInfo>(raw); }
        catch { return null; }
    }

    private static string? BuildQrDataUri(string? content)
    {
        if (string.IsNullOrWhiteSpace(content)) return null;
        using var gen = new QRCodeGenerator();
        using var data = gen.CreateQrCode(content, QRCodeGenerator.ECCLevel.M);
        var png = new PngByteQRCode(data);
        var bytes = png.GetGraphic(6);
        return "data:image/png;base64," + Convert.ToBase64String(bytes);
    }

    private (string redirectUrl, string ipnUrl) BuildMoMoCallbackUrls()
    {
        var redirectUrl = Url.Action(nameof(MoMoReturn), "Checkout", null, Request.Scheme)
            ?? $"{Request.Scheme}://{Request.Host}/Checkout/MoMoReturn";

        string ipnUrl;
        if (!string.IsNullOrWhiteSpace(_momoOptions.IpnBaseUrl))
        {
            ipnUrl = $"{_momoOptions.IpnBaseUrl.TrimEnd('/')}/Checkout/MoMoIpn";
        }
        else
        {
            ipnUrl = Url.Action(nameof(MoMoIpn), "Checkout", null, Request.Scheme)
                ?? $"{Request.Scheme}://{Request.Host}/Checkout/MoMoIpn";
        }

        return (redirectUrl, ipnUrl);
    }

    private async Task<bool> ConfirmMoMoOrderIfPendingAsync(
        Order order,
        long transId,
        string? providerOrderId,
        string source,
        CancellationToken cancellationToken = default)
    {
        if (order.PaymentMethod != PaymentMethod.MoMo)
            return false;

        var transIdText = transId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var normalizedProviderOrderId = string.IsNullOrWhiteSpace(providerOrderId) ? null : providerOrderId.Trim();
        if (normalizedProviderOrderId is not null && normalizedProviderOrderId.Length > 100)
            normalizedProviderOrderId = normalizedProviderOrderId[..100];

        // Idempotent replay: same order already paid/confirmed with this transaction.
        if (order.PaymentStatus == TaiNgheVN.Core.Entities.PaymentStatus.Paid
            && order.ProviderTransactionId == transIdText
            && order.Status == OrderStatus.Confirmed)
            return true;

        if (order.Status != OrderStatus.Pending)
        {
            // Thanh toán muộn cho đơn đã hủy: tiền đã bị trừ nhưng đơn không còn Pending để xác nhận.
            // Không bỏ qua im lặng — ghi log cảnh báo để admin đối soát/hoàn tiền.
            if (order.Status == OrderStatus.Cancelled)
                await RecordOrphanMoMoPaymentAsync(order, transId, source, cancellationToken);
            return false;
        }

        // Dedup key (transId) must be unique across orders; DB unique index is the final backstop.
        var duplicate = await _db.Orders.AnyAsync(
            o => o.Id != order.Id && o.ProviderTransactionId == transIdText, cancellationToken);
        if (duplicate)
        {
            _logger.LogWarning("MoMo transId {TransId} already recorded for another order; ignoring for order #{OrderId}",
                transIdText, order.Id);
            return false;
        }

        var oldStatus = order.Status;
        var previousPaymentStatus = order.PaymentStatus;
        var previousPaidAt = order.PaidAtUtc;
        var previousPaidAmount = order.PaidAmount;
        var previousProviderTransactionId = order.ProviderTransactionId;
        var previousProviderOrderId = order.ProviderOrderId;

        order.Status = OrderStatus.Confirmed;
        order.PaymentStatus = TaiNgheVN.Core.Entities.PaymentStatus.Paid;
        order.PaidAtUtc = DateTime.UtcNow;
        order.PaidAmount = order.DiscountedTotal;
        order.ProviderTransactionId = transIdText;
        if (normalizedProviderOrderId is not null)
            order.ProviderOrderId = normalizedProviderOrderId;

        var log = new OrderLog
        {
            OrderId = order.Id,
            PerformedBy = source,
            OldStatus = oldStatus,
            NewStatus = OrderStatus.Confirmed,
            Note = $"Thanh toán MoMo thành công (Mã GD: {transId})",
            Timestamp = DateTime.UtcNow
        };
        _db.OrderLogs.Add(log);

        try
        {
            await _db.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateException ex)
        {
            _logger.LogWarning(ex, "Failed to persist MoMo payment for order #{OrderId} transId={TransId}", order.Id, transIdText);
            order.Status = oldStatus;
            order.PaymentStatus = previousPaymentStatus;
            order.PaidAtUtc = previousPaidAt;
            order.PaidAmount = previousPaidAmount;
            order.ProviderTransactionId = previousProviderTransactionId;
            order.ProviderOrderId = previousProviderOrderId;
            _db.Entry(order).State = EntityState.Unchanged;
            _db.Entry(log).State = EntityState.Detached;
            return false;
        }
    }

    /// <summary>
    /// Ghi nhận giao dịch MoMo thành công cho đơn đã Cancelled (orphan payment) vào OrderLog để
    /// admin đối soát/hoàn tiền, đồng thời cảnh báo qua logger. Idempotent theo transId để IPN/Return
    /// lặp lại không sinh log trùng.
    /// </summary>
    private async Task RecordOrphanMoMoPaymentAsync(Order order, long transId, string source, CancellationToken cancellationToken)
    {
        var marker = $"Mã GD: {transId}";
        var alreadyRecorded = await _db.OrderLogs.AnyAsync(
            l => l.OrderId == order.Id && l.Note != null && l.Note.Contains(marker),
            cancellationToken);
        if (alreadyRecorded)
            return;

        var performedBy = $"{source} (orphan)";
        if (performedBy.Length > 100) performedBy = performedBy[..100];

        _db.OrderLogs.Add(new OrderLog
        {
            OrderId = order.Id,
            PerformedBy = performedBy,
            OldStatus = order.Status,
            NewStatus = order.Status,
            Note = $"CẢNH BÁO: MoMo báo thanh toán thành công (Mã GD: {transId}) cho đơn đã hủy. Cần hoàn tiền/đối soát thủ công.",
            Timestamp = DateTime.UtcNow
        });
        await _db.SaveChangesAsync(cancellationToken);

        _logger.LogWarning(
            "ORPHAN MoMo payment for cancelled order #{OrderId}: transId={TransId}, source={Source}, amount={Amount}. Manual refund/reconciliation required.",
            order.Id, transId, source, order.DiscountedTotal);
    }

    // POST: Checkout/PayWithMoMo — thanh toán lại đơn MoMo đang ở trạng thái Pending
    [HttpPost, ValidateAntiForgeryToken, EnableRateLimiting("checkout")]
    public async Task<IActionResult> PayWithMoMo(int orderId)
    {
        var order = await _db.Orders.FirstOrDefaultAsync(o => o.Id == orderId);
        if (order is null) return NotFound();

        var user = await _userManager.GetUserAsync(User);
        if (user is null || order.UserId != user.Id) return NotFound();

        if (order.PaymentMethod != PaymentMethod.MoMo)
        {
            TempData["Error"] = "Đơn hàng này không sử dụng phương thức thanh toán MoMo.";
            return RedirectToAction(nameof(Success), new { orderId });
        }

        if (order.Status != OrderStatus.Pending)
        {
            TempData["Info"] = "Đơn hàng này không còn ở trạng thái chờ thanh toán.";
            return RedirectToAction(nameof(Success), new { orderId });
        }

        var (redirectUrl, ipnUrl) = BuildMoMoCallbackUrls();
        var momoResult = await _momoPayment.CreatePaymentAsync(order, redirectUrl, ipnUrl, HttpContext.RequestAborted);
        if (momoResult.IsSuccess && !string.IsNullOrWhiteSpace(momoResult.PayUrl))
        {
            StoreMoMoSession(order.Id, momoResult);
            await PersistMoMoProviderOrderIdAsync(order, momoResult.MoMoOrderId, HttpContext.RequestAborted);
            return RedirectToAction(nameof(Success), new { orderId });
        }

        TempData["Error"] = momoResult.Message;
        return RedirectToAction(nameof(Success), new { orderId });
    }

    // GET: Checkout/MoMoReturn — MoMo redirect trình duyệt người dùng về sau khi thanh toán
    [HttpGet]
    public async Task<IActionResult> MoMoReturn([FromQuery] MoMoCallbackPayload payload)
    {
        if (!_momoPayment.VerifyCallbackSignature(payload))
        {
            _logger.LogWarning("MoMoReturn invalid signature for momoOrderId={OrderId}", payload.OrderId);
            TempData["Error"] = "Chữ ký phản hồi từ MoMo không hợp lệ.";
            return RedirectToAction("MyOrders", "Account");
        }

        if (!_momoPayment.TryParseOrderId(payload.OrderId, out var orderId))
        {
            TempData["Error"] = "Không xác định được mã đơn hàng từ MoMo.";
            return RedirectToAction("MyOrders", "Account");
        }

        var order = await _db.Orders.FirstOrDefaultAsync(o => o.Id == orderId);
        if (order is null) return NotFound();

        var user = await _userManager.GetUserAsync(User);
        if (user is null || order.UserId != user.Id) return NotFound();

        if (payload.Amount != order.DiscountedTotal)
        {
            _logger.LogWarning("MoMoReturn amount mismatch for order #{OrderId}: payload={PayloadAmount}, order={OrderAmount}",
                order.Id, payload.Amount, order.DiscountedTotal);
            TempData["Error"] = "Số tiền thanh toán MoMo không khớp với đơn hàng.";
            return RedirectToAction(nameof(Success), new { orderId });
        }

        if (payload.ResultCode == 0)
        {
            var confirmed = await ConfirmMoMoOrderIfPendingAsync(order, payload.TransId, payload.OrderId, "MoMo Return", HttpContext.RequestAborted);
            HttpContext.Session.Remove($"MoMoPay_{orderId}");
            if (order.Status == OrderStatus.Cancelled)
            {
                TempData["Error"] = $"MoMo đã ghi nhận thanh toán (Mã GD: {payload.TransId}) nhưng đơn hàng #{orderId} đã bị hủy. " +
                    "Vui lòng liên hệ bộ phận hỗ trợ để được hoàn tiền/đối soát.";
            }
            else if (confirmed || order.Status != OrderStatus.Pending)
            {
                TempData["Success"] = $"Thanh toán MoMo thành công! Mã giao dịch: {payload.TransId}";
            }
            else
            {
                TempData["Error"] = $"Không thể xác nhận thanh toán MoMo cho đơn hàng #{orderId}. Vui lòng liên hệ bộ phận hỗ trợ.";
            }
            return RedirectToAction(nameof(Success), new { orderId });
        }

        var reason = string.IsNullOrWhiteSpace(payload.Message) ? $"mã lỗi {payload.ResultCode}" : payload.Message;
        TempData["Error"] = $"Thanh toán MoMo chưa hoàn tất ({reason}). Đơn hàng #{orderId} vẫn đang chờ thanh toán, bạn có thể thử lại.";
        return RedirectToAction(nameof(Success), new { orderId });
    }

    // POST: Checkout/MoMoIpn — MoMo gọi server-to-server (IPN webhook) xác nhận kết quả thanh toán
    [HttpPost]
    [AllowAnonymous]
    [IgnoreAntiforgeryToken]
    public async Task<IActionResult> MoMoIpn([FromBody] MoMoCallbackPayload? payload)
    {
        if (payload is null || !_momoPayment.VerifyCallbackSignature(payload))
        {
            _logger.LogWarning("MoMoIpn rejected: invalid signature for momoOrderId={OrderId}", payload?.OrderId);
            return BadRequest(new { message = "Invalid signature" });
        }

        if (!_momoPayment.TryParseOrderId(payload.OrderId, out var orderId))
        {
            _logger.LogWarning("MoMoIpn rejected: invalid orderId format {OrderId}", payload.OrderId);
            return BadRequest(new { message = "Invalid orderId" });
        }

        var order = await _db.Orders.FirstOrDefaultAsync(o => o.Id == orderId);
        if (order is null)
            return NotFound(new { message = "Order not found" });

        if (payload.Amount != order.DiscountedTotal)
        {
            _logger.LogWarning("MoMoIpn rejected: amount mismatch for order #{OrderId}: payload={PayloadAmount}, order={OrderAmount}",
                order.Id, payload.Amount, order.DiscountedTotal);
            return BadRequest(new { message = "Amount mismatch" });
        }

        if (payload.ResultCode == 0)
        {
            await ConfirmMoMoOrderIfPendingAsync(order, payload.TransId, payload.OrderId, "MoMo IPN", HttpContext.RequestAborted);
        }
        else
        {
            _logger.LogInformation("MoMoIpn non-zero resultCode={ResultCode} for order #{OrderId}: {Message}",
                payload.ResultCode, order.Id, payload.Message);
        }

        // MoMo v2 IPN expects HTTP 204 No Content on acknowledgement
        return NoContent();
    }

    // GET: Checkout/PaymentCallback?orderId=1&status=Success&txnId=...
    // Chỉ là callback của cổng mô phỏng (Development). Không xác nhận thanh toán thật và
    // không được báo "đã thanh toán" khi Order.Status vẫn Pending.
    public IActionResult PaymentCallback(int orderId, string status, string? txnId)
    {
        if (!_env.IsDevelopment()) return NotFound();

        if (string.Equals(status, "Success", StringComparison.OrdinalIgnoreCase))
        {
            TempData["Info"] = $"Cổng thanh toán mô phỏng (môi trường phát triển) đã giả lập kết quả thành công cho đơn #{orderId}. " +
                "Đây không phải xác nhận thanh toán thật — đơn hàng vẫn đang chờ xác nhận thanh toán.";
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
            var shipLine = order.ShippingFee == 0 ? "Miễn phí" : $"{order.ShippingFee:N0} ₫";
            var emailHtml = $"""
            <h2>Xác nhận đơn hàng #{order.Id}</h2>
            <p>Xin chào <strong>{E(order.ShippingName)}</strong>,</p>
            <p>Đơn hàng của bạn đã được đặt thành công!</p>
            <table border="1" cellpadding="8" cellspacing="0" style="border-collapse:collapse; width:100%;">
                <tr style="background:#f0f0f0;"><th>Sản phẩm</th><th>SL</th><th>Đơn giá</th></tr>
                {itemsHtml}
            </table>
            <p><strong>Tạm tính:</strong> {order.Total:N0} ₫</p>
            <p><strong>Phí vận chuyển:</strong> {shipLine}</p>
            <p><strong>Tổng thanh toán:</strong> {order.DiscountedTotal:N0} ₫</p>
            <p><strong>Thanh toán:</strong> {E(PaymentMethodHelper.GetDisplayName(order.PaymentMethod))}</p>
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
        public string? ShippingProvince { get; set; }
        public string? ShippingDistrict { get; set; }
        public string? ShippingWard { get; set; }
        public string? ShippingDetail { get; set; }
        public string ShippingAddress { get; set; } = string.Empty;
        public string ShippingPhone { get; set; } = string.Empty;
        public string PaymentMethod { get; set; } = "COD";
        public int? AddressId { get; set; }
        public bool SaveAddress { get; set; }
    }

    private object BuildCheckoutSummary(List<TaiNgheVN.Core.Models.CartItem> items, TaiNgheVN.Core.Entities.AppUser? user)
    {
        var subtotal = items.Sum(i => i.Subtotal);
        var membershipLevel = user?.MembershipLevel ?? MembershipLevel.Bronze;
        var discountPercent = user?.DiscountPercent ?? 0;
        var membershipAmount = OrderMath.MembershipDiscountAmount(subtotal, membershipLevel);
        var couponCode = HttpContext.Session.GetString("CouponCode");
        var couponPct = HttpContext.Session.GetInt32("CouponDiscount") ?? 0;
        var couponMax = long.TryParse(HttpContext.Session.GetString("CouponMaxDiscount"), out var maxDisc) ? maxDisc : 0L;
        var couponAmount = OrderMath.CouponDiscountAmount(subtotal, couponPct, couponMax);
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
            couponMaxDiscountAmount = couponMax,
            couponDiscountAmount = couponAmount,
            grandTotal = grand,
            grandTotalFormatted = grand.ToString("N0") + " ₫"
        };
    }

    // GET: Checkout/SummaryJson — cho recalc live (kèm phí ship theo Tỉnh/Thành + Quận/Huyện từ kho Tân Phú)
    [HttpGet]
    public async Task<IActionResult> SummaryJson(string? province, string? district = null)
    {
        var items = _cart.GetCart();
        var user = await _userManager.GetUserAsync(User);
        var baseSummary = BuildCheckoutSummary(items, user);
        var subtotal = items.Sum(i => i.Subtotal);
        var membershipLevel = user?.MembershipLevel ?? MembershipLevel.Bronze;
        var quote = ShippingFeeCalculator.Calculate(province, district, subtotal, membershipLevel);
        var vi = System.Globalization.CultureInfo.GetCultureInfo("vi-VN");
        long grandWithShip = ((dynamic)baseSummary).grandTotal + quote.Fee;
        return Json(new
        {
            success = true,
            summary = baseSummary,
            shipFee = quote.Fee,
            shipFormatted = quote.IsFreeShipping ? "Miễn phí" : quote.Fee.ToString("N0", vi) + " ₫",
            shipZone = quote.Zone,
            estimatedDays = quote.EstimatedDays,
            isFreeShipping = quote.IsFreeShipping,
            grandWithShip,
            grandWithShipFormatted = grandWithShip.ToString("N0", vi) + "₫"
        });
    }

    // POST: api/payment/create — tạo phiên thanh toán qua IPaymentGateway (mock)
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> CreatePayment(int orderId)
    {
        var order = await _orderRepo.GetByIdWithItemsAsync(orderId);
        if (order is null) return Json(new { success = false, message = "Không tìm thấy đơn." });
        var user = await _userManager.GetUserAsync(User);
        if (user is null || order.UserId != user.Id) return Json(new { success = false, message = "Không có quyền." });
        if (order.PaymentMethod == PaymentMethod.MoMo)
        {
            var (redirectUrl, ipnUrl) = BuildMoMoCallbackUrls();
            var momoResult = await _momoPayment.CreatePaymentAsync(order, redirectUrl, ipnUrl, HttpContext.RequestAborted);
            if (!momoResult.IsSuccess) return Json(new { success = false, message = momoResult.Message });
            await PersistMoMoProviderOrderIdAsync(order, momoResult.MoMoOrderId, HttpContext.RequestAborted);
            return Json(new { success = true, txnId = momoResult.RequestId, message = momoResult.Message, paymentUrl = momoResult.PayUrl, qrCodeUrl = momoResult.QrCodeUrl });
        }

        // Không bao giờ trả URL PaymentSimulator ngoài Development; ở môi trường thật
        // chỉ MoMo mới có phiên thanh toán trực tuyến (BankTransfer dùng VietQR + admin đối soát).
        if (!_env.IsDevelopment() || order.PaymentMethod != PaymentMethod.BankTransfer || _vietQrOptions.IsConfigured)
        {
            return Json(new { success = false, message = "Phương thức thanh toán này không hỗ trợ tạo phiên thanh toán trực tuyến." });
        }

        var result = await _paymentGateway.ProcessPayment(order);
        if (!result.IsSuccess) return Json(new { success = false, message = result.Message });
        return Json(new { success = true, txnId = result.TransactionId, message = result.Message, paymentUrl = Url.Action("BankGateway", "PaymentSimulator", new { orderId, amount = order.DiscountedTotal, returnUrl = Url.Action("PaymentCallback", "Checkout", new { orderId }, Request.Scheme) }) });
    }

    // GET: api/payment/status — trạng thái đơn (poll cho trang Success + chủ động query MoMo nếu đang Pending)
    [HttpGet]
    public async Task<IActionResult> PaymentStatus(int orderId)
    {
        var order = await _orderRepo.GetByIdWithItemsAsync(orderId);
        if (order is null) return Json(new { success = false, message = "Không tìm thấy đơn." });
        var user = await _userManager.GetUserAsync(User);
        if (user is null || order.UserId != user.Id)
            return StatusCode(403, new { success = false, message = "Không có quyền." });

        if (order.PaymentMethod == PaymentMethod.MoMo
            && (order.Status == OrderStatus.Pending || order.Status == OrderStatus.Cancelled))
        {
            await TrySyncMoMoOrderStatusAsync(order, HttpContext.RequestAborted);
        }

        return Json(new
        {
            success = true,
            orderId,
            status = order.Status.ToString(),
            paymentStatus = order.PaymentStatus.ToString(),
            paymentMethod = order.PaymentMethod.ToString(),
            paidAtUtc = order.PaidAtUtc,
            paidAmount = order.PaidAmount,
            providerTransactionId = order.ProviderTransactionId,
            providerOrderId = order.ProviderOrderId,
            total = order.DiscountedTotal
        });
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
                if (string.IsNullOrWhiteSpace(dto.ShippingProvince)) dto.ShippingProvince = chosen.Province;
                if (string.IsNullOrWhiteSpace(dto.ShippingDistrict)) dto.ShippingDistrict = chosen.District;
                if (string.IsNullOrWhiteSpace(dto.ShippingWard)) dto.ShippingWard = chosen.Ward;
                if (string.IsNullOrWhiteSpace(dto.ShippingDetail)) dto.ShippingDetail = chosen.Detail;
                if (string.IsNullOrWhiteSpace(dto.ShippingAddress)) dto.ShippingAddress = chosen.FullAddress;
                if (string.IsNullOrWhiteSpace(dto.ShippingPhone)) dto.ShippingPhone = chosen.Phone;
            }
        }

        if (string.IsNullOrWhiteSpace(dto.ShippingAddress))
        {
            dto.ShippingAddress = ComposeShippingAddress(dto.ShippingDetail, dto.ShippingWard, dto.ShippingDistrict, dto.ShippingProvince);
        }

        if (string.IsNullOrWhiteSpace(dto.ShippingName) || string.IsNullOrWhiteSpace(dto.ShippingAddress) || string.IsNullOrWhiteSpace(dto.ShippingPhone))
            return Json(new { success = false, message = "Vui lòng nhập đầy đủ họ tên, địa chỉ, SĐT." });
        if (dto.ShippingName.Length > 100 || dto.ShippingAddress.Length > 300 || dto.ShippingPhone.Length > 20)
            return Json(new { success = false, message = "Thông tin giao hàng quá dài." });
        if (!VnPhone.IsValid(dto.ShippingPhone))
            return Json(new { success = false, message = "Số điện thoại VN không hợp lệ (09xx/03xx 10 số)." });

        if (!Enum.TryParse<PaymentMethod>(dto.PaymentMethod, true, out var payMethod) || !Enum.IsDefined(typeof(PaymentMethod), payMethod))
            return Json(new { success = false, message = "Phương thức thanh toán không hợp lệ." });

        if (payMethod == PaymentMethod.BankTransfer && !_vietQrOptions.IsConfigured && !_env.IsDevelopment())
            return Json(new { success = false, message = "Chuyển khoản ngân hàng (VietQR) chưa được cấu hình. Vui lòng chọn phương thức thanh toán khác." });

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
            HttpContext.Session.Remove("CouponMaxDiscount");
            return Json(new { success = false, message = couponError });
        }

        var discountPercent = user.DiscountPercent;
        var membershipAmount = OrderMath.MembershipDiscountAmount(subtotal, user.MembershipLevel);
        var couponPct = coupon?.DiscountPercent ?? 0;
        var couponAmount = OrderMath.CouponDiscountAmount(subtotal, couponPct, coupon?.MaxDiscountAmount ?? 0);
        var shipQuoteJson = ShippingFeeCalculator.Calculate(dto.ShippingProvince, dto.ShippingDistrict, subtotal, user.MembershipLevel);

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
                    UserId = user.Id,
                    ReceiverName = trimmedName,
                    Phone = trimmedPhone,
                    Province = string.IsNullOrWhiteSpace(dto.ShippingProvince) ? null : dto.ShippingProvince.Trim(),
                    District = string.IsNullOrWhiteSpace(dto.ShippingDistrict) ? null : dto.ShippingDistrict.Trim(),
                    Ward = string.IsNullOrWhiteSpace(dto.ShippingWard) ? null : dto.ShippingWard.Trim(),
                    Detail = !string.IsNullOrWhiteSpace(dto.ShippingDetail) ? dto.ShippingDetail.Trim() : dto.ShippingAddress.Trim(),
                    IsDefault = !hasAny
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
                shipQuoteJson.Fee, dto.ShippingName.Trim(), dto.ShippingAddress.Trim(), dto.ShippingPhone.Trim(), payMethod);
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
        HttpContext.Session.Remove("CouponMaxDiscount");

        await NotifyAdminNewOrderAsync(order);
        await SendOrderConfirmationEmailAsync(order, lines, user.Email);

        string? redirect;
        string? paymentError = null;
        string? momoPayUrl = null;
        string? momoQrCodeUrl = null;
        if (payMethod == PaymentMethod.MoMo)
        {
            var (redirectUrl, ipnUrl) = BuildMoMoCallbackUrls();
            var momoResult = await _momoPayment.CreatePaymentAsync(order, redirectUrl, ipnUrl, HttpContext.RequestAborted);
            if (momoResult.IsSuccess && !string.IsNullOrWhiteSpace(momoResult.PayUrl))
            {
                StoreMoMoSession(order.Id, momoResult);
                await PersistMoMoProviderOrderIdAsync(order, momoResult.MoMoOrderId, HttpContext.RequestAborted);
                momoPayUrl = momoResult.PayUrl;
                momoQrCodeUrl = momoResult.QrCodeUrl;
            }
            else
            {
                paymentError = momoResult.Message;
            }
            redirect = Url.Action(nameof(Success), new { orderId = order.Id });
        }
        else if (payMethod == PaymentMethod.BankTransfer)
        {
            redirect = _vietQrOptions.IsConfigured || !_env.IsDevelopment()
                ? Url.Action(nameof(Success), new { orderId = order.Id })
                : Url.Action("BankGateway", "PaymentSimulator", new { orderId = order.Id, amount = order.DiscountedTotal, returnUrl = Url.Action("PaymentCallback", "Checkout", new { orderId = order.Id }, Request.Scheme) });
        }
        else
        {
            redirect = Url.Action(nameof(Success), new { orderId = order.Id });
        }
        return Json(new { success = true, message = paymentError is null ? "Đặt hàng thành công!" : $"Đặt hàng thành công nhưng chưa mở được cổng MoMo: {paymentError}", orderId = order.Id, redirectUrl = redirect, paymentMethod = payMethod.ToString(), paymentError, momoPayUrl, momoQrCodeUrl });
    }

    // GET: Checkout/Success?orderId=1
    public async Task<IActionResult> Success(int orderId)
    {
        var order = await _orderRepo.GetByIdWithItemsAsync(orderId);
        if (order is null) return NotFound();

        // Ensure user can only see their own order
        var user = await _userManager.GetUserAsync(User);
        if (user is null || order.UserId != user.Id)
            return NotFound();

        ViewBag.PointsEarned = order.PointsEarned;
        ViewBag.NewMembershipLevel = MembershipHelper.GetDisplayName(user.MembershipLevel);
        ViewBag.TotalPoints = user.MembershipPoints;

        if (order.PaymentMethod == PaymentMethod.MoMo
            && (order.Status == OrderStatus.Pending || order.Status == OrderStatus.Cancelled))
        {
            await TrySyncMoMoOrderStatusAsync(order, HttpContext.RequestAborted);
        }

        if (order.PaymentMethod == PaymentMethod.MoMo && order.Status == OrderStatus.Pending)
        {
            var momo = ReadMoMoSession(order.Id);
            if (momo is not null)
            {
                ViewBag.MoMoPayUrl = momo.PayUrl;
                ViewBag.MoMoDeeplink = momo.Deeplink;
                var qrTarget = !string.IsNullOrWhiteSpace(momo.QrCodeUrl) ? momo.QrCodeUrl : momo.PayUrl;
                ViewBag.MoMoQrDataUri = BuildQrDataUri(qrTarget);
            }
        }

        if (order.PaymentMethod == PaymentMethod.BankTransfer && order.Status == OrderStatus.Pending && _vietQrOptions.IsConfigured)
        {
            ViewBag.VietQrImageUrl = _vietQrOptions.BuildQrImageUrl(order.Id, order.DiscountedTotal);
            ViewBag.VietQrTransferContent = _vietQrOptions.BuildTransferContent(order.Id);
            ViewBag.VietQrBankName = _vietQrOptions.BankName;
            ViewBag.VietQrAccountNo = _vietQrOptions.AccountNo;
            ViewBag.VietQrAccountName = _vietQrOptions.AccountName.Trim().ToUpperInvariant();
            ViewBag.BankTransferNotified = order.PaymentStatus == TaiNgheVN.Core.Entities.PaymentStatus.PendingConfirmation;
        }

        return View(order);
    }

    // POST: Checkout/ConfirmBankTransferNotice — khách xác nhận đã chuyển khoản VietQR để Admin đối soát nhanh
    [HttpPost, ValidateAntiForgeryToken, EnableRateLimiting("checkout")]
    public async Task<IActionResult> ConfirmBankTransferNotice(int orderId)
    {
        var order = await _db.Orders.FirstOrDefaultAsync(o => o.Id == orderId);
        if (order is null) return NotFound();

        var user = await _userManager.GetUserAsync(User);
        if (user is null || order.UserId != user.Id) return NotFound();

        if (order.PaymentMethod != PaymentMethod.BankTransfer || order.Status != OrderStatus.Pending)
        {
            return RedirectToAction(nameof(Success), new { orderId });
        }

        if (order.PaymentStatus == TaiNgheVN.Core.Entities.PaymentStatus.Paid)
        {
            return RedirectToAction(nameof(Success), new { orderId });
        }

        // Ghi nhận báo chuyển khoản vào payment state (SSOT) thay vì chỉ dựa vào OrderLog string.
        // Transition nguyên tử Pending/Unpaid → PendingConfirmation để 2 POST đồng thời không sinh log trùng.
        var notifiedNow = false;
        if (_db.Database.IsRelational())
        {
            var updated = await _db.Orders
                .Where(o => o.Id == orderId
                    && o.PaymentMethod == PaymentMethod.BankTransfer
                    && o.Status == OrderStatus.Pending
                    && (o.PaymentStatus == TaiNgheVN.Core.Entities.PaymentStatus.Unpaid || o.PaymentStatus == TaiNgheVN.Core.Entities.PaymentStatus.Pending))
                .ExecuteUpdateAsync(s => s.SetProperty(o => o.PaymentStatus, TaiNgheVN.Core.Entities.PaymentStatus.PendingConfirmation));

            if (updated > 0)
                notifiedNow = true;
            await _db.Entry(order).ReloadAsync();
        }
        else if (order.PaymentStatus == TaiNgheVN.Core.Entities.PaymentStatus.Unpaid || order.PaymentStatus == TaiNgheVN.Core.Entities.PaymentStatus.Pending)
        {
            order.PaymentStatus = TaiNgheVN.Core.Entities.PaymentStatus.PendingConfirmation;
            notifiedNow = true;
        }

        if (notifiedNow)
        {
            var transferContent = _vietQrOptions.BuildTransferContent(order.Id);
            _db.OrderLogs.Add(new OrderLog
            {
                OrderId = order.Id,
                PerformedBy = "Customer VietQR",
                OldStatus = order.Status,
                NewStatus = order.Status,
                Note = $"Khách báo đã chuyển khoản VietQR ({_vietQrOptions.BankName} · {order.DiscountedTotal:N0}₫ · ND: {transferContent}). Chờ Admin đối soát.",
                Timestamp = DateTime.UtcNow
            });
            await _db.SaveChangesAsync();

            try
            {
                await _adminHub.Clients.Group("Admins").SendAsync("NewOrder", new
                {
                    orderId = order.Id,
                    customerName = $"{order.ShippingName} (đã CK VietQR)",
                    total = order.DiscountedTotal,
                    totalFormatted = order.DiscountedTotal.ToString("N0") + " ₫",
                    itemCount = 0,
                    paymentMethod = "VietQR",
                    time = DateTime.Now.ToString("HH:mm dd/MM")
                });
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "SignalR VietQR transfer notice failed for order #{OrderId}", order.Id);
            }
        }

        TempData["Success"] = "Đã gửi thông báo chuyển khoản! Shop sẽ đối soát MBBank và xác nhận đơn hàng trong ít phút.";
        return RedirectToAction(nameof(Success), new { orderId });
    }
}

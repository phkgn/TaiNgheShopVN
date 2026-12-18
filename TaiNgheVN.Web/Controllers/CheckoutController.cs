using System.ComponentModel.DataAnnotations;
using System.Data;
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
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TaiNgheVN.Core;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Core.Interfaces;
using TaiNgheVN.Core.Models;
using TaiNgheVN.Core.Pricing;
using TaiNgheVN.Core.Validation;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Infrastructure.Services;
using TaiNgheVN.Web.Hubs;
using TaiNgheVN.Web.Models;
using TaiNgheVN.Web.Services;
using PaymentState = TaiNgheVN.Core.Entities.PaymentStatus;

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
    private readonly PaymentOptions _paymentOptions;
    private readonly TimeProvider _timeProvider;
    private readonly Services.StockService _stock;
    private readonly IConfiguration _configuration;
    private readonly ILogger<CheckoutController> _logger;
    private readonly IWebHostEnvironment _env;
    private readonly Services.VnLocationsService _locations;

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
        IOptions<VietQrOptions>? vietQrOptions = null,
        IOptions<PaymentOptions>? paymentOptions = null,
        TimeProvider? timeProvider = null,
        Services.VnLocationsService? locations = null)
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
        _paymentOptions = paymentOptions?.Value ?? new PaymentOptions();
        _timeProvider = timeProvider ?? TimeProvider.System;
        _stock = stock;
        _configuration = configuration;
        _logger = logger;
        _env = env;
        _locations = locations ?? new Services.VnLocationsService(env, NullLogger<Services.VnLocationsService>.Instance);
    }

    private const int MaxIdempotencyKeyLength = 64;
    private const string InvalidIdempotencyKeyMessage = "Mã biểu mẫu không hợp lệ. Vui lòng tải lại trang và thử lại.";

    private static string? NormalizeIdempotencyKey(string? rawKey)
    {
        if (string.IsNullOrWhiteSpace(rawKey)) return null;
        var trimmed = rawKey.Trim();
        return trimmed.Length == 0 ? null : trimmed;
    }

    /// <summary>
    /// Availability SSOT shared by checkout rendering, PlaceOrder and PlaceOrderJson.
    /// COD is always available; MoMo needs complete credentials; BankTransfer needs VietQR
    /// (or the Development-only simulator, as guaranteed by PAYMENT-001 fail-closed rules).
    /// </summary>
    private PaymentMethodAvailability BuildPaymentAvailability()
        => PaymentMethodAvailability.Create(
            moMoConfigured: _momoOptions.IsConfigured,
            vietQrConfigured: _vietQrOptions.IsConfigured,
            isDevelopment: _env.IsDevelopment());

    private static string ResolveViewIdempotencyKey(string? normalizedKey)
        => normalizedKey is { Length: > 0 and <= MaxIdempotencyKeyLength }
            ? normalizedKey
            : Guid.NewGuid().ToString("N");

    private async Task<Order?> FindOrderByIdempotencyKeyAsync(string userId, string idempotencyKey)
        => await _db.Orders.AsNoTracking()
            .FirstOrDefaultAsync(o => o.UserId == userId && o.IdempotencyKey == idempotencyKey);

    private static string ComposeShippingAddress(string? detail, string? ward, string? district, string? province)
        => CheckoutShippingValidation.ComposeAddress(detail, ward, district, province);

    /// <summary>
    /// ISSUE-CART-010: map form/dto fields to the shared shipping validation pipeline.
    /// </summary>
    private static CheckoutShippingInput ToShippingInput(CheckoutViewModel vm) => new(
        vm.ShippingName,
        vm.ShippingProvince,
        vm.ShippingDistrict,
        vm.ShippingWard,
        vm.ShippingDetail,
        vm.ShippingAddress,
        vm.ShippingPhone);

    private static CheckoutShippingInput ToShippingInput(PlaceOrderJsonDto dto) => new(
        dto.ShippingName,
        dto.ShippingProvince,
        dto.ShippingDistrict,
        dto.ShippingWard,
        dto.ShippingDetail,
        dto.ShippingAddress,
        dto.ShippingPhone);

    private void ApplyShippingErrors(IEnumerable<CheckoutShippingFieldError> errors)
    {
        foreach (var error in errors)
            AddModelErrorIfNone(error.Field, error.Message);
    }

    /// <summary>
    /// ISSUE-CART-010: clear stale/binding ModelState entries for shipping fields so the shared
    /// pipeline validates the trimmed values (trim before length) with the same rules as JSON.
    /// </summary>
    private void ClearShippingFieldModelState()
    {
        var fields = new[]
        {
            nameof(CheckoutViewModel.ShippingName),
            nameof(CheckoutViewModel.ShippingProvince),
            nameof(CheckoutViewModel.ShippingDistrict),
            nameof(CheckoutViewModel.ShippingWard),
            nameof(CheckoutViewModel.ShippingDetail),
            nameof(CheckoutViewModel.ShippingAddress),
            nameof(CheckoutViewModel.ShippingPhone)
        };
        foreach (var key in ModelState.Keys.ToList())
        {
            if (fields.Any(f => key == f || key.EndsWith("." + f, StringComparison.Ordinal)))
                ModelState.Remove(key);
        }
    }

    /// <summary>
    /// ISSUE-CART-006: điền một trường từ sổ địa chỉ rồi validate lại bằng chính attribute
    /// của CheckoutViewModel (Required/StringLength/VnPhone) thay vì xoá ModelState mù.
    /// </summary>
    private void InjectAddressField(CheckoutViewModel vm, string propertyName, string? value)
    {
        var prop = typeof(CheckoutViewModel).GetProperty(propertyName);
        if (prop is null || prop.PropertyType != typeof(string)) return;
        var normalized = (value ?? string.Empty).Trim();
        prop.SetValue(vm, normalized);
        ModelState.Remove(propertyName);
        var results = new List<ValidationResult>();
        if (!Validator.TryValidateProperty(normalized, new ValidationContext(vm) { MemberName = propertyName }, results))
        {
            foreach (var result in results)
            {
                var message = !string.IsNullOrWhiteSpace(result.ErrorMessage)
                    ? result.ErrorMessage
                    : propertyName == nameof(CheckoutViewModel.ShippingPhone)
                        ? VnPhone.ValidationMessage
                        : "Giá trị không hợp lệ.";
                ModelState.AddModelError(propertyName, message!);
            }
        }
    }

    private void AddModelErrorIfNone(string key, string message)
    {
        if (ModelState.TryGetValue(key, out var entry) && entry.Errors.Count > 0) return;
        ModelState.AddModelError(key, message);
    }

    /// <summary>
    /// ISSUE-PRICING-001: thêm lỗi ModelState vào đúng trường Tỉnh/Quận khi cặp địa giới thiếu
    /// hoặc không thuộc danh mục 63 tỉnh / quan hệ cha-con.
    /// </summary>
    private void AddShippingLocationErrors(ShippingLocationResolution resolution, bool includeBothWhenAllMissing = false)
    {
        switch (resolution.Error)
        {
            case ShippingLocationError.ProvinceRequired:
            case ShippingLocationError.ProvinceInvalid:
                AddModelErrorIfNone(
                    nameof(CheckoutViewModel.ShippingProvince),
                    resolution.ErrorMessage ?? ShippingLocationMessages.ProvinceInvalid);
                if (includeBothWhenAllMissing && resolution.Error == ShippingLocationError.ProvinceRequired)
                {
                    AddModelErrorIfNone(
                        nameof(CheckoutViewModel.ShippingDistrict),
                        ShippingLocationMessages.DistrictRequired);
                }
                break;
            case ShippingLocationError.DistrictRequired:
            case ShippingLocationError.DistrictInvalid:
                AddModelErrorIfNone(
                    nameof(CheckoutViewModel.ShippingDistrict),
                    resolution.ErrorMessage ?? ShippingLocationMessages.DistrictInvalid);
                break;
        }
    }

    private bool IsAddressConsistentWithLocation(ShippingLocationResolution resolution, string? addressText)
        => resolution.Province is not null
           && resolution.District is not null
           && _locations.IsAddressConsistent(resolution.Province, resolution.District, addressText);

    private string? CanonicalizeWard(VnDistrictDto district, string? ward)
    {
        if (string.IsNullOrWhiteSpace(ward)) return null;
        var matched = _locations.MatchWard(district, ward);
        return matched?.Name ?? ward.Trim();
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
        var subtotal = items.Sum(i => i.Subtotal);

        var vm = new CheckoutViewModel
        {
            Items = items,
            Subtotal = subtotal,
            // Auto-fill shipping từ sổ địa chỉ (mặc định) → fallback profile cũ
            ShippingName = user?.FullName ?? string.Empty,
            ShippingAddress = user?.Address ?? string.Empty,
            ShippingPhone = user?.PhoneNumber ?? string.Empty,
            PaymentMethod = PaymentMethod.COD,
            PaymentAvailability = BuildPaymentAvailability()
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

        // ISSUE-PRICING-001: chỉ tính phí từ cặp Tỉnh/Quận đã xác thực trong danh mục;
        // địa chỉ legacy thiếu Province/District được suy ra từ chuỗi địa chỉ, còn lại báo lỗi
        // thay vì âm thầm tính mức 30.000₫ "Toàn quốc".
        var addressTextForParse = !string.IsNullOrWhiteSpace(vm.ShippingAddress)
            ? vm.ShippingAddress
            : vm.ShippingDetail;
        var locationResolution = _locations.ResolveProvinceDistrict(vm.ShippingProvince, vm.ShippingDistrict);
        var locationConsistent = locationResolution.IsValid
            && IsAddressConsistentWithLocation(locationResolution, vm.ShippingAddress)
            && IsAddressConsistentWithLocation(locationResolution, vm.ShippingDetail);
        if (!locationResolution.IsValid || !locationConsistent)
        {
            var parsedLegacy = _locations.ParseAddress(addressTextForParse);
            if (parsedLegacy is not null)
            {
                vm.ShippingProvince = parsedLegacy.Province.Name;
                vm.ShippingDistrict = parsedLegacy.DistrictName;
                if (!string.IsNullOrWhiteSpace(parsedLegacy.Detail)) vm.ShippingDetail = parsedLegacy.Detail;
                if (!string.IsNullOrWhiteSpace(parsedLegacy.Ward)) vm.ShippingWard = parsedLegacy.Ward;
                var recomposed = ComposeShippingAddress(vm.ShippingDetail, vm.ShippingWard, vm.ShippingDistrict, vm.ShippingProvince);
                if (!string.IsNullOrWhiteSpace(recomposed)) vm.ShippingAddress = recomposed;
                locationResolution = _locations.ResolveProvinceDistrict(vm.ShippingProvince, vm.ShippingDistrict);
                locationConsistent = locationResolution.IsValid
                    && IsAddressConsistentWithLocation(locationResolution, vm.ShippingAddress)
                    && IsAddressConsistentWithLocation(locationResolution, vm.ShippingDetail);
            }
        }

        ShippingQuote shipQuote;
        if (locationResolution.IsValid && locationConsistent)
        {
            vm.ShippingProvince = locationResolution.Province!.Name;
            vm.ShippingDistrict = locationResolution.District!.Name;
            vm.ShippingWard = CanonicalizeWard(locationResolution.District, vm.ShippingWard);
            shipQuote = ShippingFeeCalculator.Calculate(
                vm.ShippingProvince, vm.ShippingDistrict, subtotal, membershipLevel);
        }
        else
        {
            AddShippingLocationErrors(locationResolution, includeBothWhenAllMissing: true);
            if (locationResolution.IsValid)
                AddModelErrorIfNone(nameof(CheckoutViewModel.ShippingAddress), ShippingLocationMessages.AddressMismatch);
            shipQuote = new ShippingQuote(0, string.Empty, string.Empty, false);
        }

        var summaryService = new Services.CartSummaryService(_db, HttpContext.Session);
        var result = await summaryService.BuildAsync(items, membershipLevel, shipQuote.Fee);
        if (result.CouponCleared)
            TempData["Info"] = (result.CouponError ?? "Mã giảm giá không còn hiệu lực.") + " Đã hủy mã giảm giá.";
        var summary = result.Summary;

        vm.Subtotal = summary.Subtotal;
        vm.DiscountPercent = summary.MembershipDiscountPercent;
        vm.DiscountAmount = summary.MembershipDiscountAmount;
        vm.CouponCode = summary.CouponCode;
        vm.CouponDiscountPercent = summary.CouponDiscountPercent;
        vm.CouponMaxDiscountAmount = summary.CouponMaxDiscountAmount;
        vm.CouponDiscountAmount = summary.CouponDiscountAmount;
        vm.MembershipLevel = user is not null ? MembershipHelper.GetDisplayName(user.MembershipLevel) : null;
        vm.MembershipBadgeClass = user is not null ? MembershipHelper.GetBadgeClass(user.MembershipLevel) : null;
        vm.ShippingFee = summary.ShippingFee;
        vm.ShippingZone = shipQuote.Zone;
        vm.ShippingEstimatedDays = shipQuote.EstimatedDays;
        vm.GrandTotal = summary.GrandTotal;

        // Server-issued idempotency token: form resubmits reuse it, each fresh render gets a new one.
        ViewBag.IdempotencyKey = Guid.NewGuid().ToString("N");
        return View(vm);
    }

    private sealed record PricedLine(Product Product, int VariantId, string? VariantInfo, int Quantity, long UnitPrice);

    /// <summary>
    /// Tính lại giá từ DB cho từng dòng giỏ (không tin UnitPrice lưu ở session),
    /// đồng thời chặn dòng không chọn biến thể với sản phẩm có biến thể / số lượng âm.
    /// </summary>
    private async Task<(List<PricedLine>? lines, long subtotal, string? error)> PriceCartAsync(List<TaiNgheVN.Core.Models.CartItem> items)
    {
        var lines = new List<PricedLine>();
        long subtotal = 0;

        var productIds = items.Select(i => i.ProductId).Distinct().ToList();
        var products = productIds.Count == 0
            ? new Dictionary<int, Product>()
            : await _db.Products
                .Include(p => p.Variants)
                .Where(p => productIds.Contains(p.Id))
                .ToDictionaryAsync(p => p.Id);

        foreach (var ci in items)
        {
            if (ci.Quantity <= 0) return (null, 0, "Số lượng sản phẩm trong giỏ không hợp lệ.");
            products.TryGetValue(ci.ProductId, out var product);
            if (product is null) return (null, 0, $"Sản phẩm \"{ci.ProductName}\" không còn tồn tại.");

            var resolved = CartPricing.Resolve(product, ci.VariantId);
            if (!resolved.IsValid)
            {
                if (ci.VariantId > 0 && resolved.VariantInfo == CartPricing.MissingVariantInfo)
                    return (null, 0, $"Biến thể của \"{product.Name}\" không còn tồn tại.");
                if (ci.VariantId == 0 && product.Variants.Count > 0)
                    return (null, 0, $"Vui lòng chọn biến thể cho \"{product.Name}\".");
                return (null, 0, resolved.Error ?? "Giỏ hàng không hợp lệ.");
            }

            lines.Add(new PricedLine(product, ci.VariantId, resolved.VariantInfo, ci.Quantity, resolved.UnitPrice));
            subtotal += resolved.UnitPrice * ci.Quantity;
        }
        return (lines, subtotal, null);
    }

    private async Task<(Order? order, string? error, bool isReplay)> CreateOrderAsync(
        AppUser user, List<PricedLine> lines, long subtotal, int discountPercent, long membershipDiscount,
        Coupon? coupon, long couponDiscount, long shippingFee,
        string shippingName, string shippingAddress, string shippingPhone, PaymentMethod payMethod,
        string? idempotencyKey,
        string? shippingProvince = null, string? shippingDistrict = null,
        string? shippingZone = null, string? shippingEstimatedDays = null)
    {
        // ISSUE-PRICING-009: phòng thủ nhiều lớp trước khi mở transaction/trừ kho/tiêu coupon.
        // Giá hiệu lực từng dòng đã được PriceCartAsync kiểm tra > 0; chặn thêm subtotal hoặc
        // tổng tiền hàng sau giảm giá <= 0 để không bao giờ tạo đơn 0₫/âm kèm trừ kho/points.
        if (lines.Count == 0 || subtotal <= 0)
            return (null, "Giá trị đơn hàng không hợp lệ. Vui lòng kiểm tra lại giỏ hàng.", false);

        long goodsTotal = OrderMath.GrandTotal(subtotal, membershipDiscount, couponDiscount);
        if (goodsTotal <= 0)
            return (null, "Tổng tiền hàng sau giảm giá phải lớn hơn 0₫. Vui lòng kiểm tra lại mã giảm giá.", false);

        long finalShippingFee = Math.Max(0L, shippingFee);
        long grandTotal = goodsTotal + finalShippingFee;

        var orderItems = lines.Select(l => new OrderItem
        {
            ProductId = l.Product.Id,
            VariantId = l.VariantId > 0 ? l.VariantId : null,
            VariantInfo = l.VariantInfo,
            Quantity = l.Quantity,
            UnitPrice = l.UnitPrice
        }).ToList();

        // Tích điểm chỉ tính trên tiền hàng sau giảm (không tích điểm trên phí vận chuyển)
        var pointsEarned = (int)(goodsTotal / 10_000);
        var nowUtc = _timeProvider.GetUtcNow().UtcDateTime;
        var order = new Order
        {
            OrderDate = nowUtc,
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
            ShippingProvince = shippingProvince,
            ShippingDistrict = shippingDistrict,
            ShippingZone = shippingZone,
            ShippingEstimatedDays = shippingEstimatedDays,
            PaymentMethod = payMethod,
            PaymentStatus = PaymentStatusHelper.InitialStatus(payMethod),
            // ISSUE-PAYMENT-007: đơn online Pending giữ kho/coupon có hạn thanh toán hữu hạn;
            // COD không có expiry (null) và không bao giờ bị job hết hạn hủy.
            PaymentExpiresAtUtc = payMethod == PaymentMethod.COD
                ? null
                : nowUtc.Add(_paymentOptions.GetPendingExpiryTtl()),
            IdempotencyKey = idempotencyKey,
            OrderItems = orderItems
        };

        // Serializable (SQLite BEGIN IMMEDIATE) lấy write lock trước khi kiểm tra key: request
        // thứ hai cùng key phải chờ request đầu commit rồi đọc thấy đơn cũ thay vì trừ kho lần nữa.
        await using var transaction = await _db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
        try
        {
            if (idempotencyKey is not null)
            {
                var existing = await _db.Orders.AsNoTracking()
                    .FirstOrDefaultAsync(o => o.UserId == user.Id && o.IdempotencyKey == idempotencyKey);
                if (existing is not null)
                {
                    await transaction.RollbackAsync();
                    return (existing, null, true);
                }
            }

            // ISSUE-DB-015: địa chỉ tự lưu khi checkout được chuẩn bị trước transaction nên
            // cờ IsDefault có thể đã cũ. Đánh giá lại bên trong write transaction để không tạo
            // 2 default / không vi phạm filtered unique index khi 2 checkout đồng thời.
            var pendingAddresses = _db.ChangeTracker.Entries<UserAddress>()
                .Where(e => e.State == EntityState.Added)
                .Select(e => e.Entity)
                .ToList();
            foreach (var group in pendingAddresses.GroupBy(a => a.UserId))
            {
                var hasDefault = await _db.UserAddresses
                    .AnyAsync(a => a.UserId == group.Key && a.IsDefault);
                foreach (var pending in group)
                {
                    if (!hasDefault)
                    {
                        pending.IsDefault = true;
                        hasDefault = true;
                    }
                    else
                    {
                        pending.IsDefault = false;
                    }
                }
            }

            // Trừ kho nguyên tử trong transaction (tránh oversell khi đặt hàng đồng thời)
            foreach (var line in lines)
            {
                var product = line.Product;
                var (ok, err) = await _stock.DeductForSaleAsync(product, line.VariantId, line.Quantity, "Order(pending)", user.FullName ?? user.Email ?? "customer", user.Id);
                if (!ok)
                {
                    await transaction.RollbackAsync();
                    return (null, err ?? $"\"{product.Name}\" đã hết hàng trong lúc xử lý. Vui lòng thử lại.", false);
                }
            }

            // Trừ lượt coupon nguyên tử trong transaction (tránh vượt MaxUsage do request đồng thời)
            if (coupon is not null)
            {
                var couponNowUtc = _timeProvider.GetUtcNow().UtcDateTime;
                if (_db.Database.IsRelational())
                {
                    var couponUpdated = await _db.Coupons
                        .Where(c => c.Id == coupon.Id)
                        .Where(Coupon.IsUsableAt(couponNowUtc))
                        .ExecuteUpdateAsync(s => s.SetProperty(c => c.TimesUsed, c => c.TimesUsed + 1));
                    if (couponUpdated == 0)
                    {
                        await transaction.RollbackAsync();
                        return (null, "Mã giảm giá không còn hiệu lực.", false);
                    }
                }
                else
                {
                    await _db.Entry(coupon).ReloadAsync();
                    if (!coupon.IsValidAt(couponNowUtc))
                    {
                        await transaction.RollbackAsync();
                        return (null, "Mã giảm giá không còn hiệu lực.", false);
                    }
                    coupon.TimesUsed++;
                }
            }

            // Điểm thành viên (PointsEarned) được lưu trên Order và chỉ cộng vào AppUser.MembershipPoints
            // khi đơn chuyển sang trạng thái Delivered (chống trục lợi đặt đơn COD ảo nâng hạng VIP rồi hủy).

            // ISSUE-ORDER-008: mọi đơn tạo từ Checkout phải có log khởi tạo Pending trong cùng
            // transaction với Order/OrderItems/StockLog, cùng contract với DemoDataSeeder.AddOrderLogs.
            var performedBy = NormalizeShortText(user.FullName, OrderLog.PerformedByMaxLength)
                ?? NormalizeShortText(user.Email, OrderLog.PerformedByMaxLength)
                ?? "customer";
            order.OrderLogs.Add(new OrderLog
            {
                Timestamp = order.OrderDate,
                PerformedBy = performedBy,
                UserId = user.Id,
                OldStatus = null,
                NewStatus = OrderStatus.Pending,
                Note = "Đơn hàng được tạo."
            });

            await _orderRepo.AddAsync(order);
            await _db.SaveChangesAsync();
            // Gán lại ReferenceId cho các StockLog vừa tạo (lúc trừ kho chưa có OrderId)
            foreach (var log in _db.StockLogs.Local.Where(l => l.ReferenceId == "Order(pending)").ToList())
                log.ReferenceId = $"Order#{order.Id}";
            await _db.SaveChangesAsync();
            await transaction.CommitAsync();
            // ISSUE-CATALOG-016: đơn đã trừ kho (StockService.DeductForSaleAsync) → invalidate suggest sau commit.
            TaiNgheVN.Web.Services.CatalogSuggestCache.Invalidate(HttpContext);
        }
        catch (DbUpdateException ex) when (idempotencyKey is not null)
        {
            await transaction.RollbackAsync();
            _db.ChangeTracker.Clear();
            // Unique index (UserId, IdempotencyKey) fallback: request đồng thời đã commit trước.
            var existing = await _db.Orders.AsNoTracking()
                .FirstOrDefaultAsync(o => o.UserId == user.Id && o.IdempotencyKey == idempotencyKey);
            if (existing is not null)
                return (existing, null, true);
            _logger.LogError(ex, "Failed to create order for user {UserId}", user.Id);
            return (null, "Đã xảy ra lỗi khi xử lý đơn hàng. Vui lòng thử lại.", false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to create order for user {UserId}", user.Id);
            await transaction.RollbackAsync();
            return (null, "Đã xảy ra lỗi khi xử lý đơn hàng. Vui lòng thử lại.", false);
        }
        return (order, null, false);
    }

    // POST: Checkout/PlaceOrder
    [HttpPost, ValidateAntiForgeryToken, EnableRateLimiting("checkout")]
    public async Task<IActionResult> PlaceOrder(CheckoutViewModel vm, string? idempotencyKey = null)
    {
        var user = await _userManager.GetUserAsync(User);
        if (user is null) return RedirectToAction("Login", "Account");

        idempotencyKey = NormalizeIdempotencyKey(idempotencyKey);
        if (idempotencyKey is { Length: > MaxIdempotencyKeyLength })
        {
            TempData["Error"] = InvalidIdempotencyKeyMessage;
            return RedirectToAction(nameof(Index));
        }

        // Idempotency phải chạy TRƯỚC empty-cart guard: sau khi đơn thành công cart đã bị clear,
        // nhưng resubmit cùng key (Back/retry/session mới) phải trả về đúng đơn cũ thay vì /Cart.
        if (idempotencyKey is not null)
        {
            var existingOrder = await FindOrderByIdempotencyKeyAsync(user.Id, idempotencyKey);
            if (existingOrder is not null)
                return RedirectToAction(nameof(Success), new { orderId = existingOrder.Id });
        }
        ViewBag.IdempotencyKey = ResolveViewIdempotencyKey(idempotencyKey);

        var items = _cart.GetCart();
        if (items.Count == 0)
        {
            TempData["Error"] = "Giỏ hàng trống.";
            return RedirectToAction("Index", "Cart");
        }

        ViewBag.Addresses = await _db.UserAddresses.Where(a => a.UserId == user.Id).OrderByDescending(a => a.IsDefault).ToListAsync();

        // ISSUE-CART-010: clear stale/binding shipping errors and run the same shared validation
        // pipeline as PlaceOrderJson (trim before length, entity/ViewModel bounds, VnPhone).
        ClearShippingFieldModelState();

        // Sổ địa chỉ chỉ dùng để điền các trường bị bỏ trống; KHÔNG ghi đè giá trị khách đã sửa.
        // Giá trị vừa điền được validate lại theo attribute của CheckoutViewModel thay vì xoá ModelState mù
        // (ISSUE-CART-006: SĐT trong sổ địa chỉ cũ không được lách rule VnPhone).
        if (vm.AddressId.HasValue && vm.AddressId > 0)
        {
            var chosen = await _db.UserAddresses.FirstOrDefaultAsync(a => a.Id == vm.AddressId && a.UserId == user.Id);
            if (chosen is not null)
            {
                var form = Request.HasFormContentType ? Request.Form : null;
                if (form is null || !form.ContainsKey(nameof(vm.ShippingName)) || string.IsNullOrWhiteSpace(vm.ShippingName))
                {
                    InjectAddressField(vm, nameof(vm.ShippingName), chosen.ReceiverName);
                }
                if (form is null || !form.ContainsKey(nameof(vm.ShippingAddress)) || string.IsNullOrWhiteSpace(vm.ShippingAddress))
                {
                    InjectAddressField(vm, nameof(vm.ShippingAddress), chosen.FullAddress);
                }
                if (string.IsNullOrWhiteSpace(vm.ShippingProvince)) InjectAddressField(vm, nameof(vm.ShippingProvince), chosen.Province);
                if (string.IsNullOrWhiteSpace(vm.ShippingDistrict)) InjectAddressField(vm, nameof(vm.ShippingDistrict), chosen.District);
                if (string.IsNullOrWhiteSpace(vm.ShippingWard)) InjectAddressField(vm, nameof(vm.ShippingWard), chosen.Ward);
                if (string.IsNullOrWhiteSpace(vm.ShippingDetail)) InjectAddressField(vm, nameof(vm.ShippingDetail), chosen.Detail);
                if (form is null || !form.ContainsKey(nameof(vm.ShippingPhone)) || string.IsNullOrWhiteSpace(vm.ShippingPhone))
                {
                    InjectAddressField(vm, nameof(vm.ShippingPhone), chosen.Phone);
                }
            }
        }

        var shippingText = CheckoutShippingValidation.NormalizeAndValidateText(ToShippingInput(vm));
        ApplyShippingErrors(shippingText.Errors);
        vm.ShippingName = shippingText.ShippingName;
        vm.ShippingProvince = shippingText.ShippingProvince;
        vm.ShippingDistrict = shippingText.ShippingDistrict;
        vm.ShippingWard = shippingText.ShippingWard;
        vm.ShippingDetail = shippingText.ShippingDetail;
        vm.ShippingAddress = shippingText.ShippingAddress;
        vm.ShippingPhone = shippingText.ShippingPhone;

        // ISSUE-PRICING-001: xác thực Tỉnh/Quận theo danh mục + quan hệ cha-con và đối chiếu
        // địa chỉ giao trước khi tính phí/ký snapshot; không tin chuỗi text client gửi.
        var shippingLocation = CheckoutShippingValidation.ValidateLocation(_locations, shippingText);
        ApplyShippingErrors(shippingLocation.Errors);
        vm.ShippingProvince = shippingLocation.ShippingProvince;
        vm.ShippingDistrict = shippingLocation.ShippingDistrict;
        vm.ShippingWard = shippingLocation.ShippingWard;

        var paymentAvailability = BuildPaymentAvailability();
        vm.PaymentAvailability = paymentAvailability;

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
        else if (!paymentAvailability.IsAvailable(vm.PaymentMethod))
        {
            // Fail-fast TRƯỚC khi tạo đơn/trừ kho/tiêu coupon/gửi email: không nhận phương thức
            // chưa được cấu hình (MoMo thiếu credentials; BankTransfer thiếu VietQR ngoài Development).
            ModelState.AddModelError(nameof(vm.PaymentMethod),
                paymentAvailability.GetUnavailableMessage(vm.PaymentMethod) ?? PaymentMethodAvailability.UnsupportedMethodMessage);
        }

        // Tính lại giá từ DB + kiểm tra lại coupon trong session
        var (lines, subtotal, priceError) = await PriceCartAsync(items);
        var couponCode = HttpContext.Session.GetString(Services.CartSummaryService.CouponCodeKey);
        var summaryService = new Services.CartSummaryService(_db, HttpContext.Session);
        var (coupon, couponError) = priceError is null
            ? await summaryService.ResolveCouponAsync(couponCode, subtotal, asNoTracking: false)
            : (null, null);
        if (couponError is not null)
        {
            summaryService.ClearSessionCoupon();
            ModelState.AddModelError(string.Empty, couponError + " Vui lòng kiểm tra lại đơn hàng.");
        }
        var shipQuote = shippingLocation.IsValidForQuote
            ? ShippingFeeCalculator.Calculate(
                shippingLocation.Resolution.Province!.Name, shippingLocation.Resolution.District!.Name, subtotal, user.MembershipLevel)
            : new ShippingQuote(0, string.Empty, string.Empty, false);
        var pricedSummary = CartPricingSummary.Calculate(
            subtotal,
            user.MembershipLevel,
            coupon?.Code,
            coupon?.DiscountPercent ?? 0,
            coupon?.MaxDiscountAmount ?? 0,
            shipQuote.Fee);
        var discountPercent = pricedSummary.MembershipDiscountPercent;
        var membershipDiscountAmount = pricedSummary.MembershipDiscountAmount;
        var couponDiscountPercent = pricedSummary.CouponDiscountPercent;
        var couponMaxDiscountAmount = pricedSummary.CouponMaxDiscountAmount;
        var couponDiscountAmount = pricedSummary.CouponDiscountAmount;
        var grandTotal = pricedSummary.GrandTotal;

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

        // ISSUE-CART-006: chuẩn hoá khoảng trắng trước khi tự lưu địa chỉ + snapshot Order.
        vm.ShippingName = vm.ShippingName.Trim();
        vm.ShippingAddress = vm.ShippingAddress.Trim();
        vm.ShippingPhone = vm.ShippingPhone.Trim();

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

        Order? order;
        string? orderError;
        bool isReplay;
        (order, orderError, isReplay) = await CreateOrderAsync(user, lines, subtotal, discountPercent, membershipDiscountAmount, coupon, couponDiscountAmount,
            shipQuote.Fee, vm.ShippingName, vm.ShippingAddress, vm.ShippingPhone, vm.PaymentMethod, idempotencyKey,
            vm.ShippingProvince, vm.ShippingDistrict, shipQuote.Zone, shipQuote.EstimatedDays);

        if (order is null)
        {
            TempData["Error"] = orderError ?? "Đã xảy ra lỗi khi xử lý đơn hàng. Vui lòng thử lại.";
            return View(nameof(Index), vm);
        }
        if (isReplay)
            return RedirectToAction(nameof(Success), new { orderId = order.Id });
        grandTotal = order.DiscountedTotal;

        // Clear cart & coupon after successful order
        _cart.ClearCart();
        HttpContext.Session.Remove("CouponCode");
        HttpContext.Session.Remove("CouponDiscount");
        HttpContext.Session.Remove("CouponMaxDiscount");

        // Notify admin via SignalR & send confirmation email (dùng chung cho cả PlaceOrder và PlaceOrderJson)
        await NotifyAdminNewOrderAsync(order);
        await SendOrderConfirmationEmailAsync(order, lines, user.Email);

        // MoMo Sandbox → tạo/tái sử dụng PaymentTransaction đã lưu DB rồi chuyển về trang Success.
        if (vm.PaymentMethod == PaymentMethod.MoMo)
        {
            var momoEnsure = await EnsureMoMoPaymentAsync(order, HttpContext.RequestAborted);
            if (momoEnsure.Result.IsSuccess && !string.IsNullOrWhiteSpace(momoEnsure.Result.PayUrl))
                return RedirectToAction(nameof(Success), new { orderId = order.Id });

            TempData["Error"] = $"{momoEnsure.Result.Message} Đơn hàng #{order.Id} đã được tạo, bạn có thể thử thanh toán lại.";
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
    private sealed record MoMoEnsureResult(MoMoCreatePaymentResult Result, PaymentTransaction? Transaction, bool Reused);
    private sealed record MoMoPaymentEvent(
        string ProviderOrderId,
        long TransId,
        long Amount,
        int ResultCode,
        string? RequestId,
        string Message,
        string Source);

    private enum MoMoPaymentOutcome
    {
        Confirmed,
        Replay,
        Duplicate,
        Orphan,
        Refunded,
        Error
    }

    private const string MoMoProvider = "MoMo";
    private static readonly TimeSpan MoMoPendingValidity = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan MoMoInFlightTimeout = TimeSpan.FromMinutes(2);
    private const string MoMoQueryThrottleKeyPrefix = "MoMoQueryThrottle:";
    private IMemoryCache? _momoQueryCache;

    private sealed record MoMoQueryGuardState(DateTimeOffset WindowStartUtc, DateTimeOffset LastQueryUtc, int Count);

    private sealed record MoMoQueryGuardDecision(bool Allowed, TimeSpan RetryAfter);

    private sealed record MoMoSyncOutcome(bool QueryAttempted, bool Confirmed, bool Throttled, long RetryAfterMs);

    private IMemoryCache? ResolveMoMoQueryCache()
        => _momoQueryCache ??= HttpContext?.RequestServices?.GetService(typeof(IMemoryCache)) as IMemoryCache;

    /// <summary>
    /// ISSUE-PAYMENT-010: bounds outbound MoMo queries per order. Uses one bounded
    /// IMemoryCache entry (Size=1, absolute TTL = remaining window, never a process-wide
    /// static dictionary) carrying the window start, last query time and count. Enforces a
    /// minimum interval (default 15s) and a maximum query count per window (default 8/10min).
    /// Fail-open only when no IMemoryCache is available (direct controller unit harnesses);
    /// production always registers IMemoryCache.
    /// </summary>
    private MoMoQueryGuardDecision TryAcquireMoMoQueryThrottle(int orderId)
    {
        var cache = ResolveMoMoQueryCache();
        if (cache is null) return new MoMoQueryGuardDecision(true, TimeSpan.Zero);

        var key = $"{MoMoQueryThrottleKeyPrefix}{orderId}";
        var now = _timeProvider.GetUtcNow();
        var minInterval = _paymentOptions.GetMoMoQueryMinInterval();
        var maxPerWindow = _paymentOptions.GetMoMoQueryMaxPerWindow();
        var window = _paymentOptions.GetMoMoQueryWindow();

        lock (cache)
        {
            var state = cache.TryGetValue(key, out MoMoQueryGuardState? existing) ? existing : null;
            if (state is null || now >= state.WindowStartUtc + window)
            {
                // New window (or first query): allow one query and start a fresh bounded window.
                var fresh = new MoMoQueryGuardState(now, now, 1);
                cache.Set(key, fresh, new MemoryCacheEntryOptions
                {
                    AbsoluteExpirationRelativeToNow = window,
                    Size = 1
                });
                return new MoMoQueryGuardDecision(true, TimeSpan.Zero);
            }

            if (state.Count >= maxPerWindow)
            {
                var retry = state.WindowStartUtc + window - now;
                if (retry < TimeSpan.Zero) retry = TimeSpan.Zero;
                return new MoMoQueryGuardDecision(false, retry);
            }

            var elapsed = now - state.LastQueryUtc;
            if (elapsed < minInterval)
                return new MoMoQueryGuardDecision(false, minInterval - elapsed);

            var updated = state with { LastQueryUtc = now, Count = state.Count + 1 };
            var remaining = state.WindowStartUtc + window - now;
            if (remaining <= TimeSpan.Zero) remaining = TimeSpan.FromMilliseconds(1);
            cache.Set(key, updated, new MemoryCacheEntryOptions
            {
                AbsoluteExpirationRelativeToNow = remaining,
                Size = 1
            });
            return new MoMoQueryGuardDecision(true, TimeSpan.Zero);
        }
    }

    private static string? NormalizeProviderOrderId(string? value, int maxLength = 100)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        return trimmed.Length > maxLength ? trimmed[..maxLength] : trimmed;
    }

    private static string? NormalizeShortText(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        return trimmed.Length > maxLength ? trimmed[..maxLength] : trimmed;
    }

    private async Task<bool> HasPaidPaymentTransactionAsync(int orderId, CancellationToken cancellationToken = default)
        => await _db.PaymentTransactions.AsNoTracking().AnyAsync(
            t => t.OrderId == orderId && t.Status == PaymentTransactionStatus.Paid, cancellationToken);

    private static JsonResult PaymentStateConflict(string message)
        => new(new { success = false, message }) { StatusCode = StatusCodes.Status409Conflict };

    /// <summary>
    /// Creates a MoMo transaction or returns the existing valid Pending one. The decision is made
    /// from persisted PaymentTransactions inside a SQLite serializable write transaction (BEGIN
    /// IMMEDIATE), never from Session/static dictionaries. Expired pending rows are marked
    /// Superseded (keeping their provider reference/pay info) before a new transaction is opened.
    /// </summary>
    private async Task<MoMoEnsureResult> EnsureMoMoPaymentAsync(Order order, CancellationToken cancellationToken)
    {
        static MoMoEnsureResult Fail(string message, int code = -1)
            => new(MoMoCreatePaymentResult.Failure(message, code), null, false);

        if (order is null || order.Id <= 0)
            return Fail("Đơn hàng không hợp lệ.");
        if (order.PaymentMethod != PaymentMethod.MoMo)
            return Fail("Đơn hàng này không sử dụng phương thức thanh toán MoMo.");
        var blockedReason = PaymentSessionPolicy.BlockedReason(order);
        if (blockedReason is not null)
            return Fail(blockedReason);

        var now = DateTime.UtcNow;
        PaymentTransaction? reusable = null;
        PaymentTransaction? reservation = null;
        var hadExpiredPending = false;

        await using (var dbTx = await _db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken))
        {
            var dbOrder = await _db.Orders.FirstOrDefaultAsync(o => o.Id == order.Id, cancellationToken);
            if (dbOrder is null)
            {
                await dbTx.RollbackAsync(cancellationToken);
                return Fail("Không tìm thấy đơn hàng.");
            }
            var dbBlockedReason = PaymentSessionPolicy.BlockedReason(dbOrder);
            if (dbBlockedReason is not null)
            {
                await dbTx.RollbackAsync(cancellationToken);
                return Fail(dbBlockedReason);
            }
            if (await _db.PaymentTransactions.AnyAsync(
                    t => t.OrderId == order.Id && t.Status == PaymentTransactionStatus.Paid,
                    cancellationToken))
            {
                await dbTx.RollbackAsync(cancellationToken);
                return Fail("Đơn hàng đã thanh toán hoặc đã hoàn tiền.");
            }

            var pendingTxs = await _db.PaymentTransactions
                .Where(t => t.OrderId == order.Id && t.Provider == MoMoProvider && t.Status == PaymentTransactionStatus.Pending)
                .OrderByDescending(t => t.CreatedAt)
                .ThenByDescending(t => t.Id)
                .ToListAsync(cancellationToken);

            foreach (var pending in pendingTxs)
            {
                if (now - pending.CreatedAt > MoMoPendingValidity)
                {
                    pending.Status = PaymentTransactionStatus.Superseded;
                    pending.CompletedAt = now;
                    pending.Note = NormalizeShortText("Hết hạn chờ thanh toán; đã bị thay thế khi tạo giao dịch mới.", 500);
                    hadExpiredPending = true;
                }
            }

            reusable = pendingTxs.FirstOrDefault(t =>
                t.Status == PaymentTransactionStatus.Pending && !string.IsNullOrWhiteSpace(t.PayUrl));

            if (reusable is null)
            {
                var inFlight = pendingTxs.FirstOrDefault(t =>
                    t.Status == PaymentTransactionStatus.Pending && string.IsNullOrWhiteSpace(t.PayUrl));
                if (inFlight is not null)
                {
                    if (now - inFlight.CreatedAt <= MoMoInFlightTimeout)
                    {
                        if (_db.ChangeTracker.HasChanges())
                            await _db.SaveChangesAsync(cancellationToken);
                        await dbTx.CommitAsync(cancellationToken);
                        return Fail("Giao dịch MoMo đang được khởi tạo. Vui lòng thử lại sau ít giây.");
                    }

                    inFlight.Status = PaymentTransactionStatus.Failed;
                    inFlight.CompletedAt = now;
                    inFlight.Note = NormalizeShortText("Khởi tạo giao dịch quá thời gian; đánh dấu thất bại.", 500);
                }

                var providerOrderId = await GenerateMoMoProviderOrderIdAsync(order.Id, now, cancellationToken);
                var requestId = NormalizeShortText($"{providerOrderId}_{Guid.NewGuid():N}", 128)!;
                reservation = new PaymentTransaction
                {
                    OrderId = order.Id,
                    Provider = MoMoProvider,
                    ProviderOrderId = providerOrderId,
                    RequestId = requestId,
                    Amount = dbOrder.DiscountedTotal,
                    Status = PaymentTransactionStatus.Pending,
                    CreatedAt = now,
                    Note = NormalizeShortText("Đã tạo giao dịch MoMo, chờ thanh toán.", 500)
                };
                _db.PaymentTransactions.Add(reservation);
                await _db.SaveChangesAsync(cancellationToken);
                await dbTx.CommitAsync(cancellationToken);
            }
            else
            {
                if (!string.Equals(dbOrder.ProviderOrderId, reusable.ProviderOrderId, StringComparison.Ordinal))
                {
                    var conflict = await _db.Orders.AnyAsync(
                        o => o.Id != dbOrder.Id && o.ProviderOrderId == reusable.ProviderOrderId,
                        cancellationToken);
                    if (!conflict) dbOrder.ProviderOrderId = reusable.ProviderOrderId;
                }
                if (_db.ChangeTracker.HasChanges())
                    await _db.SaveChangesAsync(cancellationToken);
                await dbTx.CommitAsync(cancellationToken);
            }
        }

        if (hadExpiredPending)
            HttpContext.Session.Remove($"MoMoPay_{order.Id}");

        if (reusable is not null)
        {
            order.ProviderOrderId = reusable.ProviderOrderId;
            var reusedResult = MoMoCreatePaymentResult.Success(
                reusable.PayUrl ?? string.Empty,
                reusable.ProviderOrderId,
                reusable.RequestId ?? string.Empty,
                reusable.QrCodeUrl ?? string.Empty,
                reusable.DeepLink ?? string.Empty,
                "Đang sử dụng giao dịch MoMo hiện có.");
            return new MoMoEnsureResult(reusedResult, reusable, true);
        }

        var (redirectUrl, ipnUrl) = BuildMoMoCallbackUrls();
        MoMoCreatePaymentResult result;
        try
        {
            result = await _momoPayment.CreatePaymentAsync(
                order,
                redirectUrl,
                ipnUrl,
                reservation!.ProviderOrderId,
                reservation.RequestId ?? string.Empty,
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await MarkMoMoTransactionFailedAsync(
                reservation!, -1, "Yêu cầu tạo giao dịch MoMo đã bị hủy.", CancellationToken.None);
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "MoMo create threw for order #{OrderId}", order.Id);
            result = MoMoCreatePaymentResult.Failure("Không thể kết nối tới cổng thanh toán MoMo. Vui lòng thử lại sau.");
        }

        if (!result.IsSuccess || string.IsNullOrWhiteSpace(result.PayUrl))
        {
            var message = !result.IsSuccess ? result.Message : "MoMo không trả về URL thanh toán.";
            await MarkMoMoTransactionFailedAsync(reservation!, result.ResultCode, message, cancellationToken);
            return new MoMoEnsureResult(MoMoCreatePaymentResult.Failure(message, result.ResultCode), null, false);
        }

        var actualProviderOrderId = NormalizeProviderOrderId(result.MoMoOrderId) ?? reservation!.ProviderOrderId;
        var providerConflict = await _db.PaymentTransactions.AnyAsync(
            t => t.Id != reservation!.Id && t.ProviderOrderId == actualProviderOrderId, cancellationToken)
            || await _db.Orders.AnyAsync(
                o => o.Id != order.Id && o.ProviderOrderId == actualProviderOrderId, cancellationToken);
        if (providerConflict)
        {
            const string message = "Mã giao dịch MoMo trả về đã tồn tại cho giao dịch khác.";
            _logger.LogWarning(
                "MoMo duplicate providerOrderId {ProviderOrderId} returned for order #{OrderId}",
                actualProviderOrderId, order.Id);
            await MarkMoMoTransactionFailedAsync(reservation!, result.ResultCode, message, cancellationToken);
            return new MoMoEnsureResult(MoMoCreatePaymentResult.Failure(message, result.ResultCode), null, false);
        }

        reservation!.ProviderOrderId = actualProviderOrderId;
        var responseRequestId = NormalizeShortText(result.RequestId, 128);
        if (!string.IsNullOrWhiteSpace(responseRequestId))
            reservation.RequestId = responseRequestId;
        reservation.PayUrl = NormalizeShortText(result.PayUrl, 1000);
        reservation.QrCodeUrl = NormalizeShortText(result.QrCodeUrl, 1000);
        reservation.DeepLink = NormalizeShortText(result.DeepLink, 1000);
        reservation.ResultCode = 0;
        reservation.Status = PaymentTransactionStatus.Pending;
        reservation.Note = NormalizeShortText("Đã tạo giao dịch MoMo, chờ thanh toán.", 500);

        var trackedOrder = await _db.Orders.FirstOrDefaultAsync(o => o.Id == order.Id, cancellationToken);
        if (trackedOrder is not null && trackedOrder.PaymentStatus != PaymentState.Paid)
        {
            var orderConflict = await _db.Orders.AnyAsync(
                o => o.Id != trackedOrder.Id && o.ProviderOrderId == actualProviderOrderId, cancellationToken);
            if (!orderConflict)
            {
                trackedOrder.ProviderOrderId = actualProviderOrderId;
                order.ProviderOrderId = actualProviderOrderId;
            }
        }

        try
        {
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex)
        {
            _logger.LogWarning(ex, "Failed to persist MoMo transaction for order #{OrderId}", order.Id);
            _db.Entry(reservation).State = EntityState.Detached;
            return new MoMoEnsureResult(
                MoMoCreatePaymentResult.Failure("Không thể lưu giao dịch MoMo. Vui lòng thử lại."), null, false);
        }

        var successResult = MoMoCreatePaymentResult.Success(
            reservation.PayUrl ?? result.PayUrl,
            reservation.ProviderOrderId,
            reservation.RequestId ?? result.RequestId,
            reservation.QrCodeUrl ?? string.Empty,
            reservation.DeepLink ?? string.Empty,
            result.Message);
        return new MoMoEnsureResult(successResult, reservation, false);
    }

    private async Task<string> GenerateMoMoProviderOrderIdAsync(int orderId, DateTime nowUtc, CancellationToken cancellationToken)
    {
        var ms = new DateTimeOffset(DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc)).ToUnixTimeMilliseconds();
        while (true)
        {
            var candidate = $"TNV_{orderId}_{ms}";
            var exists = await _db.PaymentTransactions.AnyAsync(t => t.ProviderOrderId == candidate, cancellationToken)
                || await _db.Orders.AnyAsync(o => o.ProviderOrderId == candidate, cancellationToken);
            if (!exists) return candidate;
            ms++;
        }
    }

    private static string BuildMoMoFailureNote(string? source, int resultCode, string? transId, string? message)
    {
        var prefix = string.IsNullOrWhiteSpace(source) ? "MoMo" : source.Trim();
        var reason = string.IsNullOrWhiteSpace(message) ? "không rõ nguyên nhân" : message.Trim();
        var transPart = string.IsNullOrWhiteSpace(transId) ? string.Empty : $", Mã GD: {transId.Trim()}";
        return NormalizeShortText($"{prefix}: resultCode={resultCode}{transPart}: {reason}", 500)
            ?? $"{prefix}: resultCode={resultCode}";
    }

    private async Task MarkMoMoTransactionFailedAsync(
        PaymentTransaction tx,
        int resultCode,
        string? message,
        CancellationToken cancellationToken,
        string? transId = null,
        string? source = null)
    {
        if (tx.Status is PaymentTransactionStatus.Paid or PaymentTransactionStatus.Duplicate or PaymentTransactionStatus.Superseded or PaymentTransactionStatus.Failed)
            return;
        tx.Status = PaymentTransactionStatus.Failed;
        tx.ResultCode = resultCode;
        tx.CompletedAt = DateTime.UtcNow;
        if (!string.IsNullOrWhiteSpace(transId) && transId != "0" && string.IsNullOrWhiteSpace(tx.TransId))
            tx.TransId = NormalizeShortText(transId, 100);
        tx.Note = BuildMoMoFailureNote(source, resultCode, transId, message);
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex)
        {
            _logger.LogWarning(ex, "Failed to mark MoMo transaction {ProviderOrderId} as Failed", tx.ProviderOrderId);
        }
    }

    /// <summary>
    /// Keeps terminal transaction state intact (Paid/Duplicate/Superseded) when a contradictory
    /// non-zero callback arrives while still persisting an idempotent OrderLog warning.
    /// </summary>
    private async Task RecordTerminalMoMoFailureAsync(
        Order order,
        MoMoCallbackPayload payload,
        string source,
        string reason,
        string transIdText,
        CancellationToken cancellationToken)
    {
        var hasTransId = payload.TransId > 0;
        var marker = source + ": resultCode=" + payload.ResultCode;
        var exists = await _db.OrderLogs.AsNoTracking().AnyAsync(
            l => l.OrderId == order.Id
                && l.Note != null
                && l.Note.Contains(marker)
                && (!hasTransId || l.Note.Contains(transIdText)),
            cancellationToken);
        if (exists) return;

        var note = NormalizeShortText(
            BuildMoMoFailureNote(source, payload.ResultCode, hasTransId ? transIdText : null, reason)
            + " - giao dịch đã ở trạng thái cuối, không ghi đè.",
            500);
        _db.OrderLogs.Add(new OrderLog
        {
            OrderId = order.Id,
            PerformedBy = NormalizeShortText(source + " (failed callback)", 100) ?? "MoMo (failed callback)",
            OldStatus = order.Status,
            NewStatus = order.Status,
            Note = note,
            Timestamp = DateTime.UtcNow
        });
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex)
        {
            _logger.LogWarning(ex, "Failed to persist MoMo failure warning log for order #{OrderId}", order.Id);
        }
    }
    /// <summary>
    /// Persists a failed MoMo callback attempt even when no PaymentTransaction row was
    /// resolved yet (legacy order/session): creates a Failed row carrying resultCode, message,
    /// transId and callback source, or updates the resolved pending transaction. Idempotent
    /// because repeated callbacks either find the Failed row (no-op) or the existing tx.
    /// </summary>
    private async Task RecordMoMoFailureAsync(
        Order order,
        PaymentTransaction? tx,
        MoMoCallbackPayload payload,
        string providerOrderId,
        string source,
        CancellationToken cancellationToken)
    {
        var reason = string.IsNullOrWhiteSpace(payload.Message)
            ? $"mã lỗi {payload.ResultCode}"
            : payload.Message.Trim();
        var transIdText = payload.TransId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (tx is not null)
        {
            if (tx.Status is PaymentTransactionStatus.Paid or PaymentTransactionStatus.Duplicate or PaymentTransactionStatus.Superseded)
            {
                await RecordTerminalMoMoFailureAsync(
                    order, payload, source, reason, transIdText, cancellationToken);
                return;
            }
            await MarkMoMoTransactionFailedAsync(
                tx, payload.ResultCode, reason, cancellationToken, transIdText, source);
            return;
        }

        var existing = await _db.PaymentTransactions.FirstOrDefaultAsync(
            t => t.Provider == MoMoProvider && t.ProviderOrderId == providerOrderId,
            cancellationToken);
        if (existing is not null)
        {
            if (existing.Status is PaymentTransactionStatus.Paid or PaymentTransactionStatus.Duplicate or PaymentTransactionStatus.Superseded)
            {
                await RecordTerminalMoMoFailureAsync(
                    order, payload, source, reason, transIdText, cancellationToken);
                return;
            }
            await MarkMoMoTransactionFailedAsync(
                existing, payload.ResultCode, reason, cancellationToken, transIdText, source);
            return;
        }

        var now = DateTime.UtcNow;
        var hasTransId = payload.TransId > 0;
        var failed = new PaymentTransaction
        {
            OrderId = order.Id,
            Provider = MoMoProvider,
            ProviderOrderId = providerOrderId,
            RequestId = NormalizeShortText(payload.RequestId, 128),
            Amount = payload.Amount,
            Status = PaymentTransactionStatus.Failed,
            TransId = hasTransId ? NormalizeShortText(transIdText, 100) : null,
            ResultCode = payload.ResultCode,
            CompletedAt = now,
            Note = BuildMoMoFailureNote(source, payload.ResultCode, hasTransId ? transIdText : null, reason),
            CreatedAt = now
        };
        _db.PaymentTransactions.Add(failed);
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex)
        {
            _db.Entry(failed).State = EntityState.Detached;
            _logger.LogWarning(ex,
                "Failed to persist failed MoMo transaction for order #{OrderId} providerOrderId={ProviderOrderId}",
                order.Id, providerOrderId);
            var raced = await _db.PaymentTransactions.FirstOrDefaultAsync(
                t => t.Provider == MoMoProvider && t.ProviderOrderId == providerOrderId,
                cancellationToken);
            if (raced is not null)
            {
                await MarkMoMoTransactionFailedAsync(
                    raced, payload.ResultCode, reason, cancellationToken, transIdText, source);
            }
        }
    }

    /// <summary>
    /// Chủ động truy vấn MoMo v2 (/api/query) dùng PaymentTransaction đã lưu DB (Session chỉ còn
    /// fallback giới hạn khi đơn hoàn toàn chưa có bản ghi giao dịch nào). Đơn Cancelled chỉ ghi
    /// nhận orphan + cảnh báo, không resurrect. ISSUE-PAYMENT-010: chỉ gọi từ explicit POST
    /// SyncPaymentStatus và luôn bị giới hạn theo order (min interval + max/window).
    /// </summary>
    private async Task<MoMoSyncOutcome> TrySyncMoMoOrderStatusAsync(Order order, CancellationToken cancellationToken = default)
    {
        if (order.PaymentMethod != PaymentMethod.MoMo)
            return new MoMoSyncOutcome(false, false, false, 0);
        var isPending = order.Status == OrderStatus.Pending;
        var isCancelled = order.Status == OrderStatus.Cancelled;
        if (!isPending && !isCancelled)
            return new MoMoSyncOutcome(false, false, false, 0);

        if (isCancelled)
        {
            // Đơn đã hủy và đã có bản ghi orphan → không gọi MoMo query lặp lại.
            var alreadyRecorded = await _db.OrderLogs.AnyAsync(
                l => l.OrderId == order.Id && l.PerformedBy.Contains("(orphan)"),
                cancellationToken);
            if (alreadyRecorded)
                return new MoMoSyncOutcome(false, false, false, 0);
        }

        var tx = await ResolveMoMoQueryTransactionAsync(order, cancellationToken);
        string? momoOrderId = tx?.ProviderOrderId;
        if (string.IsNullOrWhiteSpace(momoOrderId))
        {
            // Legacy fallback ONLY when no persisted transaction row exists for this order,
            // and only when the session reference strictly parses to this same order id.
            var hasPersistedTransactions = await _db.PaymentTransactions.AnyAsync(
                t => t.OrderId == order.Id && t.Provider == MoMoProvider,
                cancellationToken);
            if (hasPersistedTransactions)
                return new MoMoSyncOutcome(false, false, false, 0);

            var legacy = ReadLegacyMoMoSession(order.Id);
            if (legacy is null || string.IsNullOrWhiteSpace(legacy.MoMoOrderId))
                return new MoMoSyncOutcome(false, false, false, 0);
            if (legacy.MoMoOrderId.Length > 100)
                return new MoMoSyncOutcome(false, false, false, 0);
            if (!_momoPayment.TryParseOrderId(legacy.MoMoOrderId, out var parsedLegacyOrderId)
                || parsedLegacyOrderId != order.Id)
                return new MoMoSyncOutcome(false, false, false, 0);
            momoOrderId = legacy.MoMoOrderId.Trim();
        }

        var guard = TryAcquireMoMoQueryThrottle(order.Id);
        if (!guard.Allowed)
            return new MoMoSyncOutcome(
                false,
                false,
                true,
                (long)Math.Ceiling(Math.Max(0, guard.RetryAfter.TotalMilliseconds)));

        var query = await _momoPayment.QueryPaymentAsync(momoOrderId, cancellationToken);
        if (!query.IsPaid)
        {
            await ExpireStaleMoMoTransactionsAsync(order.Id, tx, cancellationToken);
            return new MoMoSyncOutcome(true, false, false, 0);
        }

        if (query.Amount != order.DiscountedTotal || (tx is not null && query.Amount != tx.Amount))
        {
            _logger.LogWarning(
                "MoMoQuery amount mismatch for order #{OrderId}: query={QueryAmount}, order={OrderAmount}, tx={TxAmount}",
                order.Id, query.Amount, order.DiscountedTotal, tx?.Amount);
            return new MoMoSyncOutcome(true, false, false, 0);
        }

        // Nạp lại entity tracked từ _db để cập nhật an toàn
        var tracked = await _db.Orders.FirstOrDefaultAsync(o => o.Id == order.Id, cancellationToken);
        if (tracked is null) return new MoMoSyncOutcome(true, false, false, 0);

        var ev = new MoMoPaymentEvent(momoOrderId, query.TransId, query.Amount, 0, null, query.Message, "MoMo Query");
        var outcome = await ProcessMoMoPaidEventAsync(tracked, tx, ev, cancellationToken);
        order.Status = tracked.Status;
        order.PaymentStatus = tracked.PaymentStatus;
        order.PaidAtUtc = tracked.PaidAtUtc;
        order.PaidAmount = tracked.PaidAmount;
        order.ProviderTransactionId = tracked.ProviderTransactionId;
        order.ProviderOrderId = tracked.ProviderOrderId;
        var confirmed = outcome is MoMoPaymentOutcome.Confirmed or MoMoPaymentOutcome.Replay;
        if (confirmed)
            HttpContext.Session.Remove($"MoMoPay_{order.Id}");
        return new MoMoSyncOutcome(true, confirmed, false, 0);
    }

    /// <summary>
    /// Retires expired Pending MoMo attempts in one conditional UPDATE (idempotent, no-op when
    /// none match). Runs after a non-paid query so a late-paid expired attempt can still confirm
    /// first; retired rows stay resolvable by ProviderOrderId for late IPN/Return reconciliation.
    /// </summary>
    private async Task ExpireStaleMoMoTransactionsAsync(
        int orderId,
        PaymentTransaction? resolvedTx,
        CancellationToken cancellationToken)
    {
        var now = DateTime.UtcNow;
        var cutoff = now - MoMoPendingValidity;
        var note = NormalizeShortText("Hết hạn chờ thanh toán MoMo; đã đánh dấu thất bại khi kiểm tra trạng thái.", 500);
        var updated = await _db.PaymentTransactions
            .Where(t => t.OrderId == orderId
                && t.Provider == MoMoProvider
                && t.Status == PaymentTransactionStatus.Pending
                && t.CreatedAt <= cutoff)
            .ExecuteUpdateAsync(s => s
                .SetProperty(t => t.Status, PaymentTransactionStatus.Failed)
                .SetProperty(t => t.CompletedAt, (DateTime?)now)
                .SetProperty(t => t.Note, note), cancellationToken);

        if (updated == 0) return;

        if (resolvedTx is not null)
            _db.Entry(resolvedTx).State = EntityState.Detached;
        HttpContext.Session.Remove($"MoMoPay_{orderId}");
        _logger.LogInformation(
            "Retired {Count} expired pending MoMo transaction(s) for order #{OrderId}", updated, orderId);
    }

    private async Task<PaymentTransaction?> ResolveMoMoQueryTransactionAsync(Order order, CancellationToken cancellationToken)
    {
        var txs = await _db.PaymentTransactions
            .Where(t => t.OrderId == order.Id && t.Provider == MoMoProvider)
            .OrderByDescending(t => t.CreatedAt)
            .ThenByDescending(t => t.Id)
            .ToListAsync(cancellationToken);
        if (txs.Count == 0) return null;

        if (order.Status == OrderStatus.Pending)
            return txs.FirstOrDefault(t => t.Status == PaymentTransactionStatus.Pending);
        if (order.Status == OrderStatus.Cancelled)
            return txs.FirstOrDefault(t =>
                t.Status == PaymentTransactionStatus.Pending || t.Status == PaymentTransactionStatus.Superseded);
        return null;
    }

    private async Task<PaymentTransaction?> ReadActiveMoMoTransactionAsync(int orderId, CancellationToken cancellationToken)
    {
        var cutoff = DateTime.UtcNow - MoMoPendingValidity;
        return await _db.PaymentTransactions.AsNoTracking()
            .Where(t => t.OrderId == orderId
                && t.Provider == MoMoProvider
                && t.Status == PaymentTransactionStatus.Pending
                && t.PayUrl != null && t.PayUrl != ""
                && t.CreatedAt > cutoff)
            .OrderByDescending(t => t.CreatedAt)
            .ThenByDescending(t => t.Id)
            .FirstOrDefaultAsync(cancellationToken);
    }

    private MoMoSessionInfo? ReadLegacyMoMoSession(int orderId)
    {
        var raw = HttpContext.Session.GetString($"MoMoPay_{orderId}");
        if (string.IsNullOrWhiteSpace(raw)) return null;
        try
        {
            var info = JsonSerializer.Deserialize<MoMoSessionInfo>(raw);
            if (info is null || string.IsNullOrWhiteSpace(info.MoMoOrderId)) return null;
            return info;
        }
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

    private async Task<(Order? Order, PaymentTransaction? Transaction, bool InvalidFormat)> LoadMoMoCallbackTargetAsync(
        string? rawProviderOrderId,
        CancellationToken cancellationToken)
    {
        var providerOrderId = NormalizeProviderOrderId(rawProviderOrderId);
        if (providerOrderId is null) return (null, null, true);

        var tx = await _db.PaymentTransactions.FirstOrDefaultAsync(
            t => t.Provider == MoMoProvider && t.ProviderOrderId == providerOrderId,
            cancellationToken);

        int orderId;
        var parsedOk = _momoPayment.TryParseOrderId(providerOrderId, out orderId);
        if (tx is not null)
        {
            var parsedId = orderId;
            orderId = tx.OrderId;
            if (parsedOk && parsedId != tx.OrderId)
            {
                _logger.LogWarning(
                    "MoMo callback providerOrderId {ProviderOrderId} does not match transaction order #{TxOrderId}",
                    providerOrderId, tx.OrderId);
                return (null, tx, true);
            }
        }
        else if (!parsedOk)
        {
            return (null, null, true);
        }

        var order = await _db.Orders.FirstOrDefaultAsync(o => o.Id == orderId, cancellationToken);
        return (order, tx, false);
    }

    private sealed record MoMoProcessResult(
        MoMoPaymentOutcome Outcome,
        Order? FreshOrder,
        PaymentTransaction? FreshTransaction,
        bool Retry = false);

    private static void ApplyOrderPaymentState(Order target, Order source)
    {
        target.Status = source.Status;
        target.PaymentStatus = source.PaymentStatus;
        target.PaidAtUtc = source.PaidAtUtc;
        target.PaidAmount = source.PaidAmount;
        target.ProviderTransactionId = source.ProviderTransactionId;
        target.ProviderOrderId = source.ProviderOrderId;
    }

    private static void ApplyTransactionState(PaymentTransaction? target, PaymentTransaction source)
    {
        if (target is null) return;
        target.OrderId = source.OrderId;
        target.Provider = source.Provider;
        target.ProviderOrderId = source.ProviderOrderId;
        target.RequestId = source.RequestId;
        target.Amount = source.Amount;
        target.Status = source.Status;
        target.TransId = source.TransId;
        target.ResultCode = source.ResultCode;
        target.CompletedAt = source.CompletedAt;
        target.Note = source.Note;
    }

    /// <summary>
    /// Processes a successful MoMo payment callback atomically and idempotently. All state reads
    /// and writes happen inside a SQLite serializable write transaction (BEGIN IMMEDIATE): the
    /// Pending → Confirmed transition is a conditional compare-and-set
    /// (WHERE Status = Pending AND PaymentMethod = MoMo AND PaymentStatus != Paid), and the
    /// order payment fields, PaymentTransaction row and single OrderLog commit together. Stale
    /// in-memory entities passed by callers are never trusted for state decisions; fresh DB state
    /// is reloaded and Callers' entities are refreshed after commit.
    /// </summary>
    private async Task<MoMoPaymentOutcome> ProcessMoMoPaidEventAsync(
        Order order,
        PaymentTransaction? tx,
        MoMoPaymentEvent ev,
        CancellationToken cancellationToken)
    {
        var now = DateTime.UtcNow;
        var transIdText = ev.TransId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var providerOrderId = NormalizeProviderOrderId(ev.ProviderOrderId);
        if (providerOrderId is null) return MoMoPaymentOutcome.Error;

        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                await using var dbTx = await _db.Database.BeginTransactionAsync(
                    IsolationLevel.Serializable, cancellationToken);

                var result = await ProcessMoMoPaidEventInTransactionAsync(
                    order, tx, ev, now, transIdText, providerOrderId, cancellationToken);

                if (result.Retry)
                {
                    await dbTx.RollbackAsync(cancellationToken);
                    _db.ChangeTracker.Clear();
                    continue;
                }
                if (result.Outcome == MoMoPaymentOutcome.Error)
                {
                    await dbTx.RollbackAsync(cancellationToken);
                    return MoMoPaymentOutcome.Error;
                }

                await dbTx.CommitAsync(cancellationToken);

                if (result.FreshOrder is not null)
                    ApplyOrderPaymentState(order, result.FreshOrder);
                if (result.FreshTransaction is not null)
                    ApplyTransactionState(tx, result.FreshTransaction);
                return result.Outcome;
            }
            catch (DbUpdateException ex)
            {
                _logger.LogWarning(ex,
                    "Failed to persist MoMo payment atomically for order #{OrderId} transId={TransId}",
                    order.Id, transIdText);
                _db.ChangeTracker.Clear();
                return MoMoPaymentOutcome.Error;
            }
        }

        _logger.LogWarning(
            "MoMo payment confirmation exhausted CAS retries for order #{OrderId} transId={TransId}",
            order.Id, transIdText);
        return MoMoPaymentOutcome.Error;
    }

    private async Task<MoMoProcessResult> ProcessMoMoPaidEventInTransactionAsync(
        Order order,
        PaymentTransaction? tx,
        MoMoPaymentEvent ev,
        DateTime now,
        string transIdText,
        string providerOrderId,
        CancellationToken cancellationToken)
    {
        // Always decide from fresh committed state inside the serializable write transaction.
        var dbOrder = await _db.Orders.AsNoTracking()
            .FirstOrDefaultAsync(o => o.Id == order.Id, cancellationToken);
        if (dbOrder is null)
            return new MoMoProcessResult(MoMoPaymentOutcome.Error, null, null);

        PaymentTransaction? txRow = null;
        if (tx is not null && tx.Id > 0)
        {
            txRow = await _db.PaymentTransactions.AsNoTracking()
                .FirstOrDefaultAsync(t => t.Id == tx.Id, cancellationToken);
        }
        if (txRow is null)
        {
            txRow = await _db.PaymentTransactions.AsNoTracking()
                .FirstOrDefaultAsync(
                    t => t.Provider == MoMoProvider && t.ProviderOrderId == providerOrderId,
                    cancellationToken);
        }

        // Fully refunded orders are terminal for payment: record late/extra MoMo success for
        // reconciliation without resurrecting Refunded -> Paid or flashing a paid-success message.
        if (dbOrder.PaymentStatus == PaymentState.Refunded)
        {
            if (txRow is not null
                && string.Equals(txRow.TransId, transIdText, StringComparison.Ordinal)
                && txRow.Status is PaymentTransactionStatus.Paid or PaymentTransactionStatus.Duplicate)
            {
                _logger.LogWarning(
                    "MoMo callback replay for already refunded order #{OrderId}: transId={TransId}, txStatus={TxStatus}, source={Source}",
                    dbOrder.Id, transIdText, txRow.Status, ev.Source);
                return new MoMoProcessResult(MoMoPaymentOutcome.Refunded, dbOrder, txRow);
            }
            var refundedDuplicate = await PersistDuplicateMoMoPaymentAsync(
                dbOrder, txRow, ev, now, "đơn hàng đã được hoàn tiền", cancellationToken);
            return new MoMoProcessResult(MoMoPaymentOutcome.Refunded, dbOrder, refundedDuplicate);
        }

        // Legacy order already paid with this same transId and no transaction row yet → replay,
        // except Cancelled orders which still need an orphan warning + non-success response.
        if (txRow is null
            && dbOrder.PaymentStatus == PaymentState.Paid
            && string.Equals(dbOrder.ProviderTransactionId, transIdText, StringComparison.Ordinal))
        {
            if (dbOrder.Status == OrderStatus.Cancelled)
            {
                var orphanLegacyTx = await RecordOrphanMoMoPaymentAsync(dbOrder, txRow, ev, now, cancellationToken);
                return new MoMoProcessResult(MoMoPaymentOutcome.Orphan, dbOrder, orphanLegacyTx);
            }
            return new MoMoProcessResult(MoMoPaymentOutcome.Replay, dbOrder, null);
        }

        // Idempotent replay of the exact transaction already recorded (no new OrderLog).
        if (txRow is not null && string.Equals(txRow.TransId, transIdText, StringComparison.Ordinal))
        {
            if (txRow.Status == PaymentTransactionStatus.Paid)
            {
                return new MoMoProcessResult(
                    dbOrder.Status == OrderStatus.Cancelled ? MoMoPaymentOutcome.Orphan : MoMoPaymentOutcome.Replay,
                    dbOrder, txRow);
            }
            if (txRow.Status == PaymentTransactionStatus.Duplicate)
                return new MoMoProcessResult(MoMoPaymentOutcome.Duplicate, dbOrder, txRow);
        }

        if (dbOrder.PaymentStatus == PaymentState.Paid)
        {
            if (string.Equals(dbOrder.ProviderTransactionId, transIdText, StringComparison.Ordinal))
            {
                if (dbOrder.Status == OrderStatus.Cancelled)
                {
                    var orphanPaidTx = await RecordOrphanMoMoPaymentAsync(dbOrder, txRow, ev, now, cancellationToken);
                    return new MoMoProcessResult(MoMoPaymentOutcome.Orphan, dbOrder, orphanPaidTx);
                }
                return new MoMoProcessResult(MoMoPaymentOutcome.Replay, dbOrder, txRow);
            }

            var duplicateTx = await PersistDuplicateMoMoPaymentAsync(
                dbOrder, txRow, ev, now, "đơn hàng đã thanh toán bằng giao dịch khác", cancellationToken);
            return new MoMoProcessResult(MoMoPaymentOutcome.Duplicate, dbOrder, duplicateTx);
        }

        if (dbOrder.Status == OrderStatus.Cancelled)
        {
            var orphanTx = await RecordOrphanMoMoPaymentAsync(dbOrder, txRow, ev, now, cancellationToken);
            return new MoMoProcessResult(MoMoPaymentOutcome.Orphan, dbOrder, orphanTx);
        }

        // transId must not belong to another order/transaction; otherwise record duplicate + warning.
        var usedByOtherOrder = await _db.Orders.AsNoTracking().AnyAsync(
            o => o.Id != dbOrder.Id && o.ProviderTransactionId == transIdText, cancellationToken)
            || await _db.PaymentTransactions.AsNoTracking().AnyAsync(
                t => t.OrderId != dbOrder.Id
                    && t.Provider == MoMoProvider
                    && t.TransId == transIdText
                    && (t.Status == PaymentTransactionStatus.Paid || t.Status == PaymentTransactionStatus.Duplicate),
                cancellationToken);
        if (usedByOtherOrder)
        {
            var duplicateTx = await PersistDuplicateMoMoPaymentAsync(
                dbOrder, txRow, ev, now, "mã giao dịch đã được ghi nhận cho đơn hàng khác", cancellationToken);
            return new MoMoProcessResult(MoMoPaymentOutcome.Duplicate, dbOrder, duplicateTx);
        }

        var effectiveProviderOrderId = txRow is not null && !string.IsNullOrWhiteSpace(txRow.ProviderOrderId)
            ? txRow.ProviderOrderId
            : providerOrderId;
        var targetProviderOrderId = dbOrder.ProviderOrderId;
        if (!string.IsNullOrWhiteSpace(effectiveProviderOrderId)
            && !string.Equals(targetProviderOrderId, effectiveProviderOrderId, StringComparison.Ordinal))
        {
            var orderConflict = await _db.Orders.AsNoTracking().AnyAsync(
                o => o.Id != dbOrder.Id && o.ProviderOrderId == effectiveProviderOrderId, cancellationToken);
            if (!orderConflict) targetProviderOrderId = effectiveProviderOrderId;
        }

        var oldStatus = dbOrder.Status;
        var newStatus = oldStatus == OrderStatus.Pending ? OrderStatus.Confirmed : oldStatus;
        var orderUpdate = _db.Orders
            .Where(o => o.Id == dbOrder.Id
                && o.PaymentMethod == PaymentMethod.MoMo
                && o.PaymentStatus != PaymentState.Paid);
        if (oldStatus == OrderStatus.Pending)
        {
            orderUpdate = orderUpdate.Where(o => o.Status == OrderStatus.Pending);
        }
        else
        {
            var expectedStatus = oldStatus;
            orderUpdate = orderUpdate.Where(o => o.Status == expectedStatus);
        }

        int updated;
        if (oldStatus == OrderStatus.Pending)
        {
            updated = await orderUpdate.ExecuteUpdateAsync(s => s
                .SetProperty(o => o.Status, OrderStatus.Confirmed)
                .SetProperty(o => o.PaymentStatus, PaymentState.Paid)
                .SetProperty(o => o.PaidAtUtc, now)
                .SetProperty(o => o.PaidAmount, dbOrder.DiscountedTotal)
                .SetProperty(o => o.ProviderTransactionId, transIdText)
                .SetProperty(o => o.ProviderOrderId, targetProviderOrderId), cancellationToken);
        }
        else
        {
            updated = await orderUpdate.ExecuteUpdateAsync(s => s
                .SetProperty(o => o.PaymentStatus, PaymentState.Paid)
                .SetProperty(o => o.PaidAtUtc, now)
                .SetProperty(o => o.PaidAmount, dbOrder.DiscountedTotal)
                .SetProperty(o => o.ProviderTransactionId, transIdText)
                .SetProperty(o => o.ProviderOrderId, targetProviderOrderId), cancellationToken);
        }
        if (updated == 0)
        {
            // The order state no longer matches what we read; retry from fresh committed state.
            return new MoMoProcessResult(MoMoPaymentOutcome.Error, null, null, Retry: true);
        }

        var txProviderOrderId = txRow is not null && !string.IsNullOrWhiteSpace(txRow.ProviderOrderId)
            ? txRow.ProviderOrderId
            : providerOrderId;
        var txRequestId = txRow is not null && !string.IsNullOrWhiteSpace(txRow.RequestId)
            ? txRow.RequestId
            : NormalizeShortText(ev.RequestId, 128);
        var successNote = NormalizeShortText($"Thanh toán MoMo thành công (Mã GD: {transIdText})", 500);

        int currentTxId;
        if (txRow is null)
        {
            var newTx = new PaymentTransaction
            {
                OrderId = dbOrder.Id,
                Provider = MoMoProvider,
                ProviderOrderId = txProviderOrderId,
                RequestId = txRequestId,
                Amount = dbOrder.DiscountedTotal,
                Status = PaymentTransactionStatus.Paid,
                TransId = transIdText,
                ResultCode = 0,
                CompletedAt = now,
                Note = successNote,
                CreatedAt = now
            };
            _db.PaymentTransactions.Add(newTx);
            await _db.SaveChangesAsync(cancellationToken);
            currentTxId = newTx.Id;
        }
        else
        {
            currentTxId = txRow.Id;
            await _db.PaymentTransactions
                .Where(t => t.Id == txRow.Id)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(t => t.OrderId, dbOrder.Id)
                    .SetProperty(t => t.Provider, MoMoProvider)
                    .SetProperty(t => t.ProviderOrderId, txProviderOrderId)
                    .SetProperty(t => t.RequestId, txRequestId)
                    .SetProperty(t => t.Amount, dbOrder.DiscountedTotal)
                    .SetProperty(t => t.Status, PaymentTransactionStatus.Paid)
                    .SetProperty(t => t.TransId, transIdText)
                    .SetProperty(t => t.ResultCode, (int?)0)
                    .SetProperty(t => t.CompletedAt, (DateTime?)now)
                    .SetProperty(t => t.Note, successNote), cancellationToken);
        }

        // Any other still-pending QR for this order must no longer be usable as current.
        var supersededNote = NormalizeShortText($"Đã bị thay thế bởi giao dịch {transIdText}.", 500);
        await _db.PaymentTransactions
            .Where(t => t.OrderId == dbOrder.Id
                && t.Provider == MoMoProvider
                && t.Status == PaymentTransactionStatus.Pending
                && t.Id != currentTxId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(t => t.Status, PaymentTransactionStatus.Superseded)
                .SetProperty(t => t.CompletedAt, (DateTime?)now)
                .SetProperty(t => t.Note, supersededNote), cancellationToken);

        _db.OrderLogs.Add(new OrderLog
        {
            OrderId = dbOrder.Id,
            PerformedBy = NormalizeShortText(ev.Source, 100) ?? "MoMo",
            OldStatus = oldStatus,
            NewStatus = newStatus,
            Note = successNote,
            Timestamp = now
        });
        await _db.SaveChangesAsync(cancellationToken);

        var freshOrder = await _db.Orders.AsNoTracking()
            .FirstOrDefaultAsync(o => o.Id == dbOrder.Id, cancellationToken);
        var freshTx = await _db.PaymentTransactions.AsNoTracking()
            .FirstOrDefaultAsync(t => t.Id == currentTxId, cancellationToken);
        return new MoMoProcessResult(MoMoPaymentOutcome.Confirmed, freshOrder, freshTx);
    }

    private async Task<PaymentTransaction?> PersistDuplicateMoMoPaymentAsync(
        Order dbOrder,
        PaymentTransaction? txRow,
        MoMoPaymentEvent ev,
        DateTime now,
        string reason,
        CancellationToken cancellationToken)
    {
        var transIdText = ev.TransId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var providerOrderId = NormalizeProviderOrderId(ev.ProviderOrderId)
            ?? (string.IsNullOrWhiteSpace(txRow?.ProviderOrderId) ? string.Empty : txRow!.ProviderOrderId);
        var effectiveProviderOrderId = txRow is not null && !string.IsNullOrWhiteSpace(txRow.ProviderOrderId)
            ? txRow.ProviderOrderId
            : providerOrderId;
        var requestId = txRow is not null && !string.IsNullOrWhiteSpace(txRow.RequestId)
            ? txRow.RequestId
            : NormalizeShortText(ev.RequestId, 128);
        var previousStatus = txRow?.Status;
        var statusNote = previousStatus.HasValue ? $" (trước đó: {previousStatus})" : "";
        var duplicateNote = NormalizeShortText(
            $"Giao dịch MoMo hợp lệ nhưng {reason}{statusNote}. Không ghi đè thanh toán hiện tại; cần đối soát/hoàn tiền.",
            500);

        int duplicateTxId;
        if (txRow is null)
        {
            var newTx = new PaymentTransaction
            {
                OrderId = dbOrder.Id,
                Provider = MoMoProvider,
                ProviderOrderId = effectiveProviderOrderId,
                RequestId = requestId,
                Amount = ev.Amount,
                Status = PaymentTransactionStatus.Duplicate,
                TransId = transIdText,
                ResultCode = 0,
                CompletedAt = now,
                Note = duplicateNote,
                CreatedAt = now
            };
            _db.PaymentTransactions.Add(newTx);
            await _db.SaveChangesAsync(cancellationToken);
            duplicateTxId = newTx.Id;
        }
        else
        {
            duplicateTxId = txRow.Id;
            await _db.PaymentTransactions
                .Where(t => t.Id == txRow.Id)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(t => t.OrderId, dbOrder.Id)
                    .SetProperty(t => t.Provider, MoMoProvider)
                    .SetProperty(t => t.ProviderOrderId, effectiveProviderOrderId)
                    .SetProperty(t => t.RequestId, requestId)
                    .SetProperty(t => t.Amount, ev.Amount)
                    .SetProperty(t => t.Status, PaymentTransactionStatus.Duplicate)
                    .SetProperty(t => t.TransId, transIdText)
                    .SetProperty(t => t.ResultCode, (int?)0)
                    .SetProperty(t => t.CompletedAt, (DateTime?)now)
                    .SetProperty(t => t.Note, duplicateNote), cancellationToken);
        }

        var duplicateLog = new OrderLog
        {
            OrderId = dbOrder.Id,
            PerformedBy = NormalizeShortText($"{ev.Source} (duplicate)", 100) ?? "MoMo (duplicate)",
            OldStatus = dbOrder.Status,
            NewStatus = dbOrder.Status,
            Note = NormalizeShortText(
                $"CẢNH BÁO: MoMo báo thanh toán thành công (Mã GD: {transIdText}) nhưng {reason}. Không ghi đè giao dịch hiện tại; cần đối soát/hoàn tiền.",
                500),
            Timestamp = now
        };
        _db.OrderLogs.Add(duplicateLog);
        await _db.SaveChangesAsync(cancellationToken);

        _logger.LogWarning(
            "DUPLICATE MoMo payment for order #{OrderId}: transId={TransId}, source={Source}, existingTransId={ExistingTransId}, reason={Reason}. Manual reconciliation/refund required.",
            dbOrder.Id, transIdText, ev.Source, dbOrder.ProviderTransactionId, reason);

        return await _db.PaymentTransactions.AsNoTracking()
            .FirstOrDefaultAsync(t => t.Id == duplicateTxId, cancellationToken);
    }

    /// <summary>
    /// Ghi nhận giao dịch MoMo thành công cho đơn đã Cancelled (orphan payment) vào OrderLog để
    /// admin đối soát/hoàn tiền, đồng thời cảnh báo qua logger. Idempotent theo transId để IPN/Return
    /// lặp lại không sinh log trùng.
    /// </summary>
    private async Task<PaymentTransaction?> RecordOrphanMoMoPaymentAsync(
        Order dbOrder,
        PaymentTransaction? txRow,
        MoMoPaymentEvent ev,
        DateTime now,
        CancellationToken cancellationToken)
    {
        var transIdText = ev.TransId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var providerOrderId = NormalizeProviderOrderId(ev.ProviderOrderId)
            ?? (string.IsNullOrWhiteSpace(txRow?.ProviderOrderId) ? string.Empty : txRow!.ProviderOrderId);
        var effectiveProviderOrderId = txRow is not null && !string.IsNullOrWhiteSpace(txRow.ProviderOrderId)
            ? txRow.ProviderOrderId
            : providerOrderId;
        var requestId = txRow is not null && !string.IsNullOrWhiteSpace(txRow.RequestId)
            ? txRow.RequestId
            : NormalizeShortText(ev.RequestId, 128);
        var orphanNote = NormalizeShortText(
            $"CẢNH BÁO: MoMo báo thanh toán thành công (Mã GD: {transIdText}) cho đơn đã hủy. Cần hoàn tiền/đối soát thủ công.",
            500);

        int txId;
        if (txRow is null)
        {
            var newTx = new PaymentTransaction
            {
                OrderId = dbOrder.Id,
                Provider = MoMoProvider,
                ProviderOrderId = effectiveProviderOrderId,
                RequestId = requestId,
                Amount = dbOrder.DiscountedTotal,
                Status = PaymentTransactionStatus.Paid,
                TransId = transIdText,
                ResultCode = 0,
                CompletedAt = now,
                Note = orphanNote,
                CreatedAt = now
            };
            _db.PaymentTransactions.Add(newTx);
            await _db.SaveChangesAsync(cancellationToken);
            txId = newTx.Id;
        }
        else
        {
            txId = txRow.Id;
            await _db.PaymentTransactions
                .Where(t => t.Id == txRow.Id)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(t => t.OrderId, dbOrder.Id)
                    .SetProperty(t => t.Provider, MoMoProvider)
                    .SetProperty(t => t.ProviderOrderId, effectiveProviderOrderId)
                    .SetProperty(t => t.RequestId, requestId)
                    .SetProperty(t => t.Amount, dbOrder.DiscountedTotal)
                    .SetProperty(t => t.Status, PaymentTransactionStatus.Paid)
                    .SetProperty(t => t.TransId, transIdText)
                    .SetProperty(t => t.ResultCode, (int?)0)
                    .SetProperty(t => t.CompletedAt, (DateTime?)now)
                    .SetProperty(t => t.Note, orphanNote), cancellationToken);
        }

        var marker = $"Mã GD: {transIdText}";
        var alreadyRecorded = await _db.OrderLogs.AsNoTracking().AnyAsync(
            l => l.OrderId == dbOrder.Id && l.Note != null && l.Note.Contains(marker),
            cancellationToken);
        if (!alreadyRecorded)
        {
            var performedBy = NormalizeShortText($"{ev.Source} (orphan)", 100) ?? "MoMo (orphan)";
            _db.OrderLogs.Add(new OrderLog
            {
                OrderId = dbOrder.Id,
                PerformedBy = performedBy,
                OldStatus = dbOrder.Status,
                NewStatus = dbOrder.Status,
                Note = orphanNote,
                Timestamp = now
            });
            await _db.SaveChangesAsync(cancellationToken);

            _logger.LogWarning(
                "ORPHAN MoMo payment for cancelled order #{OrderId}: transId={TransId}, source={Source}, amount={Amount}. Manual refund/reconciliation required.",
                dbOrder.Id, ev.TransId, ev.Source, dbOrder.DiscountedTotal);
        }

        return await _db.PaymentTransactions.AsNoTracking()
            .FirstOrDefaultAsync(t => t.Id == txId, cancellationToken);
    }

    // POST: Checkout/PayWithMoMo — tái sử dụng giao dịch MoMo Pending còn hiệu lực hoặc supersede rồi tạo mới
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

        if (PaymentSessionPolicy.BlockedReason(order) is not null
            || await HasPaidPaymentTransactionAsync(order.Id, HttpContext.RequestAborted))
        {
            TempData["Info"] = "Đơn hàng này không còn ở trạng thái chờ thanh toán.";
            return RedirectToAction(nameof(Success), new { orderId });
        }

        var momoEnsure = await EnsureMoMoPaymentAsync(order, HttpContext.RequestAborted);
        if (momoEnsure.Result.IsSuccess && !string.IsNullOrWhiteSpace(momoEnsure.Result.PayUrl))
            return RedirectToAction(nameof(Success), new { orderId });

        TempData["Error"] = momoEnsure.Result.Message;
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

        var (order, tx, invalidFormat) = await LoadMoMoCallbackTargetAsync(payload.OrderId, HttpContext.RequestAborted);
        if (invalidFormat)
        {
            TempData["Error"] = "Không xác định được mã đơn hàng từ MoMo.";
            return RedirectToAction("MyOrders", "Account");
        }
        if (order is null) return NotFound();

        var user = await _userManager.GetUserAsync(User);
        if (user is null || order.UserId != user.Id) return NotFound();

        if (order.PaymentMethod != PaymentMethod.MoMo)
        {
            TempData["Error"] = "Đơn hàng này không sử dụng phương thức thanh toán MoMo.";
            return RedirectToAction(nameof(Success), new { orderId = order.Id });
        }

        var orderId = order.Id;
        if (payload.Amount != order.DiscountedTotal || (tx is not null && payload.Amount != tx.Amount))
        {
            _logger.LogWarning(
                "MoMoReturn amount mismatch for order #{OrderId}: payload={PayloadAmount}, order={OrderAmount}, tx={TxAmount}",
                order.Id, payload.Amount, order.DiscountedTotal, tx?.Amount);
            TempData["Error"] = "Số tiền thanh toán MoMo không khớp với đơn hàng.";
            return RedirectToAction(nameof(Success), new { orderId });
        }

        if (payload.ResultCode == 0)
        {
            var providerOrderId = NormalizeProviderOrderId(payload.OrderId) ?? string.Empty;
            var ev = new MoMoPaymentEvent(
                providerOrderId,
                payload.TransId,
                payload.Amount,
                0,
                payload.RequestId,
                payload.Message ?? string.Empty,
                "MoMo Return");
            var outcome = await ProcessMoMoPaidEventAsync(order, tx, ev, HttpContext.RequestAborted);
            HttpContext.Session.Remove($"MoMoPay_{orderId}");
            switch (outcome)
            {
                case MoMoPaymentOutcome.Confirmed:
                case MoMoPaymentOutcome.Replay:
                    TempData["Success"] = $"Thanh toán MoMo thành công! Mã giao dịch: {payload.TransId}";
                    break;
                case MoMoPaymentOutcome.Orphan:
                    TempData["Error"] = $"MoMo đã ghi nhận thanh toán (Mã GD: {payload.TransId}) nhưng đơn hàng #{orderId} đã bị hủy. " +
                        "Vui lòng liên hệ bộ phận hỗ trợ để được hoàn tiền/đối soát.";
                    break;
                case MoMoPaymentOutcome.Duplicate:
                    TempData["Success"] = null;
                    TempData["Error"] = $"MoMo ghi nhận thêm giao dịch (Mã GD: {payload.TransId}) cho đơn hàng #{orderId} " +
                        "đã thanh toán hoặc đã hoàn tiền trước đó. Chúng tôi đã lưu để đối soát/hoàn tiền; vui lòng liên hệ bộ phận hỗ trợ.";
                    break;
                case MoMoPaymentOutcome.Refunded:
                    TempData["Success"] = null;
                    TempData["Error"] = $"MoMo báo giao dịch (Mã GD: {payload.TransId}) cho đơn hàng #{orderId} đã được hoàn tiền. " +
                        "Chúng tôi đã lưu để đối soát; vui lòng liên hệ bộ phận hỗ trợ nếu cần.";
                    break;
                default:
                    TempData["Error"] = $"Không thể xác nhận thanh toán MoMo cho đơn hàng #{orderId}. Vui lòng liên hệ bộ phận hỗ trợ.";
                    break;
            }
            return RedirectToAction(nameof(Success), new { orderId });
        }

        var reason = string.IsNullOrWhiteSpace(payload.Message) ? $"mã lỗi {payload.ResultCode}" : payload.Message;
        var failedProviderOrderId = NormalizeProviderOrderId(payload.OrderId) ?? string.Empty;
        await RecordMoMoFailureAsync(order, tx, payload, failedProviderOrderId, "MoMo Return", HttpContext.RequestAborted);
        HttpContext.Session.Remove($"MoMoPay_{orderId}");
        TempData["Success"] = null;
        TempData["Error"] = order.Status == OrderStatus.Pending
            ? $"Thanh toán MoMo chưa hoàn tất ({reason}). Đơn hàng #{orderId} vẫn đang chờ thanh toán, bạn có thể thử lại."
            : $"Thanh toán MoMo chưa hoàn tất ({reason}) cho đơn hàng #{orderId}. Vui lòng liên hệ bộ phận hỗ trợ để được đối soát.";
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

        var (order, tx, invalidFormat) = await LoadMoMoCallbackTargetAsync(payload.OrderId, HttpContext.RequestAborted);
        if (invalidFormat)
        {
            _logger.LogWarning("MoMoIpn rejected: invalid orderId format {OrderId}", payload.OrderId);
            return BadRequest(new { message = "Invalid orderId" });
        }
        if (order is null)
            return NotFound(new { message = "Order not found" });

        if (order.PaymentMethod != PaymentMethod.MoMo)
        {
            _logger.LogWarning("MoMoIpn rejected: order #{OrderId} is not a MoMo order", order.Id);
            return BadRequest(new { message = "Payment method mismatch" });
        }

        if (payload.Amount != order.DiscountedTotal || (tx is not null && payload.Amount != tx.Amount))
        {
            _logger.LogWarning(
                "MoMoIpn rejected: amount mismatch for order #{OrderId}: payload={PayloadAmount}, order={OrderAmount}, tx={TxAmount}",
                order.Id, payload.Amount, order.DiscountedTotal, tx?.Amount);
            return BadRequest(new { message = "Amount mismatch" });
        }

        if (payload.ResultCode == 0)
        {
            var providerOrderId = NormalizeProviderOrderId(payload.OrderId) ?? string.Empty;
            var ev = new MoMoPaymentEvent(
                providerOrderId,
                payload.TransId,
                payload.Amount,
                0,
                payload.RequestId,
                payload.Message ?? string.Empty,
                "MoMo IPN");
            await ProcessMoMoPaidEventAsync(order, tx, ev, HttpContext.RequestAborted);
        }
        else
        {
            _logger.LogInformation("MoMoIpn non-zero resultCode={ResultCode} for order #{OrderId}: {Message}",
                payload.ResultCode, order.Id, payload.Message);
            var failedProviderOrderId = NormalizeProviderOrderId(payload.OrderId) ?? string.Empty;
            await RecordMoMoFailureAsync(order, tx, payload, failedProviderOrderId, "MoMo IPN", HttpContext.RequestAborted);
            HttpContext?.Session?.Remove($"MoMoPay_{order.Id}");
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
                time = DateTime.UtcNow.UtcToStoreLocal().ToString("HH:mm dd/MM")
            };

            await _adminHub.Clients.Group(SignalRContract.AdminGroup).SendAsync(SignalRContract.NewOrder, notification);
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
                var productName = lines.FirstOrDefault(l => l.Product.Id == oi.ProductId && l.VariantId == (oi.VariantId ?? 0))?.Product.Name ?? "SP";
                var variantLabel = !string.IsNullOrEmpty(oi.VariantInfo) ? $" <small>({E(oi.VariantInfo)})</small>" : "";
                return $"<tr><td>{E(productName)}{variantLabel}</td><td align='center'>{oi.Quantity}</td><td align='right'>{oi.UnitPrice:N0} ₫</td></tr>";
            }));
            var shipLine = order.ShippingFee == 0 ? "Miễn phí" : $"{order.ShippingFee:N0} ₫";
            var memberDiscount = OrderMath.EffectiveMembershipDiscount(order);
            var couponDiscount = OrderMath.EffectiveCouponDiscount(order);
            var memberDiscountLine = order.DiscountPercent > 0 || memberDiscount > 0
                ? $"<p><strong>Giảm giá thành viên ({order.DiscountPercent}%):</strong> -{memberDiscount:N0} ₫</p>"
                : string.Empty;
            var couponDiscountLine = order.CouponDiscountPercent > 0
                || !string.IsNullOrWhiteSpace(order.CouponCode)
                || couponDiscount > 0
                ? $"<p><strong>Mã giảm giá {E(order.CouponCode)} ({order.CouponDiscountPercent}%):</strong> -{couponDiscount:N0} ₫</p>"
                : string.Empty;
            var emailHtml = $"""
            <h2>Xác nhận đơn hàng #{order.Id}</h2>
            <p>Xin chào <strong>{E(order.ShippingName)}</strong>,</p>
            <p>Đơn hàng của bạn đã được đặt thành công!</p>
            <table border="1" cellpadding="8" cellspacing="0" style="border-collapse:collapse; width:100%;">
                <tr style="background:#f0f0f0;"><th>Sản phẩm</th><th>SL</th><th>Đơn giá</th></tr>
                {itemsHtml}
            </table>
            <p><strong>Tạm tính:</strong> {order.Total:N0} ₫</p>
            {memberDiscountLine}
            {couponDiscountLine}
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

    // DTO cho PlaceOrder JSON (ISSUE-CART-010: mirror CheckoutViewModel/UserAddress bounds)
    public class PlaceOrderJsonDto
    {
        [Required(ErrorMessage = CheckoutViewModel.ShippingNameRequiredMessage)]
        [StringLength(CheckoutViewModel.ShippingNameMaxLength, ErrorMessage = CheckoutViewModel.ShippingNameMaxLengthMessage)]
        public string ShippingName { get; set; } = string.Empty;

        [StringLength(CheckoutViewModel.ShippingProvinceMaxLength, ErrorMessage = CheckoutViewModel.ShippingProvinceMaxLengthMessage)]
        public string? ShippingProvince { get; set; }

        [StringLength(CheckoutViewModel.ShippingDistrictMaxLength, ErrorMessage = CheckoutViewModel.ShippingDistrictMaxLengthMessage)]
        public string? ShippingDistrict { get; set; }

        [StringLength(CheckoutViewModel.ShippingWardMaxLength, ErrorMessage = CheckoutViewModel.ShippingWardMaxLengthMessage)]
        public string? ShippingWard { get; set; }

        [StringLength(CheckoutViewModel.ShippingDetailMaxLength, ErrorMessage = CheckoutViewModel.ShippingDetailMaxLengthMessage)]
        public string? ShippingDetail { get; set; }

        [Required(ErrorMessage = CheckoutViewModel.ShippingAddressRequiredMessage)]
        [StringLength(CheckoutViewModel.ShippingAddressMaxLength, ErrorMessage = CheckoutViewModel.ShippingAddressMaxLengthMessage)]
        public string ShippingAddress { get; set; } = string.Empty;

        [Required(ErrorMessage = CheckoutViewModel.ShippingPhoneRequiredMessage)]
        [StringLength(CheckoutViewModel.ShippingPhoneMaxLength, ErrorMessage = CheckoutViewModel.ShippingPhoneMaxLengthMessage)]
        [TaiNgheVN.Web.Models.VnPhone]
        public string ShippingPhone { get; set; } = string.Empty;

        public string PaymentMethod { get; set; } = "COD";
        public int? AddressId { get; set; }
        public bool SaveAddress { get; set; }
    }

    private async Task<object> BuildCheckoutSummary(
        List<TaiNgheVN.Core.Models.CartItem> items, TaiNgheVN.Core.Entities.AppUser? user)
    {
        var membershipLevel = user?.MembershipLevel ?? MembershipLevel.Bronze;
        var summaryService = new Services.CartSummaryService(_db, HttpContext.Session);
        var result = await summaryService.BuildAsync(items, membershipLevel);
        var summary = result.Summary;
        var grand = summary.GoodsTotal;
        return new
        {
            success = true,
            itemCount = items.Sum(i => i.Quantity),
            subtotal = summary.Subtotal,
            subtotalFormatted = summary.Subtotal.ToString("N0") + " ₫",
            discountPercent = summary.MembershipDiscountPercent,
            discountAmount = summary.MembershipDiscountAmount,
            discountFormatted = summary.MembershipDiscountAmount.ToString("N0") + " ₫",
            membershipDiscountPercent = summary.MembershipDiscountPercent,
            membershipDiscountAmount = summary.MembershipDiscountAmount,
            membershipDiscountFormatted = summary.MembershipDiscountAmount.ToString("N0") + " ₫",
            couponCode = summary.CouponCode,
            couponDiscountPercent = summary.CouponDiscountPercent,
            couponMaxDiscountAmount = summary.CouponMaxDiscountAmount,
            couponDiscountAmount = summary.CouponDiscountAmount,
            couponDiscountFormatted = summary.CouponDiscountAmount.ToString("N0") + " ₫",
            goodsTotal = summary.GoodsTotal,
            goodsTotalFormatted = summary.GoodsTotal.ToString("N0") + " ₫",
            shippingIncluded = false,
            grandTotal = grand,
            grandTotalFormatted = grand.ToString("N0") + " ₫"
        };
    }

    // GET: Checkout/SummaryJson — cho recalc live (kèm phí ship theo Tỉnh/Thành + Quận/Huyện từ kho Tân Phú)
    [HttpGet]
    public async Task<IActionResult> SummaryJson(string? province, string? district = null)
    {
        // ISSUE-PRICING-001: chỉ trả phí khi tỉnh/quận hợp lệ theo danh mục và quan hệ cha-con.
        var location = _locations.ResolveProvinceDistrict(province, district);
        if (!location.IsValid)
            return BadRequest(new { success = false, message = location.ErrorMessage ?? ShippingLocationMessages.ProvinceInvalid });

        var items = _cart.GetCart();
        var user = await _userManager.GetUserAsync(User);
        var baseSummary = await BuildCheckoutSummary(items, user);
        var subtotal = items.Sum(i => i.Subtotal);
        var membershipLevel = user?.MembershipLevel ?? MembershipLevel.Bronze;
        var quote = ShippingFeeCalculator.Calculate(
            location.Province!.Name, location.District!.Name, subtotal, membershipLevel);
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
    [HttpPost, ValidateAntiForgeryToken, EnableRateLimiting("checkout")]
    public async Task<IActionResult> CreatePayment(int orderId)
    {
        var order = await _orderRepo.GetByIdWithItemsAsync(orderId);
        if (order is null) return Json(new { success = false, message = "Không tìm thấy đơn." });
        var user = await _userManager.GetUserAsync(User);
        if (user is null || order.UserId != user.Id) return Json(new { success = false, message = "Không có quyền." });

        var blockedReason = PaymentSessionPolicy.BlockedReason(order);
        if (blockedReason is not null)
            return PaymentStateConflict(blockedReason);
        if (await HasPaidPaymentTransactionAsync(order.Id, HttpContext.RequestAborted))
            return PaymentStateConflict("Đơn hàng đã thanh toán hoặc đã hoàn tiền.");

        if (order.PaymentMethod == PaymentMethod.MoMo)
        {
            var momoEnsure = await EnsureMoMoPaymentAsync(order, HttpContext.RequestAborted);
            if (!momoEnsure.Result.IsSuccess || string.IsNullOrWhiteSpace(momoEnsure.Result.PayUrl))
                return Json(new { success = false, message = momoEnsure.Result.Message });
            return Json(new
            {
                success = true,
                txnId = momoEnsure.Transaction?.RequestId ?? momoEnsure.Result.RequestId,
                message = momoEnsure.Result.Message,
                paymentUrl = momoEnsure.Result.PayUrl,
                qrCodeUrl = momoEnsure.Result.QrCodeUrl,
                providerOrderId = momoEnsure.Transaction?.ProviderOrderId ?? momoEnsure.Result.MoMoOrderId
            });
        }

        // Không bao giờ trả URL PaymentSimulator ngoài Development; ở môi trường thật
        // chỉ MoMo mới có phiên thanh toán trực tuyến (BankTransfer dùng VietQR + admin đối soát).
        if (!_env.IsDevelopment() || order.PaymentMethod != PaymentMethod.BankTransfer || _vietQrOptions.IsConfigured)
        {
            return new JsonResult(new
            {
                success = false,
                message = "Phương thức thanh toán này không hỗ trợ tạo phiên thanh toán trực tuyến."
            })
            { StatusCode = StatusCodes.Status400BadRequest };
        }

        var result = await _paymentGateway.ProcessPayment(order);
        if (!result.IsSuccess) return Json(new { success = false, message = result.Message });
        return Json(new { success = true, txnId = result.TransactionId, message = result.Message, paymentUrl = Url.Action("BankGateway", "PaymentSimulator", new { orderId, amount = order.DiscountedTotal, returnUrl = Url.Action("PaymentCallback", "Checkout", new { orderId }, Request.Scheme) }) });
    }

    // GET: Checkout/PaymentStatus — read-only trạng thái đơn đã lưu DB (poll cho trang Success).
    // ISSUE-PAYMENT-010: GET không gọi MoMo QueryPaymentAsync và không ghi DB.
    [HttpGet]
    [EnableRateLimiting("payment-poll")]
    public async Task<IActionResult> PaymentStatus(int orderId)
    {
        var order = await _orderRepo.GetByIdWithItemsAsync(orderId);
        if (order is null) return Json(new { success = false, message = "Không tìm thấy đơn." });
        var user = await _userManager.GetUserAsync(User);
        if (user is null || order.UserId != user.Id)
            return StatusCode(403, new { success = false, message = "Không có quyền." });

        return BuildPaymentStatusJson(order);
    }

    // POST: Checkout/SyncPaymentStatus — explicit bounded MoMo reconciliation (fallback khi IPN/Return
    // không có). Chỉ action POST này được phép query MoMo + confirm, và bị giới hạn per-order bởi
    // min interval + max/window (PaymentOptions). Ownership + CSRF + rate limit "payment-sync".
    [HttpPost, ValidateAntiForgeryToken, EnableRateLimiting("payment-sync")]
    public async Task<IActionResult> SyncPaymentStatus(int orderId)
    {
        var order = await _orderRepo.GetByIdWithItemsAsync(orderId);
        if (order is null) return Json(new { success = false, message = "Không tìm thấy đơn." });
        var user = await _userManager.GetUserAsync(User);
        if (user is null || order.UserId != user.Id)
            return StatusCode(403, new { success = false, message = "Không có quyền." });

        var outcome = new MoMoSyncOutcome(false, false, false, 0);
        if (order.PaymentMethod == PaymentMethod.MoMo
            && (order.Status == OrderStatus.Pending || order.Status == OrderStatus.Cancelled))
        {
            outcome = await TrySyncMoMoOrderStatusAsync(order, HttpContext.RequestAborted);
        }

        return BuildPaymentStatusJson(order, outcome);
    }

    private JsonResult BuildPaymentStatusJson(Order order, MoMoSyncOutcome? sync = null)
    {
        if (sync is null)
        {
            return Json(new
            {
                success = true,
                orderId = order.Id,
                status = order.Status.ToString(),
                paymentStatus = order.PaymentStatus.ToString(),
                isPaid = order.PaymentStatus == PaymentState.Paid,
                paymentMethod = order.PaymentMethod.ToString(),
                paidAtUtc = order.PaidAtUtc,
                paidAmount = order.PaidAmount,
                providerTransactionId = order.ProviderTransactionId,
                providerOrderId = order.ProviderOrderId,
                total = order.DiscountedTotal
            });
        }

        return Json(new
        {
            success = true,
            orderId = order.Id,
            status = order.Status.ToString(),
            paymentStatus = order.PaymentStatus.ToString(),
            isPaid = order.PaymentStatus == PaymentState.Paid,
            paymentMethod = order.PaymentMethod.ToString(),
            paidAtUtc = order.PaidAtUtc,
            paidAmount = order.PaidAmount,
            providerTransactionId = order.ProviderTransactionId,
            providerOrderId = order.ProviderOrderId,
            total = order.DiscountedTotal,
            syncAttempted = sync.QueryAttempted,
            throttled = sync.Throttled,
            retryAfterMs = sync.RetryAfterMs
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
        var idemKey = NormalizeIdempotencyKey(Request.Headers["X-Idempotency-Key"].ToString());
        var user = await _userManager.GetUserAsync(User);
        if (user is null) return Json(new { success = false, message = "Vui lòng đăng nhập lại." });

        if (idemKey is { Length: > MaxIdempotencyKeyLength })
            return Json(new { success = false, message = InvalidIdempotencyKeyMessage });

        if (idemKey is not null)
        {
            var existingOrder = await FindOrderByIdempotencyKeyAsync(user.Id, idemKey);
            if (existingOrder is not null)
                return Json(new { success = true, message = "Đơn đã được tạo (idempotent).", orderId = existingOrder.Id, redirectUrl = Url.Action(nameof(Success), new { orderId = existingOrder.Id }) });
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

        // ISSUE-CART-010: normalize/validate through the same shared pipeline as form PlaceOrder
        // (trim before length, ViewModel/UserAddress bounds, VnPhone message, address composition).
        var shippingText = CheckoutShippingValidation.NormalizeAndValidateText(ToShippingInput(dto));
        if (!shippingText.IsValid)
            return Json(new { success = false, message = shippingText.Errors[0].Message });
        dto.ShippingName = shippingText.ShippingName;
        dto.ShippingProvince = shippingText.ShippingProvince;
        dto.ShippingDistrict = shippingText.ShippingDistrict;
        dto.ShippingWard = shippingText.ShippingWard;
        dto.ShippingDetail = shippingText.ShippingDetail;
        dto.ShippingAddress = shippingText.ShippingAddress;
        dto.ShippingPhone = shippingText.ShippingPhone;

        if (!Enum.TryParse<PaymentMethod>(dto.PaymentMethod, true, out var payMethod) || !Enum.IsDefined(typeof(PaymentMethod), payMethod))
            return Json(new { success = false, message = "Phương thức thanh toán không hợp lệ." });

        var paymentAvailability = BuildPaymentAvailability();
        if (!paymentAvailability.IsAvailable(payMethod))
            return Json(new
            {
                success = false,
                message = paymentAvailability.GetUnavailableMessage(payMethod) ?? PaymentMethodAvailability.UnsupportedMethodMessage
            });

        var items = _cart.GetCart();
        if (items.Count == 0) return Json(new { success = false, message = "Giỏ hàng trống." });

        var (lines, subtotal, priceError) = await PriceCartAsync(items);
        if (priceError is not null || lines is null) return Json(new { success = false, message = priceError ?? "Giỏ hàng không hợp lệ." });

        var couponCode = HttpContext.Session.GetString(Services.CartSummaryService.CouponCodeKey);
        var summaryService = new Services.CartSummaryService(_db, HttpContext.Session);
        var (coupon, couponError) = await summaryService.ResolveCouponAsync(couponCode, subtotal, asNoTracking: false);
        if (couponError is not null)
        {
            summaryService.ClearSessionCoupon();
            return Json(new { success = false, message = couponError });
        }

        // ISSUE-CART-010 + ISSUE-PRICING-001: shared catalog location/ward validation and
        // address consistency, identical to the form PlaceOrder pipeline.
        var shippingLocation = CheckoutShippingValidation.ValidateLocation(_locations, shippingText);
        if (!shippingLocation.IsValid)
            return Json(new { success = false, message = shippingLocation.Errors[0].Message });
        dto.ShippingProvince = shippingLocation.ShippingProvince;
        dto.ShippingDistrict = shippingLocation.ShippingDistrict;
        dto.ShippingWard = shippingLocation.ShippingWard;

        var shipQuoteJson = ShippingFeeCalculator.Calculate(
            shippingLocation.Resolution.Province!.Name,
            shippingLocation.Resolution.District!.Name,
            subtotal,
            user.MembershipLevel);
        var pricedSummary = CartPricingSummary.Calculate(
            subtotal,
            user.MembershipLevel,
            coupon?.Code,
            coupon?.DiscountPercent ?? 0,
            coupon?.MaxDiscountAmount ?? 0,
            shipQuoteJson.Fee);
        var discountPercent = user.DiscountPercent;
        var membershipAmount = pricedSummary.MembershipDiscountAmount;
        var couponAmount = pricedSummary.CouponDiscountAmount;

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

        Order? order;
        string? orderError;
        bool isReplay;
        (order, orderError, isReplay) = await CreateOrderAsync(user, lines, subtotal, discountPercent, membershipAmount, coupon, couponAmount,
            shipQuoteJson.Fee, dto.ShippingName.Trim(), dto.ShippingAddress.Trim(), dto.ShippingPhone.Trim(), payMethod, idemKey,
            dto.ShippingProvince, dto.ShippingDistrict, shipQuoteJson.Zone, shipQuoteJson.EstimatedDays);

        if (order is null) return Json(new { success = false, message = orderError ?? "Lỗi xử lý đơn hàng. Thử lại." });
        if (isReplay)
            return Json(new { success = true, message = "Đơn đã được tạo (idempotent).", orderId = order.Id, redirectUrl = Url.Action(nameof(Success), new { orderId = order.Id }) });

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
            var momoEnsure = await EnsureMoMoPaymentAsync(order, HttpContext.RequestAborted);
            if (momoEnsure.Result.IsSuccess && !string.IsNullOrWhiteSpace(momoEnsure.Result.PayUrl))
            {
                momoPayUrl = momoEnsure.Result.PayUrl;
                momoQrCodeUrl = momoEnsure.Result.QrCodeUrl;
            }
            else
            {
                paymentError = momoEnsure.Result.Message;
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
        ViewBag.PointsDebt = user.PointsDebt;

        // ISSUE-PAYMENT-010: Success GET is read-only. MoMo reconciliation happens through IPN/Return
        // or the explicit bounded POST Checkout/SyncPaymentStatus action triggered by client JS.
        if (order.PaymentMethod == PaymentMethod.MoMo && order.Status == OrderStatus.Pending)
        {
            var momo = await ReadActiveMoMoTransactionAsync(order.Id, HttpContext.RequestAborted);
            if (momo is not null)
            {
                ViewBag.MoMoPayUrl = momo.PayUrl;
                ViewBag.MoMoDeeplink = momo.DeepLink;
                var qrTarget = !string.IsNullOrWhiteSpace(momo.QrCodeUrl) ? momo.QrCodeUrl : momo.PayUrl;
                ViewBag.MoMoQrDataUri = BuildQrDataUri(qrTarget);
            }
            else
            {
                // No active QR left (failed/superseded): surface the latest failed attempt so the
                // Success page can show why payment did not complete while still offering a retry.
                var failedAttempt = await _db.PaymentTransactions.AsNoTracking()
                    .Where(t => t.OrderId == order.Id
                        && t.Provider == MoMoProvider
                        && (t.Status == PaymentTransactionStatus.Failed || t.Status == PaymentTransactionStatus.Superseded))
                    .OrderByDescending(t => t.CreatedAt)
                    .ThenByDescending(t => t.Id)
                    .Select(t => new { t.ResultCode, t.Note, t.TransId })
                    .FirstOrDefaultAsync(HttpContext.RequestAborted);
                if (failedAttempt is not null)
                {
                    ViewBag.MoMoLastFailureCode = failedAttempt.ResultCode;
                    ViewBag.MoMoLastFailureNote = failedAttempt.Note;
                    ViewBag.MoMoLastFailureTransId = failedAttempt.TransId;
                }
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
                await _adminHub.Clients.Group(SignalRContract.AdminGroup).SendAsync(SignalRContract.NewOrder, new
                {
                    orderId = order.Id,
                    customerName = $"{order.ShippingName} (đã CK VietQR)",
                    total = order.DiscountedTotal,
                    totalFormatted = order.DiscountedTotal.ToString("N0") + " ₫",
                    itemCount = 0,
                    paymentMethod = "VietQR",
                    time = DateTime.UtcNow.UtcToStoreLocal().ToString("HH:mm dd/MM")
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

using System.ComponentModel.DataAnnotations;
using System.Data;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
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
    private readonly VietQrOptions _vietQrOptions;
    private readonly PaymentOptions _paymentOptions;
    private readonly TimeProvider _timeProvider;
    private readonly Services.StockService _stock;
    private readonly ILogger<CheckoutController> _logger;
    private readonly IWebHostEnvironment _env;
    private readonly Services.VnLocationsService _locations;
    private readonly IBackgroundEmailQueue? _emailQueue;

    public CheckoutController(
        IProductRepository productRepo,
        IOrderRepository orderRepo,
        ICartService cart,
        AppDbContext db,
        UserManager<AppUser> userManager,
        Core.Interfaces.IEmailSender emailSender,
        IHubContext<AdminHub> adminHub,
        Services.StockService stock,
        ILogger<CheckoutController> logger,
        IWebHostEnvironment env,
        IOptions<VietQrOptions>? vietQrOptions = null,
        IOptions<PaymentOptions>? paymentOptions = null,
        TimeProvider? timeProvider = null,
        Services.VnLocationsService? locations = null,
        IBackgroundEmailQueue? emailQueue = null)
    {
        _productRepo = productRepo;
        _orderRepo = orderRepo;
        _cart = cart;
        _db = db;
        _userManager = userManager;
        _emailSender = emailSender;
        _adminHub = adminHub;
        _vietQrOptions = vietQrOptions?.Value ?? new VietQrOptions();
        _paymentOptions = paymentOptions?.Value ?? new PaymentOptions();
        _timeProvider = timeProvider ?? TimeProvider.System;
        _stock = stock;
        _logger = logger;
        _env = env;
        _locations = locations ?? new Services.VnLocationsService(env, NullLogger<Services.VnLocationsService>.Instance);
        _emailQueue = emailQueue;
    }

    private const int MaxIdempotencyKeyLength = 64;
    private const string InvalidIdempotencyKeyMessage = "Mã biểu mẫu không hợp lệ. Vui lòng tải lại trang và thử lại.";
    private const string QuoteChangedMessage = "Giỏ hàng hoặc tổng tiền vừa thay đổi. Vui lòng kiểm tra lại trước khi đặt hàng.";

    /// <summary>
    /// Deterministic SHA-256 hex fingerprint of the exact cart + price snapshot shown to the customer.
    /// Sorted items and invariant formatting keep it stable across requests/processes.
    /// </summary>
    public static string ComputeQuoteSignature(
        IEnumerable<(int ProductId, int VariantId, int Quantity, long UnitPrice)> items,
        long subtotal,
        int membershipDiscountPercent,
        string? couponCode,
        long couponDiscountAmount,
        long shippingFee,
        long grandTotal)
    {
        var sorted = items
            .OrderBy(i => i.ProductId)
            .ThenBy(i => i.VariantId)
            .ThenBy(i => i.Quantity)
            .ThenBy(i => i.UnitPrice)
            .ToList();

        var sb = new StringBuilder();
        foreach (var item in sorted)
        {
            sb.Append(item.ProductId.ToString(CultureInfo.InvariantCulture)).Append('|')
              .Append(item.VariantId.ToString(CultureInfo.InvariantCulture)).Append('|')
              .Append(item.Quantity.ToString(CultureInfo.InvariantCulture)).Append('|')
              .Append(item.UnitPrice.ToString(CultureInfo.InvariantCulture)).Append('\n');
        }
        sb.Append("totals|")
          .Append(subtotal.ToString(CultureInfo.InvariantCulture)).Append('|')
          .Append(membershipDiscountPercent.ToString(CultureInfo.InvariantCulture)).Append('|')
          .Append(couponCode ?? string.Empty).Append('|')
          .Append(couponDiscountAmount.ToString(CultureInfo.InvariantCulture)).Append('|')
          .Append(shippingFee.ToString(CultureInfo.InvariantCulture)).Append('|')
          .Append(grandTotal.ToString(CultureInfo.InvariantCulture));

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static string ComputeQuoteSignature(
        List<PricedLine> lines, long subtotal, int membershipDiscountPercent, string? couponCode,
        long couponDiscountAmount, long shippingFee, long grandTotal)
        => ComputeQuoteSignature(
            lines.Select(l => (ProductId: l.Product.Id, l.VariantId, l.Quantity, l.UnitPrice)),
            subtotal, membershipDiscountPercent, couponCode, couponDiscountAmount, shippingFee, grandTotal);

    private static string? NormalizeIdempotencyKey(string? rawKey)
    {
        if (string.IsNullOrWhiteSpace(rawKey)) return null;
        var trimmed = rawKey.Trim();
        return trimmed.Length == 0 ? null : trimmed;
    }

    /// <summary>
    /// Availability SSOT shared by checkout rendering, PlaceOrder and PlaceOrderJson.
    /// COD is always available; BankTransfer needs VietQR (or the Development-only simulator,
    /// as guaranteed by PAYMENT-001 fail-closed rules). Legacy MoMo is never available.
    /// </summary>
    private PaymentMethodAvailability BuildPaymentAvailability()
        => PaymentMethodAvailability.Create(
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
        vm.HasShippingQuote = locationResolution.IsValid && locationConsistent;
        if (vm.HasShippingQuote)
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
            TempData["Info"] = (result.CouponError ?? CartSummaryService.InvalidCouponMessage) + " Đã hủy mã giảm giá.";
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
        vm.QuoteSignature = ComputeQuoteSignature(
            items.Select(i => (i.ProductId, i.VariantId, i.Quantity, i.UnitPrice)),
            vm.Subtotal,
            vm.DiscountPercent,
            vm.CouponCode,
            vm.CouponDiscountAmount,
            vm.ShippingFee,
            vm.GrandTotal);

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

    /// <summary>
    /// Removes/decrements only the exact ordered (ProductId, VariantId, Quantity) lines from the
    /// user's persisted cart. Runs inside the order transaction so order + stock + coupon + cart
    /// cleanup commit or roll back together, and items added concurrently remain untouched.
    /// </summary>
    private async Task RemoveOrderedItemsFromUserCartAsync(string userId, List<PricedLine> lines)
    {
        if (lines.Count == 0) return;

        var cart = await _db.UserCarts
            .Include(c => c.Items)
            .FirstOrDefaultAsync(c => c.UserId == userId);
        if (cart is null || cart.Items.Count == 0) return;

        var orderedQuantities = lines
            .GroupBy(l => (l.Product.Id, VariantId: l.VariantId > 0 ? l.VariantId : 0))
            .ToDictionary(g => g.Key, g => g.Sum(x => x.Quantity));

        var changed = false;
        foreach (var item in cart.Items.ToList())
        {
            var key = (item.ProductId, VariantId: item.VariantId ?? 0);
            if (!orderedQuantities.TryGetValue(key, out var orderedQty) || orderedQty <= 0) continue;

            if (item.Quantity <= orderedQty)
                _db.UserCartItems.Remove(item);
            else
                item.Quantity -= orderedQty;
            changed = true;
        }

        if (changed)
            cart.UpdatedDate = _timeProvider.GetUtcNow().UtcDateTime;
    }

    private void ClearCartAfterCommittedOrderBestEffort()
    {
        // DB-backed carts are cleared atomically inside CreateOrderAsync; never re-run a full
        // ClearCartDb() that could wipe items another tab added after the order snapshot.
        if (_cart is not DbCartService)
        {
            try
            {
                _cart.ClearCart();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Session cart cleanup after committed order failed.");
            }
        }

        try
        {
            HttpContext.Session.Remove(Services.CartSummaryService.CouponCodeKey);
            HttpContext.Session.Remove(Services.CartSummaryService.CouponDiscountKey);
            HttpContext.Session.Remove(Services.CartSummaryService.CouponMaxDiscountKey);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Coupon session cleanup after committed order failed.");
        }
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

        var orderItems = lines.Select(l =>
        {
            var variant = l.VariantId > 0 ? l.Product.Variants.FirstOrDefault(v => v.Id == l.VariantId) : null;
            return new OrderItem
            {
                ProductId = l.Product.Id,
                ProductName = l.Product.Name.Length > OrderItem.ProductNameMaxLength
                    ? l.Product.Name[..OrderItem.ProductNameMaxLength]
                    : l.Product.Name,
                Sku = variant?.SKU,
                VariantId = l.VariantId > 0 ? l.VariantId : null,
                VariantInfo = l.VariantInfo,
                Quantity = l.Quantity,
                UnitPrice = l.UnitPrice
            };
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
                        return (null, CartSummaryService.InvalidCouponMessage, false);
                    }
                }
                else
                {
                    await _db.Entry(coupon).ReloadAsync();
                    if (!coupon.IsValidAt(couponNowUtc))
                    {
                        await transaction.RollbackAsync();
                        return (null, CartSummaryService.InvalidCouponMessage, false);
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

            await RemoveOrderedItemsFromUserCartAsync(user.Id, lines);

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
            // chưa được cấu hình hoặc đã ngừng hỗ trợ (BankTransfer thiếu VietQR ngoài Development; MoMo legacy).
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
        var postedQuoteSignature = vm.QuoteSignature;
        var currentQuoteSignature = priceError is null && lines is not null
            ? ComputeQuoteSignature(lines, subtotal, discountPercent, coupon?.Code, couponDiscountAmount, shipQuote.Fee, grandTotal)
            : string.Empty;

        vm.Items = lines is not null
            ? lines.Select(l => new TaiNgheVN.Core.Models.CartItem
            {
                ProductId = l.Product.Id,
                VariantId = l.VariantId,
                ProductName = l.Product.Name,
                VariantInfo = l.VariantInfo,
                UnitPrice = l.UnitPrice,
                Quantity = l.Quantity,
                ImageUrl = l.Product.ImageUrl
            }).ToList()
            : items;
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
        vm.HasShippingQuote = shippingLocation.IsValidForQuote;
        vm.GrandTotal = grandTotal;
        vm.QuoteSignature = currentQuoteSignature;
        vm.MembershipLevel = MembershipHelper.GetDisplayName(user.MembershipLevel);
        vm.MembershipBadgeClass = MembershipHelper.GetBadgeClass(user.MembershipLevel);

        if (priceError is not null) ModelState.AddModelError(string.Empty, priceError);

        if (!string.IsNullOrWhiteSpace(postedQuoteSignature)
            && priceError is null
            && lines is not null
            && !string.Equals(postedQuoteSignature, currentQuoteSignature, StringComparison.Ordinal))
        {
            ModelState.AddModelError(string.Empty, QuoteChangedMessage);
            return View(nameof(Index), vm);
        }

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

        // Cart rows were cleared atomically with the order; only session-only carts/coupon remain.
        ClearCartAfterCommittedOrderBestEffort();

        // Notify admin via SignalR & send confirmation email (dùng chung cho cả PlaceOrder và PlaceOrderJson)
        await NotifyAdminNewOrderAsync(order);
        await SendOrderConfirmationEmailAsync(order, lines, user.Email);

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

    private static string? NormalizeShortText(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        return trimmed.Length > maxLength ? trimmed[..maxLength] : trimmed;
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

    /// <summary>
    /// Shared SignalR NewOrder contract for both order-created and VietQR transfer-notice
    /// notifications so payload fields (itemCount, paymentMethod, totals, time) never drift.
    /// </summary>
    private object BuildAdminNewOrderPayload(Order order, string? customerNameSuffix = null)
    {
        var customerName = string.IsNullOrWhiteSpace(customerNameSuffix)
            ? order.ShippingName
            : order.ShippingName + customerNameSuffix;
        return new
        {
            orderId = order.Id,
            customerName,
            total = order.DiscountedTotal,
            totalFormatted = order.DiscountedTotal.ToString("N0") + " ₫",
            itemCount = order.OrderItems.Count,
            paymentMethod = order.PaymentMethod.ToString(),
            time = _timeProvider.GetUtcNow().UtcDateTime.UtcToStoreLocal().ToString("HH:mm dd/MM")
        };
    }

    private async Task NotifyAdminNewOrderAsync(Order order)
    {
        try
        {
            var notification = BuildAdminNewOrderPayload(order);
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
            var subject = $"Đơn hàng #{order.Id} đã được đặt";
            if (_emailQueue is not null && _emailSender is SmtpEmailSender)
            {
                _emailQueue.TryEnqueue(new QueuedEmail(recipientEmail, subject, emailHtml));
                return;
            }
            await _emailSender.SendEmailAsync(recipientEmail, subject, emailHtml);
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
        public string? QuoteSignature { get; set; }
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

    // GET: Checkout/PaymentStatus — read-only trạng thái đơn đã lưu DB (poll cho trang Success).
    // ISSUE-PAYMENT-010: GET chỉ đọc trạng thái đã lưu DB và không ghi DB.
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

    private JsonResult BuildPaymentStatusJson(Order order)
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

        var currentQuoteSignature = ComputeQuoteSignature(
            lines,
            subtotal,
            pricedSummary.MembershipDiscountPercent,
            coupon?.Code,
            couponAmount,
            shipQuoteJson.Fee,
            pricedSummary.GrandTotal);
        if (!string.IsNullOrWhiteSpace(dto.QuoteSignature)
            && !string.Equals(dto.QuoteSignature, currentQuoteSignature, StringComparison.Ordinal))
        {
            return Json(new { success = false, quoteChanged = true, message = QuoteChangedMessage });
        }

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

        ClearCartAfterCommittedOrderBestEffort();

        await NotifyAdminNewOrderAsync(order);
        await SendOrderConfirmationEmailAsync(order, lines, user.Email);

        string? redirect;
        if (payMethod == PaymentMethod.BankTransfer)
        {
            redirect = _vietQrOptions.IsConfigured || !_env.IsDevelopment()
                ? Url.Action(nameof(Success), new { orderId = order.Id })
                : Url.Action("BankGateway", "PaymentSimulator", new { orderId = order.Id, amount = order.DiscountedTotal, returnUrl = Url.Action("PaymentCallback", "Checkout", new { orderId = order.Id }, Request.Scheme) });
        }
        else
        {
            redirect = Url.Action(nameof(Success), new { orderId = order.Id });
        }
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
            return NotFound();

        ViewBag.PointsEarned = order.PointsEarned;
        ViewBag.NewMembershipLevel = MembershipHelper.GetDisplayName(user.MembershipLevel);
        ViewBag.TotalPoints = user.MembershipPoints;
        ViewBag.PointsDebt = user.PointsDebt;

        if (order.PaymentMethod == PaymentMethod.BankTransfer && order.Status == OrderStatus.Pending && _vietQrOptions.IsConfigured)
        {
            ViewBag.VietQrImageUrl = _vietQrOptions.BuildQrImageUrl(order.Id, order.DiscountedTotal);
            ViewBag.VietQrTransferContent = _vietQrOptions.BuildTransferContent(order.Id);
            ViewBag.VietQrBankName = _vietQrOptions.BankName;
            ViewBag.VietQrAccountNo = _vietQrOptions.AccountNo;
            ViewBag.VietQrAccountName = _vietQrOptions.AccountName.Trim().ToUpperInvariant();
            ViewBag.BankTransferNotified = order.TransferNotifiedAtUtc.HasValue;
        }

        return View(order);
    }

    // POST: Checkout/ConfirmBankTransferNotice — khách xác nhận đã chuyển khoản VietQR để Admin đối soát nhanh
    [HttpPost, ValidateAntiForgeryToken, EnableRateLimiting("checkout")]
    public async Task<IActionResult> ConfirmBankTransferNotice(int orderId)
    {
        var order = await _db.Orders
            .Include(o => o.OrderItems)
            .FirstOrDefaultAsync(o => o.Id == orderId);
        if (order is null) return NotFound();

        var user = await _userManager.GetUserAsync(User);
        if (user is null || order.UserId != user.Id) return NotFound();

        if (order.PaymentMethod != PaymentMethod.BankTransfer || order.Status != OrderStatus.Pending)
        {
            return RedirectToAction(nameof(Success), new { orderId });
        }

        if (order.PaymentStatus == PaymentState.Paid)
        {
            return RedirectToAction(nameof(Success), new { orderId });
        }

        // Durable SSOT flag: atomically claim TransferNotifiedAtUtc == null once, together with
        // PaymentStatus Pending/Unpaid → PendingConfirmation. Only the single affected caller adds
        // the audit log and emits the admin SignalR notification; repeats stay idempotent.
        var notifiedAtUtc = _timeProvider.GetUtcNow().UtcDateTime;
        var notifiedNow = false;
        await using var tx = _db.Database.IsRelational()
            ? await _db.Database.BeginTransactionAsync()
            : null;
        try
        {
            if (_db.Database.IsRelational())
            {
                var updated = await _db.Orders
                    .Where(o => o.Id == orderId
                        && o.UserId == user.Id
                        && o.PaymentMethod == PaymentMethod.BankTransfer
                        && o.Status == OrderStatus.Pending
                        && o.TransferNotifiedAtUtc == null
                        && (o.PaymentStatus == PaymentState.Unpaid || o.PaymentStatus == PaymentState.Pending))
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(o => o.TransferNotifiedAtUtc, notifiedAtUtc)
                        .SetProperty(o => o.PaymentStatus, PaymentState.PendingConfirmation));

                if (updated > 0)
                    notifiedNow = true;
                await _db.Entry(order).ReloadAsync();
            }
            else if (order.TransferNotifiedAtUtc == null
                && (order.PaymentStatus == PaymentState.Unpaid || order.PaymentStatus == PaymentState.Pending))
            {
                order.TransferNotifiedAtUtc = notifiedAtUtc;
                order.PaymentStatus = PaymentState.PendingConfirmation;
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
                    Timestamp = notifiedAtUtc
                });
                await _db.SaveChangesAsync();
            }

            if (tx is not null) await tx.CommitAsync();
        }
        catch
        {
            if (tx is not null) await tx.RollbackAsync();
            throw;
        }

        if (notifiedNow)
        {
            try
            {
                await _adminHub.Clients.Group(SignalRContract.AdminGroup).SendAsync(SignalRContract.NewOrder, BuildAdminNewOrderPayload(order, " (đã CK VietQR)"));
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

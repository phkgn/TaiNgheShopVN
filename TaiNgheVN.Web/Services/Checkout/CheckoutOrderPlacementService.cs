using System.Data;
using Microsoft.EntityFrameworkCore;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Core.Interfaces;
using TaiNgheVN.Core.Models;
using TaiNgheVN.Core.Pricing;
using TaiNgheVN.Infrastructure.Data;

namespace TaiNgheVN.Web.Services.Checkout;

/// <summary>
/// Xử lý tạo đơn hàng nguyên tử trong transaction Serializable: kiểm tra idempotency,
/// hòa giải địa chỉ mặc định, trừ kho qua <see cref="StockService"/>, trừ lượt coupon,
/// ghi <see cref="OrderLog"/> khởi tạo và dọn đúng các dòng đã đặt khỏi giỏ DB.
/// </summary>
public sealed class CheckoutOrderPlacementService
{
    private readonly AppDbContext _db;
    private readonly IOrderRepository _orderRepo;
    private readonly StockService _stock;
    private readonly PaymentOptions _paymentOptions;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger _logger;

    public CheckoutOrderPlacementService(
        AppDbContext db,
        IOrderRepository orderRepo,
        StockService stock,
        PaymentOptions paymentOptions,
        TimeProvider timeProvider,
        ILogger logger)
    {
        _db = db;
        _orderRepo = orderRepo;
        _stock = stock;
        _paymentOptions = paymentOptions ?? new PaymentOptions();
        _timeProvider = timeProvider ?? TimeProvider.System;
        _logger = logger;
    }

    public Task<Order?> FindOrderByIdempotencyKeyAsync(string userId, string idempotencyKey)
        => _db.Orders.AsNoTracking()
            .FirstOrDefaultAsync(o => o.UserId == userId && o.IdempotencyKey == idempotencyKey);

    /// <summary>
    /// Removes/decrements only the exact ordered (ProductId, VariantId, Quantity) lines from the
    /// user's persisted cart. Runs inside the order transaction so order + stock + coupon + cart
    /// cleanup commit or roll back together, and items added concurrently remain untouched.
    /// </summary>
    public async Task RemoveOrderedItemsFromUserCartAsync(string userId, List<CheckoutPricedLine> lines)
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

    public async Task<(Order? order, string? error, bool isReplay)> CreateOrderAsync(
        AppUser user,
        List<CheckoutPricedLine> lines,
        long subtotal,
        int discountPercent,
        long membershipDiscount,
        Coupon? coupon,
        long couponDiscount,
        long shippingFee,
        string shippingName,
        string shippingAddress,
        string shippingPhone,
        PaymentMethod payMethod,
        string? idempotencyKey,
        string? shippingProvince = null,
        string? shippingDistrict = null,
        string? shippingZone = null,
        string? shippingEstimatedDays = null,
        Action? onAfterCommit = null)
    {
        // ISSUE-PRICING-009: phòng thủ nhiều lớp trước khi mở transaction/trừ kho/tiêu coupon.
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
            PaymentExpiresAtUtc = payMethod == PaymentMethod.COD
                ? null
                : nowUtc.Add(_paymentOptions.GetPendingExpiryTtl()),
            IdempotencyKey = idempotencyKey,
            OrderItems = orderItems
        };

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

            // ISSUE-DB-015: hòa giải IsDefault cho UserAddress mới thêm bên trong write transaction.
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
                var (ok, err) = await _stock.DeductForSaleAsync(
                    product,
                    line.VariantId,
                    line.Quantity,
                    "Order(pending)",
                    user.FullName ?? user.Email ?? "customer",
                    user.Id);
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

            // ISSUE-ORDER-008: mọi đơn tạo từ Checkout phải có log khởi tạo Pending trong cùng transaction.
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
            foreach (var log in _db.StockLogs.Local.Where(l => l.ReferenceId == "Order(pending)").ToList())
                log.ReferenceId = $"Order#{order.Id}";
            await _db.SaveChangesAsync();
            await transaction.CommitAsync();
            onAfterCommit?.Invoke();
        }
        catch (DbUpdateException ex) when (idempotencyKey is not null)
        {
            await transaction.RollbackAsync();
            _db.ChangeTracker.Clear();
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

    private static string? NormalizeShortText(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        return trimmed.Length <= maxLength ? trimmed : trimmed[..maxLength];
    }
}

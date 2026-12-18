using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Core.Models;
using TaiNgheVN.Core.Pricing;
using TaiNgheVN.Infrastructure.Data;

namespace TaiNgheVN.Web.Services;

/// <summary>Kết quả revalidate coupon đang lưu trong Session theo DB + subtotal hiện tại.</summary>
public sealed record CouponRevalidationResult(Coupon? Coupon, string? Error, bool Cleared);

/// <summary>Tổng tiền cart/checkout đã tính lại coupon theo DB + subtotal hiện tại.</summary>
public sealed record CartSummaryResult(CartPricingSummary Summary, string? CouponError, bool CouponCleared);

/// <summary>
/// SSOT cho summary cart/mini-cart/checkout:
/// - Đọc coupon từ Session và revalidate lại theo DB (active, hạn dùng UTC DB-012, lượt dùng DB-018,
///   MinOrderAmount) trước khi tính tiền; coupon không còn hợp lệ bị xóa khỏi Session.
/// - Tính subtotal/membership discount/coupon discount/goods total/shipping/grand total qua
///   <see cref="CartPricingSummary"/> để mọi bề mặt cart page, mini-cart JSON và checkout dùng chung.
/// </summary>
public sealed class CartSummaryService
{
    public const string CouponCodeKey = "CouponCode";
    public const string CouponDiscountKey = "CouponDiscount";
    public const string CouponMaxDiscountKey = "CouponMaxDiscount";
    public const string StaleCouponMessage = "Mã giảm giá không còn hiệu lực và đã được hủy.";

    private readonly AppDbContext _db;
    private readonly ISession _session;

    public CartSummaryService(AppDbContext db, ISession session)
    {
        _db = db;
        _session = session;
    }

    public MembershipLevel GetMembershipLevel(ClaimsPrincipal? user)
        => ResolveMembershipLevel(GetMembershipPoints(user));

    public async Task<MembershipLevel> GetMembershipLevelAsync(ClaimsPrincipal? user)
        => ResolveMembershipLevel(await GetMembershipPointsAsync(user));

    private int? GetMembershipPoints(ClaimsPrincipal? user)
    {
        if (user?.Identity?.IsAuthenticated != true) return null;
        var userId = user.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(userId)) return null;
        return _db.Users.AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => (int?)u.MembershipPoints)
            .FirstOrDefault();
    }

    private async Task<int?> GetMembershipPointsAsync(ClaimsPrincipal? user)
    {
        if (user?.Identity?.IsAuthenticated != true) return null;
        var userId = user.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(userId)) return null;
        return await _db.Users.AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => (int?)u.MembershipPoints)
            .FirstOrDefaultAsync();
    }

    private static MembershipLevel ResolveMembershipLevel(int? points)
        => points.HasValue ? MembershipHelper.GetLevel(points.Value) : MembershipLevel.Bronze;

    public (Coupon? coupon, string? error) ResolveCoupon(string? code, long subtotal, bool asNoTracking = true)
    {
        if (string.IsNullOrWhiteSpace(code)) return (null, null);
        var normalizedCode = Coupon.NormalizeCode(code);
        var query = asNoTracking ? _db.Coupons.AsNoTracking() : _db.Coupons;
        var coupon = query.FirstOrDefault(c => c.Code.Trim().ToUpper() == normalizedCode);
        var error = ValidateCoupon(coupon, subtotal, DateTime.UtcNow);
        return error is null ? (coupon, null) : (null, error);
    }

    public async Task<(Coupon? coupon, string? error)> ResolveCouponAsync(
        string? code, long subtotal, bool asNoTracking = true)
    {
        if (string.IsNullOrWhiteSpace(code)) return (null, null);
        var normalizedCode = Coupon.NormalizeCode(code);
        var query = asNoTracking ? _db.Coupons.AsNoTracking() : _db.Coupons;
        var coupon = await query.FirstOrDefaultAsync(c => c.Code.Trim().ToUpper() == normalizedCode);
        var error = ValidateCoupon(coupon, subtotal, DateTime.UtcNow);
        return error is null ? (coupon, null) : (null, error);
    }

    private static string? ValidateCoupon(Coupon? coupon, long subtotal, DateTime utcNow)
    {
        if (coupon is null) return "Mã giảm giá không tồn tại.";
        if (!coupon.IsActive) return "Mã giảm giá đã bị vô hiệu hóa.";
        if (coupon.IsExpiredAt(utcNow)) return "Mã giảm giá đã hết hạn.";
        if (coupon.MaxUsage > 0 && coupon.TimesUsed >= coupon.MaxUsage) return "Mã giảm giá đã hết lượt sử dụng.";
        if (subtotal < coupon.MinOrderAmount) return $"Đơn tối thiểu {coupon.MinOrderAmount:N0} ₫ để dùng mã này.";
        return null;
    }

    public async Task<CouponRevalidationResult> RevalidateSessionCouponAsync(long subtotal)
    {
        var code = _session.GetString(CouponCodeKey);
        if (string.IsNullOrWhiteSpace(code)) return new CouponRevalidationResult(null, null, false);

        var (coupon, error) = await ResolveCouponAsync(code, subtotal, asNoTracking: true);
        if (coupon is null)
        {
            ClearSessionCoupon();
            return new CouponRevalidationResult(null, error ?? "Mã giảm giá không còn hiệu lực.", true);
        }

        SyncSessionCoupon(coupon);
        return new CouponRevalidationResult(coupon, null, false);
    }

    public CouponRevalidationResult RevalidateSessionCoupon(long subtotal)
    {
        var code = _session.GetString(CouponCodeKey);
        if (string.IsNullOrWhiteSpace(code)) return new CouponRevalidationResult(null, null, false);

        var (coupon, error) = ResolveCoupon(code, subtotal, asNoTracking: true);
        if (coupon is null)
        {
            ClearSessionCoupon();
            return new CouponRevalidationResult(null, error ?? "Mã giảm giá không còn hiệu lực.", true);
        }

        SyncSessionCoupon(coupon);
        return new CouponRevalidationResult(coupon, null, false);
    }

    public void SyncSessionCoupon(Coupon coupon)
    {
        _session.SetString(CouponCodeKey, coupon.Code);
        _session.SetInt32(CouponDiscountKey, coupon.DiscountPercent);
        _session.SetString(CouponMaxDiscountKey, coupon.MaxDiscountAmount.ToString());
    }

    public void ClearSessionCoupon()
    {
        _session.Remove(CouponCodeKey);
        _session.Remove(CouponDiscountKey);
        _session.Remove(CouponMaxDiscountKey);
    }

    public async Task<CartSummaryResult> BuildAsync(
        IReadOnlyList<CartItem> items, MembershipLevel membershipLevel, long shippingFee = 0)
    {
        var subtotal = items.Sum(i => i.Subtotal);
        var revalidation = await RevalidateSessionCouponAsync(subtotal);
        var summary = BuildSummary(subtotal, membershipLevel, revalidation.Coupon, shippingFee);
        return new CartSummaryResult(summary, revalidation.Error, revalidation.Cleared);
    }

    public CartSummaryResult Build(
        IReadOnlyList<CartItem> items, MembershipLevel membershipLevel, long shippingFee = 0)
    {
        var subtotal = items.Sum(i => i.Subtotal);
        var revalidation = RevalidateSessionCoupon(subtotal);
        var summary = BuildSummary(subtotal, membershipLevel, revalidation.Coupon, shippingFee);
        return new CartSummaryResult(summary, revalidation.Error, revalidation.Cleared);
    }

    private static CartPricingSummary BuildSummary(
        long subtotal, MembershipLevel membershipLevel, Coupon? coupon, long shippingFee)
        => CartPricingSummary.Calculate(
            subtotal,
            membershipLevel,
            coupon?.Code,
            coupon?.DiscountPercent ?? 0,
            coupon?.MaxDiscountAmount ?? 0,
            shippingFee);
}

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Core.Models;
using TaiNgheVN.Core.Pricing;
using TaiNgheVN.Infrastructure.Data;

namespace TaiNgheVN.Web.Services.Checkout;

public sealed record CheckoutPricedLine(
    Product Product,
    int VariantId,
    string? VariantInfo,
    int Quantity,
    long UnitPrice);

/// <summary>
/// Tính giá trực tiếp từ database cho giỏ hàng, sinh chữ ký báo giá (QuoteSignature)
/// và dựng đối tượng tóm tắt thanh toán cho Checkout.
/// </summary>
public sealed class CheckoutPricingService
{
    private readonly AppDbContext _db;

    public CheckoutPricingService(AppDbContext db)
    {
        _db = db;
    }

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

    public static string ComputeQuoteSignature(
        IEnumerable<CheckoutPricedLine> lines,
        long subtotal,
        int membershipDiscountPercent,
        string? couponCode,
        long couponDiscountAmount,
        long shippingFee,
        long grandTotal)
        => ComputeQuoteSignature(
            lines.Select(l => (l.Product.Id, l.VariantId, l.Quantity, l.UnitPrice)),
            subtotal,
            membershipDiscountPercent,
            couponCode,
            couponDiscountAmount,
            shippingFee,
            grandTotal);

    /// <summary>
    /// Tính lại giá từ DB cho từng dòng giỏ (không tin UnitPrice lưu ở session),
    /// đồng thời chặn dòng không chọn biến thể với sản phẩm có biến thể / số lượng âm.
    /// </summary>
    public async Task<(List<CheckoutPricedLine>? lines, long subtotal, string? error)> PriceCartAsync(
        List<CartItem> items)
    {
        var lines = new List<CheckoutPricedLine>();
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
            if (ci.Quantity <= 0)
                return (null, 0, "Số lượng sản phẩm trong giỏ không hợp lệ.");

            products.TryGetValue(ci.ProductId, out var product);
            if (product is null)
                return (null, 0, $"Sản phẩm \"{ci.ProductName}\" không còn tồn tại.");

            var resolved = CartPricing.Resolve(product, ci.VariantId);
            if (!resolved.IsValid)
            {
                if (ci.VariantId > 0 && resolved.VariantInfo == CartPricing.MissingVariantInfo)
                    return (null, 0, $"Biến thể của \"{product.Name}\" không còn tồn tại.");
                if (ci.VariantId == 0 && product.Variants.Count > 0)
                    return (null, 0, $"Vui lòng chọn biến thể cho \"{product.Name}\".");
                return (null, 0, resolved.Error ?? "Giỏ hàng không hợp lệ.");
            }

            lines.Add(new CheckoutPricedLine(product, ci.VariantId, resolved.VariantInfo, ci.Quantity, resolved.UnitPrice));
            subtotal += resolved.UnitPrice * ci.Quantity;
        }

        return (lines, subtotal, null);
    }

    public async Task<object> BuildCheckoutSummaryAsync(
        List<CartItem> items,
        AppUser? user,
        ISession session)
    {
        var membershipLevel = user?.MembershipLevel ?? MembershipLevel.Bronze;
        var summaryService = new CartSummaryService(_db, session);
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
}

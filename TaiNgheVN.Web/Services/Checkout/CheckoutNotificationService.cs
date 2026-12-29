using System.Net;
using Microsoft.AspNetCore.SignalR;
using TaiNgheVN.Core;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Core.Interfaces;
using TaiNgheVN.Core.Pricing;
using TaiNgheVN.Infrastructure.Services;
using TaiNgheVN.Web.Hubs;

namespace TaiNgheVN.Web.Services.Checkout;

/// <summary>
/// Quản lý thông báo sau đặt hàng: đẩy sự kiện SignalR <see cref="SignalRContract.NewOrder"/>
/// tới Admin và dựng/gửi email xác nhận đơn hàng (đưa vào <see cref="IBackgroundEmailQueue"/> khi dùng SMTP).
/// </summary>
public sealed class CheckoutNotificationService
{
    private readonly IHubContext<AdminHub> _adminHub;
    private readonly IEmailSender _emailSender;
    private readonly IBackgroundEmailQueue? _emailQueue;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger _logger;

    public CheckoutNotificationService(
        IHubContext<AdminHub> adminHub,
        IEmailSender emailSender,
        IBackgroundEmailQueue? emailQueue,
        TimeProvider timeProvider,
        ILogger logger)
    {
        _adminHub = adminHub;
        _emailSender = emailSender;
        _emailQueue = emailQueue;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _logger = logger;
    }

    /// <summary>
    /// Shared SignalR NewOrder contract for both order-created and VietQR transfer-notice
    /// notifications so payload fields (itemCount, paymentMethod, totals, time) never drift.
    /// </summary>
    public object BuildAdminNewOrderPayload(Order order, string? customerNameSuffix = null)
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

    public async Task NotifyAdminNewOrderAsync(Order order)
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

    public static string BuildOrderConfirmationEmailHtml(Order order, IReadOnlyList<CheckoutPricedLine> lines)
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

        return $"""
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
    }

    public async Task SendOrderConfirmationEmailAsync(
        Order order,
        IReadOnlyList<CheckoutPricedLine> lines,
        string? recipientEmail)
    {
        if (string.IsNullOrWhiteSpace(recipientEmail)) return;
        try
        {
            var emailHtml = BuildOrderConfirmationEmailHtml(order, lines);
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
}

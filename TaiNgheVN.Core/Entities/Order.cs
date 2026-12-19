using System.ComponentModel.DataAnnotations;

namespace TaiNgheVN.Core.Entities;

public class Order
{
    public int Id { get; set; }

    public DateTime OrderDate { get; set; } = DateTime.UtcNow;

    public long Total { get; set; }

    /// <summary>Final payable total (goods after discounts + ShippingFee).</summary>
    public long DiscountedTotal { get; set; }

    /// <summary>Membership discount percentage applied at the time of order (snapshot).</summary>
    public int DiscountPercent { get; set; }

    /// <summary>Actual membership discount amount in VND after cap (snapshot).</summary>
    public long MembershipDiscountAmount { get; set; }

    /// <summary>Coupon code applied to this order (snapshot, null if none).</summary>
    public string? CouponCode { get; set; }

    /// <summary>Coupon discount percentage applied (snapshot).</summary>
    public int CouponDiscountPercent { get; set; }

    /// <summary>Actual coupon discount amount in VND after cap (snapshot).</summary>
    public long CouponDiscountAmount { get; set; }

    /// <summary>Shipping fee in VND charged on this order (0 = free shipping).</summary>
    public long ShippingFee { get; set; }

    /// <summary>Membership points earned from this order.</summary>
    public int PointsEarned { get; set; }

    /// <summary>
    /// Client-supplied checkout idempotency key, persisted so replay works after the cart is
    /// cleared, across sessions/restarts/multiple instances. Unique per user (null allowed).
    /// </summary>
    public string? IdempotencyKey { get; set; }

    /// <summary>
    /// Cumulative goods amount (VND, excluding shipping) already refunded through
    /// approved/completed return requests. Snapshot written atomically with RMA approval
    /// so reporting and order views do not count refunded goods as revenue.
    /// </summary>
    public long RefundedAmount { get; set; }

    public OrderStatus Status { get; set; } = OrderStatus.Pending;

    /// <summary>Indicates if any admin or manager has viewed/read this new order notification.</summary>
    public bool IsReadByAdmin { get; set; } = false;

    // ---- Shipping Info ----
    [Required(ErrorMessage = "Họ tên người nhận là bắt buộc.")]
    [StringLength(100)]
    public string ShippingName { get; set; } = string.Empty;

    [Required(ErrorMessage = "Địa chỉ giao hàng là bắt buộc.")]
    [StringLength(300)]
    public string ShippingAddress { get; set; } = string.Empty;

    [Required(ErrorMessage = "Số điện thoại là bắt buộc.")]
    [StringLength(20)]
    public string ShippingPhone { get; set; } = string.Empty;

    /// <summary>Canonical Tỉnh/Thành phố snapshot validated via VnLocationsService at checkout (ISSUE-PRICING-001).</summary>
    [StringLength(100)]
    public string? ShippingProvince { get; set; }

    /// <summary>Canonical Quận/Huyện snapshot validated in the selected province at checkout.</summary>
    [StringLength(100)]
    public string? ShippingDistrict { get; set; }

    /// <summary>Shipping zone label used to compute ShippingFee (audit trail for admin/invoice).</summary>
    [StringLength(100)]
    public string? ShippingZone { get; set; }

    /// <summary>Estimated delivery window label from the shipping quote snapshot.</summary>
    [StringLength(50)]
    public string? ShippingEstimatedDays { get; set; }

    // ---- Payment ----
    public PaymentMethod PaymentMethod { get; set; } = PaymentMethod.COD;

    /// <summary>Payment state SSOT, independent from fulfillment <see cref="Status"/>.</summary>
    public PaymentStatus PaymentStatus { get; set; } = TaiNgheVN.Core.Entities.PaymentStatus.Unpaid;

    /// <summary>UTC timestamp when payment was confirmed received (bank reconciliation or gateway).</summary>
    public DateTime? PaidAtUtc { get; set; }

    /// <summary>Amount actually collected for this order (VND). Null while not paid.</summary>
    public long? PaidAmount { get; set; }

    /// <summary>
    /// UTC deadline for online payment (BankTransfer) while the order is Pending.
    /// Null for COD (never expires) and legacy/other orders without a reservation deadline.
    /// Overdue unpaid online Pending orders are cancelled by the expiry cleanup job.
    /// </summary>
    public DateTime? PaymentExpiresAtUtc { get; set; }

    /// <summary>
    /// Durable UTC timestamp when the customer reported a VietQR bank transfer for this order.
    /// SSOT for the "customer notified transfer" flag (OrderLog "Customer VietQR" is only audit).
    /// Written atomically once; never overwritten by repeated POST/retry.
    /// </summary>
    public DateTime? TransferNotifiedAtUtc { get; set; }

    /// <summary>Gateway/bank transaction reference code (bank transaction code). Unique when present.</summary>
    public string? ProviderTransactionId { get; set; }

    /// <summary>Provider-side order id for legacy gateway transactions. Unique when present.</summary>
    public string? ProviderOrderId { get; set; }

    // User FK (nullable for guest/legacy orders)
    public string? UserId { get; set; }
    public AppUser? User { get; set; }

    // Navigation
    public ICollection<OrderItem> OrderItems { get; set; } = new List<OrderItem>();
    public ICollection<OrderLog> OrderLogs { get; set; } = new List<OrderLog>();
}

public enum OrderStatus
{
    Pending = 0,
    Confirmed = 1,
    Processing = 2,
    Shipped = 3,
    Delivered = 4,
    Cancelled = 5
}

public enum PaymentMethod
{
    COD = 0,
    BankTransfer = 1,

    /// <summary>
    /// Legacy value retained only so existing orders persisted before the MoMo integration was
    /// removed remain readable/displayable. Checkout and payment flows reject this method.
    /// </summary>
    MoMo = 2
}

public static class PaymentMethodHelper
{
    public static string GetDisplayName(PaymentMethod method) => method switch
    {
        PaymentMethod.COD => "Thanh toán khi nhận hàng (COD)",
        PaymentMethod.BankTransfer => "Chuyển khoản ngân hàng",
        PaymentMethod.MoMo => "MoMo (ngừng hỗ trợ)",
        _ => method.ToString()
    };

    public static string GetShortName(PaymentMethod method) => method switch
    {
        PaymentMethod.COD => "COD",
        PaymentMethod.BankTransfer => "Chuyển khoản",
        PaymentMethod.MoMo => "MoMo",
        _ => method.ToString()
    };

    public static string GetShortName(string? methodName) => methodName switch
    {
        nameof(PaymentMethod.COD) => "COD",
        nameof(PaymentMethod.BankTransfer) => "Chuyển khoản",
        nameof(PaymentMethod.MoMo) => "MoMo",
        _ => string.IsNullOrWhiteSpace(methodName) ? "COD" : methodName
    };

    public static string GetBadgeClass(PaymentMethod method) => method switch
    {
        PaymentMethod.COD => "bg-secondary",
        PaymentMethod.BankTransfer => "bg-info",
        PaymentMethod.MoMo => "bg-danger",
        _ => "bg-secondary"
    };

    public static string GetIconClass(PaymentMethod method) => method switch
    {
        PaymentMethod.COD => "bi-cash-coin",
        PaymentMethod.BankTransfer => "bi-bank",
        PaymentMethod.MoMo => "bi-wallet2",
        _ => "bi-credit-card"
    };
}

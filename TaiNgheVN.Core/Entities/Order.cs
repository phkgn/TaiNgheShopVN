using System.ComponentModel.DataAnnotations;

namespace TaiNgheVN.Core.Entities;

public class Order
{
    public int Id { get; set; }

    public DateTime OrderDate { get; set; } = DateTime.UtcNow;

    public long Total { get; set; }

    /// <summary>Total after membership discount applied.</summary>
    public long DiscountedTotal { get; set; }

    /// <summary>Membership discount percentage applied at the time of order (snapshot).</summary>
    public int DiscountPercent { get; set; }

    /// <summary>Coupon code applied to this order (snapshot, null if none).</summary>
    public string? CouponCode { get; set; }

    /// <summary>Coupon discount percentage applied (snapshot).</summary>
    public int CouponDiscountPercent { get; set; }

    /// <summary>Membership points earned from this order.</summary>
    public int PointsEarned { get; set; }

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

    // ---- Payment ----
    public PaymentMethod PaymentMethod { get; set; } = PaymentMethod.COD;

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
    BankTransfer = 1
}

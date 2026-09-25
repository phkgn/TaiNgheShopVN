namespace TaiNgheVN.Core.Entities;

/// <summary>
/// Database-persisted shopping cart for authenticated users.
/// Each user has at most ONE active cart.
/// </summary>
public class UserCart
{
    public int Id { get; set; }

    public string UserId { get; set; } = string.Empty;
    public AppUser? User { get; set; }

    public DateTime UpdatedDate { get; set; } = DateTime.UtcNow;

    public ICollection<UserCartItem> Items { get; set; } = new List<UserCartItem>();
}

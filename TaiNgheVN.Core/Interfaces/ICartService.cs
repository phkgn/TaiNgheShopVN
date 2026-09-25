using TaiNgheVN.Core.Models;

namespace TaiNgheVN.Core.Interfaces;

/// <summary>
/// Session-based shopping cart abstraction.
/// </summary>
public interface ICartService
{
    List<CartItem> GetCart();
    void AddItem(int productId, string productName, long unitPrice, string? imageUrl, int quantity = 1, int variantId = 0, string? variantInfo = null);
    void RemoveItem(int productId, int variantId = 0);
    void UpdateQuantity(int productId, int quantity, int variantId = 0);
    void ClearCart();
    int GetItemCount();
    long GetTotal();
}

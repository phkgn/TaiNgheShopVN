using System.Text.Json;
using Microsoft.AspNetCore.Http;
using TaiNgheVN.Core.Interfaces;
using TaiNgheVN.Core.Models;

namespace TaiNgheVN.Web.Services;

/// <summary>
/// Shopping cart backed by <see cref="ISession"/> — cart data stored as JSON string.
/// </summary>
public class SessionCartService : ICartService
{
    private const string CartKey = "ShoppingCart";
    private readonly IHttpContextAccessor _httpContextAccessor;

    public SessionCartService(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    private ISession Session => _httpContextAccessor.HttpContext!.Session;

    public List<CartItem> GetCart()
    {
        var json = Session.GetString(CartKey);
        if (string.IsNullOrEmpty(json)) return new List<CartItem>();
        return JsonSerializer.Deserialize<List<CartItem>>(json) ?? new List<CartItem>();
    }

    public void AddItem(int productId, string productName, long unitPrice, string? imageUrl, int quantity = 1, int variantId = 0, string? variantInfo = null)
    {
        var cart = GetCart();
        var existing = cart.FirstOrDefault(c => c.ProductId == productId && c.VariantId == variantId);

        if (existing is not null)
        {
            existing.Quantity += quantity;
        }
        else
        {
            cart.Add(new CartItem
            {
                ProductId = productId,
                VariantId = variantId,
                ProductName = productName,
                VariantInfo = variantInfo,
                UnitPrice = unitPrice,
                ImageUrl = imageUrl,
                Quantity = quantity
            });
        }

        SaveCart(cart);
    }

    public void RemoveItem(int productId, int variantId = 0)
    {
        var cart = GetCart();
        cart.RemoveAll(c => c.ProductId == productId && c.VariantId == variantId);
        SaveCart(cart);
    }

    public void UpdateQuantity(int productId, int quantity, int variantId = 0)
    {
        if (quantity <= 0)
        {
            RemoveItem(productId, variantId);
            return;
        }

        var cart = GetCart();
        var item = cart.FirstOrDefault(c => c.ProductId == productId && c.VariantId == variantId);
        if (item is not null)
        {
            item.Quantity = quantity;
            SaveCart(cart);
        }
    }

    public void ClearCart()
    {
        Session.Remove(CartKey);
    }

    public int GetItemCount()
    {
        return GetCart().Sum(c => c.Quantity);
    }

    public long GetTotal()
    {
        return GetCart().Sum(c => c.Subtotal);
    }

    private void SaveCart(List<CartItem> cart)
    {
        var json = JsonSerializer.Serialize(cart);
        Session.SetString(CartKey, json);
    }
}

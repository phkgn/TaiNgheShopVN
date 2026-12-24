using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Core.Interfaces;
using TaiNgheVN.Core.Models;
using TaiNgheVN.Core.Pricing;
using TaiNgheVN.Infrastructure.Data;

namespace TaiNgheVN.Web.Services;

/// <summary>
/// Shopping cart that persists in the database for authenticated users
/// and falls back to session storage for anonymous visitors.
/// </summary>
public class DbCartService : ICartService
{
    private const string SessionCartKey = "ShoppingCart";
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly AppDbContext _db;

    public DbCartService(IHttpContextAccessor httpContextAccessor, AppDbContext db)
    {
        _httpContextAccessor = httpContextAccessor;
        _db = db;
    }

    private HttpContext Http => _httpContextAccessor.HttpContext!;
    private ISession Session => Http.Session;

    private bool IsAuthenticated => Http.User.Identity?.IsAuthenticated == true;

    private string? GetUserId()
    {
        return Http.User.FindFirstValue(ClaimTypes.NameIdentifier);
    }

    // ───────────── Public API ─────────────

    public List<CartItem> GetCart()
    {
        if (IsAuthenticated)
            return GetDbCart();
        return GetSessionCart();
    }

    public void AddItem(int productId, string productName, long unitPrice, string? imageUrl, int quantity = 1, int variantId = 0, string? variantInfo = null)
    {
        if (IsAuthenticated)
            AddItemDb(productId, productName, unitPrice, imageUrl, quantity, variantId, variantInfo);
        else
            AddItemSession(productId, productName, unitPrice, imageUrl, quantity, variantId, variantInfo);
    }

    public void RemoveItem(int productId, int variantId = 0)
    {
        if (IsAuthenticated)
            RemoveItemDb(productId, variantId);
        else
            RemoveItemSession(productId, variantId);
    }

    public void UpdateQuantity(int productId, int quantity, int variantId = 0)
    {
        if (quantity <= 0)
        {
            RemoveItem(productId, variantId);
            return;
        }

        if (IsAuthenticated)
            UpdateQuantityDb(productId, quantity, variantId);
        else
            UpdateQuantitySession(productId, quantity, variantId);
    }

    public void ClearCart()
    {
        if (IsAuthenticated)
            ClearCartDb();
        else
            Session.Remove(SessionCartKey);
    }

    public int GetItemCount() => GetCart().Sum(c => c.Quantity);

    public long GetTotal() => GetCart().Sum(c => c.Subtotal);

    // ───────────── Merge: call after login to move session → DB ─────────────

    /// <summary>
    /// Merges any items in the anonymous session cart into the authenticated
    /// user's persistent DB cart. Items already in DB have their quantity increased.
    /// Session cart is cleared afterwards.
    /// </summary>
    public void MergeSessionCartIntoDb()
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return;

        var sessionItems = LoadRawSessionCart();
        if (sessionItems.Count == 0) return;

        var cart = _db.UserCarts
            .Include(c => c.Items)
            .FirstOrDefault(c => c.UserId == userId);

        if (cart is null)
        {
            cart = new UserCart { UserId = userId, UpdatedDate = DateTime.UtcNow };
            _db.UserCarts.Add(cart);
        }

        // Chỉ merge các dòng còn hợp lệ (sản phẩm/biến thể còn tồn tại và đúng quy tắc
        // sản phẩm có biến thể phải chọn biến thể) để tránh FK violation / dữ liệu rác.
        var productIds = sessionItems.Select(i => i.ProductId).Distinct().ToList();
        var products = _db.Products
            .Where(p => productIds.Contains(p.Id))
            .Include(p => p.Variants)
            .ToDictionary(p => p.Id);

        // ISSUE-CART-003: merge phải tôn trọng tồn kho hiện tại (variant hoặc product level),
        // bỏ qua dòng hết hàng và cap tổng quantity (existing + session) theo stock.
        var validItems = new List<(CartItem Item, int AvailableStock, int CappedQuantity)>();
        foreach (var sessionItem in sessionItems)
        {
            if (sessionItem.Quantity <= 0) continue;
            if (!products.TryGetValue(sessionItem.ProductId, out var product) || !product.IsActive) continue;
            if (sessionItem.VariantId > 0)
            {
                var variant = product.Variants.FirstOrDefault(v => v.Id == sessionItem.VariantId);
                if (variant is null || !variant.IsActive) continue;
            }
            else if (product.Variants.Count > 0)
            {
                continue; // sản phẩm có biến thể nhưng dòng giỏ không chọn biến thể
            }

            var availableStock = CartPricing.AvailableStock(product, sessionItem.VariantId);
            var cappedQuantity = CartPricing.ClampToStock(sessionItem.Quantity, availableStock);
            if (cappedQuantity <= 0) continue; // hết hàng: không merge dòng này
            validItems.Add((sessionItem, availableStock, cappedQuantity));
        }

        if (validItems.Count == 0)
        {
            Session.Remove(SessionCartKey);
            return;
        }

        foreach (var (sessionItem, availableStock, cappedQuantity) in validItems)
        {
            // Unique index DB là (UserCartId, ProductId, VariantId) — cho phép nhiều biến thể cùng sản phẩm.
            var normalizedVariantId = NormalizeVariantId(sessionItem.VariantId);
            var existing = cart.Items.FirstOrDefault(i => i.ProductId == sessionItem.ProductId && i.VariantId == normalizedVariantId);
            if (existing is not null)
            {
                existing.Quantity = CartPricing.ClampToStock(SafeAdd(existing.Quantity, cappedQuantity), availableStock);
            }
            else
            {
                cart.Items.Add(new UserCartItem
                {
                    ProductId = sessionItem.ProductId,
                    VariantId = normalizedVariantId,
                    Quantity = cappedQuantity,
                    AddedDate = DateTime.UtcNow
                });
            }
        }

        cart.UpdatedDate = DateTime.UtcNow;
        _db.SaveChanges();

        // Clear session cart after merge
        Session.Remove(SessionCartKey);
    }

    private static int? NormalizeVariantId(int variantId) => variantId <= 0 ? null : variantId;

    private static int SafeAdd(int current, int delta)
    {
        var sum = (long)current + delta;
        if (sum <= 0) return 0;
        return sum > int.MaxValue ? int.MaxValue : (int)sum;
    }

    // ───────────── DB-backed methods (authenticated) ─────────────

    private UserCart GetOrCreateDbCart()
    {
        var userId = GetUserId()!;
        var cart = _db.UserCarts
            .Include(c => c.Items)
                .ThenInclude(i => i.Product)
            .FirstOrDefault(c => c.UserId == userId);

        if (cart is null)
        {
            cart = new UserCart { UserId = userId, UpdatedDate = DateTime.UtcNow };
            _db.UserCarts.Add(cart);
            _db.SaveChanges();
        }

        return cart;
    }

    private List<CartItem> GetDbCart()
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return new List<CartItem>();

        var cart = _db.UserCarts
            .Include(c => c.Items)
                .ThenInclude(i => i.Product)
                    .ThenInclude(p => p!.Variants)
            .AsNoTracking()
            .FirstOrDefault(c => c.UserId == userId);

        if (cart is null) return new List<CartItem>();

        return cart.Items.Select(i =>
        {
            var dtoVariantId = i.VariantId ?? 0;
            var resolved = CartPricing.Resolve(i.Product, dtoVariantId);
            return new CartItem
            {
                ProductId = i.ProductId,
                VariantId = dtoVariantId,
                ProductName = resolved.ProductName,
                VariantInfo = resolved.VariantInfo,
                UnitPrice = resolved.UnitPrice,
                Quantity = i.Quantity,
                ImageUrl = resolved.ImageUrl
            };
        }).ToList();
    }

    private void AddItemDb(int productId, string productName, long unitPrice, string? imageUrl, int quantity, int variantId = 0, string? variantInfo = null)
    {
        if (quantity <= 0) return;
        var cart = GetOrCreateDbCart();
        var normalizedVariantId = NormalizeVariantId(variantId);
        // Match theo (ProductId, VariantId) khớp unique index (UserCartId, ProductId, VariantId)
        var existing = cart.Items.FirstOrDefault(i => i.ProductId == productId && i.VariantId == normalizedVariantId);

        if (existing is not null)
        {
            existing.Quantity = SafeAdd(existing.Quantity, quantity);
        }
        else
        {
            cart.Items.Add(new UserCartItem
            {
                ProductId = productId,
                VariantId = normalizedVariantId,
                Quantity = quantity,
                AddedDate = DateTime.UtcNow
            });
        }

        cart.UpdatedDate = DateTime.UtcNow;
        _db.SaveChanges();
    }

    private void RemoveItemDb(int productId, int variantId = 0)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return;

        var cart = _db.UserCarts
            .Include(c => c.Items)
            .FirstOrDefault(c => c.UserId == userId);
        if (cart is null) return;

        var normalizedVariantId = NormalizeVariantId(variantId);
        var item = cart.Items.FirstOrDefault(i => i.ProductId == productId && i.VariantId == normalizedVariantId);
        if (item is not null)
        {
            _db.UserCartItems.Remove(item);
            cart.UpdatedDate = DateTime.UtcNow;
            _db.SaveChanges();
        }
    }

    private void UpdateQuantityDb(int productId, int quantity, int variantId = 0)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return;

        var cart = _db.UserCarts
            .Include(c => c.Items)
            .FirstOrDefault(c => c.UserId == userId);
        if (cart is null) return;

        var normalizedVariantId = NormalizeVariantId(variantId);
        var item = cart.Items.FirstOrDefault(i => i.ProductId == productId && i.VariantId == normalizedVariantId);
        if (item is not null)
        {
            item.Quantity = quantity;
            cart.UpdatedDate = DateTime.UtcNow;
            _db.SaveChanges();
        }
    }

    private void ClearCartDb()
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return;

        var cart = _db.UserCarts
            .Include(c => c.Items)
            .FirstOrDefault(c => c.UserId == userId);
        if (cart is null) return;

        _db.UserCartItems.RemoveRange(cart.Items);
        cart.UpdatedDate = DateTime.UtcNow;
        _db.SaveChanges();
    }

    // ───────────── Session-backed methods (anonymous) ─────────────

    private List<CartItem> LoadRawSessionCart()
    {
        var json = Session.GetString(SessionCartKey);
        if (string.IsNullOrEmpty(json)) return new List<CartItem>();
        return JsonSerializer.Deserialize<List<CartItem>>(json) ?? new List<CartItem>();
    }

    /// <summary>
    /// Session only stores identifiers/quantity; names/price/image are resolved live from
    /// the current DB Product/Variant on every read so guest totals never go stale.
    /// </summary>
    private List<CartItem> GetSessionCart()
    {
        var stored = LoadRawSessionCart();
        if (stored.Count == 0) return stored;

        var productIds = stored.Select(i => i.ProductId).Distinct().ToList();
        var products = _db.Products
            .AsNoTracking()
            .Include(p => p.Variants)
            .Where(p => productIds.Contains(p.Id))
            .ToDictionary(p => p.Id);

        return stored.Select(i =>
        {
            products.TryGetValue(i.ProductId, out var product);
            var resolved = CartPricing.Resolve(product, i.VariantId);
            return new CartItem
            {
                ProductId = i.ProductId,
                VariantId = i.VariantId,
                ProductName = resolved.ProductName,
                VariantInfo = resolved.VariantInfo,
                UnitPrice = resolved.UnitPrice,
                Quantity = i.Quantity,
                ImageUrl = resolved.ImageUrl
            };
        }).ToList();
    }

    private void SaveSessionCart(List<CartItem> cart)
    {
        Session.SetString(SessionCartKey, JsonSerializer.Serialize(cart));
    }

    private void AddItemSession(int productId, string productName, long unitPrice, string? imageUrl, int quantity, int variantId = 0, string? variantInfo = null)
    {
        if (quantity <= 0) return;
        var cart = LoadRawSessionCart();
        var existing = cart.FirstOrDefault(c => c.ProductId == productId && c.VariantId == variantId);

        if (existing is not null)
        {
            existing.Quantity = SafeAdd(existing.Quantity, quantity);
        }
        else
        {
            // Chỉ lưu định danh + số lượng; giá/tên/ảnh là dữ liệu sống đọc từ DB.
            cart.Add(new CartItem
            {
                ProductId = productId,
                VariantId = variantId,
                Quantity = quantity
            });
        }

        SaveSessionCart(cart);
    }

    private void RemoveItemSession(int productId, int variantId = 0)
    {
        var cart = LoadRawSessionCart();
        cart.RemoveAll(c => c.ProductId == productId && c.VariantId == variantId);
        SaveSessionCart(cart);
    }

    private void UpdateQuantitySession(int productId, int quantity, int variantId = 0)
    {
        var cart = LoadRawSessionCart();
        var item = cart.FirstOrDefault(c => c.ProductId == productId && c.VariantId == variantId);
        if (item is not null)
        {
            item.Quantity = quantity;
            SaveSessionCart(cart);
        }
    }
}

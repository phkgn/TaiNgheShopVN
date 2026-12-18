using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Web.Services;

namespace TaiNgheVN.Tests;

/// <summary>
/// Regression tests for ISSUE-CART-003: DbCartService.MergeSessionCartIntoDb must cap
/// each merged cart line to the current available stock (variant stock for variant
/// lines, product stock for plain products), skip out-of-stock/missing lines and keep
/// existing DB + session quantities capped at the current stock.
/// </summary>
public class AuditFix_ISSUE_CART_003_Tests
{
    private const string SessionCartKey = "ShoppingCart";

    private sealed class FakeSession : ISession
    {
        private readonly Dictionary<string, byte[]> _store = new();
        public bool IsAvailable => true;
        public string Id => "test-session";
        public IEnumerable<string> Keys => _store.Keys;
        public void Clear() => _store.Clear();
        public Task CommitAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task LoadAsync(CancellationToken ct = default) => Task.CompletedTask;
        public void Remove(string key) => _store.Remove(key);
        public void Set(string key, byte[] value) => _store[key] = value;
        public bool TryGetValue(string key, out byte[] value) => _store.TryGetValue(key, out value!);
    }

    private sealed record DisposableEnv(
        SqliteConnection Connection,
        ServiceProvider Services,
        AppDbContext Db) : IDisposable
    {
        public void Dispose()
        {
            Db.Dispose();
            Services.Dispose();
            Connection.Dispose();
        }
    }

    private sealed record Harness(DbCartService CartService, DefaultHttpContext Http, FakeSession Session);

    private static async Task<DisposableEnv> CreateEnvAsync()
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<AppDbContext>(o => o.UseSqlite(connection));
        services.AddIdentity<AppUser, IdentityRole>(o =>
        {
            o.Password.RequireDigit = true;
            o.Password.RequireLowercase = true;
            o.Password.RequireUppercase = true;
            o.Password.RequireNonAlphanumeric = true;
            o.Password.RequiredLength = 6;
            o.User.RequireUniqueEmail = true;
        })
        .AddEntityFrameworkStores<AppDbContext>()
        .AddDefaultTokenProviders();
        services.AddHttpContextAccessor();

        var sp = services.BuildServiceProvider();
        var db = sp.GetRequiredService<AppDbContext>();
        // DB-011 guard: build the SQLite schema through the real EF migrations.
        await db.Database.MigrateAsync();
        return new DisposableEnv(connection, sp, db);
    }

    private static ClaimsPrincipal MakePrincipal(AppUser user)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, user.Id),
            new(ClaimTypes.Name, user.UserName ?? user.Email ?? "user"),
            new(ClaimTypes.Email, user.Email ?? "")
        };
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "TestAuth"));
    }

    private static async Task<AppUser> CreateUserAsync(DisposableEnv env, string email)
    {
        var userManager = env.Services.GetRequiredService<UserManager<AppUser>>();
        var user = new AppUser
        {
            UserName = email,
            Email = email,
            FullName = "Cart Stock Cap User",
            EmailConfirmed = true
        };
        var created = await userManager.CreateAsync(user, "Test@123");
        Assert.True(created.Succeeded, string.Join("; ", created.Errors.Select(e => e.Description)));
        return user;
    }

    private static Harness BuildHarness(DisposableEnv env, AppUser? user)
    {
        var session = new FakeSession();
        var http = new DefaultHttpContext
        {
            Session = session,
            RequestServices = env.Services,
            User = user is null ? new ClaimsPrincipal(new ClaimsIdentity()) : MakePrincipal(user)
        };
        var accessor = env.Services.GetRequiredService<IHttpContextAccessor>();
        accessor.HttpContext = http;
        var cartService = new DbCartService(accessor, env.Db);
        return new Harness(cartService, http, session);
    }

    private static async Task<(int ProductId, int VariantId)> SeedVariantProductAsync(
        DisposableEnv env, int variantStock, long price = 10_000_000)
    {
        var product = new Product
        {
            Name = $"CART003 Variant {Guid.NewGuid():N}",
            Price = price,
            Stock = 0
        };
        var variant = new ProductVariant
        {
            Color = "Đen",
            OptionName = "Có Mic",
            PriceType = "fixed",
            Price = price,
            Stock = variantStock,
            SKU = $"CART003-V-{Guid.NewGuid():N}"
        };
        product.Variants.Add(variant);
        product.SyncStockFromVariants();
        env.Db.Products.Add(product);
        await env.Db.SaveChangesAsync();
        env.Db.ChangeTracker.Clear();
        return (product.Id, variant.Id);
    }

    private static async Task<int> SeedPlainProductAsync(
        DisposableEnv env, int stock, long price = 10_000_000)
    {
        var product = new Product
        {
            Name = $"CART003 Plain {Guid.NewGuid():N}",
            Price = price,
            Stock = stock
        };
        env.Db.Products.Add(product);
        await env.Db.SaveChangesAsync();
        env.Db.ChangeTracker.Clear();
        return product.Id;
    }

    private static async Task SetVariantStockAsync(
        DisposableEnv env, int productId, int variantId, int newStock)
    {
        env.Db.ChangeTracker.Clear();
        var product = await env.Db.Products
            .Include(p => p.Variants)
            .SingleAsync(p => p.Id == productId);
        product.Variants.Single(v => v.Id == variantId).Stock = newStock;
        product.SyncStockFromVariants();
        await env.Db.SaveChangesAsync();
        env.Db.ChangeTracker.Clear();
    }

    private static async Task SetProductStockAsync(DisposableEnv env, int productId, int newStock)
    {
        env.Db.ChangeTracker.Clear();
        var product = await env.Db.Products.SingleAsync(p => p.Id == productId);
        product.Stock = newStock;
        await env.Db.SaveChangesAsync();
        env.Db.ChangeTracker.Clear();
    }

    private static async Task SeedDbCartLineAsync(
        DisposableEnv env, string userId, int productId, int variantId, int quantity)
    {
        env.Db.ChangeTracker.Clear();
        var cart = await env.Db.UserCarts
            .Include(c => c.Items)
            .SingleOrDefaultAsync(c => c.UserId == userId);
        if (cart is null)
        {
            cart = new UserCart { UserId = userId, UpdatedDate = DateTime.UtcNow };
            env.Db.UserCarts.Add(cart);
        }
        cart.Items.Add(new UserCartItem
        {
            ProductId = productId,
            VariantId = variantId,
            Quantity = quantity,
            AddedDate = DateTime.UtcNow
        });
        await env.Db.SaveChangesAsync();
        env.Db.ChangeTracker.Clear();
    }

    private static Task<List<UserCartItem>> LoadUserCartItemsAsync(DisposableEnv env, string userId)
    {
        env.Db.ChangeTracker.Clear();
        return env.Db.UserCartItems
            .AsNoTracking()
            .Where(i => i.UserCart!.UserId == userId)
            .ToListAsync();
    }

    [Fact]
    public async Task Merge_VariantStockReduced_ClampsSessionQuantityToCurrentStock()
    {
        using var env = await CreateEnvAsync();
        var (productId, variantId) = await SeedVariantProductAsync(env, variantStock: 5);
        var h = BuildHarness(env, user: null);

        h.CartService.AddItem(productId, "CART003 Variant", 10_000_000, null, quantity: 5, variantId: variantId);
        Assert.Equal(5, Assert.Single(h.CartService.GetCart()).Quantity);

        // Stock drops after the guest added the line (e.g. offline sale / another order).
        await SetVariantStockAsync(env, productId, variantId, newStock: 2);
        var user = await CreateUserAsync(env, "cart003.variant@test.vn");

        h.Http.User = MakePrincipal(user);
        h.CartService.MergeSessionCartIntoDb();

        var items = await LoadUserCartItemsAsync(env, user.Id);
        var merged = Assert.Single(items);
        Assert.Equal(productId, merged.ProductId);
        Assert.Equal(variantId, merged.VariantId);
        Assert.Equal(2, merged.Quantity);
        Assert.DoesNotContain(SessionCartKey, h.Session.Keys);

        var dbCart = Assert.Single(h.CartService.GetCart());
        Assert.Equal(2, dbCart.Quantity);
    }

    [Fact]
    public async Task Merge_VariantStockZero_SessionLineSkippedAndSessionCleared()
    {
        using var env = await CreateEnvAsync();
        var (productId, variantId) = await SeedVariantProductAsync(env, variantStock: 5);
        var h = BuildHarness(env, user: null);

        h.CartService.AddItem(productId, "CART003 Variant", 10_000_000, null, quantity: 3, variantId: variantId);
        await SetVariantStockAsync(env, productId, variantId, newStock: 0);
        var user = await CreateUserAsync(env, "cart003.zero@test.vn");

        h.Http.User = MakePrincipal(user);
        h.CartService.MergeSessionCartIntoDb();

        var items = await LoadUserCartItemsAsync(env, user.Id);
        Assert.Empty(items);
        Assert.DoesNotContain(SessionCartKey, h.Session.Keys);
        Assert.Empty(h.CartService.GetCart());
    }

    [Fact]
    public async Task Merge_ExistingDbLinePlusSessionQuantity_CappedToCurrentStock()
    {
        using var env = await CreateEnvAsync();
        var (productA, variantA) = await SeedVariantProductAsync(env, variantStock: 5);
        var (productB, variantB) = await SeedVariantProductAsync(env, variantStock: 5);
        var user = await CreateUserAsync(env, "cart003.existing@test.vn");

        // Existing DB lines: A=3 (stock still 5), B=5 (stock later reduced to 2).
        await SeedDbCartLineAsync(env, user.Id, productA, variantA, quantity: 3);
        await SeedDbCartLineAsync(env, user.Id, productB, variantB, quantity: 5);

        var h = BuildHarness(env, user: null);
        h.CartService.AddItem(productA, "CART003 A", 10_000_000, null, quantity: 4, variantId: variantA);
        h.CartService.AddItem(productB, "CART003 B", 10_000_000, null, quantity: 4, variantId: variantB);

        await SetVariantStockAsync(env, productB, variantB, newStock: 2);

        h.Http.User = MakePrincipal(user);
        h.CartService.MergeSessionCartIntoDb();

        var items = await LoadUserCartItemsAsync(env, user.Id);
        Assert.Equal(2, items.Count);
        Assert.Equal(5, Assert.Single(items, i => i.ProductId == productA && i.VariantId == variantA).Quantity);
        // Existing 5 + session 4 must be clamped down to the reduced stock (2).
        Assert.Equal(2, Assert.Single(items, i => i.ProductId == productB && i.VariantId == variantB).Quantity);
        Assert.DoesNotContain(SessionCartKey, h.Session.Keys);
    }

    [Fact]
    public async Task Merge_PlainProducts_ClampsByProductStockAndSkipsOutOfStock()
    {
        using var env = await CreateEnvAsync();
        var productClamped = await SeedPlainProductAsync(env, stock: 5);
        var productOut = await SeedPlainProductAsync(env, stock: 3);
        var h = BuildHarness(env, user: null);

        h.CartService.AddItem(productClamped, "CART003 Plain Clamped", 10_000_000, null, quantity: 5, variantId: 0);
        h.CartService.AddItem(productOut, "CART003 Plain Out", 10_000_000, null, quantity: 3, variantId: 0);

        await SetProductStockAsync(env, productClamped, newStock: 2);
        await SetProductStockAsync(env, productOut, newStock: 0);
        var user = await CreateUserAsync(env, "cart003.plain@test.vn");

        h.Http.User = MakePrincipal(user);
        h.CartService.MergeSessionCartIntoDb();

        var items = await LoadUserCartItemsAsync(env, user.Id);
        var merged = Assert.Single(items);
        Assert.Equal(productClamped, merged.ProductId);
        Assert.Equal(0, merged.VariantId);
        Assert.Equal(2, merged.Quantity);
        Assert.DoesNotContain(items, i => i.ProductId == productOut);
        Assert.DoesNotContain(SessionCartKey, h.Session.Keys);
    }

    [Fact]
    public async Task Merge_MissingProductOrVariantLines_SkippedWhileValidLinesMerge()
    {
        using var env = await CreateEnvAsync();
        var (productA, variantA) = await SeedVariantProductAsync(env, variantStock: 5);
        var (productB, variantB) = await SeedVariantProductAsync(env, variantStock: 5);
        var plainProduct = await SeedPlainProductAsync(env, stock: 5);
        var h = BuildHarness(env, user: null);

        // Invalid lines: missing product, variant from another product, non-existent
        // variant, product with variants but VariantId=0, plain product with bogus variant.
        h.CartService.AddItem(999_999, "Missing product", 10_000_000, null, quantity: 1, variantId: 0);
        h.CartService.AddItem(productA, "CART003 A", 10_000_000, null, quantity: 1, variantId: variantB);
        h.CartService.AddItem(productA, "CART003 A", 10_000_000, null, quantity: 1, variantId: 999_999);
        h.CartService.AddItem(productA, "CART003 A", 10_000_000, null, quantity: 1, variantId: 0);
        h.CartService.AddItem(plainProduct, "CART003 Plain", 10_000_000, null, quantity: 1, variantId: 555_555);
        // Valid lines within stock.
        h.CartService.AddItem(productA, "CART003 A", 10_000_000, null, quantity: 2, variantId: variantA);
        h.CartService.AddItem(productB, "CART003 B", 10_000_000, null, quantity: 3, variantId: variantB);
        h.CartService.AddItem(plainProduct, "CART003 Plain", 10_000_000, null, quantity: 4, variantId: 0);

        var user = await CreateUserAsync(env, "cart003.missing@test.vn");
        h.Http.User = MakePrincipal(user);
        h.CartService.MergeSessionCartIntoDb();

        var items = await LoadUserCartItemsAsync(env, user.Id);
        Assert.Equal(3, items.Count);
        Assert.Equal(2, Assert.Single(items, i => i.ProductId == productA && i.VariantId == variantA).Quantity);
        Assert.Equal(3, Assert.Single(items, i => i.ProductId == productB && i.VariantId == variantB).Quantity);
        Assert.Equal(4, Assert.Single(items, i => i.ProductId == plainProduct && i.VariantId == 0).Quantity);
        Assert.DoesNotContain(items, i => i.ProductId == 999_999);
        Assert.DoesNotContain(SessionCartKey, h.Session.Keys);
    }
}

using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Infrastructure.Repositories;
using TaiNgheVN.Web.Controllers;
using TaiNgheVN.Web.Services;

namespace TaiNgheVN.Tests;

/// <summary>
/// Regression tests for ISSUE-CART-004: the cart schema/unique index and DbCartService
/// allow multiple variants of the same product in one cart. CartController must never
/// silently delete a different variant when another variant of the same product is added
/// through AddJson, Add or BuyNow (authenticated DB cart and anonymous session cart).
/// </summary>
public class AuditFix_ISSUE_CART_004_Tests
{
    private const int SonyProductId = 1;
    private const int SonyBlackVariantId = 1; // stock 25
    private const int SonySilverVariantId = 2; // stock 10

    private sealed class DummyTempDataProvider : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }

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

    private sealed class SimpleUrlHelper : IUrlHelper
    {
        public ActionContext ActionContext { get; }
        public SimpleUrlHelper(ActionContext ctx) => ActionContext = ctx;

        public string? Action(UrlActionContext actionContext)
        {
            var qs = actionContext.Values is null
                ? ""
                : "?" + string.Join("&", actionContext.Values.GetType().GetProperties()
                    .Select(p => $"{p.Name}={Uri.EscapeDataString(p.GetValue(actionContext.Values)?.ToString() ?? "")}"));
            return $"/{actionContext.Controller ?? "Cart"}/{actionContext.Action}{qs}";
        }

        public string Content(string? contentPath) => contentPath ?? "";
        public bool IsLocalUrl(string? url) => !string.IsNullOrEmpty(url) && url.StartsWith('/');
        public string? Link(string? routeName, object? values) => "/";
        public string? RouteUrl(UrlRouteContext routeContext) => "/";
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

    private sealed record Harness(
        CartController Controller,
        DbCartService CartService,
        HttpContext Http,
        FakeSession Session,
        AppUser? User);

    private static DisposableEnv CreateEnv()
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();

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
        db.Database.Migrate();
        BaselineCatalogSeed.Seed(db);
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
            FullName = "Cart Variant User",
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
        http.Request.Scheme = "https";
        http.Request.Host = new HostString("tainghe.vn");

        // Construct the accessor per harness inside the test execution context; the
        // HttpContextAccessor uses AsyncLocal, so this must not be set after an await
        // inside another async method (the value would not flow back to the test).
        var accessor = new HttpContextAccessor { HttpContext = http };

        var cartService = new DbCartService(accessor, env.Db);
        var controller = new CartController(cartService, new ProductRepository(env.Db), env.Db);
        var ctx = new ControllerContext { HttpContext = http };
        controller.ControllerContext = ctx;
        controller.TempData = new TempDataDictionary(http, new DummyTempDataProvider());
        controller.Url = new SimpleUrlHelper(ctx);

        return new Harness(controller, cartService, http, session, user);
    }

    private static JsonElement ReadJson(IActionResult result)
    {
        var json = Assert.IsType<JsonResult>(result);
        Assert.NotNull(json.Value);
        var serialized = JsonSerializer.Serialize(json.Value);
        return JsonDocument.Parse(serialized).RootElement.Clone();
    }

    private static void AssertJsonSuccess(IActionResult result)
    {
        var root = ReadJson(result);
        Assert.True(root.GetProperty("success").GetBoolean(), root.ToString());
    }

    private static async Task<Dictionary<(int ProductId, int VariantId), int>> ReadDbCartLinesAsync(
        DisposableEnv env, string userId)
    {
        var cart = await env.Db.UserCarts
            .AsNoTracking()
            .Include(c => c.Items)
            .SingleOrDefaultAsync(c => c.UserId == userId);
        if (cart is null) return new Dictionary<(int, int), int>();
        return cart.Items.ToDictionary(i => (i.ProductId, i.VariantId ?? 0), i => i.Quantity);
    }

    [Fact]
    public async Task AddJson_Authenticated_SecondVariantOfSameProduct_KeepsBothVariants()
    {
        using var env = CreateEnv();
        var user = await CreateUserAsync(env, "cart004.auth@test.vn");
        var h = BuildHarness(env, user);

        AssertJsonSuccess(await h.Controller.AddJson(SonyProductId, SonyBlackVariantId, 1));
        AssertJsonSuccess(await h.Controller.AddJson(SonyProductId, SonySilverVariantId, 1));

        var lines = await ReadDbCartLinesAsync(env, h.User!.Id);
        Assert.Equal(2, lines.Count);
        Assert.Equal(1, lines[(SonyProductId, SonyBlackVariantId)]);
        Assert.Equal(1, lines[(SonyProductId, SonySilverVariantId)]);

        // The cart summary/minicart must expose both variants as well.
        var summary = ReadJson(h.Controller.MiniCartJson());
        Assert.Equal(2, summary.GetProperty("items").GetArrayLength());
        Assert.Equal(2, summary.GetProperty("itemCount").GetInt32());

        var cart = h.CartService.GetCart();
        Assert.Equal(2, cart.Count);
        Assert.Contains(cart, c => c.ProductId == SonyProductId && c.VariantId == SonyBlackVariantId && c.Quantity == 1);
        Assert.Contains(cart, c => c.ProductId == SonyProductId && c.VariantId == SonySilverVariantId && c.Quantity == 1);
    }

    [Fact]
    public async Task AddJson_Authenticated_SameVariantTwice_AccumulatesWithoutDroppingOtherVariant()
    {
        using var env = CreateEnv();
        var user = await CreateUserAsync(env, "cart004.accumulate@test.vn");
        var h = BuildHarness(env, user);

        AssertJsonSuccess(await h.Controller.AddJson(SonyProductId, SonyBlackVariantId, 2));
        AssertJsonSuccess(await h.Controller.AddJson(SonyProductId, SonySilverVariantId, 1));
        AssertJsonSuccess(await h.Controller.AddJson(SonyProductId, SonyBlackVariantId, 3));

        var lines = await ReadDbCartLinesAsync(env, h.User!.Id);
        Assert.Equal(2, lines.Count);
        Assert.Equal(5, lines[(SonyProductId, SonyBlackVariantId)]);
        Assert.Equal(1, lines[(SonyProductId, SonySilverVariantId)]);
    }

    [Fact]
    public async Task AddJson_Anonymous_SecondVariantOfSameProduct_KeepsBothVariantsInSession()
    {
        using var env = CreateEnv();
        var h = BuildHarness(env, user: null);

        AssertJsonSuccess(await h.Controller.AddJson(SonyProductId, SonyBlackVariantId, 1));
        AssertJsonSuccess(await h.Controller.AddJson(SonyProductId, SonySilverVariantId, 2));

        var cart = h.CartService.GetCart();
        Assert.Equal(2, cart.Count);
        Assert.Contains(cart, c => c.ProductId == SonyProductId && c.VariantId == SonyBlackVariantId && c.Quantity == 1);
        Assert.Contains(cart, c => c.ProductId == SonyProductId && c.VariantId == SonySilverVariantId && c.Quantity == 2);
        Assert.Equal(0, await env.Db.UserCarts.AsNoTracking().CountAsync());
    }

    [Fact]
    public async Task AddJson_StockExceeded_DoesNotDeleteOtherVariant()
    {
        using var env = CreateEnv();
        var user = await CreateUserAsync(env, "cart004.stock@test.vn");
        var h = BuildHarness(env, user);

        AssertJsonSuccess(await h.Controller.AddJson(SonyProductId, SonyBlackVariantId, 5));
        AssertJsonSuccess(await h.Controller.AddJson(SonyProductId, SonySilverVariantId, 1));

        // Silver variant stock is 10; requesting 100 must fail and leave the cart untouched.
        var reject = ReadJson(await h.Controller.AddJson(SonyProductId, SonySilverVariantId, 100));
        Assert.False(reject.GetProperty("success").GetBoolean());

        var lines = await ReadDbCartLinesAsync(env, h.User!.Id);
        Assert.Equal(2, lines.Count);
        Assert.Equal(5, lines[(SonyProductId, SonyBlackVariantId)]);
        Assert.Equal(1, lines[(SonyProductId, SonySilverVariantId)]);
    }

    [Fact]
    public async Task Add_FormPost_SecondVariantOfSameProduct_KeepsBothVariants()
    {
        using var env = CreateEnv();
        var user = await CreateUserAsync(env, "cart004.add@test.vn");
        var h = BuildHarness(env, user);

        var first = await h.Controller.Add(SonyProductId, SonyBlackVariantId, 1);
        Assert.IsType<RedirectToActionResult>(first);
        var second = await h.Controller.Add(SonyProductId, SonySilverVariantId, 1);
        Assert.IsType<RedirectToActionResult>(second);

        var lines = await ReadDbCartLinesAsync(env, h.User!.Id);
        Assert.Equal(2, lines.Count);
        Assert.Equal(1, lines[(SonyProductId, SonyBlackVariantId)]);
        Assert.Equal(1, lines[(SonyProductId, SonySilverVariantId)]);
    }

    [Fact]
    public async Task BuyNow_SecondVariantOfSameProduct_KeepsBothVariants()
    {
        using var env = CreateEnv();
        var user = await CreateUserAsync(env, "cart004.buynow@test.vn");
        var h = BuildHarness(env, user);

        AssertJsonSuccess(await h.Controller.AddJson(SonyProductId, SonyBlackVariantId, 1));

        var result = await h.Controller.BuyNow(SonyProductId, SonySilverVariantId, 1);
        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal("Index", redirect.ActionName);
        Assert.Equal("Checkout", redirect.ControllerName);

        var lines = await ReadDbCartLinesAsync(env, h.User!.Id);
        Assert.Equal(2, lines.Count);
        Assert.Equal(1, lines[(SonyProductId, SonyBlackVariantId)]);
        Assert.Equal(1, lines[(SonyProductId, SonySilverVariantId)]);
    }

    [Fact]
    public async Task ChangeVariantJson_SwitchToVariantAlreadyInCart_MergesQuantities()
    {
        using var env = CreateEnv();
        var user = await CreateUserAsync(env, "cart004.change@test.vn");
        var h = BuildHarness(env, user);

        AssertJsonSuccess(await h.Controller.AddJson(SonyProductId, SonyBlackVariantId, 2));
        AssertJsonSuccess(await h.Controller.AddJson(SonyProductId, SonySilverVariantId, 1));

        AssertJsonSuccess(await h.Controller.ChangeVariantJson(SonyProductId, SonyBlackVariantId, SonySilverVariantId));

        var lines = await ReadDbCartLinesAsync(env, h.User!.Id);
        var line = Assert.Single(lines);
        Assert.Equal((SonyProductId, SonySilverVariantId), line.Key);
        Assert.Equal(3, line.Value);
    }
}

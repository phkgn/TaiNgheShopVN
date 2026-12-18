using System.Globalization;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Core.Interfaces;
using TaiNgheVN.Core.Models;
using TaiNgheVN.Core.Pricing;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Infrastructure.Repositories;
using TaiNgheVN.Infrastructure.Services;
using TaiNgheVN.Web.Controllers;
using TaiNgheVN.Web.Controllers.Api;
using TaiNgheVN.Web.Hubs;
using TaiNgheVN.Web.Models;
using TaiNgheVN.Web.Services;

namespace TaiNgheVN.Tests;

/// <summary>
/// Regression tests for ISSUE-CART-011: GET /api/locations/shipping-fee must not hard-code
/// Bronze membership (fee + freeShippingThreshold 500k) for every caller.
/// The endpoint accepts an explicit optional membershipLevel query enum (default Bronze),
/// validates it strictly, rejects negative subtotal, and computes fee/threshold through the
/// same ShippingFeeCalculator + MembershipHelper rules used by Checkout/SummaryJson.
/// The parity test builds SQLite via real EF migrations (MigrateAsync, DB-011 guard).
/// </summary>
public class AuditFix_ISSUE_CART_011_Tests
{
    private sealed class FakeWebHostEnvironment : IWebHostEnvironment
    {
        public FakeWebHostEnvironment(string environmentName) => EnvironmentName = environmentName;
        public string ApplicationName { get; set; } = "TaiNgheVN.Tests";
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = "";
        public string EnvironmentName { get; set; }
        public string ContentRootPath { get; set; } = "";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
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

    private sealed class CountingEmailSender : IEmailSender
    {
        public Task SendEmailAsync(string toEmail, string subject, string htmlBody) => Task.CompletedTask;
    }

    private sealed class NullPaymentGateway : IPaymentGateway
    {
        public Task<PaymentResult> ProcessPayment(Order order)
            => Task.FromResult(PaymentResult.Success($"MOCK-{order.Id}", "Mock approved."));
    }

    private sealed class UnusedMoMoService : IMoMoPaymentService
    {
        public Task<MoMoCreatePaymentResult> CreatePaymentAsync(
            Order order, string redirectUrl, string ipnUrl, CancellationToken cancellationToken = default)
            => Task.FromResult(MoMoCreatePaymentResult.Failure("Not used in CART-011 tests."));
        public Task<MoMoQueryPaymentResult> QueryPaymentAsync(string momoOrderId, CancellationToken cancellationToken = default)
            => Task.FromResult(MoMoQueryPaymentResult.Failure("Not used in CART-011 tests."));
        public bool VerifyCallbackSignature(MoMoCallbackPayload payload) => false;
        public bool TryParseOrderId(string? momoOrderId, out int orderId) { orderId = 0; return false; }
    }

    private sealed class NoopClientProxy : IClientProxy
    {
        public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class NoopHubClients : IHubClients
    {
        private static readonly NoopClientProxy Proxy = new();
        public IClientProxy All => Proxy;
        public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => Proxy;
        public IClientProxy Client(string connectionId) => Proxy;
        public IClientProxy Clients(IReadOnlyList<string> connectionIds) => Proxy;
        public IClientProxy Group(string groupName) => Proxy;
        public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => Proxy;
        public IClientProxy Groups(IReadOnlyList<string> groupNames) => Proxy;
        public IClientProxy User(string userId) => Proxy;
        public IClientProxy Users(IReadOnlyList<string> userIds) => Proxy;
    }

    private sealed class NoopGroupManager : IGroupManager
    {
        public Task AddToGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RemoveFromGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class NoopHubContext<THub> : IHubContext<THub> where THub : Hub
    {
        public IHubClients Clients { get; } = new NoopHubClients();
        public IGroupManager Groups { get; } = new NoopGroupManager();
    }

    private sealed class FakeCartService : ICartService
    {
        public List<CartItem> Items { get; } = new();
        public List<CartItem> GetCart() => Items;
        public void AddItem(int productId, string productName, long unitPrice, string? imageUrl, int quantity = 1, int variantId = 0, string? variantInfo = null)
            => Items.Add(new CartItem { ProductId = productId, ProductName = productName, UnitPrice = unitPrice, ImageUrl = imageUrl, Quantity = quantity, VariantId = variantId, VariantInfo = variantInfo });
        public void RemoveItem(int productId, int variantId = 0)
            => Items.RemoveAll(i => i.ProductId == productId && i.VariantId == variantId);
        public void UpdateQuantity(int productId, int quantity, int variantId = 0)
        {
            var item = Items.FirstOrDefault(i => i.ProductId == productId && i.VariantId == variantId);
            if (item is not null) item.Quantity = quantity;
        }
        public void ClearCart() => Items.Clear();
        public int GetItemCount() => Items.Sum(i => i.Quantity);
        public long GetTotal() => Items.Sum(i => i.UnitPrice * i.Quantity);
    }

    private sealed class TestEnv : IDisposable
    {
        public required SqliteConnection Connection { get; init; }
        public required ServiceProvider Services { get; init; }
        public required AppDbContext Db { get; init; }

        public static async Task<TestEnv> CreateAsync()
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
            services.AddSingleton<IWebHostEnvironment>(new FakeWebHostEnvironment("Development"));
            services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());

            var sp = services.BuildServiceProvider();
            var db = sp.GetRequiredService<AppDbContext>();
            // DB-011 guard: build the SQLite schema through the real EF migrations, never EnsureCreated.
            await db.Database.MigrateAsync();
            return new TestEnv { Connection = connection, Services = sp, Db = db };
        }

        public void Dispose()
        {
            Db.Dispose();
            Services.Dispose();
            Connection.Dispose();
        }
    }

    private static string ResolveLocationsJsonPath()
    {
        var baseDir = Path.Combine(AppContext.BaseDirectory, "Data", "vn-locations.json");
        if (File.Exists(baseDir)) return baseDir;

        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "TaiNgheVN.Web", "Data", "vn-locations.json");
            if (File.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        throw new FileNotFoundException("vn-locations.json not found for tests.");
    }

    private static VnLocationsService NewLocations()
        => new(ResolveLocationsJsonPath());

    private static LocationsApiController NewApi()
        => new(NewLocations());

    private static object? InvokeShippingFeeRaw(
        LocationsApiController api,
        string? province,
        string? district,
        long subtotal,
        MembershipLevel? membershipLevel)
    {
        var method = typeof(LocationsApiController).GetMethod(nameof(LocationsApiController.ShippingFee));
        Assert.NotNull(method);
        var parameters = method!.GetParameters();

        if (membershipLevel is null)
        {
            if (parameters.Length == 3)
                return method.Invoke(api, new object?[] { province, district, subtotal });
            Assert.True(parameters.Length >= 4, "Shipping-fee API must expose an optional membershipLevel parameter.");
            Assert.True(parameters[3].IsOptional, "membershipLevel must be optional.");
            Assert.Equal(typeof(MembershipLevel), parameters[3].ParameterType);
            return method.Invoke(api, new object?[] { province, district, subtotal, MembershipLevel.Bronze });
        }

        Assert.True(parameters.Length >= 4, "Shipping-fee API must expose an optional membershipLevel parameter.");
        Assert.Equal(typeof(MembershipLevel), parameters[3].ParameterType);
        Assert.True(parameters[3].IsOptional, "membershipLevel must be optional (default Bronze).");
        return method.Invoke(api, new object?[] { province, district, subtotal, membershipLevel.Value });
    }

    private static IActionResult InvokeShippingFee(
        LocationsApiController api,
        string? province,
        string? district,
        long subtotal,
        MembershipLevel? membershipLevel = null)
        => Assert.IsAssignableFrom<IActionResult>(InvokeShippingFeeRaw(api, province, district, subtotal, membershipLevel));

    private static JsonElement ReadOkJson(IActionResult result)
    {
        var ok = Assert.IsType<OkObjectResult>(result);
        Assert.NotNull(ok.Value);
        return JsonSerializer.SerializeToElement(ok.Value);
    }

    private static JsonElement ReadJsonResult(IActionResult result)
    {
        var json = Assert.IsType<JsonResult>(result);
        Assert.NotNull(json.Value);
        return JsonSerializer.SerializeToElement(json.Value);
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

    private static async Task<AppUser> CreateUserAsync(TestEnv env, string email, int points)
    {
        var userManager = env.Services.GetRequiredService<UserManager<AppUser>>();
        var user = new AppUser
        {
            UserName = email,
            Email = email,
            FullName = "Cart 011 User",
            EmailConfirmed = true,
            MembershipPoints = points
        };
        var created = await userManager.CreateAsync(user, "Test@123");
        Assert.True(created.Succeeded, string.Join("; ", created.Errors.Select(e => e.Description)));
        return user;
    }

    private static CheckoutController BuildCheckoutController(TestEnv env, AppUser user, FakeCartService cart)
    {
        var session = new FakeSession();
        var http = new DefaultHttpContext
        {
            User = MakePrincipal(user),
            Session = session,
            RequestServices = env.Services
        };
        http.RequestAborted = CancellationToken.None;
        http.Request.Scheme = "https";
        http.Request.Host = new HostString("localhost");

        var controller = new CheckoutController(
            new ProductRepository(env.Db),
            new OrderRepository(env.Db),
            cart,
            env.Db,
            env.Services.GetRequiredService<UserManager<AppUser>>(),
            new CountingEmailSender(),
            new NoopHubContext<AdminHub>(),
            new NullPaymentGateway(),
            new UnusedMoMoService(),
            Options.Create(new MoMoOptions()),
            new StockService(env.Db),
            env.Services.GetRequiredService<IConfiguration>(),
            NullLogger<CheckoutController>.Instance,
            env.Services.GetRequiredService<IWebHostEnvironment>(),
            Options.Create(new VietQrOptions()),
            locations: NewLocations());
        controller.ControllerContext = new ControllerContext { HttpContext = http };
        return controller;
    }

    // =========================================================================
    // 1. API contract: optional explicit membershipLevel query enum, default Bronze
    // =========================================================================

    [Fact]
    public void ShippingFee_Contract_AcceptsOptionalMembershipLevelQueryDefaultingToBronze()
    {
        var method = typeof(LocationsApiController).GetMethod(nameof(LocationsApiController.ShippingFee));
        Assert.NotNull(method);
        var parameters = method!.GetParameters();

        Assert.Equal(4, parameters.Length);
        Assert.Equal("membershipLevel", parameters[3].Name);
        Assert.Equal(typeof(MembershipLevel), parameters[3].ParameterType);
        Assert.True(parameters[3].IsOptional);
        Assert.True(parameters[3].HasDefaultValue);
        Assert.Equal((int)MembershipLevel.Bronze, Convert.ToInt32(parameters[3].DefaultValue));
        Assert.Contains(parameters[3].GetCustomAttributes(typeof(FromQueryAttribute), inherit: true),
            a => a is FromQueryAttribute);
    }

    [Fact]
    public void ShippingFee_WithoutMembershipParameter_DefaultsToBronze()
    {
        var result = InvokeShippingFee(NewApi(), "Tỉnh Hà Giang", "Thành phố Hà Giang", 350_000);

        var root = ReadOkJson(result);
        Assert.Equal(35_000, root.GetProperty("fee").GetInt64());
        Assert.Equal(500_000, root.GetProperty("freeShippingThreshold").GetInt64());
        Assert.False(root.GetProperty("isFreeShipping").GetBoolean());
        Assert.Equal("Bronze", root.GetProperty("membershipLevel").GetString());
    }

    // =========================================================================
    // 2. Fee + threshold per membership tier and subtotal boundaries
    // =========================================================================

    [Theory]
    [InlineData(MembershipLevel.Bronze, 0, 500_000, 35_000, false)]
    [InlineData(MembershipLevel.Bronze, 499_999, 500_000, 35_000, false)]
    [InlineData(MembershipLevel.Bronze, 500_000, 500_000, 0, true)]
    [InlineData(MembershipLevel.Bronze, 500_001, 500_000, 0, true)]
    [InlineData(MembershipLevel.Silver, 0, 300_000, 35_000, false)]
    [InlineData(MembershipLevel.Silver, 299_999, 300_000, 35_000, false)]
    [InlineData(MembershipLevel.Silver, 300_000, 300_000, 0, true)]
    [InlineData(MembershipLevel.Silver, 350_000, 300_000, 0, true)]
    [InlineData(MembershipLevel.Gold, 0, 0, 0, true)]
    [InlineData(MembershipLevel.Gold, 50_000, 0, 0, true)]
    public void ShippingFee_ReturnsFeeAndThresholdForRequestedMembership(
        MembershipLevel level, long subtotal, long expectedThreshold, long expectedFee, bool expectedFree)
    {
        var result = InvokeShippingFee(
            NewApi(), "Tỉnh Hà Giang", "Thành phố Hà Giang", subtotal, level);

        var root = ReadOkJson(result);
        Assert.Equal(expectedFee, root.GetProperty("fee").GetInt64());
        Assert.Equal(expectedThreshold, root.GetProperty("freeShippingThreshold").GetInt64());
        Assert.Equal(expectedFree, root.GetProperty("isFreeShipping").GetBoolean());
        Assert.Equal(level.ToString(), root.GetProperty("membershipLevel").GetString());
        Assert.Equal("Tỉnh Hà Giang", root.GetProperty("province").GetString());
        Assert.Equal("Thành phố Hà Giang", root.GetProperty("district").GetString());
        Assert.Equal("Vùng xa / Miền núi / Hải đảo", root.GetProperty("zone").GetString());
        Assert.Equal("4–5 ngày", root.GetProperty("estimatedDays").GetString());

        var vi = CultureInfo.GetCultureInfo("vi-VN");
        var expectedFormatted = expectedFee == 0 ? "Miễn phí" : expectedFee.ToString("N0", vi) + " ₫";
        Assert.Equal(expectedFormatted, root.GetProperty("feeFormatted").GetString());

        // Same rule as the shared calculator used by Checkout/SummaryJson.
        var shared = ShippingFeeCalculator.Calculate("Tỉnh Hà Giang", "Thành phố Hà Giang", subtotal, level);
        Assert.Equal(shared.Fee, root.GetProperty("fee").GetInt64());
        Assert.Equal(shared.IsFreeShipping, root.GetProperty("isFreeShipping").GetBoolean());
    }

    [Theory]
    [InlineData("Thành phố Hồ Chí Minh", "Quận Tân Phú", MembershipLevel.Bronze, 200_000, 15_000, 500_000, false)]
    [InlineData("Thành phố Hồ Chí Minh", "Quận Tân Phú", MembershipLevel.Silver, 200_000, 15_000, 300_000, false)]
    [InlineData("Thành phố Hồ Chí Minh", "Quận Tân Phú", MembershipLevel.Silver, 300_000, 0, 300_000, true)]
    [InlineData("Thành phố Hồ Chí Minh", "Quận 1", MembershipLevel.Gold, 10_000, 0, 0, true)]
    public void ShippingFee_ComputesDistrictZoneFee_WithRequestedMembershipThreshold(
        string province, string district, MembershipLevel level, long subtotal,
        long expectedFee, long expectedThreshold, bool expectedFree)
    {
        var result = InvokeShippingFee(NewApi(), province, district, subtotal, level);

        var root = ReadOkJson(result);
        Assert.Equal(expectedFee, root.GetProperty("fee").GetInt64());
        Assert.Equal(expectedThreshold, root.GetProperty("freeShippingThreshold").GetInt64());
        Assert.Equal(expectedFree, root.GetProperty("isFreeShipping").GetBoolean());
        Assert.Equal(level.ToString(), root.GetProperty("membershipLevel").GetString());
    }

    [Fact]
    public void ShippingFee_ResponseJsonKeepsExistingFieldNames_AndAddsOnlyMembershipLevel()
    {
        var root = ReadOkJson(InvokeShippingFee(
            NewApi(), "Thành phố Hồ Chí Minh", "Quận Tân Phú", 200_000, MembershipLevel.Silver));

        var names = root.EnumerateObject().Select(p => p.Name).OrderBy(n => n).ToArray();
        Assert.Equal(new[]
        {
            "district", "estimatedDays", "fee", "feeFormatted", "freeShippingThreshold",
            "isFreeShipping", "membershipLevel", "province", "zone"
        }, names);
    }

    // =========================================================================
    // 3. Validation: invalid membership enum, negative subtotal, existing location errors
    // =========================================================================

    [Theory]
    [InlineData(99)]
    [InlineData(-1)]
    public void ShippingFee_InvalidMembershipLevel_ReturnsBadRequest(int rawLevel)
    {
        var result = InvokeShippingFee(
            NewApi(), "Tỉnh Hà Giang", "Thành phố Hà Giang", 200_000, (MembershipLevel)rawLevel);

        var bad = Assert.IsType<BadRequestObjectResult>(result);
        var root = JsonSerializer.SerializeToElement(bad.Value);
        Assert.False(root.GetProperty("success").GetBoolean());
        Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("message").GetString()));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(long.MinValue)]
    public void ShippingFee_NegativeSubtotal_ReturnsBadRequest(long subtotal)
    {
        var result = InvokeShippingFee(NewApi(), "Tỉnh Hà Giang", "Thành phố Hà Giang", subtotal);

        var bad = Assert.IsType<BadRequestObjectResult>(result);
        var root = JsonSerializer.SerializeToElement(bad.Value);
        Assert.False(root.GetProperty("success").GetBoolean());
        Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("message").GetString()));
    }

    [Theory]
    [InlineData(null, "Quận 1")]
    [InlineData("Thành phố Hồ Chí Minh", null)]
    [InlineData("Tỉnh Atlantis", "Quận 1")]
    [InlineData("Thành phố Hồ Chí Minh", "Quận Ba Đình")]
    public void ShippingFee_InvalidLocation_StillReturnsBadRequest(string? province, string? district)
    {
        var result = InvokeShippingFee(NewApi(), province, district, 200_000);

        var bad = Assert.IsType<BadRequestObjectResult>(result);
        var root = JsonSerializer.SerializeToElement(bad.Value);
        Assert.False(root.GetProperty("success").GetBoolean());
        Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("message").GetString()));
    }

    // =========================================================================
    // 4. Parity with Checkout/SummaryJson for the same authenticated membership tier
    // =========================================================================

    [Theory]
    [InlineData(0, MembershipLevel.Bronze, 350_000, 35_000, 500_000, false)]
    [InlineData(3_000, MembershipLevel.Silver, 350_000, 0, 300_000, true)]
    [InlineData(3_000, MembershipLevel.Silver, 299_999, 35_000, 300_000, false)]
    [InlineData(12_000, MembershipLevel.Gold, 50_000, 0, 0, true)]
    public async Task ShippingFeeApi_MatchesCheckoutSummaryJson_ForSameMembershipTier(
        int points, MembershipLevel level, long subtotal,
        long expectedFee, long expectedThreshold, bool expectedFree)
    {
        using var env = await TestEnv.CreateAsync();
        var user = await CreateUserAsync(env, $"cart011-{Guid.NewGuid():N}@test.vn", points);
        Assert.Equal(level, user.MembershipLevel);

        var cart = new FakeCartService();
        cart.Items.Add(new CartItem
        {
            ProductId = 1,
            ProductName = "CART011 Parity Headphone",
            UnitPrice = subtotal,
            Quantity = 1
        });
        var checkout = BuildCheckoutController(env, user, cart);

        var summaryResult = await checkout.SummaryJson("Tỉnh Hà Giang", "Thành phố Hà Giang");
        var summary = ReadJsonResult(summaryResult);
        Assert.True(summary.GetProperty("success").GetBoolean());
        Assert.Equal(expectedFee, summary.GetProperty("shipFee").GetInt64());
        Assert.Equal(expectedFree, summary.GetProperty("isFreeShipping").GetBoolean());

        var api = ReadOkJson(InvokeShippingFee(
            NewApi(), "Tỉnh Hà Giang", "Thành phố Hà Giang", subtotal, level));

        Assert.Equal(summary.GetProperty("shipFee").GetInt64(), api.GetProperty("fee").GetInt64());
        Assert.Equal(summary.GetProperty("shipZone").GetString(), api.GetProperty("zone").GetString());
        Assert.Equal(summary.GetProperty("estimatedDays").GetString(), api.GetProperty("estimatedDays").GetString());
        Assert.Equal(summary.GetProperty("isFreeShipping").GetBoolean(), api.GetProperty("isFreeShipping").GetBoolean());
        Assert.Equal(expectedThreshold, api.GetProperty("freeShippingThreshold").GetInt64());
        Assert.Equal(level.ToString(), api.GetProperty("membershipLevel").GetString());
    }
}

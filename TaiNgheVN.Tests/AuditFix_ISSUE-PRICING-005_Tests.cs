using System.Reflection;
using System.Security.Claims;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.Routing;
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
using TaiNgheVN.Web.Hubs;
using TaiNgheVN.Web.Services;

namespace TaiNgheVN.Tests;

/// <summary>
/// Regression tests for ISSUE-PRICING-005: the order confirmation email must show the
/// membership and coupon discount lines (including legacy fallback snapshots) so that
/// Tạm tính - discounts + shipping reconciles with Tổng thanh toán (Order.DiscountedTotal).
/// </summary>
public class AuditFix_ISSUE_PRICING_005_Tests
{
    // ---------------------------------------------------------------------
    // 1. Real checkout flow: membership + coupon + shipping breakdown in email
    // ---------------------------------------------------------------------

    [Fact]
    public async Task PlaceOrderJson_WithMembershipCouponAndShipping_EmailBreakdownReconcilesToDiscountedTotal()
    {
        var dbPath = NewDbPath();
        try
        {
            using var root = BuildRoot(dbPath);
            await MigrateAsync(root);

            AppUser user;
            using (var scope = root.CreateScope())
                user = await CreateUserAsync(scope.ServiceProvider, "pricing005-discount@test.vn", membershipPoints: 2_000);

            var product = await SeedProductAsync(root, "Pricing005 Headphones", price: 200_000, stock: 5);
            await SeedCouponAsync(root, "EMAIL10", discountPercent: 10, maxDiscountAmount: 0, minOrderAmount: 0, maxUsage: 10);

            var sender = new CapturingEmailSender();
            var cart = new FakeCartService();
            cart.Items.Add(new CartItem
            {
                ProductId = product.Id,
                ProductName = product.Name,
                UnitPrice = product.Price,
                Quantity = 1,
                VariantId = 0
            });

            using var scope2 = root.CreateScope();
            var db = scope2.ServiceProvider.GetRequiredService<AppDbContext>();
            var http = CreateHttp(user);
            http.Session.SetString("CouponCode", "EMAIL10");
            http.Session.SetInt32("CouponDiscount", 10);
            http.Session.SetString("CouponMaxDiscount", "0");
            var controller = BuildCheckoutController(scope2.ServiceProvider, db, cart, http, sender);

            var result = await controller.PlaceOrderJson(NewDto(province: "Hà Nội", district: "Quận Ba Đình"));
            var json = Assert.IsType<JsonResult>(result);
            Assert.NotNull(json.Value);
            Assert.True((bool)json.Value!.GetType().GetProperty("success")!.GetValue(json.Value)!,
                "PlaceOrderJson must create the discounted order: " +
                (json.Value.GetType().GetProperty("message")?.GetValue(json.Value) as string));
            var orderId = Convert.ToInt32(json.Value.GetType().GetProperty("orderId")!.GetValue(json.Value));

            Order order;
            using (var readScope = root.CreateScope())
            {
                var readDb = readScope.ServiceProvider.GetRequiredService<AppDbContext>();
                order = await readDb.Orders.AsNoTracking()
                    .Include(o => o.OrderItems)
                    .SingleAsync(o => o.Id == orderId);
            }

            // Snapshot written by checkout: Silver 3% = 6,000; coupon 10% = 20,000; ship 20,000.
            Assert.Equal(200_000L, order.Total);
            Assert.Equal(3, order.DiscountPercent);
            Assert.Equal(6_000L, order.MembershipDiscountAmount);
            Assert.Equal("EMAIL10", order.CouponCode);
            Assert.Equal(10, order.CouponDiscountPercent);
            Assert.Equal(20_000L, order.CouponDiscountAmount);
            Assert.Equal(20_000L, order.ShippingFee);
            Assert.Equal(194_000L, order.DiscountedTotal);

            var email = Assert.Single(sender.Sent);
            Assert.Equal(user.Email, email.To);
            Assert.Contains($"Đơn hàng #{order.Id}", email.Subject);
            Assert.Contains("Pricing005 Headphones", email.Body);
            Assert.Contains(System.Net.WebUtility.HtmlEncode("Thanh toán khi nhận hàng (COD)"), email.Body);

            Assert.Equal(200_000L, ExtractAmount(email.Body, "Tạm tính"));
            var memberDiscount = ExtractAmount(email.Body, "Giảm giá thành viên (3%)");
            var couponDiscount = ExtractAmount(email.Body, "Mã giảm giá EMAIL10 (10%)");
            var shipping = ExtractAmount(email.Body, "Phí vận chuyển");
            var total = ExtractAmount(email.Body, "Tổng thanh toán");

            Assert.Equal(6_000L, memberDiscount);
            Assert.Equal(20_000L, couponDiscount);
            Assert.Equal(20_000L, shipping);
            Assert.Equal(order.DiscountedTotal, total);
            Assert.Equal(total, 200_000L - memberDiscount - couponDiscount + shipping);
        }
        finally
        {
            CleanupDb(dbPath);
        }
    }

    // ---------------------------------------------------------------------
    // 2. Legacy order: snapshot amounts are 0, only percentages/code exist
    // ---------------------------------------------------------------------

    [Fact]
    public async Task LegacyOrder_EmailUsesEffectiveFallbackDiscounts_AndReconcilesTotal()
    {
        var dbPath = NewDbPath();
        try
        {
            using var root = BuildRoot(dbPath);
            await MigrateAsync(root);

            AppUser user;
            using (var scope = root.CreateScope())
                user = await CreateUserAsync(scope.ServiceProvider, "pricing005-legacy@test.vn", membershipPoints: 0);
            var product = await SeedProductAsync(root, "Pricing005 Legacy Headphones", price: 1_000_000, stock: 5);

            var sender = new CapturingEmailSender();
            var cart = new FakeCartService();
            using var scope2 = root.CreateScope();
            var db = scope2.ServiceProvider.GetRequiredService<AppDbContext>();
            var http = CreateHttp(user);
            var controller = BuildCheckoutController(scope2.ServiceProvider, db, cart, http, sender);

            var legacyOrder = new Order
            {
                UserId = user.Id,
                Status = OrderStatus.Pending,
                PaymentMethod = PaymentMethod.COD,
                OrderDate = new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc),
                Total = 1_000_000,
                DiscountPercent = 3,
                MembershipDiscountAmount = 0, // legacy: amount snapshot not populated
                CouponCode = "LEGACY10",
                CouponDiscountPercent = 10,
                CouponDiscountAmount = 0, // legacy: amount snapshot not populated
                ShippingFee = 0,
                DiscountedTotal = 870_000,
                ShippingName = "Legacy Buyer",
                ShippingAddress = "1 Legacy Street",
                ShippingPhone = "0901234567",
                OrderItems = new List<OrderItem>
                {
                    new()
                    {
                        ProductId = product.Id,
                        VariantId = null,
                        VariantInfo = null,
                        Quantity = 1,
                        UnitPrice = 1_000_000
                    }
                }
            };
            db.Orders.Add(legacyOrder);
            await db.SaveChangesAsync();

            // Sanity check: the persisted legacy row really has zero amount snapshots.
            Assert.Equal(0L, legacyOrder.MembershipDiscountAmount);
            Assert.Equal(0L, legacyOrder.CouponDiscountAmount);
            Assert.Equal(870_000L, OrderMath.GoodsPaidTotal(legacyOrder));
            Assert.Equal(30_000L, OrderMath.EffectiveMembershipDiscount(legacyOrder));
            Assert.Equal(100_000L, OrderMath.EffectiveCouponDiscount(legacyOrder));

            await InvokeSendOrderConfirmationEmailAsync(controller, legacyOrder, product, user.Email!);

            var email = Assert.Single(sender.Sent);
            Assert.Equal(user.Email, email.To);
            Assert.Contains("Pricing005 Legacy Headphones", email.Body);
            Assert.Contains("Miễn phí", email.Body);

            Assert.Equal(1_000_000L, ExtractAmount(email.Body, "Tạm tính"));
            var memberDiscount = ExtractAmount(email.Body, "Giảm giá thành viên (3%)");
            var couponDiscount = ExtractAmount(email.Body, "Mã giảm giá LEGACY10 (10%)");
            var total = ExtractAmount(email.Body, "Tổng thanh toán");

            Assert.Equal(30_000L, memberDiscount);
            Assert.Equal(100_000L, couponDiscount);
            Assert.Equal(870_000L, total);
            Assert.Equal(total, 1_000_000L - memberDiscount - couponDiscount);
        }
        finally
        {
            CleanupDb(dbPath);
        }
    }

    // ---------------------------------------------------------------------
    // 3. Zero-discount order: no discount lines, but shipping/total stay intact
    // ---------------------------------------------------------------------

    [Theory]
    [InlineData(PaymentMethod.COD, "Thanh toán khi nhận hàng (COD)")]
    [InlineData(PaymentMethod.MoMo, "Ví MoMo (Sandbox)")]
    [InlineData(PaymentMethod.BankTransfer, "Chuyển khoản ngân hàng")]
    public async Task ZeroDiscountOrder_EmailOmitsDiscountLines_AndPreservesItemsPaymentAndShipping(
        PaymentMethod paymentMethod,
        string expectedPaymentLabel)
    {
        var dbPath = NewDbPath();
        try
        {
            using var root = BuildRoot(dbPath);
            await MigrateAsync(root);

            AppUser user;
            using (var scope = root.CreateScope())
                user = await CreateUserAsync(scope.ServiceProvider, $"pricing005-zero-{paymentMethod}@test.vn", membershipPoints: 0);
            var product = await SeedProductAsync(root, "Pricing005 Full Price Headphones", price: 500_000, stock: 5);

            var sender = new CapturingEmailSender();
            var cart = new FakeCartService();
            using var scope2 = root.CreateScope();
            var db = scope2.ServiceProvider.GetRequiredService<AppDbContext>();
            var http = CreateHttp(user);
            var controller = BuildCheckoutController(scope2.ServiceProvider, db, cart, http, sender);

            var order = new Order
            {
                UserId = user.Id,
                Status = OrderStatus.Pending,
                PaymentMethod = paymentMethod,
                Total = 500_000,
                DiscountPercent = 0,
                MembershipDiscountAmount = 0,
                CouponCode = null,
                CouponDiscountPercent = 0,
                CouponDiscountAmount = 0,
                ShippingFee = 30_000,
                DiscountedTotal = 530_000,
                ShippingName = "Full Price Buyer",
                ShippingAddress = "2 Full Price Street",
                ShippingPhone = "0901234567",
                OrderItems = new List<OrderItem>
                {
                    new()
                    {
                        ProductId = product.Id,
                        VariantId = null,
                        VariantInfo = null,
                        Quantity = 2,
                        UnitPrice = 250_000
                    }
                }
            };
            db.Orders.Add(order);
            await db.SaveChangesAsync();

            await InvokeSendOrderConfirmationEmailAsync(controller, order, product, user.Email!);

            var email = Assert.Single(sender.Sent);
            Assert.Equal(user.Email, email.To);
            Assert.Contains("Pricing005 Full Price Headphones", email.Body);
            Assert.Contains(System.Net.WebUtility.HtmlEncode(expectedPaymentLabel), email.Body);
            Assert.DoesNotContain("Giảm giá thành viên", email.Body);
            Assert.DoesNotContain("Mã giảm giá", email.Body);

            var subtotal = ExtractAmount(email.Body, "Tạm tính");
            var shipping = ExtractAmount(email.Body, "Phí vận chuyển");
            var total = ExtractAmount(email.Body, "Tổng thanh toán");
            Assert.Equal(500_000L, subtotal);
            Assert.Equal(30_000L, shipping);
            Assert.Equal(530_000L, total);
            Assert.Equal(total, subtotal + shipping);
        }
        finally
        {
            CleanupDb(dbPath);
        }
    }

    // ---------------------------------------------------------------------
    // 4. HTML encoding on the new discount/coupon values
    // ---------------------------------------------------------------------

    [Fact]
    public async Task Email_DiscountAndCouponValues_AreHtmlEncoded()
    {
        var dbPath = NewDbPath();
        try
        {
            using var root = BuildRoot(dbPath);
            await MigrateAsync(root);

            AppUser user;
            using (var scope = root.CreateScope())
                user = await CreateUserAsync(scope.ServiceProvider, "pricing005-encode@test.vn", membershipPoints: 0);
            var product = await SeedProductAsync(root, "<b>Encoded Product</b>", price: 100_000, stock: 5);

            var sender = new CapturingEmailSender();
            var cart = new FakeCartService();
            using var scope2 = root.CreateScope();
            var db = scope2.ServiceProvider.GetRequiredService<AppDbContext>();
            var http = CreateHttp(user);
            var controller = BuildCheckoutController(scope2.ServiceProvider, db, cart, http, sender);

            const string rawCouponCode = "<b>X&Y</b>";
            var order = new Order
            {
                UserId = user.Id,
                Status = OrderStatus.Pending,
                PaymentMethod = PaymentMethod.COD,
                Total = 100_000,
                DiscountPercent = 0,
                MembershipDiscountAmount = 0,
                CouponCode = rawCouponCode,
                CouponDiscountPercent = 10,
                CouponDiscountAmount = 10_000,
                ShippingFee = 0,
                DiscountedTotal = 90_000,
                ShippingName = "<script>alert(1)</script>",
                ShippingAddress = "<img src=x onerror=alert(1)>",
                ShippingPhone = "0901234567",
                OrderItems = new List<OrderItem>
                {
                    new()
                    {
                        ProductId = product.Id,
                        VariantId = null,
                        VariantInfo = "<i>variant</i>",
                        Quantity = 1,
                        UnitPrice = 100_000
                    }
                }
            };
            db.Orders.Add(order);
            await db.SaveChangesAsync();

            await InvokeSendOrderConfirmationEmailAsync(controller, order, product, user.Email!);

            var email = Assert.Single(sender.Sent);
            Assert.Equal(user.Email, email.To);
            Assert.Contains("&lt;b&gt;X&amp;Y&lt;/b&gt;", email.Body);
            Assert.DoesNotContain(rawCouponCode, email.Body);
            Assert.Contains("&lt;script&gt;alert(1)&lt;/script&gt;", email.Body);
            Assert.DoesNotContain("<script>alert(1)</script>", email.Body);
            Assert.Contains("&lt;img src=x onerror=alert(1)&gt;", email.Body);
            Assert.Contains("&lt;i&gt;variant&lt;/i&gt;", email.Body);
            Assert.Contains("&lt;b&gt;Encoded Product&lt;/b&gt;", email.Body);
            Assert.Equal(10_000L, ExtractAmount(email.Body, "Mã giảm giá &lt;b&gt;X&amp;Y&lt;/b&gt; (10%)"));
        }
        finally
        {
            CleanupDb(dbPath);
        }
    }

    // ---------------------------------------------------------------------
    // Helpers / fakes
    // ---------------------------------------------------------------------

    private static long ExtractAmount(string html, string label)
    {
        var match = Regex.Match(html, Regex.Escape(label) + @"[^0-9]*([0-9][0-9.,]*)\s*₫");
        Assert.True(match.Success, $"Email is missing the amount line for '{label}'.\n{html}");
        var digits = new string(match.Groups[1].Value.Where(char.IsDigit).ToArray());
        Assert.False(string.IsNullOrEmpty(digits), $"No numeric amount found for '{label}'.");
        return long.Parse(digits, System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task InvokeSendOrderConfirmationEmailAsync(
        CheckoutController controller,
        Order order,
        Product product,
        string recipientEmail)
    {
        var pricedLineType = typeof(CheckoutController).GetNestedType("PricedLine", BindingFlags.NonPublic);
        Assert.NotNull(pricedLineType);
        var ctor = pricedLineType!.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
            .Single(c => c.GetParameters().Length == 5);
        var line = ctor.Invoke(new object?[]
        {
            product,
            order.OrderItems.First().VariantId ?? 0,
            order.OrderItems.First().VariantInfo,
            order.OrderItems.First().Quantity,
            order.OrderItems.First().UnitPrice
        });
        var lines = (System.Collections.IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(pricedLineType))!;
        lines.Add(line);

        var method = typeof(CheckoutController).GetMethod(
            "SendOrderConfirmationEmailAsync", BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(method);
        var task = (Task)method!.Invoke(controller, new object?[] { order, lines, recipientEmail })!;
        await task;
    }

    private static string NewDbPath()
        => Path.Combine(Path.GetTempPath(), $"tainghevn-pricing005-{Guid.NewGuid():N}.db");

    private static void CleanupDb(string dbPath)
    {
        SqliteConnection.ClearAllPools();
        try
        {
            if (File.Exists(dbPath)) File.Delete(dbPath);
        }
        catch
        {
            // Best-effort temp cleanup only; never mask test assertions.
        }
    }

    private static ServiceProvider BuildRoot(string dbPath)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<AppDbContext>(o => o.UseSqlite($"Data Source={dbPath};Default Timeout=30"));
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
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<IWebHostEnvironment>(new FakeWebHostEnvironment("Development"));
        return services.BuildServiceProvider();
    }

    private static async Task MigrateAsync(ServiceProvider root)
    {
        using var scope = root.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.Database.MigrateAsync();
    }

    private static async Task<AppUser> CreateUserAsync(IServiceProvider services, string email, int membershipPoints)
    {
        var userManager = services.GetRequiredService<UserManager<AppUser>>();
        var user = new AppUser
        {
            UserName = email,
            Email = email,
            FullName = "Pricing 005 User",
            EmailConfirmed = true,
            MembershipPoints = membershipPoints
        };
        var result = await userManager.CreateAsync(user, "Test@123");
        Assert.True(result.Succeeded, string.Join("; ", result.Errors.Select(e => e.Description)));
        return user;
    }

    private static async Task<Product> SeedProductAsync(ServiceProvider root, string name, long price, int stock)
    {
        using var scope = root.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var product = new Product { Name = name, Price = price, Stock = stock };
        db.Products.Add(product);
        await db.SaveChangesAsync();
        return product;
    }

    private static async Task SeedCouponAsync(
        ServiceProvider root,
        string code,
        int discountPercent,
        long maxDiscountAmount,
        long minOrderAmount,
        int maxUsage)
    {
        using var scope = root.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.Coupons.Add(new Coupon
        {
            Code = code,
            DiscountPercent = discountPercent,
            MaxDiscountAmount = maxDiscountAmount,
            MinOrderAmount = minOrderAmount,
            MaxUsage = maxUsage,
            IsActive = true
        });
        await db.SaveChangesAsync();
    }

    private static DefaultHttpContext CreateHttp(AppUser user)
    {
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.NameIdentifier, user.Id),
                new Claim(ClaimTypes.Name, user.UserName ?? user.Email ?? "user"),
                new Claim(ClaimTypes.Email, user.Email ?? "")
            }, "TestAuth")),
            Session = new FakeSession()
        };
        http.RequestAborted = CancellationToken.None;
        http.Request.Scheme = "https";
        http.Request.Host = new HostString("localhost");
        return http;
    }

    private static CheckoutController BuildCheckoutController(
        IServiceProvider services,
        AppDbContext db,
        FakeCartService cart,
        DefaultHttpContext http,
        CapturingEmailSender sender)
    {
        var controller = new CheckoutController(
            new ProductRepository(db),
            new OrderRepository(db),
            cart,
            db,
            services.GetRequiredService<UserManager<AppUser>>(),
            sender,
            new NoopHubContext<AdminHub>(),
            new MockPaymentService(),
            new UnusedMoMoService(),
            Options.Create(new MoMoOptions()),
            new StockService(db),
            new ConfigurationBuilder().Build(),
            NullLogger<CheckoutController>.Instance,
            new FakeWebHostEnvironment("Development"),
            Options.Create(new VietQrOptions()));
        controller.ControllerContext = new ControllerContext { HttpContext = http };
        controller.TempData = new TempDataDictionary(http, new DummyTempDataProvider());
        controller.Url = new TestUrlHelper(new ActionContext { HttpContext = http, RouteData = new RouteData() });
        return controller;
    }

    private static CheckoutController.PlaceOrderJsonDto NewDto(string province, string? district) => new()
    {
        ShippingName = "Pricing 005 User",
        ShippingAddress = string.IsNullOrWhiteSpace(district) ? $"123 Street, {province}" : $"123 Street, {district}, {province}",
        ShippingProvince = province,
        ShippingDistrict = district,
        ShippingPhone = "0901234567",
        PaymentMethod = nameof(PaymentMethod.COD),
        SaveAddress = false
    };

    private sealed record SentEmail(string To, string Subject, string Body);

    private sealed class CapturingEmailSender : IEmailSender
    {
        public List<SentEmail> Sent { get; } = new();

        public Task SendEmailAsync(string toEmail, string subject, string htmlBody)
        {
            Sent.Add(new SentEmail(toEmail, subject, htmlBody));
            return Task.CompletedTask;
        }
    }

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

    private sealed class TestUrlHelper : IUrlHelper
    {
        public ActionContext ActionContext { get; }
        public TestUrlHelper(ActionContext ctx) => ActionContext = ctx;
        public string? Action(UrlActionContext actionContext)
        {
            var qs = actionContext.Values is null
                ? ""
                : "?" + string.Join("&", actionContext.Values.GetType().GetProperties()
                    .Select(p => $"{p.Name}={Uri.EscapeDataString(p.GetValue(actionContext.Values)?.ToString() ?? "")}"));
            return $"/{actionContext.Controller ?? "Checkout"}/{actionContext.Action}{qs}";
        }
        public string? Content(string? contentPath) => contentPath ?? "";
        public bool IsLocalUrl(string? url) => !string.IsNullOrEmpty(url) && url.StartsWith('/');
        public string? Link(string? routeName, object? values) => "/";
        public string? RouteUrl(UrlRouteContext routeContext) => "/";
    }

    private sealed class FakeCartService : ICartService
    {
        public List<CartItem> Items { get; set; } = new();
        public List<CartItem> GetCart() => Items;
        public void AddItem(int productId, string productName, long unitPrice, string? imageUrl, int quantity = 1, int variantId = 0, string? variantInfo = null)
            => Items.Add(new CartItem { ProductId = productId, ProductName = productName, UnitPrice = unitPrice, Quantity = quantity, VariantId = variantId, VariantInfo = variantInfo, ImageUrl = imageUrl });
        public void RemoveItem(int productId, int variantId = 0) => Items.RemoveAll(i => i.ProductId == productId && i.VariantId == variantId);
        public void UpdateQuantity(int productId, int quantity, int variantId = 0) { }
        public void ClearCart() => Items.Clear();
        public int GetItemCount() => Items.Sum(i => i.Quantity);
        public long GetTotal() => Items.Sum(i => i.Subtotal);
    }

    private sealed class UnusedMoMoService : IMoMoPaymentService
    {
        public Task<MoMoCreatePaymentResult> CreatePaymentAsync(Order order, string redirectUrl, string ipnUrl, CancellationToken cancellationToken = default)
            => Task.FromResult(MoMoCreatePaymentResult.Failure("Not used in PRICING-005 tests."));
        public Task<MoMoQueryPaymentResult> QueryPaymentAsync(string momoOrderId, CancellationToken cancellationToken = default)
            => Task.FromResult(MoMoQueryPaymentResult.Failure("Not used in PRICING-005 tests."));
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
}

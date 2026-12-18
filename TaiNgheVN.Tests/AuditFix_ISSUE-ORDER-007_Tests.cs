using System.Globalization;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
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
using TaiNgheVN.Core;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Core.Interfaces;
using TaiNgheVN.Core.Models;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Infrastructure.Repositories;
using TaiNgheVN.Infrastructure.Services;
using TaiNgheVN.Web.Controllers;
using TaiNgheVN.Web.Controllers.Api;
using TaiNgheVN.Web.Hubs;
using TaiNgheVN.Web.Models;
using TaiNgheVN.Web.Services;
using AdminOrdersController = TaiNgheVN.Web.Areas.Admin.Controllers.OrdersController;

namespace TaiNgheVN.Tests;

/// <summary>
/// Verification tests for ISSUE-ORDER-007: Order.OrderDate/PaidAtUtc are stored as UTC, but SQLite/EF
/// materialize DateTime with Kind=Unspecified. The raw API/CSV bug was already fixed by DB-012
/// commit ca063d3 (OrdersApiController serializes orderDate/paidAtUtc via .AsUtc() -> Z; Admin
/// Orders/ExportCsv formats via UtcToStoreLocal + Vietnam-dated filename). This file locks that
/// contract with real SQLite migrations (MigrateAsync, never EnsureCreated).
/// </summary>
public class AuditFix_ISSUE_ORDER_007_Tests
{
    // 2026-12-16 17:30 UTC == 2026-12-17 00:30 Vietnam (UTC+7): crosses the store day boundary.
    private static readonly DateTime BoundaryUtc = new(2026, 12, 16, 17, 30, 0, DateTimeKind.Utc);
    private static readonly DateTime BoundaryStoreLocal = new(2026, 12, 17, 0, 30, 0);
    private static readonly DateTime BoundaryPaidAtUtc = new(2026, 12, 16, 18, 0, 0, DateTimeKind.Utc);
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    // =========================================================================
    // 1. Helper / entity contract
    // =========================================================================

    [Fact]
    public void DateHelpers_Boundary1730Utc_IsNextVietnamDay_AndUnspecifiedIsTreatedAsUtc()
    {
        Assert.Equal(BoundaryStoreLocal, BoundaryUtc.ToLocalFromUtc());
        Assert.Equal(BoundaryStoreLocal, BoundaryUtc.UtcToStoreLocal());
        Assert.Equal("2026-12-17 00:30", BoundaryUtc.ToLocalFromUtc().ToString("yyyy-MM-dd HH:mm", Invariant));
        Assert.Equal("2026-12-16 17:30", BoundaryUtc.ToString("yyyy-MM-dd HH:mm", Invariant));

        // EF materializes SQLite DateTime values as Kind=Unspecified; helpers must treat them as UTC.
        var unspecified = DateTime.SpecifyKind(BoundaryUtc, DateTimeKind.Unspecified);
        Assert.Equal(DateTimeKind.Unspecified, unspecified.Kind);
        Assert.Equal(BoundaryUtc, unspecified.AsUtc());
        Assert.Equal(DateTimeKind.Utc, unspecified.AsUtc().Kind);
        Assert.Equal(BoundaryStoreLocal, unspecified.ToLocalFromUtc());
        Assert.Equal(BoundaryStoreLocal, unspecified.UtcToStoreLocal());

        // Nullable AsUtc helper used by PaidAtUtc.
        DateTime? nullPaidAt = null;
        Assert.Null(nullPaidAt.AsUtc());
        Assert.Equal(BoundaryPaidAtUtc, ((DateTime?)DateTime.SpecifyKind(BoundaryPaidAtUtc, DateTimeKind.Unspecified)).AsUtc());

        // Order default timestamp is UTC (same contract as Checkout).
        var before = DateTime.UtcNow.AddSeconds(-1);
        var order = new Order();
        var after = DateTime.UtcNow.AddSeconds(1);
        Assert.Equal(DateTimeKind.Utc, order.OrderDate.Kind);
        Assert.InRange(order.OrderDate, before, after);
    }

    // =========================================================================
    // 2. API /api/orders Mine + Details: materialized Unspecified -> JSON with Z
    // =========================================================================

    [Fact]
    public async Task OrdersApi_MineAndDetails_MaterializedUnspecifiedOrderDate_SerializesWithZUtc()
    {
        await using var env = await Env.CreateAsync();
        var user = await CreateUserAsync(env, $"order007-api-{Guid.NewGuid():N}@test.local");
        var product = await SeedProductAsync(env);
        var order = AddBoundaryOrder(env.Db, user, product);
        await env.Db.SaveChangesAsync();
        env.Db.ChangeTracker.Clear();

        // Prove the SQLite roundtrip really produces Kind=Unspecified (the original bug condition).
        var materialized = await env.Db.Orders.AsNoTracking()
            .SingleAsync(o => o.Id == order.Id);
        Assert.Equal(DateTimeKind.Unspecified, materialized.OrderDate.Kind);
        Assert.Equal(BoundaryUtc.Ticks, materialized.OrderDate.Ticks);
        Assert.Equal(DateTimeKind.Unspecified, materialized.PaidAtUtc!.Value.Kind);
        Assert.Equal(BoundaryPaidAtUtc.Ticks, materialized.PaidAtUtc.Value.Ticks);
        Assert.Equal(BoundaryStoreLocal, materialized.OrderDate.ToLocalFromUtc());

        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.NameIdentifier, user.Id),
                new Claim("sub", user.Id)
            }, "TestAuth"))
        };
        var api = new OrdersApiController(new OrderRepository(env.Db), env.Db)
        {
            ControllerContext = new ControllerContext { HttpContext = http }
        };
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);

        var mine = Assert.IsType<OkObjectResult>(await api.Mine());
        using (var mineDoc = JsonDocument.Parse(JsonSerializer.Serialize(mine.Value, options)))
        {
            var row = mineDoc.RootElement.EnumerateArray().Single(r => r.GetProperty("id").GetInt32() == order.Id);
            Assert.Equal("2026-12-16T17:30:00Z", row.GetProperty("orderDate").GetString());
            Assert.EndsWith("Z", row.GetProperty("orderDate").GetString(), StringComparison.Ordinal);
            Assert.Equal("2026-12-16T18:00:00Z", row.GetProperty("paidAtUtc").GetString());
            Assert.NotEqual("2026-12-16T17:30:00", row.GetProperty("orderDate").GetString());
        }

        var details = Assert.IsType<OkObjectResult>(await api.Details(order.Id));
        using (var detailsDoc = JsonDocument.Parse(JsonSerializer.Serialize(details.Value, options)))
        {
            Assert.Equal("2026-12-16T17:30:00Z", detailsDoc.RootElement.GetProperty("orderDate").GetString());
            Assert.EndsWith("Z", detailsDoc.RootElement.GetProperty("orderDate").GetString(), StringComparison.Ordinal);
            Assert.Equal("2026-12-16T18:00:00Z", detailsDoc.RootElement.GetProperty("paidAtUtc").GetString());
            Assert.NotEqual("2026-12-16T17:30:00", detailsDoc.RootElement.GetProperty("orderDate").GetString());
        }
    }

    // =========================================================================
    // 3. Admin Orders ExportCsv: store-local Date column + VN-dated filename
    // =========================================================================

    [Fact]
    public async Task AdminOrders_ExportCsv_MaterializedOrderDate_MatchesStoreLocalUi_NextVietnamDay_AndFilename()
    {
        await using var env = await Env.CreateAsync();
        var user = await CreateUserAsync(env, $"order007-csv-{Guid.NewGuid():N}@test.local");
        var product = await SeedProductAsync(env);
        var order = AddBoundaryOrder(env.Db, user, product);
        await env.Db.SaveChangesAsync();
        env.Db.ChangeTracker.Clear();

        var materialized = await env.Db.Orders.AsNoTracking().SingleAsync(o => o.Id == order.Id);
        Assert.Equal(DateTimeKind.Unspecified, materialized.OrderDate.Kind);

        var http = new DefaultHttpContext();
        var controller = new AdminOrdersController(
            env.Db,
            null!,
            new StockService(env.Db),
            new AuditLogger(env.Db, new HttpContextAccessor { HttpContext = http }))
        {
            ControllerContext = new ControllerContext { HttpContext = http }
        };

        var beforeUtc = DateTime.UtcNow;
        var result = await controller.ExportCsv(null, null);
        var afterUtc = DateTime.UtcNow;

        var file = Assert.IsType<FileContentResult>(result);
        var fileName = file.FileDownloadName;
        var nameMatch = Regex.Match(fileName, @"^orders-(\d{8})\.csv$");
        Assert.True(nameMatch.Success, $"Unexpected export filename: {fileName}");
        var expectedDates = new[]
        {
            beforeUtc.UtcToStoreLocal().ToString("yyyyMMdd", Invariant),
            afterUtc.UtcToStoreLocal().ToString("yyyyMMdd", Invariant)
        };
        Assert.Contains(nameMatch.Groups[1].Value, expectedDates);

        var csv = Encoding.UTF8.GetString(file.FileContents).TrimStart('\uFEFF');
        var lines = csv.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.TrimEnd('\r'))
            .ToList();
        Assert.Equal("Id,Date,Customer,Phone,Status,Total,Discounted,Coupon,Items", lines[0]);

        var row = lines.Single(l => l.StartsWith(order.Id.ToString(Invariant) + ",", StringComparison.Ordinal));
        var columns = row.Split(',');
        Assert.Equal("2026-12-17 00:30", columns[1]);
        Assert.Equal(
            materialized.OrderDate.ToLocalFromUtc().ToString("yyyy-MM-dd HH:mm", Invariant),
            columns[1]);
        Assert.DoesNotContain("2026-12-16 17:30", csv);

        // The admin UI list/detail/invoice display the same store-local day (17/12/2026 00:30).
        var uiExpected = materialized.OrderDate.ToLocalFromUtc().ToString("dd/MM/yyyy HH:mm", Invariant);
        Assert.Equal("17/12/2026 00:30", uiExpected);
        Assert.StartsWith("17/12/2026", uiExpected, StringComparison.Ordinal);
        Assert.Equal("2026-12-17", materialized.OrderDate.ToLocalFromUtc().ToString("yyyy-MM-dd", Invariant));
    }

    // =========================================================================
    // 4. Checkout writes OrderDate as UTC from TimeProvider (form + JSON)
    // =========================================================================

    [Fact]
    public async Task Checkout_PlaceOrderAndPlaceOrderJson_WritesOrderDateUtcInstant()
    {
        await using var env = await Env.CreateAsync();
        var user = await CreateUserAsync(env, $"order007-checkout-{Guid.NewGuid():N}@test.local");
        var product = await SeedProductAsync(env, price: 200_000, stock: 5);
        AddProductToCart(env, product);
        var fixedTime = new FixedTimeProvider(BoundaryUtc);
        var controller = BuildCheckoutController(env, user, fixedTime);

        var vm = ValidVm();
        var formResult = await controller.PlaceOrder(vm);
        var redirect = Assert.IsType<RedirectToActionResult>(formResult);
        Assert.Equal(nameof(CheckoutController.Success), redirect.ActionName);
        var orderId = Convert.ToInt32(redirect.RouteValues!["orderId"]);

        env.Db.ChangeTracker.Clear();
        var order = await env.Db.Orders.AsNoTracking().SingleAsync(o => o.Id == orderId);
        Assert.Equal(BoundaryUtc.Ticks, order.OrderDate.Ticks);
        Assert.Equal(BoundaryUtc, order.OrderDate.AsUtc());
        Assert.Equal(DateTimeKind.Utc, order.OrderDate.AsUtc().Kind);
        Assert.Equal(BoundaryStoreLocal, order.OrderDate.ToLocalFromUtc());
        Assert.NotEqual(BoundaryStoreLocal.Ticks, order.OrderDate.Ticks);

        // Sibling path: PlaceOrderJson shares the same UTC order creation path (fresh controller = new request).
        AddProductToCart(env, product);
        var jsonController = BuildCheckoutController(env, user, fixedTime);
        var jsonResult = await jsonController.PlaceOrderJson(new CheckoutController.PlaceOrderJsonDto
        {
            ShippingName = "Order007 Buyer",
            ShippingProvince = "Thành phố Hồ Chí Minh",
            ShippingDistrict = "Quận Tân Phú",
            ShippingDetail = "123 Test Street",
            ShippingAddress = "123 Test Street, Quận Tân Phú, Thành phố Hồ Chí Minh",
            ShippingPhone = "0901234567",
            PaymentMethod = "COD",
            SaveAddress = false
        });
        var json = Assert.IsType<JsonResult>(jsonResult);
        Assert.NotNull(json.Value);
        var doc = JsonSerializer.SerializeToElement(json.Value);
        Assert.True(doc.GetProperty("success").GetBoolean(), doc.ToString());
        var jsonOrderId = doc.GetProperty("orderId").GetInt32();
        Assert.NotEqual(orderId, jsonOrderId);

        env.Db.ChangeTracker.Clear();
        var jsonOrder = await env.Db.Orders.AsNoTracking().SingleAsync(o => o.Id == jsonOrderId);
        Assert.Equal(BoundaryUtc.Ticks, jsonOrder.OrderDate.Ticks);
        Assert.Equal(BoundaryUtc, jsonOrder.OrderDate.AsUtc());
        Assert.Equal(BoundaryStoreLocal, jsonOrder.OrderDate.ToLocalFromUtc());
        Assert.NotEqual(BoundaryStoreLocal.Ticks, jsonOrder.OrderDate.Ticks);
    }

    // =========================================================================
    // 5. Source contracts: no raw OrderDate API/CSV/UI surfaces remain
    // =========================================================================

    [Fact]
    public void OrdersApiController_Source_AllOrderDateAndPaidAtProjectionsUseAsUtc()
    {
        var source = ReadRepoFile(
            "TaiNgheVN.Web", "Controllers", "Api", "OrdersApiController.cs");

        Assert.Equal(2, Regex.Matches(source, @"orderDate\s*=\s*o\.OrderDate\.AsUtc\(\)").Count);
        Assert.Equal(2, Regex.Matches(source, @"paidAtUtc\s*=\s*o\.PaidAtUtc\?\.AsUtc\(\)").Count);
        Assert.DoesNotContain("orderDate = o.OrderDate,", source);
        Assert.DoesNotContain("orderDate = o.OrderDate;", source);
        Assert.DoesNotContain("paidAtUtc = o.PaidAtUtc,", source);
        Assert.DoesNotContain("DateTime.Now", source);

        // Audit every API controller: any OrderDate/PaidAtUtc projection must normalize UTC.
        var apiDir = Path.GetDirectoryName(ResolveRepoFile(
            "TaiNgheVN.Web", "Controllers", "Api", "OrdersApiController.cs"))!;
        var rawSurfaceLines = new List<string>();
        var convertedSurfaceLines = new List<string>();
        foreach (var file in Directory.EnumerateFiles(apiDir, "*.cs", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(apiDir, file);
            foreach (var line in File.ReadLines(file))
            {
                if (!line.Contains("OrderDate", StringComparison.Ordinal)
                    && !line.Contains("PaidAtUtc", StringComparison.Ordinal)) continue;

                if (line.Contains(".AsUtc()", StringComparison.Ordinal)
                    || line.Contains("ToLocalFromUtc", StringComparison.Ordinal)
                    || line.Contains("UtcToStoreLocal", StringComparison.Ordinal))
                    convertedSurfaceLines.Add(relative + ": " + line.Trim());
                else
                    rawSurfaceLines.Add(relative + ": " + line.Trim());
            }
        }

        Assert.Empty(rawSurfaceLines);
        Assert.NotEmpty(convertedSurfaceLines);
        Assert.Contains(convertedSurfaceLines, l => l.Contains("orderDate = o.OrderDate.AsUtc()"));
        Assert.Contains(convertedSurfaceLines, l => l.Contains("paidAtUtc = o.PaidAtUtc?.AsUtc()"));
    }

    [Fact]
    public void AdminOrdersCsv_Source_DateAndFilenameUseStoreLocalConversion_NoRawUtc()
    {
        var source = ReadRepoFile(
            "TaiNgheVN.Web", "Areas", "Admin", "Controllers", "OrdersController.cs");

        Assert.Contains("o.OrderDate.UtcToStoreLocal().ToString(\"yyyy-MM-dd HH:mm\")", source);
        Assert.Contains("DateTime.UtcNow.UtcToStoreLocal():yyyyMMdd", source);
        Assert.DoesNotContain("o.OrderDate.ToString(\"yyyy-MM-dd HH:mm\")", source);
        Assert.DoesNotContain("o.OrderDate.ToString(\"yyyy-MM-dd", source);
        Assert.DoesNotContain("DateTime.Now", source);

        // Sibling admin report/export surface: debt row dates are converted before export.
        var reports = ReadRepoFile(
            "TaiNgheVN.Web", "Areas", "Admin", "Controllers", "ReportsController.cs");
        Assert.Contains("o.OrderDate.UtcToStoreLocal()", reports);
        Assert.Contains("o.OrderDate.ToLocalFromUtc().Date", reports);
        Assert.DoesNotContain("o.OrderDate.ToString(", reports);
    }

    [Fact]
    public void OrderViews_Source_AllOrderDateDisplaysConvertUtcToStoreLocal()
    {
        var apiDir = Path.GetDirectoryName(ResolveRepoFile(
            "TaiNgheVN.Web", "Controllers", "Api", "OrdersApiController.cs"))!;
        var webRoot = Directory.GetParent(Directory.GetParent(apiDir)!.FullName)!.FullName;

        var viewFiles = Directory.EnumerateFiles(
                Path.Combine(webRoot, "Views"), "*.cshtml", SearchOption.AllDirectories)
            .Concat(Directory.EnumerateFiles(
                Path.Combine(webRoot, "Areas", "Admin", "Views"), "*.cshtml", SearchOption.AllDirectories))
            .ToList();
        Assert.NotEmpty(viewFiles);

        var rawOrderDateLines = new List<string>();
        var convertedOrderDateLines = new List<string>();
        foreach (var file in viewFiles)
        {
            var relative = Path.GetRelativePath(webRoot, file);
            foreach (var line in File.ReadLines(file))
            {
                if (!line.Contains("OrderDate", StringComparison.Ordinal)) continue;

                if (line.Contains("ToLocalFromUtc", StringComparison.Ordinal)
                    || line.Contains("UtcToStoreLocal", StringComparison.Ordinal)
                    || line.Contains("FormatStore", StringComparison.Ordinal))
                    convertedOrderDateLines.Add(relative + ": " + line.Trim());
                else
                    rawOrderDateLines.Add(relative + ": " + line.Trim());
            }
        }

        Assert.Empty(rawOrderDateLines);
        Assert.Contains(convertedOrderDateLines, l =>
            l.Contains("Areas\\Admin\\Views\\Orders\\Index.cshtml")
            || l.Contains("Areas/Admin/Views/Orders/Index.cshtml"));
        Assert.Contains(convertedOrderDateLines, l =>
            l.Contains("Areas\\Admin\\Views\\Orders\\Details.cshtml")
            || l.Contains("Areas/Admin/Views/Orders/Details.cshtml"));
        Assert.Contains(convertedOrderDateLines, l =>
            l.Contains("Areas\\Admin\\Views\\Orders\\PrintInvoice.cshtml")
            || l.Contains("Areas/Admin/Views/Orders/PrintInvoice.cshtml"));
        Assert.Contains(convertedOrderDateLines, l =>
            l.Contains("Views\\Account\\OrderDetails.cshtml")
            || l.Contains("Views/Account/OrderDetails.cshtml"));
        Assert.Contains(convertedOrderDateLines, l =>
            l.Contains("Views\\Checkout\\Success.cshtml")
            || l.Contains("Views/Checkout/Success.cshtml"));
    }

    [Fact]
    public void CheckoutController_Source_SetsOrderDateFromUtcTimeProvider()
    {
        var source = ReadRepoFile("TaiNgheVN.Web", "Controllers", "CheckoutController.cs");

        Assert.Contains("var nowUtc = _timeProvider.GetUtcNow().UtcDateTime;", source);
        Assert.Contains("OrderDate = nowUtc,", source);
        Assert.DoesNotContain("OrderDate = DateTime.UtcNow", source);
        Assert.DoesNotContain("OrderDate = DateTime.Now", source);
        Assert.DoesNotContain("DateTime.Now", source);
    }

    // =========================================================================
    // Shared helpers
    // =========================================================================

    private static Order AddBoundaryOrder(AppDbContext db, AppUser user, Product product)
    {
        var order = new Order
        {
            UserId = user.Id,
            OrderDate = BoundaryUtc,
            PaidAtUtc = BoundaryPaidAtUtc,
            Status = OrderStatus.Confirmed,
            PaymentStatus = PaymentStatus.Paid,
            PaymentMethod = PaymentMethod.COD,
            Total = 100_000,
            DiscountedTotal = 100_000,
            ShippingFee = 0,
            ShippingName = "Order007 Buyer",
            ShippingAddress = "123 Test Street",
            ShippingPhone = "0901234567",
            ShippingProvince = "Thành phố Hồ Chí Minh",
            ShippingDistrict = "Quận Tân Phú"
        };
        order.OrderItems.Add(new OrderItem
        {
            ProductId = product.Id,
            Quantity = 1,
            UnitPrice = 100_000
        });
        db.Orders.Add(order);
        return order;
    }

    private static async Task<AppUser> CreateUserAsync(Env env, string email)
    {
        var user = new AppUser
        {
            UserName = email,
            Email = email,
            FullName = "Order007 User",
            EmailConfirmed = true
        };
        var result = await env.UserManager.CreateAsync(user, "Test@123");
        Assert.True(result.Succeeded, string.Join("; ", result.Errors.Select(e => e.Description)));
        return user;
    }

    private static async Task<Product> SeedProductAsync(Env env, long price = 100_000, int stock = 5)
    {
        var product = new Product
        {
            Name = "Order007 Headphone",
            Price = price,
            Stock = stock
        };
        env.Db.Products.Add(product);
        await env.Db.SaveChangesAsync();
        env.Db.ChangeTracker.Clear();
        return product;
    }

    private static void AddProductToCart(Env env, Product product, int quantity = 1)
    {
        env.Cart.Items.Add(new CartItem
        {
            ProductId = product.Id,
            ProductName = product.Name,
            UnitPrice = product.Price,
            Quantity = quantity,
            VariantId = 0
        });
    }

    private static CheckoutViewModel ValidVm() => new()
    {
        ShippingName = "Order007 Buyer",
        ShippingProvince = "Thành phố Hồ Chí Minh",
        ShippingDistrict = "Quận Tân Phú",
        ShippingDetail = "123 Test Street",
        ShippingAddress = "123 Test Street, Quận Tân Phú, Thành phố Hồ Chí Minh",
        ShippingPhone = "0901234567",
        PaymentMethod = PaymentMethod.COD,
        SaveAddress = false
    };

    private static VnLocationsService NewLocations()
        => new(ResolveRepoFile("TaiNgheVN.Web", "Data", "vn-locations.json"));

    private static CheckoutController BuildCheckoutController(Env env, AppUser user, TimeProvider timeProvider)
    {
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.NameIdentifier, user.Id),
                new Claim(ClaimTypes.Name, user.UserName ?? user.Email ?? "user"),
                new Claim(ClaimTypes.Email, user.Email ?? "")
            }, "TestAuth")),
            Session = env.Session,
            RequestServices = env.Services
        };
        http.RequestAborted = CancellationToken.None;
        http.Request.Scheme = "https";
        http.Request.Host = new HostString("localhost");

        var controller = new CheckoutController(
            new ProductRepository(env.Db),
            new OrderRepository(env.Db),
            env.Cart,
            env.Db,
            env.UserManager,
            new NullEmailSender(),
            new NoopHubContext<AdminHub>(),
            new NullPaymentGateway(),
            new UnusedMoMoService(),
            Options.Create(new MoMoOptions()),
            new StockService(env.Db),
            new ConfigurationBuilder().Build(),
            NullLogger<CheckoutController>.Instance,
            new FakeWebHostEnvironment("Development"),
            Options.Create(new VietQrOptions()),
            timeProvider: timeProvider,
            locations: NewLocations());
        var ctx = new ControllerContext { HttpContext = http };
        controller.ControllerContext = ctx;
        controller.TempData = new TempDataDictionary(http, new DummyTempDataProvider());
        controller.Url = new SimpleUrlHelper(ctx);
        return controller;
    }

    private static string ResolveRepoFile(params string[] relativePath)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(new[] { dir.FullName }.Concat(relativePath).ToArray());
            if (File.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        throw new FileNotFoundException("Repo file not found for test: " + string.Join('/', relativePath));
    }

    private static string ReadRepoFile(params string[] relativePath)
        => File.ReadAllText(ResolveRepoFile(relativePath));

    // =========================================================================
    // Test infrastructure
    // =========================================================================

    private sealed class FixedTimeProvider : TimeProvider
    {
        private readonly DateTimeOffset _now;
        public FixedTimeProvider(DateTime utcNow)
            => _now = new DateTimeOffset(DateTime.SpecifyKind(utcNow, DateTimeKind.Utc));
        public override DateTimeOffset GetUtcNow() => _now;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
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
            return $"/{actionContext.Controller ?? "Checkout"}/{actionContext.Action}{qs}";
        }
        public string? Content(string? contentPath) => contentPath ?? "";
        public bool IsLocalUrl(string? url) => !string.IsNullOrEmpty(url) && url.StartsWith('/');
        public string? Link(string? routeName, object? values) => "/";
        public string? RouteUrl(UrlRouteContext routeContext) => "/";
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

    private sealed class NullEmailSender : IEmailSender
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
        public Task<MoMoCreatePaymentResult> CreatePaymentAsync(Order order, string redirectUrl, string ipnUrl, CancellationToken cancellationToken = default)
            => Task.FromResult(MoMoCreatePaymentResult.Failure("Not used in ORDER-007 tests."));
        public Task<MoMoQueryPaymentResult> QueryPaymentAsync(string momoOrderId, CancellationToken cancellationToken = default)
            => Task.FromResult(MoMoQueryPaymentResult.Failure("Not used in ORDER-007 tests."));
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

    private sealed class Env : IAsyncDisposable
    {
        private readonly SqliteConnection _connection;
        private readonly ServiceProvider _services;
        public AppDbContext Db { get; }
        public ServiceProvider Services => _services;
        public UserManager<AppUser> UserManager { get; }
        public FakeCartService Cart { get; }
        public FakeSession Session { get; } = new();

        private Env(
            SqliteConnection connection,
            ServiceProvider services,
            AppDbContext db,
            UserManager<AppUser> userManager,
            FakeCartService cart)
        {
            _connection = connection;
            _services = services;
            Db = db;
            UserManager = userManager;
            Cart = cart;
        }

        public static async Task<Env> CreateAsync()
        {
            var connection = new SqliteConnection("DataSource=:memory:");
            await connection.OpenAsync();
            var cart = new FakeCartService();
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddMemoryCache();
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
            // DB-011 guard: build the SQLite schema through real EF migrations, never EnsureCreated.
            await db.Database.MigrateAsync();
            var userManager = sp.GetRequiredService<UserManager<AppUser>>();
            return new Env(connection, sp, db, userManager, cart);
        }

        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
            _services.Dispose();
            await _connection.DisposeAsync();
        }
    }
}

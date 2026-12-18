using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Core.Interfaces;
using TaiNgheVN.Core.Models;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Infrastructure.Repositories;
using TaiNgheVN.Infrastructure.Services;
using TaiNgheVN.Web.Controllers;
using TaiNgheVN.Web.Models;
using TaiNgheVN.Web.Services;

namespace TaiNgheVN.Tests;

/// <summary>
/// Regression tests for ISSUE-PAYMENT-011: the legacy mock gateway path
/// (IPaymentGateway/MockPaymentService + Checkout/CreatePayment + no-op anonymous
/// Checkout/PaymentWebhook) must be removed, tracked appsettings must not contain the
/// dev webhook secret, product comments/routes must not drift to non-existent api/payment/*
/// endpoints, and the real MoMo/VietQR/COD checkout selection must remain intact.
/// The DB-backed harness uses the real EF migration pipeline (DB-011).
/// </summary>
public class AuditFix_ISSUE_PAYMENT_011_Tests
{
    private static readonly Regex LegacyCreatePaymentWord = new(@"\bCreatePayment\b", RegexOptions.Compiled);

    // ---------------------------------------------------------------------
    // Repository file helpers
    // ---------------------------------------------------------------------

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "TaiNgheVN.sln")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("Repo root (TaiNgheVN.sln) not found from " + AppContext.BaseDirectory);
    }

    private static string ReadRepoFile(params string[] relativePath)
        => File.ReadAllText(Path.Combine(new[] { RepoRoot() }.Concat(relativePath).ToArray()));

    private static IEnumerable<string> EnumerateRepoFiles(string rootRelativeDir, string searchPattern)
    {
        var root = RepoRoot();
        var dir = Path.Combine(root, rootRelativeDir);
        if (!Directory.Exists(dir)) yield break;
        foreach (var file in Directory.EnumerateFiles(dir, searchPattern, SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (rel.Contains("/bin/", StringComparison.Ordinal) || rel.Contains("/obj/", StringComparison.Ordinal)
                || rel.Contains("/node_modules/", StringComparison.Ordinal) || rel.Contains("/wwwroot/lib/", StringComparison.Ordinal)
                || rel.Contains("/TestResults/", StringComparison.Ordinal))
                continue;
            yield return file;
        }
    }

    private static IEnumerable<string> EnumerateProductCSharpFiles()
    {
        foreach (var dir in new[] { "TaiNgheVN.Core", "TaiNgheVN.Web", "TaiNgheVN.Infrastructure" })
            foreach (var file in EnumerateRepoFiles(dir, "*.cs"))
                yield return file;
    }

    private static IEnumerable<Type> AllTypes(Assembly assembly)
    {
        try
        {
            return assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            return ex.Types.Where(t => t is not null)!;
        }
    }

    private static bool ContainsJsonProperty(JsonElement element, string propertyName)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    if (string.Equals(property.Name, propertyName, StringComparison.OrdinalIgnoreCase))
                        return true;
                    if (ContainsJsonProperty(property.Value, propertyName))
                        return true;
                }
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                    if (ContainsJsonProperty(item, propertyName))
                        return true;
                break;
        }
        return false;
    }

    private static CheckoutController CreateCheckoutController(
        AppDbContext db,
        IWebHostEnvironment env,
        MoMoOptions momoOptions,
        VietQrOptions vietQrOptions)
    {
        var cart = new FakeCartService();
        var ctor = typeof(CheckoutController)
            .GetConstructors(BindingFlags.Public | BindingFlags.Instance)
            .OrderByDescending(c => c.GetParameters().Length)
            .First();
        var args = ctor.GetParameters().Select(p => p.Name switch
        {
            "productRepo" => (object)new ProductRepository(db),
            "orderRepo" => new OrderRepository(db),
            "cart" => cart,
            "db" => db,
            "emailSender" => null!,
            "adminHub" => null!,
            "paymentGateway" => null!,
            "momoPayment" => null!,
            "momoOptions" => Options.Create(momoOptions),
            "stock" => new StockService(db),
            "configuration" => null!,
            "logger" => NullLogger<CheckoutController>.Instance,
            "env" => env,
            "vietQrOptions" => Options.Create(vietQrOptions),
            "paymentOptions" => Options.Create(new PaymentOptions()),
            "timeProvider" => TimeProvider.System,
            "locations" => new VnLocationsService(env, NullLogger<VnLocationsService>.Instance),
            _ => p.HasDefaultValue
                ? p.DefaultValue
                : (p.ParameterType.IsValueType ? Activator.CreateInstance(p.ParameterType) : null)
        }).ToArray();
        return (CheckoutController)ctor.Invoke(args);
    }

    private static PaymentMethodAvailability BuildAvailability(
        AppDbContext db,
        string environmentName,
        MoMoOptions momoOptions,
        VietQrOptions vietQrOptions)
    {
        var env = new FakeWebHostEnvironment(environmentName);
        var controller = CreateCheckoutController(db, env, momoOptions, vietQrOptions);
        var method = typeof(CheckoutController).GetMethod(
            "BuildPaymentAvailability", BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(method);
        var availability = method!.Invoke(controller, null);
        return Assert.IsType<PaymentMethodAvailability>(availability);
    }

    // ---------------------------------------------------------------------
    // 1. Legacy mock endpoints must be gone
    // ---------------------------------------------------------------------

    [Fact]
    public void CheckoutController_DoesNotExposeLegacyCreatePaymentOrPaymentWebhook()
    {
        const BindingFlags anyMethod = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

        Assert.Null(typeof(CheckoutController).GetMethod("CreatePayment", anyMethod));
        Assert.Null(typeof(CheckoutController).GetMethod("PaymentWebhook", anyMethod));
        Assert.Null(typeof(CheckoutController).GetNestedType("PaymentWebhookDto", BindingFlags.Public | BindingFlags.NonPublic));
    }

    // ---------------------------------------------------------------------
    // 2. Legacy gateway abstraction/implementation/DI registration removed
    // ---------------------------------------------------------------------

    [Fact]
    public void LegacyMockGateway_TypesRegistrationAndDependencies_AreRemoved()
    {
        var legacyTypeNames = new[] { "IPaymentGateway", "MockPaymentService", "PaymentResult" };
        var assemblies = new[]
        {
            typeof(CheckoutController).Assembly,
            typeof(AppDbContext).Assembly,
            typeof(Order).Assembly
        };

        foreach (var assembly in assemblies)
        {
            var found = AllTypes(assembly)
                .Where(t => legacyTypeNames.Contains(t.Name, StringComparer.Ordinal))
                .Select(t => t.FullName)
                .ToArray();
            Assert.True(found.Length == 0, $"Legacy payment type(s) still present in {assembly.GetName().Name}: {string.Join(", ", found)}");
        }

        var program = ReadRepoFile("TaiNgheVN.Web", "Program.cs");
        Assert.DoesNotContain("IPaymentGateway", program, StringComparison.Ordinal);
        Assert.DoesNotContain("MockPaymentService", program, StringComparison.Ordinal);

        var root = RepoRoot();
        Assert.False(File.Exists(Path.Combine(root, "TaiNgheVN.Core", "Interfaces", "IPaymentGateway.cs")));
        Assert.False(File.Exists(Path.Combine(root, "TaiNgheVN.Infrastructure", "Services", "MockPaymentService.cs")));
        Assert.False(File.Exists(Path.Combine(root, "TaiNgheVN.Core", "Models", "PaymentResult.cs")));

        var constructors = typeof(CheckoutController).GetConstructors(BindingFlags.Public | BindingFlags.Instance);
        Assert.NotEmpty(constructors);
        foreach (var ctor in constructors)
        {
            var parameters = ctor.GetParameters();
            Assert.DoesNotContain(parameters, p => p.ParameterType.Name is "IPaymentGateway" or "IConfiguration");
            Assert.DoesNotContain(parameters, p => p.Name is "paymentGateway" or "configuration");
        }

        var fields = typeof(CheckoutController).GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        Assert.DoesNotContain(fields, f => f.Name is "_paymentGateway" or "_configuration");
    }

    // ---------------------------------------------------------------------
    // 3. Tracked config/source must not contain the dev webhook secret
    // ---------------------------------------------------------------------

    [Fact]
    public void TrackedConfigurationAndSource_DoNotContainLegacyWebhookSecret()
    {
        var bannedLiteral = string.Concat("dev-only-", "webhook-secret");
        var appsettingsFiles = new[]
        {
            new[] { "TaiNgheVN.Web", "appsettings.json" },
            new[] { "TaiNgheVN.Web", "appsettings.Development.json" },
            new[] { "TaiNgheVN.Web", "appsettings.Production.json" }
        };

        foreach (var parts in appsettingsFiles)
        {
            var content = ReadRepoFile(parts);
            Assert.DoesNotContain(bannedLiteral, content, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("WebhookSecret", content, StringComparison.OrdinalIgnoreCase);
            using var doc = JsonDocument.Parse(content);
            Assert.False(ContainsJsonProperty(doc.RootElement, "WebhookSecret"),
                $"{string.Join('/', parts)} must not define WebhookSecret.");
        }

        var scanDirs = new[] { "TaiNgheVN.Core", "TaiNgheVN.Web", "TaiNgheVN.Infrastructure", "scripts" };
        foreach (var dir in scanDirs)
        {
            foreach (var file in EnumerateRepoFiles(dir, "*"))
            {
                var ext = Path.GetExtension(file);
                if (!new[] { ".cs", ".json", ".cshtml", ".js", ".ps1", ".config", ".xml" }
                        .Contains(ext, StringComparer.OrdinalIgnoreCase))
                    continue;
                if (new FileInfo(file).Length > 2_000_000) continue;
                var text = File.ReadAllText(file);
                Assert.DoesNotContain(bannedLiteral, text, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("Payment:WebhookSecret", text, StringComparison.OrdinalIgnoreCase);
            }
        }

        var checkoutSource = ReadRepoFile("TaiNgheVN.Web", "Controllers", "CheckoutController.cs");
        Assert.DoesNotContain("WebhookSecret", checkoutSource, StringComparison.OrdinalIgnoreCase);
    }

    // ---------------------------------------------------------------------
    // 4. No stale api/payment route comments or legacy mock references remain
    // ---------------------------------------------------------------------

    [Fact]
    public void ProductSource_HasNoLegacyApiPaymentRouteDriftOrMockGatewayReferences()
    {
        var violations = new List<string>();
        foreach (var file in EnumerateProductCSharpFiles())
        {
            var relative = Path.GetRelativePath(RepoRoot(), file).Replace('\\', '/');
            var text = File.ReadAllText(file);
            if (text.Contains("api/payment", StringComparison.OrdinalIgnoreCase))
                violations.Add($"{relative}: api/payment route reference");
            if (text.Contains("PaymentWebhook", StringComparison.Ordinal))
                violations.Add($"{relative}: PaymentWebhook reference");
            if (text.Contains("IPaymentGateway", StringComparison.Ordinal))
                violations.Add($"{relative}: IPaymentGateway reference");
            if (text.Contains("MockPaymentService", StringComparison.Ordinal))
                violations.Add($"{relative}: MockPaymentService reference");
            if (LegacyCreatePaymentWord.IsMatch(text))
                violations.Add($"{relative}: legacy CreatePayment reference");
        }
        Assert.True(violations.Count == 0, "Legacy payment drift remains:\n" + string.Join("\n", violations));

        foreach (var script in EnumerateRepoFiles("scripts", "*.ps1"))
        {
            var text = File.ReadAllText(script);
            Assert.DoesNotContain("Checkout/CreatePayment", text, StringComparison.Ordinal);
            if (text.Contains("Checkout/PaymentWebhook", StringComparison.Ordinal))
            {
                // The smoke script intentionally probes the removed route and must expect 404,
                // not the old 401 shared-secret contract.
                Assert.Contains("legacy webhook route removed", text, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("[int]$webhook -eq 404", text, StringComparison.Ordinal);
                Assert.DoesNotContain("webhook rejects wrong secret", text, StringComparison.OrdinalIgnoreCase);
            }
        }

        var checkout = ReadRepoFile("TaiNgheVN.Web", "Controllers", "CheckoutController.cs");
        Assert.Contains("Checkout/PaymentStatus", checkout, StringComparison.Ordinal);
        Assert.Contains("Checkout/SyncPaymentStatus", checkout, StringComparison.Ordinal);
        Assert.Contains("MoMoIpn", checkout, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------------
    // 5. Only MoMo IPN remains as the anonymous callback surface
    // ---------------------------------------------------------------------

    [Fact]
    public void CheckoutController_AnonymousSurface_IsOnlyMoMoIpn()
    {
        var methods = typeof(CheckoutController)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(m => !m.IsSpecialName)
            .ToArray();

        var anonymous = methods
            .Where(m => m.GetCustomAttributes(typeof(AllowAnonymousAttribute), inherit: true).Any())
            .Select(m => m.Name)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(new[] { "MoMoIpn" }, anonymous);

        var noAntiforgery = methods
            .Where(m => m.GetCustomAttributes(typeof(IgnoreAntiforgeryTokenAttribute), inherit: true).Any())
            .Select(m => m.Name)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(new[] { "MoMoIpn" }, noAntiforgery);
    }

    // ---------------------------------------------------------------------
    // 6. MoMo polling/sync route contracts remain accurate (regression guard)
    // ---------------------------------------------------------------------

    [Fact]
    public void PaymentStatusAndSyncPaymentStatus_RoutesAndRateLimits_RemainIntact()
    {
        const BindingFlags publicInstance = BindingFlags.Public | BindingFlags.Instance;

        var status = typeof(CheckoutController).GetMethod("PaymentStatus", publicInstance);
        Assert.NotNull(status);
        Assert.NotNull(status!.GetCustomAttributes(typeof(HttpGetAttribute), inherit: true).SingleOrDefault());
        Assert.Equal("payment-poll", status.GetCustomAttributes(typeof(EnableRateLimitingAttribute), true)
            .OfType<EnableRateLimitingAttribute>().Single().PolicyName);
        Assert.Empty(status.GetCustomAttributes(typeof(AllowAnonymousAttribute), true));

        var sync = typeof(CheckoutController).GetMethod("SyncPaymentStatus", publicInstance);
        Assert.NotNull(sync);
        Assert.NotNull(sync!.GetCustomAttributes(typeof(HttpPostAttribute), inherit: true).SingleOrDefault());
        Assert.NotNull(sync.GetCustomAttributes(typeof(ValidateAntiForgeryTokenAttribute), inherit: true).SingleOrDefault());
        Assert.Equal("payment-sync", sync.GetCustomAttributes(typeof(EnableRateLimitingAttribute), true)
            .OfType<EnableRateLimitingAttribute>().Single().PolicyName);

        Assert.NotNull(typeof(CheckoutController).GetMethod("MoMoIpn", publicInstance));
        Assert.NotNull(typeof(CheckoutController).GetMethod("MoMoReturn", publicInstance));
    }

    // ---------------------------------------------------------------------
    // 7. Real payment method selection stays intact (COD/MoMo/VietQR)
    // ---------------------------------------------------------------------

    [Fact]
    public async Task PaymentMethodSelection_CodMoMoVietQr_StillWorks_WithRealMigratedDatabase()
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        try
        {
            var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options;
            await using var db = new AppDbContext(options);
            // DB-011 guard: use the real EF migration pipeline, never EnsureCreated.
            await db.Database.MigrateAsync();

            var configuredMoMo = new MoMoOptions
            {
                PartnerCode = "MOMOTEST",
                AccessKey = "test-access-key",
                SecretKey = "test-secret-key",
                Endpoint = "https://test-payment.momo.vn/v2/gateway/api/create"
            };
            var unconfiguredMoMo = new MoMoOptions();
            var configuredVietQr = new VietQrOptions
            {
                BankId = "MB",
                AccountNo = "0123456789",
                AccountName = "TAINGHEVN"
            };
            var unconfiguredVietQr = new VietQrOptions();

            // Production with both gateways configured: COD, MoMo, BankTransfer all selectable.
            var allConfigured = BuildAvailability(db, "Production", configuredMoMo, configuredVietQr);
            Assert.True(allConfigured.IsAvailable(PaymentMethod.COD));
            Assert.True(allConfigured.IsAvailable(PaymentMethod.MoMo));
            Assert.True(allConfigured.IsAvailable(PaymentMethod.BankTransfer));
            Assert.Null(allConfigured.GetUnavailableMessage(PaymentMethod.COD));
            Assert.Null(allConfigured.GetUnavailableMessage(PaymentMethod.MoMo));
            Assert.Null(allConfigured.GetUnavailableMessage(PaymentMethod.BankTransfer));

            // Production with nothing configured: COD stays available; MoMo and BankTransfer fail closed.
            var noneConfigured = BuildAvailability(db, "Production", unconfiguredMoMo, unconfiguredVietQr);
            Assert.True(noneConfigured.IsAvailable(PaymentMethod.COD));
            Assert.False(noneConfigured.IsAvailable(PaymentMethod.MoMo));
            Assert.False(noneConfigured.IsAvailable(PaymentMethod.BankTransfer));
            Assert.Equal(PaymentMethodAvailability.MoMoUnavailableMessage, noneConfigured.GetUnavailableMessage(PaymentMethod.MoMo));
            Assert.Equal(PaymentMethodAvailability.VietQrUnavailableMessage, noneConfigured.GetUnavailableMessage(PaymentMethod.BankTransfer));

            // Development keeps the Development-only bank simulator fallback (PAYMENT-001),
            // while MoMo still requires real credentials.
            var devUnconfigured = BuildAvailability(db, "Development", unconfiguredMoMo, unconfiguredVietQr);
            Assert.True(devUnconfigured.IsAvailable(PaymentMethod.COD));
            Assert.True(devUnconfigured.IsAvailable(PaymentMethod.BankTransfer));
            Assert.False(devUnconfigured.IsAvailable(PaymentMethod.MoMo));
        }
        finally
        {
            await connection.CloseAsync();
            await connection.DisposeAsync();
        }
    }

    // ---------------------------------------------------------------------
    // Test doubles
    // ---------------------------------------------------------------------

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
}

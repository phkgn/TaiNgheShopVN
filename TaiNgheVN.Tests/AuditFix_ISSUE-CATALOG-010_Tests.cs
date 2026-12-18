using System.Security.Claims;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Core.Interfaces;
using TaiNgheVN.Core.Models;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Infrastructure.Repositories;
using TaiNgheVN.Infrastructure.Services;
using TaiNgheVN.Web.Controllers;
using TaiNgheVN.Web.Services;

namespace TaiNgheVN.Tests;

/// <summary>
/// ISSUE-CATALOG-010 / alias ISSUE-DB-008: deleting a Product referenced by a
/// PurchaseOrderItem (FK Restrict) must be blocked with a friendly admin error
/// instead of an unhandled DbUpdateException/500, and DB/files must remain intact.
/// Also guards the delete side-effect ordering (files removed only after commit),
/// cascade preservation, and best-effort file cleanup. Real EF migrations + real
/// LocalFileStorageService against a temp webroot.
/// </summary>
public class AuditFix_ISSUE_CATALOG_010_Tests
{
    private static readonly byte[] JpegBytes =
    {
        0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0x00, 0x01
    };

    private sealed class StubWebHostEnvironment : IWebHostEnvironment
    {
        public StubWebHostEnvironment(string webRootPath) => WebRootPath = webRootPath;
        public string ApplicationName { get; set; } = "TaiNgheVN.Tests";
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; }
        public string EnvironmentName { get; set; } = "Development";
        public string ContentRootPath { get; set; } = string.Empty;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class DummyTempDataProvider : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }

    private sealed class SimpleUrlHelper : IUrlHelper
    {
        public ActionContext ActionContext { get; }
        public SimpleUrlHelper(ActionContext ctx) => ActionContext = ctx;
        public string? Action(UrlActionContext actionContext) => $"/{actionContext.Action}";
        public string? Content(string? contentPath) => contentPath ?? "";
        public bool IsLocalUrl(string? url) => !string.IsNullOrEmpty(url) && url.StartsWith('/');
        public string? Link(string? routeName, object? values) => "/";
        public string? RouteUrl(UrlRouteContext routeContext) => "/";
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = new();
        public IDisposable BeginScope<TState>(TState state) where TState : notnull => new NullScope();
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
            => Entries.Add((logLevel, formatter(state, exception), exception));

        private sealed class NullScope : IDisposable
        {
            public void Dispose() { }
        }
    }

    /// <summary>Real LocalFileStorageService wrapper that can record deletes, inject DB-state checks, or throw.</summary>
    private sealed class RecordingFileStorage : IFileStorageService
    {
        private readonly LocalFileStorageService _inner;
        public RecordingFileStorage(LocalFileStorageService inner) => _inner = inner;
        public List<string> DeletedUrls { get; } = new();
        public Func<string, Task>? OnDelete { get; set; }
        public bool ThrowOnDelete { get; set; }

        public Task<string> SaveFileAsync(FileUploadData file, string folderName)
            => _inner.SaveFileAsync(file, folderName);

        public async Task DeleteFileAsync(string filePath)
        {
            DeletedUrls.Add(filePath);
            if (OnDelete is not null) await OnDelete(filePath);
            if (ThrowOnDelete) throw new IOException("forced file delete failure");
            await _inner.DeleteFileAsync(filePath);
        }
    }

    private sealed class Env : IAsyncDisposable
    {
        public required SqliteConnection Connection { get; init; }
        public required ServiceProvider Services { get; init; }
        public required AppDbContext Db { get; init; }
        public required string WebRoot { get; init; }
        public required RecordingFileStorage Storage { get; init; }

        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
            Services.Dispose();
            await Connection.DisposeAsync();
            try
            {
                if (Directory.Exists(WebRoot)) Directory.Delete(WebRoot, recursive: true);
            }
            catch
            {
                // Temp directory cleanup must not hide test results.
            }
        }
    }

    private static async Task<Env> CreateEnvAsync()
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<AppDbContext>(o => o.UseSqlite(connection));
        services.AddIdentity<AppUser, IdentityRole>()
            .AddEntityFrameworkStores<AppDbContext>()
            .AddDefaultTokenProviders();
        services.AddHttpContextAccessor();

        var sp = services.BuildServiceProvider();
        var db = sp.GetRequiredService<AppDbContext>();
        await db.Database.MigrateAsync();

        var webRoot = Path.Combine(Path.GetTempPath(), "tainghevn-catalog010-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(webRoot);
        Directory.CreateDirectory(Path.Combine(webRoot, "user-uploads", "products"));

        return new Env
        {
            Connection = connection,
            Services = sp,
            Db = db,
            WebRoot = webRoot,
            Storage = new RecordingFileStorage(new LocalFileStorageService(new StubWebHostEnvironment(webRoot)))
        };
    }

    private static ProductsController CreateController(Env env, ILogger<ProductsController>? logger = null)
    {
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.NameIdentifier, "admin-catalog-010"),
                new Claim(ClaimTypes.Name, "admin-catalog010@test.vn"),
                new Claim(ClaimTypes.Role, "Admin")
            }, "TestAuth")),
            RequestServices = env.Services
        };

        var accessor = new HttpContextAccessor { HttpContext = http };
        var controller = new ProductsController(
            new ProductRepository(env.Db),
            env.Storage,
            env.Db,
            env.Services.GetRequiredService<UserManager<AppUser>>(),
            new AuditLogger(env.Db, accessor),
            new StockService(env.Db),
            logger);
        var actionContext = new ActionContext(http, new RouteData(), new ActionDescriptor());
        controller.ControllerContext = new ControllerContext { HttpContext = http };
        controller.TempData = new TempDataDictionary(http, new DummyTempDataProvider());
        controller.Url = new SimpleUrlHelper(actionContext);
        return controller;
    }

    private static string FullPath(Env env, string relativeUrl)
        => Path.Combine(env.WebRoot, relativeUrl.TrimStart('/').Replace('/', Path.DirectorySeparatorChar));

    private static void WriteUpload(Env env, string relativeUrl)
    {
        var full = FullPath(env, relativeUrl);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllBytes(full, JpegBytes);
    }

    private static bool UploadExists(Env env, string relativeUrl) => File.Exists(FullPath(env, relativeUrl));

    private static async Task<Product> SeedProductAsync(
        Env env, string name, string? imageUrl = null, params string[] galleryUrls)
    {
        var product = new Product
        {
            Name = name,
            Price = 1_000_000,
            Stock = 5,
            ImageUrl = imageUrl
        };
        for (int i = 0; i < galleryUrls.Length; i++)
            product.Images.Add(new ProductImage { ImageUrl = galleryUrls[i], SortOrder = i });
        env.Db.Products.Add(product);
        await env.Db.SaveChangesAsync();
        return product;
    }

    private static async Task SeedPurchaseOrderItemAsync(
        Env env, int productId, int? variantId = null, int quantity = 5)
    {
        var po = new PurchaseOrder
        {
            SupplierName = "NCC CATALOG-010",
            CreatedBy = "admin-catalog-010",
            Status = PurchaseOrderStatus.Draft,
            TotalQty = quantity,
            TotalCost = quantity * 500_000L
        };
        po.Items.Add(new PurchaseOrderItem
        {
            ProductId = productId,
            VariantId = variantId,
            Quantity = quantity,
            CostPrice = 500_000
        });
        env.Db.PurchaseOrders.Add(po);
        await env.Db.SaveChangesAsync();
    }

    private static void AssertBlockedRedirect(IActionResult result, ITempDataDictionary tempData)
    {
        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal("Index", redirect.ActionName);
        Assert.Equal("Products", redirect.ControllerName);
        Assert.Equal("Admin", redirect.RouteValues?["area"]);
        Assert.Null(tempData["Success"]);
        var error = Assert.IsType<string>(tempData["Error"]);
        Assert.Contains("Không thể xóa", error);
    }

    // =========================================================================
    // Referenced-by-PurchaseOrder guard (root defect)
    // =========================================================================

    [Fact]
    public async Task DeleteConfirmed_ProductReferencedByPurchaseOrder_BlockedFriendly_RowAndFilesIntact()
    {
        await using var env = await CreateEnvAsync();
        const string main = "/user-uploads/products/po-block-main.jpg";
        const string gallery = "/user-uploads/products/po-block-gallery.jpg";
        WriteUpload(env, main);
        WriteUpload(env, gallery);
        var product = await SeedProductAsync(env, "CAT010 PO Referenced", main, gallery);
        await SeedPurchaseOrderItemAsync(env, product.Id);
        env.Db.ChangeTracker.Clear();
        var controller = CreateController(env);

        var result = await controller.DeleteConfirmed(product.Id);

        AssertBlockedRedirect(result, controller.TempData);
        var error = Assert.IsType<string>(controller.TempData["Error"]);
        Assert.Contains("phiếu nhập kho", error, StringComparison.OrdinalIgnoreCase);

        env.Db.ChangeTracker.Clear();
        Assert.Equal(1, await env.Db.Products.AsNoTracking().CountAsync(p => p.Id == product.Id));
        Assert.Equal(1, await env.Db.PurchaseOrderItems.AsNoTracking().CountAsync(i => i.ProductId == product.Id));
        Assert.Equal(1, await env.Db.ProductImages.AsNoTracking().CountAsync(i => i.ProductId == product.Id));
        Assert.True(UploadExists(env, main));
        Assert.True(UploadExists(env, gallery));
    }

    [Fact]
    public async Task DeleteConfirmed_ProductVariantReferencedByPurchaseOrder_BlockedFriendly_RowAndFilesIntact()
    {
        await using var env = await CreateEnvAsync();
        const string main = "/user-uploads/products/po-variant-block-main.jpg";
        WriteUpload(env, main);
        var target = new Product
        {
            Name = "CAT010 Variant PO Target",
            Price = 2_000_000,
            Stock = 4,
            ImageUrl = main,
            Variants = new List<ProductVariant>
            {
                new()
                {
                    Color = "Đen",
                    OptionName = "Mặc định",
                    PriceType = "fixed",
                    Price = 2_000_000,
                    Stock = 4,
                    SKU = "CAT010-PO-VAR-1"
                }
            }
        };
        var other = new Product { Name = "CAT010 Other Product", Price = 1_000_000, Stock = 2 };
        env.Db.Products.AddRange(target, other);
        await env.Db.SaveChangesAsync();
        var variantId = target.Variants.Single().Id;
        // Legacy/mismatched PO line: ProductId points elsewhere but VariantId still
        // belongs to target. Deleting target cascades ProductVariants -> FK Restrict.
        await SeedPurchaseOrderItemAsync(env, other.Id, variantId);
        env.Db.ChangeTracker.Clear();
        var controller = CreateController(env);

        var result = await controller.DeleteConfirmed(target.Id);

        AssertBlockedRedirect(result, controller.TempData);
        env.Db.ChangeTracker.Clear();
        Assert.Equal(1, await env.Db.Products.AsNoTracking().CountAsync(p => p.Id == target.Id));
        Assert.Equal(1, await env.Db.ProductVariants.AsNoTracking().CountAsync(v => v.Id == variantId));
        Assert.True(UploadExists(env, main));
    }

    [Fact]
    public async Task DeleteConfirmed_ProductReferencedByOrderItem_StillBlockedFriendly_RowAndFilesIntact()
    {
        await using var env = await CreateEnvAsync();
        const string main = "/user-uploads/products/order-block-main.jpg";
        WriteUpload(env, main);
        var product = await SeedProductAsync(env, "CAT010 Order Referenced", main);
        var order = new Order
        {
            ShippingName = "Customer",
            ShippingAddress = "1 Test Street",
            ShippingPhone = "0900000000",
            Total = 1_000_000,
            DiscountedTotal = 1_000_000
        };
        order.OrderItems.Add(new OrderItem
        {
            ProductId = product.Id,
            Quantity = 1,
            UnitPrice = 1_000_000
        });
        env.Db.Orders.Add(order);
        await env.Db.SaveChangesAsync();
        env.Db.ChangeTracker.Clear();
        var controller = CreateController(env);

        var result = await controller.DeleteConfirmed(product.Id);

        AssertBlockedRedirect(result, controller.TempData);
        env.Db.ChangeTracker.Clear();
        Assert.Equal(1, await env.Db.Products.AsNoTracking().CountAsync(p => p.Id == product.Id));
        Assert.True(UploadExists(env, main));
    }

    // =========================================================================
    // Unreferenced delete: cascades preserved and files removed after commit
    // =========================================================================

    [Fact]
    public async Task DeleteConfirmed_Unreferenced_DeletesAfterCommit_CascadesRows_AndRemovesFiles()
    {
        await using var env = await CreateEnvAsync();
        const string main = "/user-uploads/products/ok-main.jpg";
        const string gallery = "/user-uploads/products/ok-gallery.jpg";
        WriteUpload(env, main);
        WriteUpload(env, gallery);

        var user = new AppUser
        {
            Id = "cat010-user",
            UserName = "cat010@test.vn",
            NormalizedUserName = "CAT010@TEST.VN",
            Email = "cat010@test.vn",
            NormalizedEmail = "CAT010@TEST.VN",
            EmailConfirmed = true,
            FullName = "Catalog 010 User"
        };
        var product = new Product
        {
            Name = "CAT010 Delete OK",
            Price = 3_000_000,
            Stock = 3,
            ImageUrl = main
        };
        product.Images.Add(new ProductImage { ImageUrl = gallery, SortOrder = 0 });
        product.Variants.Add(new ProductVariant
        {
            Color = "Đen",
            OptionName = "Mặc định",
            PriceType = "fixed",
            Price = 3_000_000,
            Stock = 3,
            SKU = "CAT010-OK-1"
        });
        env.Db.Users.Add(user);
        env.Db.Products.Add(product);
        await env.Db.SaveChangesAsync();
        var variantId = product.Variants.Single().Id;

        env.Db.Reviews.Add(new Review { UserId = user.Id, ProductId = product.Id, Rating = 5, Comment = "ok", IsApproved = true });
        env.Db.WishlistItems.Add(new WishlistItem { UserId = user.Id, ProductId = product.Id });
        var cart = new UserCart { UserId = user.Id };
        cart.Items.Add(new UserCartItem { ProductId = product.Id, VariantId = variantId, Quantity = 1 });
        env.Db.UserCarts.Add(cart);
        env.Db.StockLogs.Add(new StockLog
        {
            ProductId = product.Id,
            VariantId = variantId,
            ChangeQty = 3,
            OldStock = 0,
            NewStock = 3,
            Type = StockChangeType.Adjust,
            PerformedBy = "test"
        });
        await env.Db.SaveChangesAsync();
        var productId = product.Id;
        env.Db.ChangeTracker.Clear();

        int? productCountAtFirstFileDelete = null;
        int? imageCountAtFirstFileDelete = null;
        env.Storage.OnDelete = async _ =>
        {
            if (productCountAtFirstFileDelete is not null) return;
            productCountAtFirstFileDelete = await env.Db.Products.AsNoTracking().CountAsync(p => p.Id == productId);
            imageCountAtFirstFileDelete = await env.Db.ProductImages.AsNoTracking().CountAsync(i => i.ProductId == productId);
        };
        var controller = CreateController(env);

        var result = await controller.DeleteConfirmed(productId);

        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal("Index", redirect.ActionName);
        Assert.NotNull(controller.TempData["Success"]);
        Assert.Null(controller.TempData["Error"]);
        Assert.Equal(0, productCountAtFirstFileDelete);
        Assert.Equal(0, imageCountAtFirstFileDelete);
        Assert.Equal(2, env.Storage.DeletedUrls.Count);

        env.Db.ChangeTracker.Clear();
        Assert.Equal(0, await env.Db.Products.AsNoTracking().CountAsync(p => p.Id == productId));
        Assert.Equal(0, await env.Db.ProductImages.AsNoTracking().CountAsync(i => i.ProductId == productId));
        Assert.Equal(0, await env.Db.ProductVariants.AsNoTracking().CountAsync(v => v.ProductId == productId));
        Assert.Equal(0, await env.Db.Reviews.AsNoTracking().CountAsync(r => r.ProductId == productId));
        Assert.Equal(0, await env.Db.WishlistItems.AsNoTracking().CountAsync(w => w.ProductId == productId));
        Assert.Equal(0, await env.Db.UserCartItems.AsNoTracking().CountAsync(c => c.ProductId == productId));
        Assert.Equal(1, await env.Db.UserCarts.AsNoTracking().CountAsync(c => c.UserId == user.Id));
        var stockLog = await env.Db.StockLogs.AsNoTracking().SingleAsync();
        Assert.Null(stockLog.ProductId);
        Assert.Null(stockLog.VariantId);
        Assert.False(UploadExists(env, main));
        Assert.False(UploadExists(env, gallery));
    }

    // =========================================================================
    // DB failure / race / cleanup failures keep row + files and stay non-500
    // =========================================================================

    [Fact]
    public async Task DeleteConfirmed_DbFailure_KeepsProductRowsAndFilesIntact()
    {
        await using var env = await CreateEnvAsync();
        const string main = "/user-uploads/products/dbfail-main.jpg";
        const string gallery = "/user-uploads/products/dbfail-gallery.jpg";
        WriteUpload(env, main);
        WriteUpload(env, gallery);
        var product = await SeedProductAsync(env, "CAT010 DB Fail", main, gallery);
        await env.Db.Database.ExecuteSqlRawAsync(
            "CREATE TRIGGER fail_product_delete BEFORE DELETE ON Products BEGIN SELECT RAISE(ABORT, 'forced delete failure'); END;");
        env.Db.ChangeTracker.Clear();
        var controller = CreateController(env);

        var ex = await Record.ExceptionAsync(() => controller.DeleteConfirmed(product.Id));

        Assert.IsAssignableFrom<DbUpdateException>(ex);
        Assert.Null(controller.TempData["Success"]);
        env.Db.ChangeTracker.Clear();
        Assert.Equal(1, await env.Db.Products.AsNoTracking().CountAsync(p => p.Id == product.Id));
        Assert.Equal(1, await env.Db.ProductImages.AsNoTracking().CountAsync(i => i.ProductId == product.Id));
        Assert.Empty(env.Storage.DeletedUrls);
        Assert.True(UploadExists(env, main));
        Assert.True(UploadExists(env, gallery));
    }

    [Fact]
    public async Task DeleteConfirmed_ForeignKeyRaceAfterGuard_ReturnsFriendlyError_AndKeepsFiles()
    {
        await using var env = await CreateEnvAsync();
        const string main = "/user-uploads/products/fkrace-main.jpg";
        WriteUpload(env, main);
        var product = await SeedProductAsync(env, "CAT010 FK Race", main);
        // Simulates a concurrent PO/order reference arriving after the guard query.
        await env.Db.Database.ExecuteSqlRawAsync(
            "CREATE TRIGGER fail_product_delete_fk BEFORE DELETE ON Products BEGIN SELECT RAISE(ABORT, 'FOREIGN KEY constraint failed'); END;");
        env.Db.ChangeTracker.Clear();
        var controller = CreateController(env);

        var result = await controller.DeleteConfirmed(product.Id);

        AssertBlockedRedirect(result, controller.TempData);
        env.Db.ChangeTracker.Clear();
        Assert.Equal(1, await env.Db.Products.AsNoTracking().CountAsync(p => p.Id == product.Id));
        Assert.Empty(env.Storage.DeletedUrls);
        Assert.True(UploadExists(env, main));
    }

    [Fact]
    public async Task DeleteConfirmed_FileCleanupFailure_IsLoggedAndNonFatal()
    {
        await using var env = await CreateEnvAsync();
        const string main = "/user-uploads/products/cleanup-fail-main.jpg";
        WriteUpload(env, main);
        var product = await SeedProductAsync(env, "CAT010 Cleanup Fail", main);
        env.Db.ChangeTracker.Clear();
        env.Storage.ThrowOnDelete = true;
        var logger = new CapturingLogger<ProductsController>();
        var controller = CreateController(env, logger);

        var result = await controller.DeleteConfirmed(product.Id);

        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal("Index", redirect.ActionName);
        Assert.NotNull(controller.TempData["Success"]);
        Assert.Null(controller.TempData["Error"]);
        env.Db.ChangeTracker.Clear();
        Assert.Equal(0, await env.Db.Products.AsNoTracking().CountAsync(p => p.Id == product.Id));
        Assert.True(UploadExists(env, main));
        Assert.Contains(logger.Entries, e =>
            e.Level == LogLevel.Warning
            && e.Message.Contains(main, StringComparison.Ordinal)
            && e.Exception is IOException);
    }
}

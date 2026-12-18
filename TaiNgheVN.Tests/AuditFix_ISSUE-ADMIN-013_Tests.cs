using System.Net;
using System.Security.Claims;
using System.Text.Json;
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
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Core.Interfaces;
using TaiNgheVN.Core.Models;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Infrastructure.Repositories;
using TaiNgheVN.Web.Controllers;
using TaiNgheVN.Web.Services;
using AdminInventoryController = TaiNgheVN.Web.Areas.Admin.Controllers.InventoryController;
using AdminOrdersController = TaiNgheVN.Web.Areas.Admin.Controllers.OrdersController;
using AdminReturnsController = TaiNgheVN.Web.Areas.Admin.Controllers.ReturnsController;

namespace TaiNgheVN.Tests;

/// <summary>
/// Regression tests for ISSUE-ADMIN-013: AuditLogger must stage AuditLog rows in the
/// caller's shared AppDbContext/transaction instead of calling SaveChanges itself.
/// Every audit call-site (Inventory/Orders/Returns/Products) must persist the audit row
/// atomically with the business mutation: rollback on audit failure removes both, and a
/// successful commit persists both with actor/IP/UTC timestamp/JSON intact.
/// Uses real SQLite migrations (MigrateAsync), never EnsureCreated.
/// </summary>
public class AuditFix_ISSUE_ADMIN_013_Tests
{
    private sealed class DummyTempDataProvider : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }

    private sealed class FakeFileStorage : IFileStorageService
    {
        public Task<string> SaveFileAsync(FileUploadData file, string folderName)
            => Task.FromResult($"/user-uploads/{folderName}/admin013.jpg");
        public Task DeleteFileAsync(string filePath) => Task.CompletedTask;
    }

    private sealed class SimpleUrlHelper : IUrlHelper
    {
        public ActionContext ActionContext { get; }
        public SimpleUrlHelper(ActionContext ctx) => ActionContext = ctx;
        public string? Action(UrlActionContext actionContext) => $"/{actionContext.Action}";
        public string Content(string? contentPath) => contentPath ?? "";
        public bool IsLocalUrl(string? url) => !string.IsNullOrEmpty(url) && url.StartsWith('/');
        public string? Link(string? routeName, object? values) => "/";
        public string? RouteUrl(UrlRouteContext routeContext) => "/";
    }

    private static readonly Lazy<ServiceProvider> IdentityServices = new(() =>
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<AppDbContext>(o => o.UseSqlite("DataSource=:memory:"));
        services.AddIdentity<AppUser, IdentityRole>()
            .AddEntityFrameworkStores<AppDbContext>()
            .AddDefaultTokenProviders();
        services.AddHttpContextAccessor();
        return services.BuildServiceProvider();
    });

    private static DbContextOptions<AppDbContext> SqliteOptions(string dbPath)
        => new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={dbPath};Default Timeout=30")
            .Options;

    private static string NewDbPath()
        => Path.Combine(Path.GetTempPath(), $"tainghevn-admin013-{Guid.NewGuid():N}.db");

    private static void DeleteDb(string dbPath)
    {
        SqliteConnection.ClearAllPools();
        foreach (var suffix in new[] { "", "-shm", "-wal" })
        {
            var file = dbPath + suffix;
            if (File.Exists(file)) File.Delete(file);
        }
    }

    private static DefaultHttpContext BuildHttp(string userId, string userName, string remoteIp = "203.0.113.13")
    {
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.NameIdentifier, userId),
                new Claim(ClaimTypes.Name, userName),
                new Claim(ClaimTypes.Role, "Admin")
            }, "TestAuth"))
        };
        http.Connection.RemoteIpAddress = IPAddress.Parse(remoteIp);
        return http;
    }

    private static AdminInventoryController BuildInventoryController(AppDbContext db, DefaultHttpContext http)
        => new(
            db,
            new StockService(db),
            new AuditLogger(db, new HttpContextAccessor { HttpContext = http }))
        {
            ControllerContext = new ControllerContext { HttpContext = http },
            TempData = new TempDataDictionary(http, new DummyTempDataProvider())
        };

    private static AdminOrdersController BuildOrdersController(AppDbContext db, DefaultHttpContext http)
        => new(
            db,
            null!,
            new StockService(db),
            new AuditLogger(db, new HttpContextAccessor { HttpContext = http }))
        {
            ControllerContext = new ControllerContext { HttpContext = http },
            TempData = new TempDataDictionary(http, new DummyTempDataProvider())
        };

    private static AdminReturnsController BuildReturnsController(AppDbContext db, DefaultHttpContext http)
        => new(
            db,
            new StockService(db),
            new AuditLogger(db, new HttpContextAccessor { HttpContext = http }))
        {
            ControllerContext = new ControllerContext { HttpContext = http },
            TempData = new TempDataDictionary(http, new DummyTempDataProvider())
        };

    private static ProductsController BuildProductsController(AppDbContext db, DefaultHttpContext http)
    {
        http.Request.ContentType = "application/x-www-form-urlencoded";
        http.Request.Body = new MemoryStream();
        var accessor = new HttpContextAccessor { HttpContext = http };
        var controller = new ProductsController(
            new ProductRepository(db),
            new FakeFileStorage(),
            db,
            IdentityServices.Value.GetRequiredService<UserManager<AppUser>>(),
            new AuditLogger(db, accessor));
        var actionContext = new ActionContext(http, new RouteData(), new ActionDescriptor());
        controller.ControllerContext = new ControllerContext { HttpContext = http };
        controller.TempData = new TempDataDictionary(http, new DummyTempDataProvider());
        controller.Url = new SimpleUrlHelper(actionContext);
        return controller;
    }

    private static Task InstallAuditFailureTriggerAsync(AppDbContext db)
        => db.Database.ExecuteSqlRawAsync(
            "CREATE TRIGGER fail_audit_insert BEFORE INSERT ON AuditLogs " +
            "BEGIN SELECT RAISE(ABORT, 'forced audit failure'); END;");

    private static AppUser NewUser(string id, string email, string fullName) => new()
    {
        Id = id,
        UserName = email,
        NormalizedUserName = email.ToUpperInvariant(),
        Email = email,
        NormalizedEmail = email.ToUpperInvariant(),
        EmailConfirmed = true,
        FullName = fullName,
        SecurityStamp = Guid.NewGuid().ToString("N"),
        ConcurrencyStamp = Guid.NewGuid().ToString("N")
    };

    private static Order NewOrder(string? userId, OrderStatus status, PaymentMethod method = PaymentMethod.COD) => new()
    {
        UserId = userId,
        Status = status,
        PaymentMethod = method,
        PaymentStatus = PaymentStatus.Unpaid,
        Total = 100_000,
        DiscountedTotal = 100_000,
        ShippingName = "Khách ADMIN013",
        ShippingAddress = "123 Test Street",
        ShippingPhone = "0901234567",
        OrderDate = DateTime.UtcNow
    };

    // =========================================================================
    // Root contract: AuditLogger must not SaveChanges pending business changes.
    // =========================================================================

    [Fact]
    public async Task AuditLogger_LogAsync_StagesAuditWithoutFlushingPendingBusinessChanges()
    {
        var dbPath = NewDbPath();
        try
        {
            await using var db = new AppDbContext(SqliteOptions(dbPath));
            await db.Database.MigrateAsync();

            var http = BuildHttp("admin-admin013", "admin@admin013.test");
            var audit = new AuditLogger(db, new HttpContextAccessor { HttpContext = http });

            var product = new Product { Name = "ADMIN013 Pending", Price = 1_000_000, Stock = 1 };
            db.Products.Add(product);

            await audit.LogAsync("Update", "Product", "999", new { Price = 1_000_000 },
                new { Price = 1_200_000 }, "admin-admin013", "admin@admin013.test");

            // The audit logger must only stage the AuditLog; the shared DbContext still has
            // pending business changes and nothing has been committed to the database yet.
            Assert.Equal(EntityState.Added, db.Entry(product).State);
            await using (var before = new AppDbContext(SqliteOptions(dbPath)))
            {
                Assert.Equal(0, await before.Products.AsNoTracking()
                    .CountAsync(p => p.Name == "ADMIN013 Pending"));
                Assert.Equal(0, await before.AuditLogs.AsNoTracking().CountAsync());
            }

            // The caller's single SaveChanges/commit persists both atomically.
            await db.SaveChangesAsync();
            await using var after = new AppDbContext(SqliteOptions(dbPath));
            Assert.Equal(1, await after.Products.AsNoTracking().CountAsync(p => p.Name == "ADMIN013 Pending"));
            var log = await after.AuditLogs.AsNoTracking().SingleAsync();
            Assert.Equal("Update", log.Action);
            Assert.Equal("Product", log.EntityName);
            Assert.Equal("999", log.EntityId);
            Assert.Equal("admin-admin013", log.UserId);
            Assert.Equal("admin@admin013.test", log.UserName);
            Assert.Equal("203.0.113.13", log.IpAddress);
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    // =========================================================================
    // Inventory: Adjust / CancelPO / CreatePO rollback removes audit + business.
    // =========================================================================

    [Fact]
    public async Task Inventory_Adjust_AuditInsertFails_RollsBackStockAndStockLog()
    {
        var dbPath = NewDbPath();
        try
        {
            int productId;
            await using (var seed = new AppDbContext(SqliteOptions(dbPath)))
            {
                await seed.Database.MigrateAsync();
                var product = new Product { Name = "ADMIN013 Adjust", Price = 1_000_000, Stock = 10 };
                seed.Products.Add(product);
                await seed.SaveChangesAsync();
                productId = product.Id;
            }

            await using (var db = new AppDbContext(SqliteOptions(dbPath)))
            {
                await InstallAuditFailureTriggerAsync(db);
                var http = BuildHttp("admin-admin013", "admin@admin013.test");
                var controller = BuildInventoryController(db, http);
                var ex = await Record.ExceptionAsync(
                    async () => { await controller.Adjust(productId, 0, 7, "Kiểm kê ADMIN013"); });
                Assert.NotNull(ex);
            }

            await using var verify = new AppDbContext(SqliteOptions(dbPath));
            Assert.Equal(10, (await verify.Products.AsNoTracking().SingleAsync(p => p.Id == productId)).Stock);
            Assert.Equal(0, await verify.StockLogs.AsNoTracking().CountAsync());
            Assert.Equal(0, await verify.AuditLogs.AsNoTracking().CountAsync());
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    [Fact]
    public async Task Inventory_CancelPO_AuditInsertFails_RollsBackDraftStatus()
    {
        var dbPath = NewDbPath();
        try
        {
            int poId;
            await using (var seed = new AppDbContext(SqliteOptions(dbPath)))
            {
                await seed.Database.MigrateAsync();
                var po = new PurchaseOrder { SupplierName = "NCC ADMIN013", Status = PurchaseOrderStatus.Draft };
                seed.PurchaseOrders.Add(po);
                await seed.SaveChangesAsync();
                poId = po.Id;
            }

            await using (var db = new AppDbContext(SqliteOptions(dbPath)))
            {
                await InstallAuditFailureTriggerAsync(db);
                var http = BuildHttp("admin-admin013", "admin@admin013.test");
                var controller = BuildInventoryController(db, http);
                var ex = await Record.ExceptionAsync(async () => { await controller.CancelPO(poId); });
                Assert.NotNull(ex);
            }

            await using var verify = new AppDbContext(SqliteOptions(dbPath));
            Assert.Equal(PurchaseOrderStatus.Draft,
                (await verify.PurchaseOrders.AsNoTracking().SingleAsync(p => p.Id == poId)).Status);
            Assert.Equal(0, await verify.AuditLogs.AsNoTracking().CountAsync());
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    [Fact]
    public async Task Inventory_CreatePO_AuditInsertFails_RollsBackPurchaseOrder()
    {
        var dbPath = NewDbPath();
        try
        {
            int productId;
            await using (var seed = new AppDbContext(SqliteOptions(dbPath)))
            {
                await seed.Database.MigrateAsync();
                var product = new Product { Name = "ADMIN013 CreatePO", Price = 1_000_000, Stock = 0 };
                seed.Products.Add(product);
                await seed.SaveChangesAsync();
                productId = product.Id;
            }

            await using (var db = new AppDbContext(SqliteOptions(dbPath)))
            {
                await InstallAuditFailureTriggerAsync(db);
                var http = BuildHttp("admin-admin013", "admin@admin013.test");
                var controller = BuildInventoryController(db, http);
                var ex = await Record.ExceptionAsync(async () =>
                {
                    await controller.CreatePO("NCC ADMIN013", "test", new List<int> { productId },
                        new List<int> { 0 }, new List<int> { 2 }, new List<long> { 100_000 });
                });
                Assert.NotNull(ex);
            }

            await using var verify = new AppDbContext(SqliteOptions(dbPath));
            Assert.Equal(0, await verify.PurchaseOrders.AsNoTracking().CountAsync());
            Assert.Equal(0, await verify.AuditLogs.AsNoTracking().CountAsync());
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    [Fact]
    public async Task Inventory_CreatePO_Success_PersistsAuditWithGeneratedPurchaseOrderId()
    {
        var dbPath = NewDbPath();
        try
        {
            int productId;
            await using (var seed = new AppDbContext(SqliteOptions(dbPath)))
            {
                await seed.Database.MigrateAsync();
                var product = new Product { Name = "ADMIN013 CreatePO Success", Price = 1_000_000, Stock = 0 };
                seed.Products.Add(product);
                await seed.SaveChangesAsync();
                productId = product.Id;
            }

            var beforeUtc = DateTime.UtcNow.AddSeconds(-1);
            await using (var db = new AppDbContext(SqliteOptions(dbPath)))
            {
                var http = BuildHttp("admin-admin013", "admin@admin013.test", "198.51.100.16");
                var controller = BuildInventoryController(db, http);
                await controller.CreatePO("NCC ADMIN013 Success", "test", new List<int> { productId },
                    new List<int> { 0 }, new List<int> { 2 }, new List<long> { 100_000 });
                Assert.Null(controller.TempData["Error"]);
                Assert.NotNull(controller.TempData["Success"]);
            }
            var afterUtc = DateTime.UtcNow.AddSeconds(1);

            await using var verify = new AppDbContext(SqliteOptions(dbPath));
            var po = await verify.PurchaseOrders.AsNoTracking().SingleAsync();
            Assert.Equal(2, po.TotalQty);
            var audit = await verify.AuditLogs.AsNoTracking().SingleAsync();
            Assert.Equal("Create", audit.Action);
            Assert.Equal("PurchaseOrder", audit.EntityName);
            Assert.Equal(po.Id.ToString(), audit.EntityId);
            Assert.NotEqual("0", audit.EntityId);
            Assert.Equal("admin-admin013", audit.UserId);
            Assert.Equal("admin@admin013.test", audit.UserName);
            Assert.Equal("198.51.100.16", audit.IpAddress);
            Assert.InRange(audit.Timestamp, beforeUtc, afterUtc);
            using var doc = JsonDocument.Parse(audit.NewValuesJson!);
            Assert.Equal("NCC ADMIN013 Success", doc.RootElement.GetProperty("SupplierName").GetString());
            Assert.Equal(2, doc.RootElement.GetProperty("TotalQty").GetInt32());
            Assert.Equal(200_000, doc.RootElement.GetProperty("TotalCost").GetInt64());
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    // =========================================================================
    // Orders: UpdateStatus / ConfirmLegacyOnlinePayment rollback removes audit.
    // =========================================================================

    [Fact]
    public async Task Orders_UpdateStatus_AuditInsertFails_RollsBackStatusAndOrderLog()
    {
        var dbPath = NewDbPath();
        try
        {
            int orderId;
            await using (var seed = new AppDbContext(SqliteOptions(dbPath)))
            {
                await seed.Database.MigrateAsync();
                var order = NewOrder(null, OrderStatus.Pending, PaymentMethod.COD);
                seed.Orders.Add(order);
                await seed.SaveChangesAsync();
                orderId = order.Id;
            }

            await using (var db = new AppDbContext(SqliteOptions(dbPath)))
            {
                await InstallAuditFailureTriggerAsync(db);
                var http = BuildHttp("admin-admin013", "admin@admin013.test");
                var controller = BuildOrdersController(db, http);
                var ex = await Record.ExceptionAsync(async () =>
                {
                    await controller.UpdateStatus(orderId, OrderStatus.Confirmed);
                });
                Assert.True(ex is not null || controller.TempData["Error"] is not null,
                    "Audit insert failure must surface as an error, not silent success.");
                Assert.Null(controller.TempData["Success"]);
            }

            await using var verify = new AppDbContext(SqliteOptions(dbPath));
            Assert.Equal(OrderStatus.Pending,
                (await verify.Orders.AsNoTracking().SingleAsync(o => o.Id == orderId)).Status);
            Assert.Equal(0, await verify.OrderLogs.AsNoTracking().CountAsync(l => l.OrderId == orderId));
            Assert.Equal(0, await verify.AuditLogs.AsNoTracking().CountAsync());
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    [Fact]
    public async Task Orders_ConfirmLegacyOnlinePayment_AuditInsertFails_RollsBackPaymentAndOrderLog()
    {
        var dbPath = NewDbPath();
        try
        {
            int orderId;
            await using (var seed = new AppDbContext(SqliteOptions(dbPath)))
            {
                await seed.Database.MigrateAsync();
                var order = NewOrder(null, OrderStatus.Confirmed, PaymentMethod.BankTransfer);
                seed.Orders.Add(order);
                await seed.SaveChangesAsync();
                orderId = order.Id;
            }

            await using (var db = new AppDbContext(SqliteOptions(dbPath)))
            {
                await InstallAuditFailureTriggerAsync(db);
                var http = BuildHttp("admin-admin013", "admin@admin013.test");
                var controller = BuildOrdersController(db, http);
                var ex = await Record.ExceptionAsync(async () =>
                {
                    await controller.ConfirmLegacyOnlinePayment(orderId, "BANK-REF-ADMIN013");
                });
                Assert.True(ex is not null || controller.TempData["Error"] is not null,
                    "Audit insert failure must surface as an error, not silent success.");
                Assert.Null(controller.TempData["Success"]);
            }

            await using var verify = new AppDbContext(SqliteOptions(dbPath));
            var orderAfter = await verify.Orders.AsNoTracking().SingleAsync(o => o.Id == orderId);
            Assert.Equal(PaymentStatus.Unpaid, orderAfter.PaymentStatus);
            Assert.Null(orderAfter.ProviderTransactionId);
            Assert.Null(orderAfter.PaidAtUtc);
            Assert.Equal(0, await verify.OrderLogs.AsNoTracking().CountAsync(l => l.OrderId == orderId));
            Assert.Equal(0, await verify.AuditLogs.AsNoTracking().CountAsync());
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    // =========================================================================
    // Returns: Reject / Complete rollback removes audit + business mutation.
    // =========================================================================

    [Fact]
    public async Task Returns_Reject_AuditInsertFails_RollsBackPendingStatus()
    {
        var dbPath = NewDbPath();
        try
        {
            int requestId;
            await using (var seed = new AppDbContext(SqliteOptions(dbPath)))
            {
                await seed.Database.MigrateAsync();
                var buyer = NewUser("buyer-admin013", "buyer@admin013.test", "Buyer ADMIN013");
                seed.Users.Add(buyer);
                var order = NewOrder(buyer.Id, OrderStatus.Delivered);
                seed.Orders.Add(order);
                await seed.SaveChangesAsync();
                var request = new ReturnRequest
                {
                    OrderId = order.Id,
                    UserId = buyer.Id,
                    ItemsJson = "[]",
                    Reason = "Lỗi ADMIN013",
                    Status = ReturnStatus.Pending
                };
                seed.ReturnRequests.Add(request);
                await seed.SaveChangesAsync();
                requestId = request.Id;
            }

            await using (var db = new AppDbContext(SqliteOptions(dbPath)))
            {
                await InstallAuditFailureTriggerAsync(db);
                var http = BuildHttp("admin-admin013", "admin@admin013.test");
                var controller = BuildReturnsController(db, http);
                var ex = await Record.ExceptionAsync(async () =>
                {
                    await controller.Reject(requestId, "Không đủ điều kiện ADMIN013");
                });
                Assert.NotNull(ex);
            }

            await using var verify = new AppDbContext(SqliteOptions(dbPath));
            var requestAfter = await verify.ReturnRequests.AsNoTracking().SingleAsync(r => r.Id == requestId);
            Assert.Equal(ReturnStatus.Pending, requestAfter.Status);
            Assert.Null(requestAfter.ResolvedAt);
            Assert.Equal(0, await verify.AuditLogs.AsNoTracking().CountAsync());
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    [Fact]
    public async Task Returns_Complete_AuditInsertFails_RollsBackApprovedStatusAndOrderLog()
    {
        var dbPath = NewDbPath();
        try
        {
            int requestId;
            await using (var seed = new AppDbContext(SqliteOptions(dbPath)))
            {
                await seed.Database.MigrateAsync();
                var buyer = NewUser("buyer-admin013", "buyer@admin013.test", "Buyer ADMIN013");
                seed.Users.Add(buyer);
                var order = NewOrder(buyer.Id, OrderStatus.Delivered);
                seed.Orders.Add(order);
                await seed.SaveChangesAsync();
                var request = new ReturnRequest
                {
                    OrderId = order.Id,
                    UserId = buyer.Id,
                    ItemsJson = "[]",
                    Reason = "Lỗi ADMIN013",
                    Status = ReturnStatus.Approved,
                    RefundAmount = 100_000,
                    ResolvedAt = DateTime.UtcNow,
                    ResolvedBy = "Admin ADMIN013"
                };
                seed.ReturnRequests.Add(request);
                await seed.SaveChangesAsync();
                requestId = request.Id;
            }

            await using (var db = new AppDbContext(SqliteOptions(dbPath)))
            {
                await InstallAuditFailureTriggerAsync(db);
                var http = BuildHttp("admin-admin013", "admin@admin013.test");
                var controller = BuildReturnsController(db, http);
                var ex = await Record.ExceptionAsync(async () => { await controller.Complete(requestId); });
                Assert.True(ex is not null || controller.TempData["Error"] is not null,
                    "Audit insert failure must surface as an error, not silent success.");
                Assert.Null(controller.TempData["Success"]);
            }

            await using var verify = new AppDbContext(SqliteOptions(dbPath));
            Assert.Equal(ReturnStatus.Approved,
                (await verify.ReturnRequests.AsNoTracking().SingleAsync(r => r.Id == requestId)).Status);
            Assert.Equal(0, await verify.OrderLogs.AsNoTracking().CountAsync());
            Assert.Equal(0, await verify.AuditLogs.AsNoTracking().CountAsync());
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    // =========================================================================
    // Products: Edit audit failure rolls back the product update.
    // =========================================================================

    [Fact]
    public async Task Products_Edit_AuditInsertFails_RollsBackProductUpdate()
    {
        var dbPath = NewDbPath();
        try
        {
            int productId;
            string stamp;
            await using (var seed = new AppDbContext(SqliteOptions(dbPath)))
            {
                await seed.Database.MigrateAsync();
                var product = new Product { Name = "ADMIN013 Old Name", Price = 1_000_000, Stock = 5 };
                seed.Products.Add(product);
                await seed.SaveChangesAsync();
                productId = product.Id;
                stamp = product.ConcurrencyStamp;
            }

            await using (var db = new AppDbContext(SqliteOptions(dbPath)))
            {
                await InstallAuditFailureTriggerAsync(db);
                var http = BuildHttp("admin-admin013", "admin@admin013.test");
                var controller = BuildProductsController(db, http);
                var model = new Product
                {
                    Id = productId,
                    Name = "ADMIN013 New Name",
                    Price = 1_200_000,
                    Stock = 5,
                    ConcurrencyStamp = stamp,
                    Variants = new List<ProductVariant>()
                };
                var ex = await Record.ExceptionAsync(async () =>
                {
                    await controller.Edit(productId, model, null, null);
                });
                Assert.NotNull(ex);
            }

            await using var verify = new AppDbContext(SqliteOptions(dbPath));
            var productAfter = await verify.Products.AsNoTracking().SingleAsync(p => p.Id == productId);
            Assert.Equal("ADMIN013 Old Name", productAfter.Name);
            Assert.Equal(1_000_000, productAfter.Price);
            Assert.Equal(0, await verify.AuditLogs.AsNoTracking().CountAsync());
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    // =========================================================================
    // Commit persistence: audit row saved atomically with actor/IP/timestamp/JSON.
    // =========================================================================

    [Fact]
    public async Task Inventory_Adjust_Success_PersistsStockAndAuditWithActorIpTimestamp()
    {
        var dbPath = NewDbPath();
        try
        {
            int productId;
            await using (var seed = new AppDbContext(SqliteOptions(dbPath)))
            {
                await seed.Database.MigrateAsync();
                var product = new Product { Name = "ADMIN013 Adjust Success", Price = 1_000_000, Stock = 10 };
                seed.Products.Add(product);
                await seed.SaveChangesAsync();
                productId = product.Id;
            }

            var beforeUtc = DateTime.UtcNow.AddSeconds(-1);
            await using (var db = new AppDbContext(SqliteOptions(dbPath)))
            {
                var http = BuildHttp("admin-admin013", "admin@admin013.test", "198.51.100.13");
                var controller = BuildInventoryController(db, http);
                await controller.Adjust(productId, 0, 8, "Kiểm kê ADMIN013");
                Assert.Null(controller.TempData["Error"]);
            }
            var afterUtc = DateTime.UtcNow.AddSeconds(1);

            await using var verify = new AppDbContext(SqliteOptions(dbPath));
            Assert.Equal(8, (await verify.Products.AsNoTracking().SingleAsync(p => p.Id == productId)).Stock);
            var stockLog = await verify.StockLogs.AsNoTracking().SingleAsync(l => l.ProductId == productId);
            Assert.Equal(StockChangeType.Adjust, stockLog.Type);
            var audit = await verify.AuditLogs.AsNoTracking().SingleAsync();
            Assert.Equal("Update", audit.Action);
            Assert.Equal("Product", audit.EntityName);
            Assert.Equal(productId.ToString(), audit.EntityId);
            Assert.Equal("admin-admin013", audit.UserId);
            Assert.Equal("admin@admin013.test", audit.UserName);
            Assert.Equal("198.51.100.13", audit.IpAddress);
            Assert.InRange(audit.Timestamp, beforeUtc, afterUtc);
            using var doc = JsonDocument.Parse(audit.NewValuesJson!);
            Assert.Equal(8, doc.RootElement.GetProperty("NewStock").GetInt32());
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    [Fact]
    public async Task Products_Edit_Success_PersistsProductUpdateAndAudit()
    {
        var dbPath = NewDbPath();
        try
        {
            int productId;
            string stamp;
            await using (var seed = new AppDbContext(SqliteOptions(dbPath)))
            {
                await seed.Database.MigrateAsync();
                var product = new Product { Name = "ADMIN013 Edit Old", Price = 1_000_000, Stock = 5 };
                seed.Products.Add(product);
                await seed.SaveChangesAsync();
                productId = product.Id;
                stamp = product.ConcurrencyStamp;
            }

            await using (var db = new AppDbContext(SqliteOptions(dbPath)))
            {
                var http = BuildHttp("admin-admin013", "admin@admin013.test", "198.51.100.14");
                var controller = BuildProductsController(db, http);
                var model = new Product
                {
                    Id = productId,
                    Name = "ADMIN013 Edit New",
                    Price = 1_200_000,
                    Stock = 5,
                    ConcurrencyStamp = stamp,
                    Variants = new List<ProductVariant>()
                };
                var result = await controller.Edit(productId, model, null, null);
                Assert.IsType<RedirectToActionResult>(result);
                Assert.Null(controller.TempData["Error"]);
            }

            await using var verify = new AppDbContext(SqliteOptions(dbPath));
            var productAfter = await verify.Products.AsNoTracking().SingleAsync(p => p.Id == productId);
            Assert.Equal("ADMIN013 Edit New", productAfter.Name);
            Assert.Equal(1_200_000, productAfter.Price);
            var audit = await verify.AuditLogs.AsNoTracking().SingleAsync();
            Assert.Equal("Update", audit.Action);
            Assert.Equal("Product", audit.EntityName);
            Assert.Equal(productId.ToString(), audit.EntityId);
            Assert.Equal("admin@admin013.test", audit.UserName);
            Assert.Equal("198.51.100.14", audit.IpAddress);
            using var oldDoc = JsonDocument.Parse(audit.OldValuesJson!);
            using var newDoc = JsonDocument.Parse(audit.NewValuesJson!);
            Assert.Equal(1_000_000, oldDoc.RootElement.GetProperty("Price").GetInt64());
            Assert.Equal(1_200_000, newDoc.RootElement.GetProperty("Price").GetInt64());
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    [Fact]
    public async Task Orders_UpdateStatus_Success_PersistsStatusOrderLogAndAudit()
    {
        var dbPath = NewDbPath();
        try
        {
            int orderId;
            await using (var seed = new AppDbContext(SqliteOptions(dbPath)))
            {
                await seed.Database.MigrateAsync();
                var order = NewOrder(null, OrderStatus.Pending, PaymentMethod.COD);
                seed.Orders.Add(order);
                await seed.SaveChangesAsync();
                orderId = order.Id;
            }

            await using (var db = new AppDbContext(SqliteOptions(dbPath)))
            {
                var http = BuildHttp("admin-admin013", "admin@admin013.test", "198.51.100.15");
                var controller = BuildOrdersController(db, http);
                await controller.UpdateStatus(orderId, OrderStatus.Confirmed);
                Assert.Null(controller.TempData["Error"]);
            }

            await using var verify = new AppDbContext(SqliteOptions(dbPath));
            Assert.Equal(OrderStatus.Confirmed,
                (await verify.Orders.AsNoTracking().SingleAsync(o => o.Id == orderId)).Status);
            var orderLog = await verify.OrderLogs.AsNoTracking().SingleAsync(l => l.OrderId == orderId);
            Assert.Equal(OrderStatus.Pending, orderLog.OldStatus);
            Assert.Equal(OrderStatus.Confirmed, orderLog.NewStatus);
            var audit = await verify.AuditLogs.AsNoTracking().SingleAsync();
            Assert.Equal("StatusChange", audit.Action);
            Assert.Equal("Order", audit.EntityName);
            Assert.Equal(orderId.ToString(), audit.EntityId);
            Assert.Equal("198.51.100.15", audit.IpAddress);
            using var doc = JsonDocument.Parse(audit.NewValuesJson!);
            Assert.Equal("Confirmed", doc.RootElement.GetProperty("Status").GetString());
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }
}

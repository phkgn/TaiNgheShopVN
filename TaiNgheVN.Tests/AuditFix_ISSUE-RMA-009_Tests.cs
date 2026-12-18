using System.ComponentModel.DataAnnotations;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Web.Controllers;
using TaiNgheVN.Web.Services;
using AdminReturnsController = TaiNgheVN.Web.Areas.Admin.Controllers.ReturnsController;

namespace TaiNgheVN.Tests;

/// <summary>
/// Regression tests for ISSUE-RMA-009: ReturnRequest.Reason and AdminNote are configured
/// with max length 500 in Core/EF, but controllers only enforced min-length/whitespace
/// and the Razor inputs lacked maxlength. SQLite TEXT does not enforce the annotation.
/// These tests pin the shared 500-char contract across entity validation, EF model,
/// controller boundaries (500 accepted / 501 rejected) and views, using real
/// MigrateAsync() databases (never EnsureCreated).
/// </summary>
public class AuditFix_RMA009_Tests
{
    private const int ExpectedMaxLength = 500;

    private sealed class DummyTempDataProvider : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }

    private sealed record ReturnLineDto(int OrderItemId, int Quantity);

    private sealed record SeededOrder(
        int OrderId,
        int ItemId,
        string BuyerId,
        string AdminId,
        int ProductId,
        int InitialStock);

    private static DbContextOptions<AppDbContext> SqliteOptions(string dbPath)
        => new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={dbPath};Default Timeout=30")
            .Options;

    private static string NewDbPath()
        => Path.Combine(Path.GetTempPath(), $"tainghevn-rma009-{Guid.NewGuid():N}.db");

    private static void DeleteDb(string dbPath)
    {
        SqliteConnection.ClearAllPools();
        foreach (var suffix in new[] { "", "-shm", "-wal" })
        {
            var file = dbPath + suffix;
            if (File.Exists(file)) File.Delete(file);
        }
    }

    private static AppUser NewUser(string fullName, string email, int points = 0) => new()
    {
        Id = Guid.NewGuid().ToString("N"),
        UserName = email,
        NormalizedUserName = email.ToUpperInvariant(),
        Email = email,
        NormalizedEmail = email.ToUpperInvariant(),
        EmailConfirmed = true,
        FullName = fullName,
        MembershipPoints = points,
        SecurityStamp = Guid.NewGuid().ToString("N"),
        ConcurrencyStamp = Guid.NewGuid().ToString("N")
    };

    private static async Task<SeededOrder> SeedDeliveredOrderAsync(
        string dbPath,
        int orderedQty = 2,
        int initialStock = 5)
    {
        await using var db = new AppDbContext(SqliteOptions(dbPath));
        await db.Database.MigrateAsync();

        var admin = NewUser("Admin RMA009", $"admin-{Guid.NewGuid():N}@rma009.test");
        var buyer = NewUser("Buyer RMA009", $"buyer-{Guid.NewGuid():N}@rma009.test");
        db.Users.AddRange(admin, buyer);

        var product = new Product
        {
            Name = "RMA009 Headphone",
            Price = 1_000_000,
            Stock = initialStock
        };
        db.Products.Add(product);
        await db.SaveChangesAsync();

        var order = new Order
        {
            UserId = buyer.Id,
            Status = OrderStatus.Delivered,
            Total = orderedQty * 1_000_000L,
            DiscountedTotal = orderedQty * 1_000_000L,
            ShippingFee = 0,
            PointsEarned = 0,
            ShippingName = "Buyer RMA009",
            ShippingAddress = "123 Test Street",
            ShippingPhone = "0901234567",
            OrderDate = DateTime.UtcNow.AddHours(-1)
        };
        var item = new OrderItem
        {
            Product = product,
            ProductId = product.Id,
            Quantity = orderedQty,
            UnitPrice = 1_000_000
        };
        order.OrderItems.Add(item);
        db.Orders.Add(order);
        await db.SaveChangesAsync();

        return new SeededOrder(order.Id, item.Id, buyer.Id, admin.Id, product.Id, initialStock);
    }

    private static async Task<int> AddReturnRequestAsync(
        string dbPath,
        SeededOrder seeded,
        int quantity = 1,
        string? adminNote = null)
    {
        await using var db = new AppDbContext(SqliteOptions(dbPath));
        var request = new ReturnRequest
        {
            OrderId = seeded.OrderId,
            UserId = seeded.BuyerId,
            ItemsJson = JsonSerializer.Serialize(
                new List<ReturnLineDto> { new(seeded.ItemId, quantity) }),
            Reason = "Sản phẩm bị lỗi khi nhận hàng.",
            AdminNote = adminNote,
            Status = ReturnStatus.Pending,
            RequestedAt = DateTime.UtcNow.AddMinutes(-5)
        };
        db.ReturnRequests.Add(request);
        await db.SaveChangesAsync();
        return request.Id;
    }

    private static UserManager<AppUser> CreateUserManager(AppDbContext db)
    {
        var store = new UserStore<AppUser, IdentityRole, AppDbContext>(db);
        return new UserManager<AppUser>(
            store,
            Options.Create(new IdentityOptions()),
            new PasswordHasher<AppUser>(),
            Array.Empty<IUserValidator<AppUser>>(),
            Array.Empty<IPasswordValidator<AppUser>>(),
            new UpperInvariantLookupNormalizer(),
            new IdentityErrorDescriber(),
            new ServiceCollection().BuildServiceProvider(),
            NullLogger<UserManager<AppUser>>.Instance);
    }

    private static ReturnsController BuildCustomerController(AppDbContext db, string buyerId)
    {
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.NameIdentifier, buyerId),
                new Claim(ClaimTypes.Name, "buyer@rma009.test")
            }, "TestAuth"))
        };
        return new ReturnsController(db, CreateUserManager(db))
        {
            ControllerContext = new ControllerContext { HttpContext = http },
            TempData = new TempDataDictionary(http, new DummyTempDataProvider())
        };
    }

    private static AdminReturnsController BuildAdminController(AppDbContext db, string adminId)
    {
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.NameIdentifier, adminId),
                new Claim(ClaimTypes.Name, "admin@rma009.test"),
                new Claim(ClaimTypes.Role, "Admin")
            }, "TestAuth"))
        };
        return new AdminReturnsController(
            db,
            new StockService(db),
            new AuditLogger(db, new HttpContextAccessor { HttpContext = http }))
        {
            ControllerContext = new ControllerContext { HttpContext = http },
            TempData = new TempDataDictionary(http, new DummyTempDataProvider())
        };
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

    // -------------------------------------------------------------------------
    // Shared contract: entity constant + DataAnnotations + EF model + Razor inputs
    // must all agree on 500.
    // -------------------------------------------------------------------------
    [Fact]
    public async Task AllLayers_ShareReturnRequestMaxLength500_AndViewsDeclareMaxlength()
    {
        var reasonConstant = typeof(ReturnRequest).GetField(
            "ReasonMaxLength", BindingFlags.Public | BindingFlags.Static | BindingFlags.FlattenHierarchy);
        Assert.NotNull(reasonConstant);
        Assert.True(reasonConstant!.IsLiteral, "ReturnRequest.ReasonMaxLength must be a compile-time const.");
        Assert.Equal(ExpectedMaxLength, reasonConstant.GetRawConstantValue());

        var adminNoteConstant = typeof(ReturnRequest).GetField(
            "AdminNoteMaxLength", BindingFlags.Public | BindingFlags.Static | BindingFlags.FlattenHierarchy);
        Assert.NotNull(adminNoteConstant);
        Assert.True(adminNoteConstant!.IsLiteral, "ReturnRequest.AdminNoteMaxLength must be a compile-time const.");
        Assert.Equal(ExpectedMaxLength, adminNoteConstant.GetRawConstantValue());

        var reasonLength = typeof(ReturnRequest)
            .GetProperty(nameof(ReturnRequest.Reason))!
            .GetCustomAttribute<StringLengthAttribute>();
        Assert.NotNull(reasonLength);
        Assert.Equal(ExpectedMaxLength, reasonLength!.MaximumLength);
        Assert.False(string.IsNullOrWhiteSpace(reasonLength.ErrorMessage));
        Assert.Contains("500", reasonLength.ErrorMessage);

        var adminNoteLength = typeof(ReturnRequest)
            .GetProperty(nameof(ReturnRequest.AdminNote))!
            .GetCustomAttribute<StringLengthAttribute>();
        Assert.NotNull(adminNoteLength);
        Assert.Equal(ExpectedMaxLength, adminNoteLength!.MaximumLength);
        Assert.False(string.IsNullOrWhiteSpace(adminNoteLength.ErrorMessage));
        Assert.Contains("500", adminNoteLength.ErrorMessage);

        await using (var db = new AppDbContext(SqliteOptions(NewDbPath())))
        {
            var entityType = db.Model.FindEntityType(typeof(ReturnRequest))!;
            Assert.Equal(ExpectedMaxLength, entityType.FindProperty(nameof(ReturnRequest.Reason))!.GetMaxLength());
            Assert.Equal(ExpectedMaxLength, entityType.FindProperty(nameof(ReturnRequest.AdminNote))!.GetMaxLength());
        }

        var createView = File.ReadAllText(ResolveRepoFile("TaiNgheVN.Web", "Views", "Returns", "Create.cshtml"));
        var reasonTag = Regex.Match(
            createView,
            "<textarea\\b[^>]*name=\"reason\"[^>]*>",
            RegexOptions.Singleline | RegexOptions.IgnoreCase);
        Assert.True(reasonTag.Success, "Returns/Create must render the reason textarea.");
        var reasonMax = Regex.Match(reasonTag.Value, "maxlength=\"([^\"]+)\"", RegexOptions.IgnoreCase);
        Assert.True(reasonMax.Success, "Reason textarea must declare maxlength.");
        Assert.True(
            reasonMax.Groups[1].Value == ExpectedMaxLength.ToString() ||
            reasonMax.Groups[1].Value == "@ReturnRequest.ReasonMaxLength",
            $"Reason maxlength must resolve to {ExpectedMaxLength}, got '{reasonMax.Groups[1].Value}'.");

        var detailsView = File.ReadAllText(
            ResolveRepoFile("TaiNgheVN.Web", "Areas", "Admin", "Views", "Returns", "Details.cshtml"));
        foreach (var id in new[] { "approveNote", "rejectNote" })
        {
            var inputTag = Regex.Match(
                detailsView,
                $"<input\\b[^>]*id=\"{id}\"[^>]*>",
                RegexOptions.Singleline | RegexOptions.IgnoreCase);
            Assert.True(inputTag.Success, $"Admin Returns/Details must render #{id}.");
            var max = Regex.Match(inputTag.Value, "maxlength=\"([^\"]+)\"", RegexOptions.IgnoreCase);
            Assert.True(max.Success, $"Admin input #{id} must declare maxlength.");
            Assert.True(
                max.Groups[1].Value == ExpectedMaxLength.ToString() ||
                max.Groups[1].Value == "@ReturnRequest.AdminNoteMaxLength",
                $"Admin input #{id} maxlength must resolve to {ExpectedMaxLength}, got '{max.Groups[1].Value}'.");
        }
    }

    // -------------------------------------------------------------------------
    // Customer POST Create: 500 chars accepted, 501 rejected with clear
    // Vietnamese error and no persisted row.
    // -------------------------------------------------------------------------
    [Theory]
    [InlineData(500, true)]
    [InlineData(501, false)]
    public async Task CreateReason_EnforcesMaxLength_AtBoundary(int length, bool shouldAccept)
    {
        var dbPath = NewDbPath();
        try
        {
            var seeded = await SeedDeliveredOrderAsync(dbPath);
            var reason = new string('a', length);
            Assert.Equal(length, reason.Length);

            await using (var db = new AppDbContext(SqliteOptions(dbPath)))
            {
                var controller = BuildCustomerController(db, seeded.BuyerId);
                var result = await controller.Create(
                    seeded.OrderId,
                    new Dictionary<int, int> { [seeded.ItemId] = 1 },
                    reason,
                    $"idem-rma009-create-{length}");

                var redirect = Assert.IsType<RedirectToActionResult>(result);
                if (shouldAccept)
                {
                    Assert.Null(controller.TempData["Error"]);
                    Assert.False(string.IsNullOrWhiteSpace(controller.TempData["Success"] as string));
                    Assert.Equal(nameof(ReturnsController.Index), redirect.ActionName);
                }
                else
                {
                    var error = Assert.IsType<string>(controller.TempData["Error"]);
                    Assert.Contains("500", error);
                    Assert.Contains("tối đa", error);
                    Assert.Null(controller.TempData["Success"]);
                    Assert.Equal(nameof(ReturnsController.Create), redirect.ActionName);
                    Assert.True(controller.ModelState.ContainsKey("reason"));
                    Assert.Contains(controller.ModelState["reason"]!.Errors,
                        e => (e.ErrorMessage ?? string.Empty).Contains("500"));
                }
            }

            await using (var verify = new AppDbContext(SqliteOptions(dbPath)))
            {
                var requests = await verify.ReturnRequests.AsNoTracking()
                    .Where(r => r.OrderId == seeded.OrderId)
                    .ToListAsync();
                if (shouldAccept)
                {
                    var saved = Assert.Single(requests);
                    Assert.Equal(reason, saved.Reason);
                    Assert.Equal(length, saved.Reason.Length);
                    Assert.Equal(ReturnStatus.Pending, saved.Status);
                }
                else
                {
                    Assert.Empty(requests);
                }
            }
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    // -------------------------------------------------------------------------
    // Admin Approve: adminNote 500 accepted, 501 rejected before any
    // transaction/state/stock/audit mutation. Optional null/whitespace preserved.
    // -------------------------------------------------------------------------
    [Theory]
    [InlineData(500, true)]
    [InlineData(501, false)]
    public async Task ApproveAdminNote_EnforcesMaxLength_AtBoundary_WithoutMutationsOnReject(int length, bool shouldAccept)
    {
        var dbPath = NewDbPath();
        try
        {
            var seeded = await SeedDeliveredOrderAsync(dbPath, orderedQty: 2, initialStock: 5);
            var requestId = await AddReturnRequestAsync(dbPath, seeded, quantity: 1);
            var adminNote = new string('b', length);
            Assert.Equal(length, adminNote.Length);

            await using (var db = new AppDbContext(SqliteOptions(dbPath)))
            {
                var controller = BuildAdminController(db, seeded.AdminId);
                var result = await controller.Approve(requestId, adminNote);

                var redirect = Assert.IsType<RedirectToActionResult>(result);
                Assert.Equal(nameof(AdminReturnsController.Details), redirect.ActionName);
                Assert.Equal(requestId, redirect.RouteValues!["id"]);

                if (shouldAccept)
                {
                    Assert.Null(controller.TempData["Error"]);
                    Assert.False(string.IsNullOrWhiteSpace(controller.TempData["Success"] as string));
                }
                else
                {
                    var error = Assert.IsType<string>(controller.TempData["Error"]);
                    Assert.Contains("500", error);
                    Assert.Contains("tối đa", error);
                    Assert.Null(controller.TempData["Success"]);
                    Assert.True(controller.ModelState.ContainsKey("adminNote"));
                    Assert.Contains(controller.ModelState["adminNote"]!.Errors,
                        e => (e.ErrorMessage ?? string.Empty).Contains("500"));
                }
            }

            await using (var verify = new AppDbContext(SqliteOptions(dbPath)))
            {
                var request = await verify.ReturnRequests.AsNoTracking().FirstAsync(r => r.Id == requestId);
                var product = await verify.Products.AsNoTracking().FirstAsync(p => p.Id == seeded.ProductId);
                var order = await verify.Orders.AsNoTracking().FirstAsync(o => o.Id == seeded.OrderId);
                var auditLogs = await verify.AuditLogs.AsNoTracking()
                    .Where(l => l.EntityName == "ReturnRequest" && l.EntityId == requestId.ToString())
                    .ToListAsync();
                var stockLogs = await verify.StockLogs.AsNoTracking()
                    .Where(l => l.ReferenceId == $"Return#{requestId}")
                    .ToListAsync();
                var orderLogs = await verify.OrderLogs.AsNoTracking()
                    .Where(l => l.OrderId == seeded.OrderId)
                    .ToListAsync();

                if (shouldAccept)
                {
                    Assert.Equal(ReturnStatus.Approved, request.Status);
                    Assert.Equal(adminNote, request.AdminNote);
                    Assert.Equal(length, request.AdminNote!.Length);
                    Assert.NotNull(request.ResolvedAt);
                    Assert.True(request.RefundAmount > 0);
                    Assert.True(product.Stock > seeded.InitialStock);
                    Assert.Single(stockLogs);
                    Assert.Contains(auditLogs, l => l.Action == "Approve");
                }
                else
                {
                    Assert.Equal(ReturnStatus.Pending, request.Status);
                    Assert.Null(request.AdminNote);
                    Assert.Null(request.ResolvedAt);
                    Assert.Null(request.ResolvedBy);
                    Assert.Equal(0, request.RefundAmount);
                    Assert.Equal(seeded.InitialStock, product.Stock);
                    Assert.Equal(0, order.RefundedAmount);
                    Assert.Empty(stockLogs);
                    Assert.Empty(auditLogs);
                    Assert.Empty(orderLogs);
                }
            }
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    [Fact]
    public async Task ApproveAdminNote_NullOrWhitespace_RemainsOptional()
    {
        var dbPath = NewDbPath();
        try
        {
            var seeded = await SeedDeliveredOrderAsync(dbPath, orderedQty: 2, initialStock: 5);
            var firstId = await AddReturnRequestAsync(dbPath, seeded, quantity: 1);
            var secondId = await AddReturnRequestAsync(dbPath, seeded, quantity: 1);

            await using (var db = new AppDbContext(SqliteOptions(dbPath)))
            {
                var controller1 = BuildAdminController(db, seeded.AdminId);
                await controller1.Approve(firstId, null);
                Assert.Null(controller1.TempData["Error"]);
                Assert.False(string.IsNullOrWhiteSpace(controller1.TempData["Success"] as string));
            }
            await using (var db = new AppDbContext(SqliteOptions(dbPath)))
            {
                var controller2 = BuildAdminController(db, seeded.AdminId);
                await controller2.Approve(secondId, "   ");
                Assert.Null(controller2.TempData["Error"]);
                Assert.False(string.IsNullOrWhiteSpace(controller2.TempData["Success"] as string));
            }

            await using var verify = new AppDbContext(SqliteOptions(dbPath));
            var requests = await verify.ReturnRequests.AsNoTracking()
                .Where(r => r.Id == firstId || r.Id == secondId)
                .OrderBy(r => r.Id)
                .ToListAsync();
            Assert.All(requests, r => Assert.Equal(ReturnStatus.Approved, r.Status));
            Assert.Null(requests.Single(r => r.Id == firstId).AdminNote);
            Assert.Equal("   ", requests.Single(r => r.Id == secondId).AdminNote);
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    // -------------------------------------------------------------------------
    // Admin Reject: adminNote 500 accepted, 501 rejected with no state/audit
    // mutation; whitespace-only still rejected by the existing required guard.
    // -------------------------------------------------------------------------
    [Theory]
    [InlineData(500, true)]
    [InlineData(501, false)]
    public async Task RejectAdminNote_EnforcesMaxLength_AtBoundary_WithoutMutationsOnReject(int length, bool shouldAccept)
    {
        var dbPath = NewDbPath();
        try
        {
            var seeded = await SeedDeliveredOrderAsync(dbPath);
            var requestId = await AddReturnRequestAsync(dbPath, seeded);
            var adminNote = new string('c', length);
            Assert.Equal(length, adminNote.Length);

            await using (var db = new AppDbContext(SqliteOptions(dbPath)))
            {
                var controller = BuildAdminController(db, seeded.AdminId);
                var result = await controller.Reject(requestId, adminNote);

                var redirect = Assert.IsType<RedirectToActionResult>(result);
                Assert.Equal(nameof(AdminReturnsController.Details), redirect.ActionName);
                Assert.Equal(requestId, redirect.RouteValues!["id"]);

                if (shouldAccept)
                {
                    Assert.Null(controller.TempData["Error"]);
                    Assert.False(string.IsNullOrWhiteSpace(controller.TempData["Success"] as string));
                }
                else
                {
                    var error = Assert.IsType<string>(controller.TempData["Error"]);
                    Assert.Contains("500", error);
                    Assert.Contains("tối đa", error);
                    Assert.Null(controller.TempData["Success"]);
                    Assert.True(controller.ModelState.ContainsKey("adminNote"));
                    Assert.Contains(controller.ModelState["adminNote"]!.Errors,
                        e => (e.ErrorMessage ?? string.Empty).Contains("500"));
                }
            }

            await using (var verify = new AppDbContext(SqliteOptions(dbPath)))
            {
                var request = await verify.ReturnRequests.AsNoTracking().FirstAsync(r => r.Id == requestId);
                var auditLogs = await verify.AuditLogs.AsNoTracking()
                    .Where(l => l.EntityName == "ReturnRequest" && l.EntityId == requestId.ToString())
                    .ToListAsync();
                var stockLogs = await verify.StockLogs.AsNoTracking()
                    .Where(l => l.ReferenceId == $"Return#{requestId}")
                    .ToListAsync();

                if (shouldAccept)
                {
                    Assert.Equal(ReturnStatus.Rejected, request.Status);
                    Assert.Equal(adminNote, request.AdminNote);
                    Assert.Equal(length, request.AdminNote!.Length);
                    Assert.NotNull(request.ResolvedAt);
                    Assert.Contains(auditLogs, l => l.Action == "Reject");
                }
                else
                {
                    Assert.Equal(ReturnStatus.Pending, request.Status);
                    Assert.Null(request.AdminNote);
                    Assert.Null(request.ResolvedAt);
                    Assert.Null(request.ResolvedBy);
                    Assert.Empty(auditLogs);
                    Assert.Empty(stockLogs);
                }
            }
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    [Fact]
    public async Task RejectAdminNote_WhitespaceOnly_StillRejectedByRequiredGuard()
    {
        var dbPath = NewDbPath();
        try
        {
            var seeded = await SeedDeliveredOrderAsync(dbPath);
            var requestId = await AddReturnRequestAsync(dbPath, seeded);

            await using (var db = new AppDbContext(SqliteOptions(dbPath)))
            {
                var controller = BuildAdminController(db, seeded.AdminId);
                await controller.Reject(requestId, "   ");
                Assert.False(string.IsNullOrWhiteSpace(controller.TempData["Error"] as string));
                Assert.Null(controller.TempData["Success"]);
            }

            await using var verify = new AppDbContext(SqliteOptions(dbPath));
            var request = await verify.ReturnRequests.AsNoTracking().FirstAsync(r => r.Id == requestId);
            Assert.Equal(ReturnStatus.Pending, request.Status);
            Assert.Null(request.AdminNote);
            Assert.Empty(await verify.AuditLogs.AsNoTracking()
                .Where(l => l.EntityName == "ReturnRequest" && l.EntityId == requestId.ToString())
                .ToListAsync());
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }
}

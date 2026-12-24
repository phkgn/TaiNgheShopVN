using System.Reflection;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Web.Areas.Admin.Models;
using TaiNgheVN.Web.Services;
using AdminReturnsController = TaiNgheVN.Web.Areas.Admin.Controllers.ReturnsController;

namespace TaiNgheVN.Tests;

/// <summary>
/// Regression tests for ISSUE-RMA-005: Complete is an Admin-only privileged RMA action
/// (consistent with the Admin role matrix). Manager must not be offered the Complete
/// form or be authorized to complete a return, while Approve/Reject stay Admin+Manager.
/// </summary>
public class AuditFix_RMA005_Tests
{
    private sealed class DummyTempDataProvider : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }

    private sealed record SeededRequest(
        string AdminId,
        string ManagerId,
        string BuyerId,
        int RequestId);

    private static DbContextOptions<AppDbContext> SqliteOptions(string dbPath)
        => new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={dbPath};Default Timeout=30")
            .Options;

    private static string NewDbPath()
        => Path.Combine(Path.GetTempPath(), $"tainghevn-rma005-{Guid.NewGuid():N}.db");

    private static void DeleteDb(string dbPath)
    {
        SqliteConnection.ClearAllPools();
        if (File.Exists(dbPath)) File.Delete(dbPath);
    }

    private static AppUser NewUser(string fullName, string email) => new()
    {
        Id = Guid.NewGuid().ToString("N"),
        UserName = email,
        NormalizedUserName = email.ToUpperInvariant(),
        Email = email,
        NormalizedEmail = email.ToUpperInvariant(),
        EmailConfirmed = true,
        FullName = fullName,
        SecurityStamp = Guid.NewGuid().ToString("N"),
        ConcurrencyStamp = Guid.NewGuid().ToString("N")
    };

    private static async Task<SeededRequest> SeedApprovedRequestAsync(string dbPath)
    {
        await using var db = new AppDbContext(SqliteOptions(dbPath));
        await db.Database.MigrateAsync();

        var admin = NewUser("Admin RMA005", "admin@rma005.test");
        var manager = NewUser("Manager RMA005", "manager@rma005.test");
        var buyer = NewUser("Buyer RMA005", "buyer@rma005.test");
        db.Users.AddRange(admin, manager, buyer);

        var product = new Product { Name = "RMA005 Headphone", Price = 1_000_000, Stock = 5 };
        db.Products.Add(product);
        await db.SaveChangesAsync();

        var order = new Order
        {
            UserId = buyer.Id,
            Status = OrderStatus.Delivered,
            Total = 1_000_000,
            DiscountedTotal = 1_000_000,
            ShippingFee = 0,
            PointsEarned = 0,
            ShippingName = "Buyer RMA005",
            ShippingAddress = "123 Test Street",
            ShippingPhone = "0901234567",
            OrderDate = DateTime.UtcNow
        };
        order.OrderItems.Add(new OrderItem
        {
            Product = product,
            ProductId = product.Id,
            VariantId = null,
            Quantity = 1,
            UnitPrice = 1_000_000
        });
        db.Orders.Add(order);
        await db.SaveChangesAsync();

        var request = new ReturnRequest
        {
            OrderId = order.Id,
            UserId = buyer.Id,
            Items = new List<ReturnRequestItem>
            {
                new() { OrderItemId = order.OrderItems.First().Id, Quantity = 1 }
            },
            Reason = "Sản phẩm bị lỗi.",
            Status = ReturnStatus.Approved,
            RefundAmount = 1_000_000,
            ResolvedBy = "admin@rma005.test",
            ResolvedAt = DateTime.UtcNow
        };
        db.ReturnRequests.Add(request);
        await db.SaveChangesAsync();

        return new SeededRequest(admin.Id, manager.Id, buyer.Id, request.Id);
    }

    private static ClaimsPrincipal MakeUser(string userId, string userName, params string[] roles)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, userId),
            new(ClaimTypes.Name, userName)
        };
        claims.AddRange(roles.Select(r => new Claim(ClaimTypes.Role, r)));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "TestAuth"));
    }

    private static AdminReturnsController BuildController(
        AppDbContext db,
        string userId,
        string userName,
        params string[] roles)
    {
        var http = new DefaultHttpContext { User = MakeUser(userId, userName, roles) };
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
    // Core drift: Details must expose the effective role capability so the view
    // can hide the Complete form from Manager. Before the fix the view model has
    // no role-aware flag at all and renders Complete for every staff member.
    // -------------------------------------------------------------------------
    [Fact]
    public async Task Details_AsManager_OnApprovedRequest_CannotComplete_AsAdmin_CanComplete()
    {
        var dbPath = NewDbPath();
        try
        {
            var seeded = await SeedApprovedRequestAsync(dbPath);

            await using (var db = new AppDbContext(SqliteOptions(dbPath)))
            {
                var managerController = BuildController(db, seeded.ManagerId, "manager@rma005.test", "Manager");
                var managerResult = await managerController.Details(seeded.RequestId);
                var managerView = Assert.IsType<ViewResult>(managerResult);
                var managerModel = Assert.IsType<ReturnDetailsViewModel>(managerView.Model);

                var canCompleteProp = typeof(ReturnDetailsViewModel).GetProperty("CanComplete");
                Assert.NotNull(canCompleteProp);
                Assert.Equal(typeof(bool), canCompleteProp!.PropertyType);
                Assert.False((bool)canCompleteProp.GetValue(managerModel)!,
                    "Manager must not be offered the Admin-only Complete action.");

                var adminController = BuildController(db, seeded.AdminId, "admin@rma005.test", "Admin");
                var adminResult = await adminController.Details(seeded.RequestId);
                var adminView = Assert.IsType<ViewResult>(adminResult);
                var adminModel = Assert.IsType<ReturnDetailsViewModel>(adminView.Model);
                Assert.True((bool)canCompleteProp.GetValue(adminModel)!,
                    "Admin must be offered the Complete action on an Approved request.");
            }
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }

    // -------------------------------------------------------------------------
    // View contract: the Complete form must only render for Model.CanComplete and
    // non-Admin staff must get the "Chỉ Admin" note instead of a dead-end button.
    // -------------------------------------------------------------------------
    [Fact]
    public void DetailsView_CompleteForm_IsGatedByCanComplete_AndManagerSeesAdminOnlyNote()
    {
        var content = File.ReadAllText(ResolveRepoFile(
            "TaiNgheVN.Web", "Areas", "Admin", "Views", "Returns", "Details.cshtml"));

        var gateIndex = content.IndexOf("@if (Model.CanComplete)", StringComparison.Ordinal);
        Assert.True(gateIndex >= 0,
            "Details view must gate the Complete form on the server-computed CanComplete flag.");

        Assert.True(content[..gateIndex].IndexOf("asp-action=\"Complete\"", StringComparison.Ordinal) < 0,
            "Complete form must not be rendered before the CanComplete role gate.");

        var afterGate = content[gateIndex..];
        var formIndex = afterGate.IndexOf("asp-action=\"Complete\"", StringComparison.Ordinal);
        Assert.True(formIndex >= 0, "Admin must still get the Complete form inside the CanComplete branch.");

        var noteIndex = afterGate.IndexOf("Chỉ Admin", StringComparison.Ordinal);
        Assert.True(noteIndex > formIndex,
            "Non-Admin staff must see a 'Chỉ Admin' note in the else branch instead of the Complete button.");

        Assert.True(afterGate[formIndex..].IndexOf("@Html.AntiForgeryToken()", StringComparison.Ordinal) >= 0,
            "Complete form must keep its antiforgery token.");
    }

    // -------------------------------------------------------------------------
    // Effective authorization policy from controller + action attributes:
    // Complete must deny Manager and allow Admin; Approve/Reject allow both.
    // -------------------------------------------------------------------------
    [Fact]
    public async Task EffectiveAuthorizationPolicy_CompleteIsAdminOnly_ApproveAndRejectAllowManager()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAuthorization();
        await using var provider = services.BuildServiceProvider();
        var policyProvider = provider.GetRequiredService<IAuthorizationPolicyProvider>();
        var authorizationService = provider.GetRequiredService<IAuthorizationService>();

        async Task<bool> IsAllowedAsync(string actionName, params string[] roles)
        {
            var authorizeData = new List<IAuthorizeData>();
            authorizeData.AddRange(typeof(AdminReturnsController)
                .GetCustomAttributes<AuthorizeAttribute>(inherit: true));
            authorizeData.AddRange(typeof(AdminReturnsController)
                .GetMethod(actionName)!
                .GetCustomAttributes<AuthorizeAttribute>(inherit: true));

            var policy = await AuthorizationPolicy.CombineAsync(policyProvider, authorizeData);
            Assert.NotNull(policy);
            var user = MakeUser("user-1", $"{string.Join("-", roles)}@rma005.test", roles);
            var result = await authorizationService.AuthorizeAsync(user, resource: null, policy!);
            return result.Succeeded;
        }

        Assert.True(await IsAllowedAsync("Complete", "Admin"));
        Assert.False(await IsAllowedAsync("Complete", "Manager"));
        Assert.False(await IsAllowedAsync("Complete", "Customer"));

        Assert.True(await IsAllowedAsync("Approve", "Admin"));
        Assert.True(await IsAllowedAsync("Approve", "Manager"));
        Assert.False(await IsAllowedAsync("Approve", "Customer"));

        Assert.True(await IsAllowedAsync("Reject", "Admin"));
        Assert.True(await IsAllowedAsync("Reject", "Manager"));
        Assert.False(await IsAllowedAsync("Reject", "Customer"));
    }

    // -------------------------------------------------------------------------
    // Attribute contract: Complete remains POST + antiforgery + Admin-only;
    // Approve/Reject stay POST + antiforgery under the Admin,Manager controller.
    // -------------------------------------------------------------------------
    [Fact]
    public void ReturnsController_RoleAttributes_AreConsistentWithPolicy()
    {
        var classAuthorize = typeof(AdminReturnsController).GetCustomAttribute<AuthorizeAttribute>();
        Assert.NotNull(classAuthorize);
        var staffRoles = (classAuthorize!.Roles ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .OrderBy(r => r, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(new[] { "Admin", "Manager" }, staffRoles);

        var completeAuthorize = typeof(AdminReturnsController)
            .GetMethod(nameof(AdminReturnsController.Complete))!
            .GetCustomAttribute<AuthorizeAttribute>();
        Assert.NotNull(completeAuthorize);
        var completeRoles = (completeAuthorize!.Roles ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.Equal(new[] { "Admin" }, completeRoles);

        foreach (var actionName in new[] { "Approve", "Reject", "Complete" })
        {
            var method = typeof(AdminReturnsController).GetMethod(actionName);
            Assert.NotNull(method);
            Assert.NotNull(method!.GetCustomAttribute<HttpPostAttribute>());
            Assert.NotNull(method.GetCustomAttribute<ValidateAntiForgeryTokenAttribute>());
        }

        Assert.Null(typeof(AdminReturnsController)
            .GetMethod(nameof(AdminReturnsController.Approve))!
            .GetCustomAttribute<AuthorizeAttribute>());
        Assert.Null(typeof(AdminReturnsController)
            .GetMethod(nameof(AdminReturnsController.Reject))!
            .GetCustomAttribute<AuthorizeAttribute>());
    }

    // -------------------------------------------------------------------------
    // Behavior: Admin can close an Approved return (Approved -> Completed) and
    // the status change is audited.
    // -------------------------------------------------------------------------
    [Fact]
    public async Task Complete_AsAdmin_TransitionsApprovedToCompleted_AndAudits()
    {
        var dbPath = NewDbPath();
        try
        {
            var seeded = await SeedApprovedRequestAsync(dbPath);

            await using (var db = new AppDbContext(SqliteOptions(dbPath)))
            {
                var controller = BuildController(db, seeded.AdminId, "admin@rma005.test", "Admin");
                var result = await controller.Complete(seeded.RequestId);
                var redirect = Assert.IsType<RedirectToActionResult>(result);
                Assert.Equal("Details", redirect.ActionName);
                Assert.False(string.IsNullOrWhiteSpace(controller.TempData["Success"] as string));
            }

            await using var verify = new AppDbContext(SqliteOptions(dbPath));
            var request = await verify.ReturnRequests.AsNoTracking()
                .FirstAsync(r => r.Id == seeded.RequestId);
            Assert.Equal(ReturnStatus.Completed, request.Status);

            var audit = await verify.AuditLogs.AsNoTracking()
                .Where(a => a.Action == "Complete" &&
                            a.EntityName == "ReturnRequest" &&
                            a.EntityId == seeded.RequestId.ToString())
                .ToListAsync();
            Assert.Single(audit);
        }
        finally
        {
            DeleteDb(dbPath);
        }
    }
}

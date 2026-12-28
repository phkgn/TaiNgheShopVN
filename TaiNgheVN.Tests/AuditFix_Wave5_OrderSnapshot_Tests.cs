using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Infrastructure.Repositories;
using TaiNgheVN.Web.Controllers.Api;

namespace TaiNgheVN.Tests;

/// <summary>
/// Regression tests for Wave 5 E1: order screens/API must display the snapshotted
/// OrderItem.ProductName rather than the live Product.Name, falling back to
/// Product?.Name and finally "Sản phẩm" only when the snapshot is blank.
/// </summary>
public class AuditFix_Wave5_OrderSnapshot_Tests
{
    private sealed class TestEnv : IDisposable
    {
        public required SqliteConnection Connection { get; init; }
        public required ServiceProvider RootServices { get; init; }
        public required IServiceScope Scope { get; init; }
        public required AppDbContext Db { get; init; }

        public void Dispose()
        {
            Scope.Dispose();
            RootServices.Dispose();
            Connection.Dispose();
        }
    }

    private static async Task<TestEnv> CreateEnvAsync()
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<AppDbContext>(o => o.UseSqlite(connection));

        var root = services.BuildServiceProvider();
        var scope = root.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.Database.MigrateAsync();

        return new TestEnv
        {
            Connection = connection,
            RootServices = root,
            Scope = scope,
            Db = db
        };
    }

    private static async Task<AppUser> CreateUserAsync(TestEnv env, string email)
    {
        var user = new AppUser
        {
            Id = Guid.NewGuid().ToString("N"),
            UserName = email,
            NormalizedUserName = email.ToUpperInvariant(),
            Email = email,
            NormalizedEmail = email.ToUpperInvariant(),
            EmailConfirmed = true,
            FullName = "Wave5 Buyer",
            SecurityStamp = Guid.NewGuid().ToString("N"),
            ConcurrencyStamp = Guid.NewGuid().ToString("N")
        };
        env.Db.Users.Add(user);
        await env.Db.SaveChangesAsync();
        return user;
    }

    private static DefaultHttpContext CreateHttp(AppUser user)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, user.Id),
            new(ClaimTypes.Name, user.Email ?? user.UserName ?? "tester")
        };
        return new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(claims, "TestAuth"))
        };
    }

    private static OrdersApiController BuildApi(TestEnv env, AppUser user) =>
        new(new OrderRepository(env.Db), env.Db)
        {
            ControllerContext = new ControllerContext { HttpContext = CreateHttp(user) }
        };

    private static async Task<(Product Product, Order Order)> SeedOrderAsync(
        TestEnv env, AppUser user, string productName, string snapshotName)
    {
        var product = new Product { Name = productName, Price = 2_000_000, Stock = 10 };
        env.Db.Products.Add(product);
        await env.Db.SaveChangesAsync();

        var order = new Order
        {
            UserId = user.Id,
            OrderDate = DateTime.UtcNow,
            Total = 2_000_000,
            DiscountedTotal = 2_000_000,
            ShippingName = user.FullName ?? "Wave5 Buyer",
            ShippingAddress = "1 Test Street",
            ShippingPhone = "0901234567",
            Status = OrderStatus.Pending,
            PaymentMethod = PaymentMethod.COD
        };
        order.OrderItems.Add(new OrderItem
        {
            ProductId = product.Id,
            ProductName = snapshotName,
            Quantity = 1,
            UnitPrice = 2_000_000
        });
        env.Db.Orders.Add(order);
        await env.Db.SaveChangesAsync();
        return (product, order);
    }

    [Fact]
    public async Task OrdersApi_MineAndDetails_ReturnSnapshottedProductName_AfterProductRename()
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, "wave5-snapshot-api@test.local");
        var (product, order) = await SeedOrderAsync(env, user, "Original Name", "Original Name");

        product.Name = "Renamed Product";
        await env.Db.SaveChangesAsync();
        env.Db.ChangeTracker.Clear();

        var api = BuildApi(env, user);

        var mine = Assert.IsType<OkObjectResult>(await api.Mine());
        var mineDoc = JsonSerializer.SerializeToElement(mine.Value);
        var mineItem = Assert.Single(mineDoc.EnumerateArray());
        Assert.Equal("Original Name", mineItem.GetProperty("items")[0].GetProperty("name").GetString());
        Assert.DoesNotContain("Renamed Product", mineDoc.GetRawText());

        var details = Assert.IsType<OkObjectResult>(await api.Details(order.Id));
        var detailsDoc = JsonSerializer.SerializeToElement(details.Value);
        Assert.Equal("Original Name", detailsDoc.GetProperty("items")[0].GetProperty("name").GetString());
        Assert.DoesNotContain("Renamed Product", detailsDoc.GetRawText());
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task OrdersApi_MineAndDetails_FallBackToLiveProductName_WhenSnapshotBlank(string blankSnapshot)
    {
        using var env = await CreateEnvAsync();
        var user = await CreateUserAsync(env, "wave5-snapshot-blank@test.local");
        var (_, order) = await SeedOrderAsync(env, user, "Live Product", blankSnapshot);

        var api = BuildApi(env, user);

        var mine = Assert.IsType<OkObjectResult>(await api.Mine());
        var mineDoc = JsonSerializer.SerializeToElement(mine.Value);
        var mineItem = Assert.Single(mineDoc.EnumerateArray());
        Assert.Equal("Live Product", mineItem.GetProperty("items")[0].GetProperty("name").GetString());

        var details = Assert.IsType<OkObjectResult>(await api.Details(order.Id));
        var detailsDoc = JsonSerializer.SerializeToElement(details.Value);
        Assert.Equal("Live Product", detailsDoc.GetProperty("items")[0].GetProperty("name").GetString());
    }

    [Fact]
    public void OrdersApiController_Source_PrefersProductNameSnapshot_InBothProjections()
    {
        var source = File.ReadAllText(ResolveRepoFile(
            "TaiNgheVN.Web", "Controllers", "Api", "OrdersApiController.cs"));

        var matches = System.Text.RegularExpressions.Regex.Matches(
            source,
            @"name\s*=\s*!string\.IsNullOrWhiteSpace\(i\.ProductName\)\s*\?\s*i\.ProductName\s*:\s*\(i\.Product\?\.Name \?\? ""Sản phẩm""\)");
        Assert.Equal(2, matches.Count);
        Assert.DoesNotContain("name = i.Product?.Name", source);
    }

    [Fact]
    public void MyOrdersView_PrefersProductNameSnapshot_OverLiveProductName()
    {
        var view = File.ReadAllText(ResolveRepoFile(
            "TaiNgheVN.Web", "Views", "Account", "MyOrders.cshtml"));

        Assert.Contains("!string.IsNullOrWhiteSpace(item.ProductName)", view);
        Assert.Contains("? item.ProductName", view);
        Assert.Contains("(item.Product?.Name ?? \"Sản phẩm\")", view);
        Assert.Contains("@itemName", view);
        Assert.DoesNotContain("item.Product?.Name ?? \"N/A\"", view);
    }

    [Fact]
    public void ProfileView_PrefersProductNameSnapshot_OverLiveProductName()
    {
        var view = File.ReadAllText(ResolveRepoFile(
            "TaiNgheVN.Web", "Views", "Account", "Profile.cshtml"));

        Assert.Contains(
            "!string.IsNullOrWhiteSpace(oi.ProductName) ? oi.ProductName : (oi.Product?.Name ?? \"Sản phẩm\")",
            view);
        Assert.DoesNotContain("oi.Product?.Name ?? \"N/A\"", view);
    }

    private static string ResolveRepoFile(params string[] relativePath)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "TaiNgheVN.sln")))
                return Path.Combine(new[] { dir.FullName }.Concat(relativePath).ToArray());
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException(
            "Could not locate repository root (TaiNgheVN.sln) above " + AppContext.BaseDirectory);
    }
}

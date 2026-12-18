using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Infrastructure.Repositories;
using TaiNgheVN.Web.Controllers;

namespace TaiNgheVN.Tests;

/// <summary>
/// Regression tests for ISSUE-CATALOG-012: _ProductCard needs the product's Category and
/// approved Reviews to render category label and rating consistently. Related products
/// (GetRelatedAsync) and Wishlist/Index must load those navigations without pulling
/// unapproved reviews into the card query, while preserving wishlist ownership/order,
/// category fallback and DB-002 EffectiveStock/DisplayPrice semantics.
/// </summary>
public class AuditFix_ISSUE_CATALOG_012_Tests
{
    private sealed record Env(SqliteConnection Connection, string DbPath) : IAsyncDisposable
    {
        private DbContextOptions<AppDbContext> Options => new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(Connection)
            .Options;

        public AppDbContext NewContext() => new(Options);

        public async ValueTask DisposeAsync()
        {
            await Connection.DisposeAsync();
            if (File.Exists(DbPath)) File.Delete(DbPath);
        }
    }

    // DB-011 guard: use the real EF Core migration pipeline (never model-only setup) on a
    // real SQLite file, so separate DbContexts see persisted rows without shared tracking.
    private static async Task<Env> CreateEnvAsync()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"catalog012-{Guid.NewGuid():N}.db");
        var connection = new SqliteConnection($"DataSource={dbPath};Pooling=False");
        await connection.OpenAsync();
        var env = new Env(connection, dbPath);

        await using (var db = env.NewContext())
        {
            await db.Database.MigrateAsync();

            // Remove HasData catalog rows so assertions target only this fixture.
            db.WishlistItems.RemoveRange(db.WishlistItems);
            db.Reviews.RemoveRange(db.Reviews);
            db.ProductVariants.RemoveRange(db.ProductVariants);
            db.Products.RemoveRange(db.Products);
            await db.SaveChangesAsync();
        }

        return env;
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

    private static AppUser NewUser(string email, string fullName) => new()
    {
        Id = Guid.NewGuid().ToString("N"),
        UserName = email,
        NormalizedUserName = email.ToUpperInvariant(),
        Email = email,
        NormalizedEmail = email.ToUpperInvariant(),
        EmailConfirmed = true,
        FullName = fullName
    };

    private static ClaimsPrincipal PrincipalFor(AppUser user) => new(
        new ClaimsIdentity(new[]
        {
            new Claim(ClaimTypes.NameIdentifier, user.Id),
            new Claim(ClaimTypes.Name, user.UserName ?? user.Email ?? user.Id)
        }, "TestAuth"));

    private static Product NewProduct(string name, long price, int stock, int? categoryId) => new()
    {
        Name = name,
        Price = price,
        Stock = stock,
        CategoryId = categoryId,
        ConcurrencyStamp = Guid.NewGuid().ToString()
    };

    [Fact]
    public async Task GetRelatedAsync_LoadsCategoryAndApprovedReviews_ForCardRatingConsistency()
    {
        await using var env = await CreateEnvAsync();

        int targetId;
        int relatedId;
        int categoryId;

        await using (var seed = env.NewContext())
        {
            var category = new Category { Name = "CAT012 Related Category", SortOrder = 90 };
            seed.Categories.Add(category);
            await seed.SaveChangesAsync();
            categoryId = category.Id;

            var user1 = NewUser("cat012-r1@test.vn", "Reviewer 1");
            var user2 = NewUser("cat012-r2@test.vn", "Reviewer 2");
            var user3 = NewUser("cat012-r3@test.vn", "Pending Reviewer");
            seed.Users.AddRange(user1, user2, user3);

            var target = NewProduct("CAT012 Target Product", 1_000_000, 5, categoryId);
            var related = NewProduct("CAT012 Related Product", 2_000_000, 0, categoryId);
            related.SalePrice = 1_500_000;
            related.SaleEndDate = DateTime.UtcNow.AddDays(5);
            related.Variants.Add(new ProductVariant
            {
                SKU = "CAT012-REL-BASE",
                Color = "Đen",
                OptionName = "Tiêu chuẩn",
                PriceType = "base",
                Price = 2_000_000,
                Stock = 3
            });
            related.Variants.Add(new ProductVariant
            {
                SKU = "CAT012-REL-FIXED",
                Color = "Bạc",
                OptionName = "Giá riêng",
                PriceType = "fixed",
                Price = 1_200_000,
                Stock = 4
            });

            seed.Products.AddRange(target, related);
            await seed.SaveChangesAsync();
            targetId = target.Id;
            relatedId = related.Id;

            // Deliberately keep Product.Stock stale (0) while variants hold 7 units:
            // DB-002 says EffectiveStock/filtering must use the variant sum.
            related.Stock = 0;

            seed.Reviews.AddRange(
                new Review { UserId = user1.Id, ProductId = relatedId, Rating = 5, Comment = "Tốt", IsApproved = true },
                new Review { UserId = user2.Id, ProductId = relatedId, Rating = 4, Comment = "Ổn", IsApproved = true },
                new Review { UserId = user3.Id, ProductId = relatedId, Rating = 1, Comment = "Chờ duyệt", IsApproved = false });
            await seed.SaveChangesAsync();
        }

        await using (var query = env.NewContext())
        {
            var repo = new ProductRepository(query);
            var relatedItems = (await repo.GetRelatedAsync(targetId, categoryId, count: 4)).ToList();

            var card = Assert.Single(relatedItems);
            Assert.Equal(relatedId, card.Id);

            // Category label used by _ProductCard.
            Assert.NotNull(card.Category);
            Assert.Equal("CAT012 Related Category", card.Category!.Name);

            // Only approved reviews are relevant to the card; unapproved must not leak in.
            var approved = card.Reviews.Where(r => r.IsApproved).ToList();
            Assert.Equal(2, card.Reviews.Count);
            Assert.Equal(2, approved.Count);
            Assert.Contains(approved, r => r.Rating == 5 && r.Comment == "Tốt");
            Assert.Contains(approved, r => r.Rating == 4 && r.Comment == "Ổn");
            Assert.DoesNotContain(card.Reviews, r => r.Rating == 1 && r.Comment == "Chờ duyệt");

            // DB-002 semantics preserved on the included navigation shapes.
            Assert.Equal(7, card.EffectiveStock);
            Assert.Equal(2, card.Variants.Count);
            Assert.Equal(1_200_000, card.DisplayPrice);
            Assert.True(card.DisplayIsOnSale);
        }
    }

    [Fact]
    public async Task WishlistIndex_LoadsCategoryAndApprovedReviews_PreservesOwnershipOrderAndStock()
    {
        await using var env = await CreateEnvAsync();

        AppUser owner;
        AppUser other;
        int oldProductId;
        int newProductId;
        int otherProductId;
        string categoryAName = "CAT012 Wishlist Category A";
        string categoryBName = "CAT012 Wishlist Category B";

        await using (var seed = env.NewContext())
        {
            var categoryA = new Category { Name = categoryAName, SortOrder = 91 };
            var categoryB = new Category { Name = categoryBName, SortOrder = 92 };
            seed.Categories.AddRange(categoryA, categoryB);
            await seed.SaveChangesAsync();

            owner = NewUser("cat012-owner@test.vn", "Wishlist Owner");
            other = NewUser("cat012-other@test.vn", "Wishlist Other");
            var reviewer = NewUser("cat012-reviewer@test.vn", "Wishlist Reviewer");
            seed.Users.AddRange(owner, other, reviewer);

            var oldProduct = NewProduct("CAT012 Wishlist Old", 1_500_000, 0, categoryA.Id);
            oldProduct.Variants.Add(new ProductVariant
            {
                SKU = "CAT012-WL-OLD-A",
                Color = "Đen",
                OptionName = "Tiêu chuẩn",
                PriceType = "base",
                Price = 1_500_000,
                Stock = 2
            });
            oldProduct.Variants.Add(new ProductVariant
            {
                SKU = "CAT012-WL-OLD-B",
                Color = "Trắng",
                OptionName = "Giá riêng",
                PriceType = "fixed",
                Price = 1_900_000,
                Stock = 0
            });
            var newProduct = NewProduct("CAT012 Wishlist New", 2_500_000, 5, categoryB.Id);
            var otherProduct = NewProduct("CAT012 Wishlist Other", 900_000, 5, categoryA.Id);

            seed.Products.AddRange(oldProduct, newProduct, otherProduct);
            await seed.SaveChangesAsync();
            oldProductId = oldProduct.Id;
            newProductId = newProduct.Id;
            otherProductId = otherProduct.Id;

            // Keep Product.Stock stale for the variant product; EffectiveStock must come from variants.
            oldProduct.Stock = 0;

            seed.Reviews.Add(
                new Review { UserId = reviewer.Id, ProductId = oldProductId, Rating = 5, Comment = "Đã duyệt", IsApproved = true });
            seed.Reviews.Add(
                new Review { UserId = other.Id, ProductId = oldProductId, Rating = 1, Comment = "Chưa duyệt", IsApproved = false });
            await seed.SaveChangesAsync();

            var now = DateTime.UtcNow;
            seed.WishlistItems.AddRange(
                new WishlistItem { UserId = owner.Id, ProductId = oldProductId, AddedDate = now.AddDays(-2) },
                new WishlistItem { UserId = owner.Id, ProductId = newProductId, AddedDate = now.AddDays(-1) },
                new WishlistItem { UserId = other.Id, ProductId = otherProductId, AddedDate = now });
            await seed.SaveChangesAsync();
        }

        await using (var query = env.NewContext())
        {
            var controller = new WishlistController(query, CreateUserManager(query));
            var http = new DefaultHttpContext { User = PrincipalFor(owner) };
            controller.ControllerContext = new ControllerContext { HttpContext = http };

            var result = Assert.IsType<ViewResult>(await controller.Index());
            var items = Assert.IsAssignableFrom<List<WishlistItem>>(result.Model);

            // Ownership and order preserved: only owner's items, newest AddedDate first.
            Assert.Equal(2, items.Count);
            Assert.Equal(new[] { newProductId, oldProductId }, items.Select(i => i.ProductId).ToArray());
            Assert.DoesNotContain(items, i => i.ProductId == otherProductId);

            var newItem = items[0];
            var oldItem = items[1];

            // Category is loaded for every card (also drives legacy fallback spec line).
            Assert.NotNull(newItem.Product.Category);
            Assert.Equal(categoryBName, newItem.Product.Category!.Name);
            Assert.NotNull(oldItem.Product.Category);
            Assert.Equal(categoryAName, oldItem.Product.Category!.Name);

            // Rating data for _ProductCard: approved only; product without reviews stays empty.
            var oldApproved = oldItem.Product.Reviews.Where(r => r.IsApproved).ToList();
            Assert.Single(oldApproved);
            Assert.Equal(5, oldApproved[0].Rating);
            Assert.DoesNotContain(oldItem.Product.Reviews, r => r.Rating == 1 && r.Comment == "Chưa duyệt");
            Assert.Empty(newItem.Product.Reviews);

            // DB-002 / variant data used by the card remain loaded and variant-aware.
            Assert.Equal(2, oldItem.Product.Variants.Count);
            Assert.Equal(2, oldItem.Product.EffectiveStock);
            Assert.Equal(1_500_000, oldItem.Product.DisplayPrice);
            Assert.Equal(5, newItem.Product.EffectiveStock);
            Assert.Equal(2_500_000, newItem.Product.DisplayPrice);
        }
    }

    [Fact]
    public async Task SearchAsync_LoadsOnlyApprovedReviews_ForCatalogCardRatingConsistency()
    {
        await using var env = await CreateEnvAsync();

        int productId;

        await using (var seed = env.NewContext())
        {
            var category = new Category { Name = "CAT012 Search Category", SortOrder = 93 };
            seed.Categories.Add(category);
            await seed.SaveChangesAsync();

            var reviewer = NewUser("cat012-search-approved@test.vn", "Approved Reviewer");
            var pending = NewUser("cat012-search-pending@test.vn", "Pending Reviewer");
            seed.Users.AddRange(reviewer, pending);

            var product = NewProduct("CAT012 Search Product", 1_800_000, 8, category.Id);
            product.TechSpecsJson = """{"Battery":"20 giờ"}""";
            seed.Products.Add(product);
            await seed.SaveChangesAsync();
            productId = product.Id;

            seed.Reviews.AddRange(
                new Review { UserId = reviewer.Id, ProductId = productId, Rating = 5, Comment = "OK", IsApproved = true },
                new Review { UserId = pending.Id, ProductId = productId, Rating = 1, Comment = "Pending", IsApproved = false });
            await seed.SaveChangesAsync();
        }

        await using (var query = env.NewContext())
        {
            var repo = new ProductRepository(query);
            var products = (await repo.SearchAsync(null, null, null, null, null, null, 1, 20)).ToList();
            var card = Assert.Single(products, p => p.Id == productId);

            Assert.NotNull(card.Category);
            Assert.Equal("CAT012 Search Category", card.Category!.Name);
            Assert.Single(card.Reviews);
            var onlyReview = Assert.Single(card.Reviews);
            Assert.True(onlyReview.IsApproved);
            Assert.Equal(5, onlyReview.Rating);
        }
    }
}

using System.ComponentModel.DataAnnotations;
using System.Reflection;
using System.Security.Claims;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Core.Interfaces;
using TaiNgheVN.Core.Models;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Infrastructure.Repositories;
using TaiNgheVN.Web.Controllers;
using TaiNgheVN.Web.Hubs;
using TaiNgheVN.Web.Services;
using AdminBannersController = TaiNgheVN.Web.Areas.Admin.Controllers.BannersController;
using AdminCategoriesController = TaiNgheVN.Web.Areas.Admin.Controllers.CategoriesController;
using AdminChatController = TaiNgheVN.Web.Areas.Admin.Controllers.ChatController;
using AdminCouponsController = TaiNgheVN.Web.Areas.Admin.Controllers.CouponsController;
using AdminInventoryController = TaiNgheVN.Web.Areas.Admin.Controllers.InventoryController;

namespace TaiNgheVN.Tests;

/// <summary>
/// Regression tests for ISSUE-DB-016: SQLite TEXT does not enforce EF HasMaxLength /
/// [StringLength] metadata, and several write paths accepted overlong values. These
/// tests pin the shared max-length contract across entities, EF model, controller/hub
/// write paths, boundary acceptance/rejection and Razor maxlength attributes, using
/// real EF migrations (MigrateAsync) on fresh SQLite databases.
/// </summary>
public class AuditFix_ISSUE_DB_016_Tests
{
    private sealed class DummyTempDataProvider : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }

    private sealed class FakeFileStorage : IFileStorageService
    {
        public Task<string> SaveFileAsync(FileUploadData file, string folderName)
            => Task.FromResult($"/user-uploads/{folderName}/db016.jpg");
        public Task DeleteFileAsync(string filePath) => Task.CompletedTask;
    }

    private sealed class SimpleUrlHelper : IUrlHelper
    {
        public ActionContext ActionContext { get; }
        public SimpleUrlHelper(ActionContext context) => ActionContext = context;
        public string? Action(UrlActionContext actionContext) => $"/{actionContext.Action}";
        public string? Content(string? contentPath) => contentPath ?? string.Empty;
        public bool IsLocalUrl(string? url) => !string.IsNullOrEmpty(url) && url.StartsWith('/');
        public string? Link(string? routeName, object? values) => "/";
        public string? RouteUrl(UrlRouteContext routeContext) => "/";
    }

    private sealed class DbEnv : IAsyncDisposable
    {
        public required SqliteConnection Connection { get; init; }
        public required AppDbContext Db { get; init; }

        public static async Task<DbEnv> CreateAsync()
        {
            var connection = new SqliteConnection("DataSource=:memory:");
            await connection.OpenAsync();
            var options = new DbContextOptionsBuilder<AppDbContext>()
                .UseSqlite(connection)
                .Options;
            var db = new AppDbContext(options);
            await db.Database.MigrateAsync();
            return new DbEnv { Connection = connection, Db = db };
        }

        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
            await Connection.DisposeAsync();
        }
    }

    private static AppUser NewUser(string id, string fullName)
    {
        var email = $"{id}@db016.test";
        return new AppUser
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
    }

    private static async Task<AppUser> AddUserAsync(AppDbContext db, string id, string fullName)
    {
        var user = NewUser(id, fullName);
        db.Users.Add(user);
        await db.SaveChangesAsync();
        return user;
    }

    private static string NewId(string prefix) => $"{prefix}-{Guid.NewGuid():N}";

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

    private static DefaultHttpContext BuildHttp(string userId, string userName, params string[] roles)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, userId),
            new(ClaimTypes.Name, userName)
        };
        claims.AddRange(roles.Select(role => new Claim(ClaimTypes.Role, role)));
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(claims, "TestAuth"))
        };
        http.Request.ContentType = "application/x-www-form-urlencoded";
        http.Request.Body = new MemoryStream();
        return http;
    }

    private static ProductsController BuildProductsController(
        AppDbContext db, DefaultHttpContext http, IFileStorageService? storage = null, StockService? stock = null)
    {
        var audit = new AuditLogger(db, new HttpContextAccessor { HttpContext = http });
        var controller = new ProductsController(
            new ProductRepository(db),
            storage ?? new FakeFileStorage(),
            db,
            CreateUserManager(db),
            audit,
            stock ?? new StockService(db),
            NullLogger<ProductsController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = http },
            TempData = new TempDataDictionary(http, new DummyTempDataProvider())
        };
        controller.Url = new SimpleUrlHelper(new ActionContext(http, new RouteData(), new ActionDescriptor()));
        return controller;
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

    private static AdminCategoriesController BuildCategoriesController(AppDbContext db, DefaultHttpContext http)
        => new(db, new AuditLogger(db, new HttpContextAccessor { HttpContext = http }))
        {
            ControllerContext = new ControllerContext { HttpContext = http },
            TempData = new TempDataDictionary(http, new DummyTempDataProvider())
        };

    private static AdminBannersController BuildBannersController(AppDbContext db, DefaultHttpContext http)
        => new(
            db,
            new FakeFileStorage(),
            new MemoryCache(new MemoryCacheOptions()),
            new AuditLogger(db, new HttpContextAccessor { HttpContext = http }))
        {
            ControllerContext = new ControllerContext { HttpContext = http },
            TempData = new TempDataDictionary(http, new DummyTempDataProvider())
        };

    private static AdminCouponsController BuildCouponsController(AppDbContext db, DefaultHttpContext http)
        => new(db, new AuditLogger(db, new HttpContextAccessor { HttpContext = http }))
        {
            ControllerContext = new ControllerContext { HttpContext = http },
            TempData = new TempDataDictionary(http, new DummyTempDataProvider())
        };

    private static string ResolveRepoFile(params string[] relativeParts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(new[] { dir.FullName }.Concat(relativeParts).ToArray());
            if (File.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        throw new FileNotFoundException("Repo file not found: " + string.Join('/', relativeParts));
    }

    private static string ReadRepoFile(params string[] relativeParts)
        => File.ReadAllText(ResolveRepoFile(relativeParts));

    private static void AssertPublicIntConst(Type type, string name, int expected)
    {
        var field = type.GetField(name, BindingFlags.Public | BindingFlags.Static | BindingFlags.FlattenHierarchy);
        Assert.NotNull(field);
        Assert.True(field!.IsLiteral, $"{type.Name}.{name} must be a compile-time const.");
        Assert.Equal(expected, Convert.ToInt32(field.GetRawConstantValue()));
    }

    private static (AppUser Buyer, Product Product, Order Order) SeedPurchasedOrder(AppDbContext db)
    {
        var buyer = NewUser(NewId("buyer"), "Người Mua");
        var product = new Product { Name = "Tai nghe DB016", Price = 1_000_000, Stock = 5 };
        db.Users.Add(buyer);
        db.Products.Add(product);
        db.SaveChanges();

        var order = new Order
        {
            UserId = buyer.Id,
            Status = OrderStatus.Delivered,
            Total = 1_000_000,
            DiscountedTotal = 1_000_000,
            ShippingName = "Người Mua",
            ShippingAddress = "123 Đường Test",
            ShippingPhone = "0901234567",
            OrderDate = DateTime.UtcNow.AddDays(-1)
        };
        order.OrderItems.Add(new OrderItem
        {
            ProductId = product.Id,
            Quantity = 1,
            UnitPrice = 1_000_000
        });
        db.Orders.Add(order);
        db.SaveChanges();
        return (buyer, product, order);
    }

    private static async Task<(AppDbContext Db, SqliteConnection Connection, Product Product)> CreateInventoryEnvWithProductAsync()
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options;
        var db = new AppDbContext(options);
        await db.Database.MigrateAsync();
        var product = new Product { Name = "Kho DB016", Price = 1_000_000, Stock = 5 };
        db.Products.Add(product);
        await db.SaveChangesAsync();
        return (db, connection, product);
    }

    // -------------------------------------------------------------------------
    // Shared entity / EF / view contracts
    // -------------------------------------------------------------------------

    [Fact]
    public void AllLayers_ShareReviewCommentMaxLength_AndDetailsTextareaUsesIt()
    {
        AssertPublicIntConst(typeof(Review), "CommentMaxLength", 1000);
        var stringLength = typeof(Review).GetProperty(nameof(Review.Comment))!
            .GetCustomAttribute<StringLengthAttribute>();
        Assert.NotNull(stringLength);
        Assert.Equal(1000, stringLength!.MaximumLength);

        using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite("DataSource=:memory:").Options);
        var efMax = db.Model.FindEntityType(typeof(Review))!
            .FindProperty(nameof(Review.Comment))!.GetMaxLength();
        Assert.Equal(1000, efMax);

        var details = ReadRepoFile("TaiNgheVN.Web", "Views", "Products", "Details.cshtml");
        Assert.Contains("maxlength=\"@Review.CommentMaxLength\"", details);
    }

    [Fact]
    public void AllLayers_ShareChatMessageLengths_AndViewsUseMessageConst()
    {
        AssertPublicIntConst(typeof(ChatMessage), "RoomIdMaxLength", 100);
        AssertPublicIntConst(typeof(ChatMessage), "SenderNameMaxLength", 100);
        AssertPublicIntConst(typeof(ChatMessage), "MessageMaxLength", 2000);
        AssertPublicIntConst(typeof(ChatMessaging), "MaxRoomIdLength", 100);
        AssertPublicIntConst(typeof(ChatMessaging), "MaxMessageLength", 2000);
        AssertPublicIntConst(typeof(ChatMessaging), "MaxSenderNameLength", 100);

        using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite("DataSource=:memory:").Options);
        var entity = db.Model.FindEntityType(typeof(ChatMessage))!;
        Assert.Equal(100, entity.FindProperty(nameof(ChatMessage.RoomId))!.GetMaxLength());
        Assert.Equal(100, entity.FindProperty(nameof(ChatMessage.SenderName))!.GetMaxLength());
        Assert.Equal(2000, entity.FindProperty(nameof(ChatMessage.Message))!.GetMaxLength());

        var widget = ReadRepoFile("TaiNgheVN.Web", "Views", "Shared", "_ChatWidget.cshtml");
        var adminChat = ReadRepoFile("TaiNgheVN.Web", "Areas", "Admin", "Views", "Chat", "Index.cshtml");
        Assert.Contains("maxlength=\"@ChatMessage.MessageMaxLength\"", widget);
        Assert.Contains("maxlength=\"@ChatMessage.MessageMaxLength\"", adminChat);
    }

    [Fact]
    public void AllLayers_ShareProductMetadataMaxLengths_AndViewsDeclareMaxlength()
    {
        AssertPublicIntConst(typeof(Product), "NameMaxLength", 200);
        AssertPublicIntConst(typeof(Product), "BrandMaxLength", 100);
        AssertPublicIntConst(typeof(Product), "ImageUrlMaxLength", 500);
        AssertPublicIntConst(typeof(Product), "TechSpecsJsonMaxLength", 4000);
        AssertPublicIntConst(typeof(Product), "DescriptionMaxLength", 20000);

        using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite("DataSource=:memory:").Options);
        var entity = db.Model.FindEntityType(typeof(Product))!;
        Assert.Equal(200, entity.FindProperty(nameof(Product.Name))!.GetMaxLength());
        Assert.Equal(100, entity.FindProperty(nameof(Product.Brand))!.GetMaxLength());
        Assert.Equal(500, entity.FindProperty(nameof(Product.ImageUrl))!.GetMaxLength());

        var create = ReadRepoFile("TaiNgheVN.Web", "Views", "Products", "Create.cshtml");
        var edit = ReadRepoFile("TaiNgheVN.Web", "Views", "Products", "Edit.cshtml");
        foreach (var html in new[] { create, edit })
        {
            Assert.Contains("maxlength=\"@Product.NameMaxLength\"", html);
            Assert.Contains("maxlength=\"@Product.BrandMaxLength\"", html);
            Assert.Contains("maxlength=\"@Product.DescriptionMaxLength\"", html);
        }
        var techSpecs = ReadRepoFile("TaiNgheVN.Web", "Views", "Products", "_TechSpecsEditor.cshtml");
        Assert.Contains("@Product.TechSpecsJsonMaxLength", techSpecs);
    }

    [Fact]
    public void AllLayers_ShareInventoryLengths_AndViewsDeclareMaxlength()
    {
        AssertPublicIntConst(typeof(PurchaseOrder), "SupplierNameMaxLength", 200);
        AssertPublicIntConst(typeof(PurchaseOrder), "NoteMaxLength", 500);
        AssertPublicIntConst(typeof(PurchaseOrder), "CreatedByMaxLength", 100);
        AssertPublicIntConst(typeof(StockLog), "PerformedByMaxLength", 100);
        AssertPublicIntConst(typeof(StockLog), "ReferenceIdMaxLength", 50);
        AssertPublicIntConst(typeof(StockLog), "NoteMaxLength", 500);

        using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite("DataSource=:memory:").Options);
        var po = db.Model.FindEntityType(typeof(PurchaseOrder))!;
        Assert.Equal(200, po.FindProperty(nameof(PurchaseOrder.SupplierName))!.GetMaxLength());
        Assert.Equal(500, po.FindProperty(nameof(PurchaseOrder.Note))!.GetMaxLength());
        Assert.Equal(100, po.FindProperty(nameof(PurchaseOrder.CreatedBy))!.GetMaxLength());
        var log = db.Model.FindEntityType(typeof(StockLog))!;
        Assert.Equal(100, log.FindProperty(nameof(StockLog.PerformedBy))!.GetMaxLength());
        Assert.Equal(50, log.FindProperty(nameof(StockLog.ReferenceId))!.GetMaxLength());
        Assert.Equal(500, log.FindProperty(nameof(StockLog.Note))!.GetMaxLength());

        var index = ReadRepoFile("TaiNgheVN.Web", "Areas", "Admin", "Views", "Inventory", "Index.cshtml");
        var createPo = ReadRepoFile("TaiNgheVN.Web", "Areas", "Admin", "Views", "Inventory", "CreatePO.cshtml");
        Assert.Contains("maxlength=\"@StockLog.NoteMaxLength\"", index);
        Assert.Contains("maxlength=\"@PurchaseOrder.SupplierNameMaxLength\"", createPo);
        Assert.Contains("maxlength=\"@PurchaseOrder.NoteMaxLength\"", createPo);
    }

    [Fact]
    public void AllLayers_ShareSimpleAdminEntityLengths_AndViewsDeclareMaxlength()
    {
        AssertPublicIntConst(typeof(Category), "NameMaxLength", 100);
        AssertPublicIntConst(typeof(Category), "DescriptionMaxLength", 500);
        AssertPublicIntConst(typeof(Banner), "TitleMaxLength", 200);
        AssertPublicIntConst(typeof(Banner), "SubtitleMaxLength", 500);
        AssertPublicIntConst(typeof(Banner), "LinkUrlMaxLength", 500);
        AssertPublicIntConst(typeof(Coupon), "CodeMaxLength", 50);

        using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite("DataSource=:memory:").Options);
        var category = db.Model.FindEntityType(typeof(Category))!;
        Assert.Equal(100, category.FindProperty(nameof(Category.Name))!.GetMaxLength());
        Assert.Equal(500, category.FindProperty(nameof(Category.Description))!.GetMaxLength());
        var banner = db.Model.FindEntityType(typeof(Banner))!;
        Assert.Equal(200, banner.FindProperty(nameof(Banner.Title))!.GetMaxLength());
        Assert.Equal(500, banner.FindProperty(nameof(Banner.Subtitle))!.GetMaxLength());
        Assert.Equal(500, banner.FindProperty(nameof(Banner.LinkUrl))!.GetMaxLength());
        var coupon = db.Model.FindEntityType(typeof(Coupon))!;
        Assert.Equal(50, coupon.FindProperty(nameof(Coupon.Code))!.GetMaxLength());

        var catCreate = ReadRepoFile("TaiNgheVN.Web", "Areas", "Admin", "Views", "Categories", "Create.cshtml");
        var catEdit = ReadRepoFile("TaiNgheVN.Web", "Areas", "Admin", "Views", "Categories", "Edit.cshtml");
        foreach (var html in new[] { catCreate, catEdit })
        {
            Assert.Contains("maxlength=\"@Category.NameMaxLength\"", html);
            Assert.Contains("maxlength=\"@Category.DescriptionMaxLength\"", html);
        }
        var banCreate = ReadRepoFile("TaiNgheVN.Web", "Areas", "Admin", "Views", "Banners", "Create.cshtml");
        var banEdit = ReadRepoFile("TaiNgheVN.Web", "Areas", "Admin", "Views", "Banners", "Edit.cshtml");
        foreach (var html in new[] { banCreate, banEdit })
        {
            Assert.Contains("maxlength=\"@Banner.TitleMaxLength\"", html);
            Assert.Contains("maxlength=\"@Banner.SubtitleMaxLength\"", html);
            Assert.Contains("maxlength=\"@Banner.LinkUrlMaxLength\"", html);
        }
        var couponCreate = ReadRepoFile("TaiNgheVN.Web", "Areas", "Admin", "Views", "Coupons", "Create.cshtml");
        Assert.Contains("maxlength=\"@Coupon.CodeMaxLength\"", couponCreate);
    }

    [Fact]
    public void AllLayers_ShareAuditOrderPointsLengths()
    {
        AssertPublicIntConst(typeof(AuditLog), "UserNameMaxLength", 100);
        AssertPublicIntConst(typeof(AuditLog), "ActionMaxLength", 50);
        AssertPublicIntConst(typeof(AuditLog), "EntityNameMaxLength", 100);
        AssertPublicIntConst(typeof(AuditLog), "EntityIdMaxLength", 50);
        AssertPublicIntConst(typeof(OrderLog), "PerformedByMaxLength", 100);
        AssertPublicIntConst(typeof(OrderLog), "NoteMaxLength", 500);
        AssertPublicIntConst(typeof(PointTransaction), "ReferenceMaxLength", 100);
        AssertPublicIntConst(typeof(PointTransaction), "NoteMaxLength", 500);
        AssertPublicIntConst(typeof(PointTransaction), "PerformedByMaxLength", 100);
    }

    // -------------------------------------------------------------------------
    // Review.AddReview comment boundary + trim/blank normalization
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(1000, true)]
    [InlineData(1001, false)]
    public async Task AddReview_EnforcesCommentMaxLength_AtBoundary(int length, bool shouldAccept)
    {
        await using var env = await DbEnv.CreateAsync();
        var (buyer, product, _) = SeedPurchasedOrder(env.Db);
        var http = BuildHttp(buyer.Id, buyer.Email!, "Customer");
        var controller = BuildProductsController(env.Db, http);
        var comment = new string('x', length);

        var result = await controller.AddReview(product.Id, 5, comment);

        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal(nameof(ProductsController.Details), redirect.ActionName);
        var reviews = await env.Db.Reviews.AsNoTracking().Where(r => r.ProductId == product.Id).ToListAsync();
        if (shouldAccept)
        {
            Assert.Null(controller.TempData["Error"]);
            Assert.False(string.IsNullOrWhiteSpace(controller.TempData["Success"] as string));
            var saved = Assert.Single(reviews);
            Assert.Equal(length, saved.Comment!.Length);
            Assert.Equal(comment, saved.Comment);
        }
        else
        {
            var error = Assert.IsType<string>(controller.TempData["Error"]);
            Assert.Contains("1000", error);
            Assert.Contains("tối đa", error);
            Assert.Null(controller.TempData["Success"]);
            Assert.True(controller.ModelState.ContainsKey("comment"));
            Assert.Contains(controller.ModelState["comment"]!.Errors,
                e => (e.ErrorMessage ?? string.Empty).Contains("1000"));
            Assert.Empty(reviews);
        }
    }

    [Fact]
    public async Task AddReview_TrimsBeforeLengthCheck_AndNormalizesBlankCommentToNull()
    {
        await using var env = await DbEnv.CreateAsync();
        var (buyer, product, _) = SeedPurchasedOrder(env.Db);
        var http = BuildHttp(buyer.Id, buyer.Email!, "Customer");
        var controller = BuildProductsController(env.Db, http);
        var trimmedBody = new string('y', 1000);
        var padded = "  " + trimmedBody + "  ";

        var result = await controller.AddReview(product.Id, 5, padded);

        Assert.IsType<RedirectToActionResult>(result);
        Assert.Null(controller.TempData["Error"]);
        var saved = await env.Db.Reviews.AsNoTracking().SingleAsync(r => r.ProductId == product.Id);
        Assert.Equal(trimmedBody, saved.Comment);
        Assert.Equal(1000, saved.Comment!.Length);

        await using var env2 = await DbEnv.CreateAsync();
        var (buyer2, product2, _) = SeedPurchasedOrder(env2.Db);
        var controller2 = BuildProductsController(env2.Db, BuildHttp(buyer2.Id, buyer2.Email!, "Customer"));
        var result2 = await controller2.AddReview(product2.Id, 4, "   ");

        Assert.IsType<RedirectToActionResult>(result2);
        Assert.Null(controller2.TempData["Error"]);
        var saved2 = await env2.Db.Reviews.AsNoTracking().SingleAsync(r => r.ProductId == product2.Id);
        Assert.Null(saved2.Comment);
    }

    // -------------------------------------------------------------------------
    // Product metadata boundaries (Create + Edit)
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("Name", 201, "200")]
    [InlineData("Brand", 101, "100")]
    [InlineData("ImageUrl", 501, "500")]
    [InlineData("TechSpecsJson", 4001, "4000")]
    [InlineData("Description", 20001, "20000")]
    public async Task Create_RejectsOverlongMetadata_BeforeAnyDbWrite(string field, int length, string expectedMaxText)
    {
        await using var env = await DbEnv.CreateAsync();
        var http = BuildHttp(NewId("admin"), "admin@db016.test", "Admin");
        var controller = BuildProductsController(env.Db, http);
        var product = new Product
        {
            Name = "Sản phẩm hợp lệ",
            Brand = "Brand",
            Price = 1_000_000,
            Stock = 1
        };
        var overlong = new string('z', length);
        switch (field)
        {
            case "Name": product.Name = overlong; break;
            case "Brand": product.Brand = overlong; break;
            case "ImageUrl": product.ImageUrl = overlong; break;
            case "TechSpecsJson": product.TechSpecsJson = overlong; break;
            case "Description": product.Description = overlong; break;
            default: throw new ArgumentOutOfRangeException(nameof(field));
        }

        var before = await env.Db.Products.AsNoTracking().CountAsync();
        var result = await controller.Create(product, null, null);

        Assert.IsType<ViewResult>(result);
        Assert.False(controller.ModelState.IsValid);
        var errors = controller.ModelState.Values.SelectMany(v => v.Errors).Select(e => e.ErrorMessage).ToList();
        Assert.Contains(errors, e => e.Contains(expectedMaxText));
        Assert.Equal(before, await env.Db.Products.AsNoTracking().CountAsync());
    }

    [Fact]
    public async Task Create_AcceptsExactMaxMetadata_AndPersistsExactLengths()
    {
        await using var env = await DbEnv.CreateAsync();
        var http = BuildHttp(NewId("admin"), "admin@db016.test", "Admin");
        var controller = BuildProductsController(env.Db, http);
        var name = new string('n', 200);
        var brand = new string('b', 100);
        var imageUrl = "/" + new string('i', 499);
        var specs = new string('s', 4000);
        var description = new string('d', 20000);
        var product = new Product
        {
            Name = name,
            Brand = brand,
            Price = 1_000_000,
            Stock = 1,
            ImageUrl = imageUrl,
            TechSpecsJson = specs,
            Description = description
        };

        var result = await controller.Create(product, null, null);

        Assert.IsType<RedirectToActionResult>(result);
        Assert.True(controller.ModelState.IsValid, string.Join("; ",
            controller.ModelState.Values.SelectMany(v => v.Errors).Select(e => e.ErrorMessage)));
        var saved = await env.Db.Products.AsNoTracking().SingleAsync(p => p.Name == name);
        Assert.Equal(200, saved.Name.Length);
        Assert.Equal(100, saved.Brand!.Length);
        Assert.Equal(500, saved.ImageUrl!.Length);
        Assert.Equal(4000, saved.TechSpecsJson!.Length);
        Assert.Equal(20000, saved.Description!.Length);
    }

    [Fact]
    public async Task Edit_RejectsOverlongTechSpecsJson_AndPreservesExistingRow()
    {
        await using var env = await DbEnv.CreateAsync();
        var existing = new Product
        {
            Name = "Sản phẩm cũ",
            Brand = "OldBrand",
            Price = 1_000_000,
            Stock = 5,
            TechSpecsJson = "{\"Driver\":\"40mm\"}",
            Description = "Mô tả cũ"
        };
        env.Db.Products.Add(existing);
        await env.Db.SaveChangesAsync();
        var originalSpecs = existing.TechSpecsJson;
        var originalDesc = existing.Description;

        var http = BuildHttp(NewId("admin"), "admin@db016.test", "Admin");
        var controller = BuildProductsController(env.Db, http);
        var posted = new Product
        {
            Id = existing.Id,
            ConcurrencyStamp = existing.ConcurrencyStamp,
            Name = existing.Name,
            Brand = existing.Brand,
            Price = existing.Price,
            Stock = existing.Stock,
            ImageUrl = existing.ImageUrl,
            Description = existing.Description,
            TechSpecsJson = new string('t', 4001)
        };

        var result = await controller.Edit(existing.Id, posted, null, null);

        Assert.IsType<ViewResult>(result);
        Assert.False(controller.ModelState.IsValid);
        var errors = controller.ModelState.Values.SelectMany(v => v.Errors).Select(e => e.ErrorMessage).ToList();
        Assert.Contains(errors, e => e.Contains("4000"));
        env.Db.ChangeTracker.Clear();
        var saved = await env.Db.Products.AsNoTracking().SingleAsync(p => p.Id == existing.Id);
        Assert.Equal(originalSpecs, saved.TechSpecsJson);
        Assert.Equal(originalDesc, saved.Description);
    }

    // -------------------------------------------------------------------------
    // Inventory PurchaseOrder + StockLog note length boundaries
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("supplier", 201, "200")]
    [InlineData("note", 501, "500")]
    public async Task InventoryCreatePO_RejectsOverlongFields_AndPersistsNothing(
        string field, int length, string expectedMaxText)
    {
        var (db, connection, product) = await CreateInventoryEnvWithProductAsync();
        try
        {
            var http = BuildHttp(NewId("admin"), "admin@db016.test", "Admin");
            var controller = BuildInventoryController(db, http);
            var supplier = field == "supplier" ? new string('s', length) : "Nhà cung cấp hợp lệ";
            var note = field == "note" ? new string('n', length) : "Ghi chú hợp lệ";

            var result = await controller.CreatePO(
                supplier, note,
                new List<int> { product.Id },
                new List<int> { 0 },
                new List<int> { 1 },
                new List<long> { 500_000 });

            var redirect = Assert.IsType<RedirectToActionResult>(result);
            Assert.Equal(nameof(AdminInventoryController.CreatePO), redirect.ActionName);
            var error = Assert.IsType<string>(controller.TempData["Error"]);
            Assert.Contains(expectedMaxText, error);
            Assert.Equal(0, await db.PurchaseOrders.AsNoTracking().CountAsync());
            Assert.Equal(0, await db.AuditLogs.AsNoTracking().CountAsync());
        }
        finally
        {
            await db.DisposeAsync();
            await connection.DisposeAsync();
        }
    }

    [Fact]
    public async Task InventoryCreatePO_AcceptsExactMaxFields_AndTruncatesDerivedActorTo100()
    {
        var (db, connection, product) = await CreateInventoryEnvWithProductAsync();
        try
        {
            var longActor = new string('a', 150);
            var http = BuildHttp(NewId("admin"), longActor, "Admin");
            var controller = BuildInventoryController(db, http);
            var supplier = new string('s', 200);
            var note = new string('n', 500);

            var result = await controller.CreatePO(
                supplier, note,
                new List<int> { product.Id },
                new List<int> { 0 },
                new List<int> { 2 },
                new List<long> { 500_000 });

            var redirect = Assert.IsType<RedirectToActionResult>(result);
            Assert.Equal(nameof(AdminInventoryController.PurchaseOrders), redirect.ActionName);
            Assert.Null(controller.TempData["Error"]);
            var po = await db.PurchaseOrders.AsNoTracking().SingleAsync();
            Assert.Equal(200, po.SupplierName.Length);
            Assert.Equal(500, po.Note!.Length);
            Assert.Equal(100, po.CreatedBy.Length);
            var audit = await db.AuditLogs.AsNoTracking().SingleAsync();
            Assert.Equal(100, audit.UserName.Length);
        }
        finally
        {
            await db.DisposeAsync();
            await connection.DisposeAsync();
        }
    }

    [Fact]
    public async Task InventoryAdjust_RejectsOverlongNote_500_WithoutAnyStockOrAuditMutation()
    {
        var (db, connection, product) = await CreateInventoryEnvWithProductAsync();
        try
        {
            var http = BuildHttp(NewId("admin"), "admin@db016.test", "Admin");
            var controller = BuildInventoryController(db, http);

            var result = await controller.Adjust(product.Id, 0, 9, new string('n', 501));

            var redirect = Assert.IsType<RedirectToActionResult>(result);
            Assert.Equal(nameof(AdminInventoryController.Index), redirect.ActionName);
            var error = Assert.IsType<string>(controller.TempData["Error"]);
            Assert.Contains("500", error);
            var saved = await db.Products.AsNoTracking().SingleAsync(p => p.Id == product.Id);
            Assert.Equal(5, saved.Stock);
            Assert.Equal(0, await db.StockLogs.AsNoTracking().CountAsync());
            Assert.Equal(0, await db.AuditLogs.AsNoTracking().CountAsync());
        }
        finally
        {
            await db.DisposeAsync();
            await connection.DisposeAsync();
        }
    }

    [Fact]
    public async Task InventoryAdjust_AcceptsExactMaxNote_AndTruncatesDerivedActorTo100()
    {
        var (db, connection, product) = await CreateInventoryEnvWithProductAsync();
        try
        {
            var longActor = new string('m', 150);
            var http = BuildHttp(NewId("admin"), longActor, "Admin");
            var controller = BuildInventoryController(db, http);
            var note = new string('n', 500);

            var result = await controller.Adjust(product.Id, 0, 9, note);

            var redirect = Assert.IsType<RedirectToActionResult>(result);
            Assert.Equal(nameof(AdminInventoryController.Index), redirect.ActionName);
            Assert.Null(controller.TempData["Error"]);
            var saved = await db.Products.AsNoTracking().SingleAsync(p => p.Id == product.Id);
            Assert.Equal(9, saved.Stock);
            var stockLog = await db.StockLogs.AsNoTracking().SingleAsync();
            Assert.Equal(500, stockLog.Note!.Length);
            Assert.Equal(100, stockLog.PerformedBy.Length);
            var audit = await db.AuditLogs.AsNoTracking().SingleAsync();
            Assert.Equal(100, audit.UserName.Length);
        }
        finally
        {
            await db.DisposeAsync();
            await connection.DisposeAsync();
        }
    }

    // -------------------------------------------------------------------------
    // Category / Banner / Coupon direct-controller max-length boundaries
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("Name", 100, true)]
    [InlineData("Name", 101, false)]
    [InlineData("Description", 500, true)]
    [InlineData("Description", 501, false)]
    public async Task CategoryCreate_EnforcesMaxLength_AtBoundary(string field, int length, bool shouldAccept)
    {
        await using var env = await DbEnv.CreateAsync();
        var http = BuildHttp(NewId("admin"), "admin@db016.test", "Admin");
        var controller = BuildCategoriesController(env.Db, http);
        var category = new Category
        {
            Name = field == "Name" ? new string('c', length) : "Danh mục hợp lệ",
            Description = field == "Description" ? new string('d', length) : "Mô tả",
            SortOrder = 1
        };

        var expectedName = category.Name;
        var expectedDescription = category.Description;
        var before = await env.Db.Categories.AsNoTracking().CountAsync();
        var result = await controller.Create(category);

        if (shouldAccept)
        {
            Assert.IsType<RedirectToActionResult>(result);
            var saved = await env.Db.Categories.AsNoTracking().OrderByDescending(c => c.Id).FirstAsync();
            Assert.Equal(expectedName.Length, saved.Name.Length);
            Assert.Equal(expectedDescription!.Length, saved.Description!.Length);
            Assert.Equal(before + 1, await env.Db.Categories.AsNoTracking().CountAsync());
        }
        else
        {
            Assert.IsType<ViewResult>(result);
            Assert.False(controller.ModelState.IsValid);
            Assert.Equal(before, await env.Db.Categories.AsNoTracking().CountAsync());
        }
    }

    [Theory]
    [InlineData("Title", 200, true)]
    [InlineData("Title", 201, false)]
    [InlineData("Subtitle", 500, true)]
    [InlineData("Subtitle", 501, false)]
    [InlineData("LinkUrl", 500, true)]
    [InlineData("LinkUrl", 501, false)]
    public async Task BannerCreate_EnforcesMaxLength_AtBoundary(string field, int length, bool shouldAccept)
    {
        await using var env = await DbEnv.CreateAsync();
        var http = BuildHttp(NewId("admin"), "admin@db016.test", "Admin");
        var controller = BuildBannersController(env.Db, http);
        var banner = new Banner
        {
            Title = field == "Title" ? new string('t', length) : "Banner hợp lệ",
            Subtitle = field == "Subtitle" ? new string('s', length) : "Phụ đề",
            LinkUrl = field == "LinkUrl" ? "/" + new string('l', length - 1) : "/products",
            IsActive = true
        };

        var expectedTitle = banner.Title;
        var expectedSubtitle = banner.Subtitle;
        var expectedLink = banner.LinkUrl;
        var before = await env.Db.Banners.AsNoTracking().CountAsync();
        var result = await controller.Create(banner, null);

        if (shouldAccept)
        {
            Assert.IsType<RedirectToActionResult>(result);
            var saved = await env.Db.Banners.AsNoTracking().OrderByDescending(b => b.Id).FirstAsync();
            Assert.Equal(expectedTitle.Length, saved.Title.Length);
            Assert.Equal(expectedSubtitle!.Length, saved.Subtitle!.Length);
            Assert.Equal(expectedLink!.Length, saved.LinkUrl!.Length);
            Assert.Equal(before + 1, await env.Db.Banners.AsNoTracking().CountAsync());
        }
        else
        {
            Assert.IsType<ViewResult>(result);
            Assert.False(controller.ModelState.IsValid);
            Assert.Equal(before, await env.Db.Banners.AsNoTracking().CountAsync());
        }
    }

    [Theory]
    [InlineData(50, true)]
    [InlineData(51, false)]
    public async Task CouponCreate_EnforcesCodeMaxLength_AtBoundary(int length, bool shouldAccept)
    {
        await using var env = await DbEnv.CreateAsync();
        var http = BuildHttp(NewId("admin"), "admin@db016.test", "Admin");
        var controller = BuildCouponsController(env.Db, http);
        var coupon = new Coupon
        {
            Code = new string('A', length),
            DiscountPercent = 10,
            IsActive = true
        };

        var before = await env.Db.Coupons.AsNoTracking().CountAsync();
        var result = await controller.Create(coupon);

        if (shouldAccept)
        {
            Assert.IsType<RedirectToActionResult>(result);
            var saved = await env.Db.Coupons.AsNoTracking().SingleAsync(c => c.Code == coupon.Code);
            Assert.Equal(length, saved.Code.Length);
            Assert.Equal(before + 1, await env.Db.Coupons.AsNoTracking().CountAsync());
        }
        else
        {
            Assert.IsType<ViewResult>(result);
            Assert.False(controller.ModelState.IsValid);
            Assert.Equal(before, await env.Db.Coupons.AsNoTracking().CountAsync());
        }
    }

    // -------------------------------------------------------------------------
    // ChatHub / Admin HTTP chat boundary + sender-name truncation
    // -------------------------------------------------------------------------

    private sealed class RecordingHubClients : IHubCallerClients, IHubClients
    {
        public List<(string Target, string Method, object?[] Args)> Sent { get; } = new();

        private sealed class Proxy : IClientProxy
        {
            private readonly RecordingHubClients _owner;
            private readonly string _target;
            public Proxy(RecordingHubClients owner, string target) { _owner = owner; _target = target; }
            public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default)
            {
                _owner.Sent.Add((_target, method, args));
                return Task.CompletedTask;
            }
        }

        private IClientProxy ProxyFor(string target) => new Proxy(this, target);
        public IClientProxy Caller => ProxyFor("Caller");
        public IClientProxy Others => ProxyFor("Others");
        public IClientProxy All => ProxyFor("All");
        public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => ProxyFor("AllExcept");
        public IClientProxy Client(string connectionId) => ProxyFor("Client:" + connectionId);
        public IClientProxy Clients(IReadOnlyList<string> connectionIds) => ProxyFor("Clients");
        public IClientProxy Group(string groupName) => ProxyFor("Group:" + groupName);
        public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => ProxyFor("GroupExcept:" + groupName);
        public IClientProxy Groups(IReadOnlyList<string> groupNames) => ProxyFor("Groups");
        public IClientProxy User(string userId) => ProxyFor("User:" + userId);
        public IClientProxy Users(IReadOnlyList<string> userIds) => ProxyFor("Users");
        public IClientProxy OthersInGroup(string groupName) => ProxyFor("OthersInGroup:" + groupName);
    }

    private sealed class RecordingGroupManager : IGroupManager
    {
        public Task AddToGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
        public Task RemoveFromGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }

    private sealed class FakeHubContext : IHubContext<ChatHub>
    {
        public RecordingHubClients Recording { get; } = new();
        public IHubClients Clients => Recording;
        public IGroupManager Groups { get; } = new RecordingGroupManager();
    }

    private sealed class FakeHubCallerContext : HubCallerContext
    {
        public FakeHubCallerContext(string? userId, ClaimsPrincipal user)
        {
            ConnectionId = "conn-db016";
            UserIdentifier = userId;
            User = user;
        }

        public override string ConnectionId { get; }
        public override string? UserIdentifier { get; }
        public override ClaimsPrincipal? User { get; }
        public override IDictionary<object, object?> Items { get; } = new Dictionary<object, object?>();
        public override Microsoft.AspNetCore.Http.Features.IFeatureCollection Features { get; } = new Microsoft.AspNetCore.Http.Features.FeatureCollection();
        public override CancellationToken ConnectionAborted { get; } = CancellationToken.None;
        public override void Abort() { }
    }

    private static ChatHub CreateHub(AppDbContext db, string userId, string? userName, params string[] roles)
    {
        var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, userId) };
        if (!string.IsNullOrEmpty(userName)) claims.Add(new Claim(ClaimTypes.Name, userName));
        claims.AddRange(roles.Select(role => new Claim(ClaimTypes.Role, role)));
        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, "TestAuth"));
        return new ChatHub(db)
        {
            Context = new FakeHubCallerContext(userId, principal),
            Clients = new RecordingHubClients(),
            Groups = new RecordingGroupManager()
        };
    }

    private static AdminChatController CreateAdminChatController(
        AppDbContext db, IHubContext<ChatHub> hub, string userId, string? userName, params string[] roles)
    {
        var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, userId) };
        if (!string.IsNullOrEmpty(userName)) claims.Add(new Claim(ClaimTypes.Name, userName));
        claims.AddRange(roles.Select(role => new Claim(ClaimTypes.Role, role)));
        return new AdminChatController(db, hub)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(claims, "TestAuth"))
                }
            }
        };
    }

    [Fact]
    public async Task ChatHub_MessageBoundary_2000Accepted_2001Rejected()
    {
        await using var env = await DbEnv.CreateAsync();
        await AddUserAsync(env.Db, NewId("cust"), "Khách Hàng");
        var hub = CreateHub(env.Db, (await env.Db.Users.AsNoTracking().SingleAsync()).Id, null, "Customer");

        var overlong = await Assert.ThrowsAsync<HubException>(() => hub.SendMessage("", new string('m', 2001)));
        Assert.Contains("2000", overlong.Message);
        Assert.Equal(0, await env.Db.ChatMessages.AsNoTracking().CountAsync());

        var accepted = new string('m', 2000);
        await hub.SendMessage("", accepted);
        var saved = await env.Db.ChatMessages.AsNoTracking().SingleAsync();
        Assert.Equal(2000, saved.Message.Length);
        Assert.Equal(accepted, saved.Message);
    }

    [Fact]
    public async Task ChatHub_TruncatesDerivedSenderNameTo100_ForCustomerAndAdmin()
    {
        await using var env = await DbEnv.CreateAsync();
        var customer = await AddUserAsync(env.Db, NewId("cust"), new string('c', 150));
        var admin = await AddUserAsync(env.Db, NewId("admin"), new string('a', 150));

        var customerHub = CreateHub(env.Db, customer.Id, customer.UserName, "Customer");
        await customerHub.SendMessage("", "Xin chào");

        var adminHub = CreateHub(env.Db, admin.Id, admin.UserName, "Admin");
        await adminHub.SendMessage(customer.Id, "Phản hồi");

        var rows = await env.Db.ChatMessages.AsNoTracking().OrderBy(m => m.Id).ToListAsync();
        Assert.Equal(2, rows.Count);
        Assert.All(rows, row => Assert.Equal(100, row.SenderName.Length));
        Assert.Equal(new string('c', 100), rows[0].SenderName);
        Assert.Equal(new string('a', 100), rows[1].SenderName);
    }

    [Fact]
    public async Task ChatHub_AcceptsRoomId100_AndRejects101()
    {
        await using var env = await DbEnv.CreateAsync();
        var id100 = new string('r', 100);
        var id101 = new string('q', 101);
        await AddUserAsync(env.Db, id100, "Khách 100");
        await AddUserAsync(env.Db, id101, "Khách 101");

        var hub100 = CreateHub(env.Db, id100, "khach100@db016.test", "Customer");
        await hub100.SendMessage("", "Tin hợp lệ");
        var hub101 = CreateHub(env.Db, id101, "khach101@db016.test", "Customer");
        var ex = await Assert.ThrowsAsync<HubException>(() => hub101.SendMessage("", "Tin quá dài"));
        Assert.Contains("100", ex.Message);

        var saved = await env.Db.ChatMessages.AsNoTracking().SingleAsync();
        Assert.Equal(id100, saved.RoomId);
        Assert.Equal(100, saved.RoomId.Length);
    }

    [Fact]
    public async Task AdminHttpSend_EnforcesBoundaries_AndTruncatesSenderName()
    {
        await using var env = await DbEnv.CreateAsync();
        var admin = await AddUserAsync(env.Db, NewId("admin"), new string('a', 150));
        var customer = await AddUserAsync(env.Db, new string('c', 100), "Khách Dài");
        var hub = new FakeHubContext();
        var controller = CreateAdminChatController(env.Db, hub, admin.Id, admin.UserName, "Admin");

        var accepted = await controller.Send(customer.Id, new string('m', 2000));
        Assert.IsType<JsonResult>(accepted);
        var rejected = await controller.Send(customer.Id, new string('m', 2001));
        Assert.IsType<BadRequestObjectResult>(rejected);
        var overlongRoom = await controller.Send(new string('r', 101), "Xin chào");
        Assert.IsType<BadRequestObjectResult>(overlongRoom);

        var saved = await env.Db.ChatMessages.AsNoTracking().SingleAsync();
        Assert.Equal(2000, saved.Message.Length);
        Assert.Equal(100, saved.SenderName.Length);
        Assert.Equal(new string('a', 100), saved.SenderName);
    }

    // -------------------------------------------------------------------------
    // Address book: shared constants/view maxlength, server validation,
    // and antiforgery/HTTP attribute contract on Delete
    // -------------------------------------------------------------------------

    [Fact]
    public void AllLayers_ShareUserAddressLengths_AndViewsDeclareMaxlength()
    {
        AssertPublicIntConst(typeof(UserAddress), "ReceiverNameMaxLength", 100);
        AssertPublicIntConst(typeof(UserAddress), "PhoneMaxLength", 20);
        AssertPublicIntConst(typeof(UserAddress), "AddressPartMaxLength", 100);
        AssertPublicIntConst(typeof(UserAddress), "DetailMaxLength", 300);

        using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite("DataSource=:memory:").Options);
        var entity = db.Model.FindEntityType(typeof(UserAddress))!;
        Assert.Equal(100, entity.FindProperty(nameof(UserAddress.ReceiverName))!.GetMaxLength());
        Assert.Equal(20, entity.FindProperty(nameof(UserAddress.Phone))!.GetMaxLength());
        Assert.Equal(100, entity.FindProperty(nameof(UserAddress.Province))!.GetMaxLength());
        Assert.Equal(100, entity.FindProperty(nameof(UserAddress.District))!.GetMaxLength());
        Assert.Equal(100, entity.FindProperty(nameof(UserAddress.Ward))!.GetMaxLength());
        Assert.Equal(300, entity.FindProperty(nameof(UserAddress.Detail))!.GetMaxLength());

        var create = ReadRepoFile("TaiNgheVN.Web", "Views", "Addresses", "Create.cshtml");
        var edit = ReadRepoFile("TaiNgheVN.Web", "Views", "Addresses", "Edit.cshtml");
        foreach (var html in new[] { create, edit })
        {
            Assert.Contains("maxlength=\"@UserAddress.ReceiverNameMaxLength\"", html);
            Assert.Contains("maxlength=\"@UserAddress.PhoneMaxLength\"", html);
            Assert.Contains("maxlength=\"@UserAddress.DetailMaxLength\"", html);
        }
    }

    [Fact]
    public void AddressesController_Delete_RetainsHttpPostAndValidateAntiForgeryToken()
    {
        const BindingFlags publicInstance = BindingFlags.Public | BindingFlags.Instance;
        var delete = typeof(AddressesController).GetMethod(
            nameof(AddressesController.Delete), publicInstance, null, new[] { typeof(int) }, null);
        Assert.NotNull(delete);
        Assert.NotNull(delete!.GetCustomAttribute<HttpPostAttribute>());
        Assert.NotNull(delete.GetCustomAttribute<ValidateAntiForgeryTokenAttribute>());

        var createPost = typeof(AddressesController).GetMethod(
            nameof(AddressesController.Create), publicInstance, null, new[] { typeof(UserAddress) }, null);
        var editPost = typeof(AddressesController).GetMethod(
            nameof(AddressesController.Edit), publicInstance, null, new[] { typeof(int), typeof(UserAddress) }, null);
        var setDefaultPost = typeof(AddressesController).GetMethod(
            nameof(AddressesController.SetDefault), publicInstance, null, new[] { typeof(int) }, null);
        foreach (var action in new[] { createPost, editPost, setDefaultPost, delete })
        {
            Assert.NotNull(action);
            Assert.NotNull(action!.GetCustomAttribute<HttpPostAttribute>());
            Assert.NotNull(action.GetCustomAttribute<ValidateAntiForgeryTokenAttribute>());
        }

        var privateWithAttributes = typeof(AddressesController)
            .GetMethods(BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(m => m.GetCustomAttribute<HttpPostAttribute>() != null
                || m.GetCustomAttribute<ValidateAntiForgeryTokenAttribute>() != null)
            .ToList();
        Assert.Empty(privateWithAttributes);
    }

    private static AddressesController BuildAddressesController(AppDbContext db, DefaultHttpContext http)
    {
        var locations = new VnLocationsService(
            Path.Combine(Path.GetTempPath(), $"missing-vn-db016-{Guid.NewGuid():N}.json"));
        return new AddressesController(db, CreateUserManager(db), locations)
        {
            ControllerContext = new ControllerContext { HttpContext = http },
            TempData = new TempDataDictionary(http, new DummyTempDataProvider())
        };
    }

    [Theory]
    [InlineData("ReceiverName", 101, "100")]
    [InlineData("Phone", 21, "20")]
    [InlineData("Province", 101, "100")]
    [InlineData("District", 101, "100")]
    [InlineData("Ward", 101, "100")]
    [InlineData("Detail", 301, "300")]
    public async Task AddressCreate_RejectsOverlongFields_WithoutPersisting(
        string field, int length, string expectedMaxText)
    {
        await using var env = await DbEnv.CreateAsync();
        var user = await AddUserAsync(env.Db, NewId("buyer"), "Người Mua");
        var http = BuildHttp(user.Id, user.Email!, "Customer");
        var controller = BuildAddressesController(env.Db, http);
        var addr = new UserAddress
        {
            ReceiverName = "Người nhận",
            Phone = "0901234567",
            Detail = "123 Đường Test"
        };
        var overlong = new string('x', length);
        switch (field)
        {
            case "ReceiverName": addr.ReceiverName = overlong; break;
            case "Phone": addr.Phone = overlong; break;
            case "Province": addr.Province = overlong; break;
            case "District": addr.District = overlong; break;
            case "Ward": addr.Ward = overlong; break;
            case "Detail": addr.Detail = overlong; break;
            default: throw new ArgumentOutOfRangeException(nameof(field));
        }

        var result = await controller.Create(addr);

        Assert.IsType<ViewResult>(result);
        Assert.False(controller.ModelState.IsValid);
        var errors = controller.ModelState.Values.SelectMany(v => v.Errors).Select(e => e.ErrorMessage).ToList();
        Assert.Contains(errors, e => e.Contains(expectedMaxText));
        Assert.Equal(0, await env.Db.UserAddresses.AsNoTracking().CountAsync());
    }

    [Fact]
    public async Task AddressCreate_AcceptsBoundaryTrimmedFields_AndPersistsNormalized()
    {
        await using var env = await DbEnv.CreateAsync();
        var user = await AddUserAsync(env.Db, NewId("buyer"), "Người Mua");
        var controller = BuildAddressesController(env.Db, BuildHttp(user.Id, user.Email!, "Customer"));
        var receiver = "  " + new string('r', 100) + "  ";
        var detail = "  " + new string('d', 300) + "  ";
        var addr = new UserAddress
        {
            ReceiverName = receiver,
            Phone = " 0912345678 ",
            Detail = detail
        };

        var result = await controller.Create(addr);

        Assert.IsType<RedirectToActionResult>(result);
        Assert.Null(controller.TempData["Error"]);
        var saved = await env.Db.UserAddresses.AsNoTracking().SingleAsync();
        Assert.Equal(user.Id, saved.UserId);
        Assert.Equal(100, saved.ReceiverName.Length);
        Assert.Equal(new string('r', 100), saved.ReceiverName);
        Assert.Equal("0912345678", saved.Phone);
        Assert.Equal(300, saved.Detail.Length);
        Assert.Equal(new string('d', 300), saved.Detail);
    }

    [Fact]
    public async Task AddressEdit_RejectsOverlongDetail_AndPreservesExistingRow()
    {
        await using var env = await DbEnv.CreateAsync();
        var user = await AddUserAsync(env.Db, NewId("buyer"), "Người Mua");
        var existing = new UserAddress
        {
            UserId = user.Id,
            ReceiverName = "Tên Cũ",
            Phone = "0901234567",
            Province = "TP.HCM",
            Detail = "Địa chỉ cũ",
            IsDefault = true
        };
        env.Db.UserAddresses.Add(existing);
        await env.Db.SaveChangesAsync();
        var controller = BuildAddressesController(env.Db, BuildHttp(user.Id, user.Email!, "Customer"));
        var posted = new UserAddress
        {
            Id = existing.Id,
            ReceiverName = "Tên Mới",
            Phone = "0901234567",
            Province = "TP.HCM",
            Detail = new string('d', 301),
            IsDefault = true
        };

        var result = await controller.Edit(existing.Id, posted);

        Assert.IsType<ViewResult>(result);
        Assert.False(controller.ModelState.IsValid);
        var errors = controller.ModelState.Values.SelectMany(v => v.Errors).Select(e => e.ErrorMessage).ToList();
        Assert.Contains(errors, e => e.Contains("300"));
        env.Db.ChangeTracker.Clear();
        var saved = await env.Db.UserAddresses.AsNoTracking().SingleAsync(a => a.Id == existing.Id);
        Assert.Equal("Tên Cũ", saved.ReceiverName);
        Assert.Equal("Địa chỉ cũ", saved.Detail);
    }

    [Fact]
    public async Task AddressEdit_AcceptsBoundaryTrimmedFields_AndPersistsNormalized()
    {
        await using var env = await DbEnv.CreateAsync();
        var user = await AddUserAsync(env.Db, NewId("buyer"), "Người Mua");
        var existing = new UserAddress
        {
            UserId = user.Id,
            ReceiverName = "Tên Cũ",
            Phone = "0901234567",
            Detail = "Địa chỉ cũ",
            IsDefault = true
        };
        env.Db.UserAddresses.Add(existing);
        await env.Db.SaveChangesAsync();
        var controller = BuildAddressesController(env.Db, BuildHttp(user.Id, user.Email!, "Customer"));
        var receiver = "  " + new string('r', 100) + "  ";
        var detail = "  " + new string('d', 300) + "  ";
        var posted = new UserAddress
        {
            Id = existing.Id,
            ReceiverName = receiver,
            Phone = " 0901234567 ",
            Detail = detail,
            IsDefault = true
        };

        var result = await controller.Edit(existing.Id, posted);

        Assert.IsType<RedirectToActionResult>(result);
        Assert.Null(controller.TempData["Error"]);
        env.Db.ChangeTracker.Clear();
        var saved = await env.Db.UserAddresses.AsNoTracking().SingleAsync(a => a.Id == existing.Id);
        Assert.Equal(new string('r', 100), saved.ReceiverName);
        Assert.Equal("0901234567", saved.Phone);
        Assert.Equal(new string('d', 300), saved.Detail);
    }
}

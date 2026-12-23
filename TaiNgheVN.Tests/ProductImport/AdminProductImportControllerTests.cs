using System.IO.Compression;
using System.Reflection;
using System.Security.Claims;
using System.Text;
using ClosedXML.Excel;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Infrastructure.Services;
using TaiNgheVN.Web.Areas.Admin.Models;
using TaiNgheVN.Web.Services;
using TaiNgheVN.Web.Services.ProductImport;
using AdminProductsController = TaiNgheVN.Web.Areas.Admin.Controllers.ProductsController;

namespace TaiNgheVN.Tests.ProductImport;

public class AdminProductImportControllerTests
{
    private static readonly byte[] JpegBytes = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0x00, 0x01];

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

    private sealed class Env : IAsyncDisposable
    {
        public required SqliteConnection Connection { get; init; }
        public required AppDbContext Db { get; init; }
        public required string WebRoot { get; init; }
        public required string PreviewRoot { get; init; }
        public required ProductImportPreviewStore PreviewStore { get; init; }
        public required ProductImportService ImportService { get; init; }
        public required LocalFileStorageService Storage { get; init; }

        public AdminProductsController Controller(string userId = "admin-1", bool isAdmin = true)
        {
            var roles = isAdmin ? new[] { "Admin", "Manager" } : new[] { "Manager" };
            var claims = new List<Claim>
            {
                new(ClaimTypes.NameIdentifier, userId),
                new(ClaimTypes.Name, userId + "@test.vn")
            };
            claims.AddRange(roles.Select(r => new Claim(ClaimTypes.Role, r)));
            var http = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(claims, "TestAuth"))
            };
            var controller = new AdminProductsController(Db, ImportService)
            {
                ControllerContext = new ControllerContext { HttpContext = http },
                TempData = new TempDataDictionary(http, new DummyTempDataProvider())
            };
            return controller;
        }

        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
            await Connection.DisposeAsync();
            foreach (var dir in new[] { WebRoot, PreviewRoot })
            {
                try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { /* best effort */ }
            }
        }
    }

    private static async Task<Env> CreateEnvAsync()
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        await db.Database.ExecuteSqlRawAsync(
            "DELETE FROM ProductImages; DELETE FROM StockLogs; DELETE FROM AuditLogs; DELETE FROM ProductVariants; DELETE FROM Products; DELETE FROM Categories;");
        var webRoot = Path.Combine(Path.GetTempPath(), "tainghevn-ctrl-web-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(webRoot, "user-uploads", "products"));
        var previewRoot = Path.Combine(Path.GetTempPath(), "tainghevn-ctrl-preview-" + Guid.NewGuid().ToString("N"));
        var storage = new LocalFileStorageService(new StubWebHostEnvironment(webRoot));
        var previewStore = new ProductImportPreviewStore(previewRoot);
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection().BuildServiceProvider();
        var accessor = new HttpContextAccessor { HttpContext = new DefaultHttpContext { RequestServices = services } };
        var stock = new StockService(db);
        var audit = new AuditLogger(db, accessor);
        var importService = new ProductImportService(db, storage, stock, audit, previewStore, accessor);
        return new Env
        {
            Connection = connection, Db = db, WebRoot = webRoot, PreviewRoot = previewRoot,
            PreviewStore = previewStore, ImportService = importService, Storage = storage
        };
    }

    private static IFormFile UploadFile(string name, byte[] bytes)
        => new FormFile(new MemoryStream(bytes), 0, bytes.Length, "file", name);

    private static IFormFile Csv(string text)
        => UploadFile("data.csv", Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(text)).ToArray());

    private static string CsvLine(params string[] cells)
        => string.Join(",", cells.Select(ProductImportFileCodec.EscapeCsvCell));

    private static byte[] Zip(params (string Name, byte[] Bytes)[] entries)
    {
        using var ms = new MemoryStream();
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, true))
        {
            foreach (var (name, bytes) in entries)
            {
                var entry = archive.CreateEntry(name);
                using var stream = entry.Open();
                stream.Write(bytes);
            }
        }
        return ms.ToArray();
    }

    [Fact]
    public async Task Index_sets_without_variant_count_and_legacy_constructor_still_works()
    {
        await using var env = await CreateEnvAsync();
        var cat = new Category { Name = "Test" };
        env.Db.Categories.Add(cat);
        await env.Db.SaveChangesAsync();
        env.Db.Products.Add(new Product { Name = "No Variant Product", CategoryId = cat.Id, Price = 1000 });
        await env.Db.SaveChangesAsync();

        var legacy = new AdminProductsController(env.Db);
        var result = await legacy.Index(null, null, null, 1);

        Assert.IsType<ViewResult>(result);
        Assert.Equal(1, legacy.ViewBag.ProductsWithoutVariantsCount);
    }

    [Fact]
    public async Task Admin_index_view_contains_import_export_buttons()
    {
        await using var env = await CreateEnvAsync();
        var controller = env.Controller();
        await controller.Index(null, null, null, 1);
        var viewPath = Path.Combine(FindRepoRoot(), "TaiNgheVN.Web", "Areas", "Admin", "Views", "Products", "Index.cshtml");
        var source = await File.ReadAllTextAsync(viewPath);
        Assert.Contains("asp-action=\"Import\"", source);
        Assert.Contains("asp-action=\"Export\"", source);
        Assert.Contains("asp-action=\"ImportTemplate\"", source);
        Assert.Contains("ProductsWithoutVariantsCount", source);
    }

    [Fact]
    public async Task Template_and_export_return_expected_files_and_skip_products_without_variants()
    {
        await using var env = await CreateEnvAsync();
        var catA = new Category { Name = "IEM Test" };
        var catB = new Category { Name = "Over Test" };
        env.Db.Categories.AddRange(catA, catB);
        await env.Db.SaveChangesAsync();
        var withVariant = new Product { Name = "Export Match", CategoryId = catA.Id, Price = 1000000, Brand = "B" };
        var noVariant = new Product { Name = "Export No Variant", CategoryId = catA.Id, Price = 1000, Brand = "B" };
        env.Db.Products.AddRange(withVariant, noVariant);
        await env.Db.SaveChangesAsync();
        env.Db.ProductVariants.Add(new ProductVariant
        {
            ProductId = withVariant.Id, SKU = "EXP-1", Color = "Đen", OptionName = "Mặc định",
            PriceType = "fixed", Price = 1000000, Stock = 2
        });
        await env.Db.SaveChangesAsync();

        var controller = env.Controller();
        var csv = await controller.Export("csv", "Export", catA.Id, null);
        var csvFile = Assert.IsType<FileContentResult>(csv);
        Assert.Contains("text/csv", csvFile.ContentType, StringComparison.OrdinalIgnoreCase);
        var csvText = Encoding.UTF8.GetString(csvFile.FileContents);
        Assert.Contains("EXP-1", csvText);
        Assert.DoesNotContain("Export No Variant", csvText);

        var xlsx = await controller.Export("xlsx", "Export", catA.Id, null);
        var xlsxFile = Assert.IsType<FileContentResult>(xlsx);
        Assert.Contains("spreadsheetml", xlsxFile.ContentType, StringComparison.OrdinalIgnoreCase);
        using (var wb = new XLWorkbook(new MemoryStream(xlsxFile.FileContents)))
            Assert.Contains("EXP-1", wb.Worksheet(1).CellsUsed().Select(c => c.GetString()));

        var template = await controller.ImportTemplate("xlsx");
        var templateFile = Assert.IsType<FileContentResult>(template);
        using (var wb = new XLWorkbook(new MemoryStream(templateFile.FileContents)))
        {
            Assert.True(wb.TryGetWorksheet("DanhMuc", out var catSheet));
            var names = catSheet.CellsUsed().Select(c => c.GetString()).ToList();
            Assert.Contains("IEM Test", names);
            Assert.Contains("Over Test", names);
        }

        var csvTemplate = await controller.ImportTemplate("csv");
        Assert.Contains("sku,product_name", Encoding.UTF8.GetString(Assert.IsType<FileContentResult>(csvTemplate).FileContents));
    }

    [Fact]
    public async Task Import_preview_confirm_image_and_cancel_flow_enforces_owner()
    {
        await using var env = await CreateEnvAsync();
        var cat = new Category { Name = "IEM Test" };
        env.Db.Categories.Add(cat);
        await env.Db.SaveChangesAsync();
        var header = "sku,product_name,brand,category_name,description,tech_specs,product_price,color,option_name,price_type,price,extra_price,stock";
        var csv = header + "\n" +
            CsvLine("CTRL-1", "Controller Product", "Brand", "IEM Test", "Mô tả", "", "1000000", "Đen", "Mặc định", "fixed", "1000000", "", "1") + "\n";
        var zip = Zip(("CTRL-1.jpg", JpegBytes));

        var admin = env.Controller("admin-1", true);
        var getResult = await admin.Import();
        Assert.IsType<ViewResult>(getResult);

        var postResult = await admin.Import(Csv(csv), UploadFile("images.zip", zip), null);
        var redirect = Assert.IsType<RedirectToActionResult>(postResult);
        Assert.Equal("ImportPreview", redirect.ActionName);
        var token = Assert.IsType<string>(redirect.RouteValues!["token"]);

        var manager = env.Controller("manager-1", false);
        var denied = await manager.ImportPreview(token);
        var deniedRedirect = Assert.IsType<RedirectToActionResult>(denied);
        Assert.Equal("Import", deniedRedirect.ActionName);
        Assert.NotNull(manager.TempData["Error"]);

        var preview = await admin.ImportPreview(token);
        var previewView = Assert.IsType<ViewResult>(preview);
        var info = Assert.IsType<ProductImportPreviewInfo>(previewView.Model);
        Assert.Equal(1, info.CreateCount);
        Assert.Equal(0, info.ErrorCount);
        var imageEntry = Assert.Single(info.Images);

        var imageResult = await admin.ImportPreviewImage(token, imageEntry.Id);
        Assert.IsType<PhysicalFileResult>(imageResult);
        Assert.IsType<NotFoundResult>(await manager.ImportPreviewImage(token, imageEntry.Id));

        var confirm = await admin.ImportConfirm(token);
        var file = Assert.IsType<FileContentResult>(confirm);
        Assert.Contains("text/csv", file.ContentType, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("product-import-result", file.FileDownloadName, StringComparison.OrdinalIgnoreCase);
        Assert.NotEmpty(file.FileContents);
        Assert.Single(await env.Db.Products.Where(p => p.Name == "Controller Product").ToListAsync());
        Assert.Single(await env.Db.ProductVariants.Where(v => v.SKU == "CTRL-1").ToListAsync());

        var postAgain = await admin.Import(Csv(csv), UploadFile("images.zip", zip), null);
        var token2 = Assert.IsType<string>(Assert.IsType<RedirectToActionResult>(postAgain).RouteValues!["token"]);
        var cancel = await admin.ImportCancel(token2);
        Assert.IsType<RedirectToActionResult>(cancel);
        Assert.Null(await env.PreviewStore.LoadAsync(token2, "admin-1"));
    }

    [Fact]
    public async Task Import_invalid_file_shows_error_on_import_view()
    {
        await using var env = await CreateEnvAsync();
        var controller = env.Controller();
        var result = await controller.Import(Csv("product_name,stock\nA,1\n"), null, null);

        var view = Assert.IsType<ViewResult>(result);
        Assert.Equal("Import", view.ViewName);
        Assert.NotNull(controller.TempData["Error"]);
        Assert.Null(controller.TempData["Success"]);
    }

    [Fact]
    public void Admin_controller_has_required_security_attributes()
    {
        var type = typeof(AdminProductsController);
        var authorize = Assert.Single(type.GetCustomAttributes<AuthorizeAttribute>());
        Assert.Contains("Admin", authorize.Roles);
        Assert.Contains("Manager", authorize.Roles);

        foreach (var actionName in new[] { "Import", "ImportConfirm", "ImportCancel" })
        {
            var postMethod = type.GetMethods().Single(m =>
                m.Name == actionName && m.GetCustomAttributes<HttpPostAttribute>().Any());
            Assert.NotNull(postMethod.GetCustomAttribute<ValidateAntiForgeryTokenAttribute>());
        }

        var importPost = type.GetMethods().Single(m =>
            m.Name == "Import" && m.GetCustomAttributes<HttpPostAttribute>().Any());
        var sizeLimit = importPost.GetCustomAttribute<RequestSizeLimitAttribute>();
        Assert.NotNull(sizeLimit);
        var formLimits = importPost.GetCustomAttribute<RequestFormLimitsAttribute>();
        Assert.NotNull(formLimits);
    }

    private static string FindRepoRoot()
    {
        var configured = Environment.GetEnvironmentVariable("TAINGHEVN_REPO_ROOT");
        if (!string.IsNullOrWhiteSpace(configured) &&
            File.Exists(Path.Combine(configured, "TaiNgheVN.sln")))
            return configured;

        foreach (var start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            var dir = new DirectoryInfo(start);
            while (dir is not null)
            {
                if (File.Exists(Path.Combine(dir.FullName, "TaiNgheVN.sln"))) return dir.FullName;
                dir = dir.Parent;
            }
        }
        throw new InvalidOperationException("Không tìm thấy thư mục repo.");
    }
}

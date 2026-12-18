using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using ClosedXML.Excel;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Core.Pricing;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Web.Services;

namespace TaiNgheVN.Tests;

public class SwarmHardeningTests
{
    // =========================================================================
    // 1. OrderMath hardening tests
    // =========================================================================

    [Theory]
    [InlineData(1_000_000, -10, 0)]
    [InlineData(1_000_000, 0, 0)]
    [InlineData(1_000_000, 100, 1_000_000)]
    [InlineData(1_000_000, 150, 1_000_000)]
    [InlineData(1_000_000, int.MaxValue, 1_000_000)]
    [InlineData(0, 50, 0)]
    [InlineData(-500_000, 50, 0)]
    public void OrderMath_DiscountHelpers_ClampPercentOutside0To100(long total, int percent, long expected)
    {
        Assert.Equal(expected, OrderMath.MembershipDiscountAmount(total, percent));
        Assert.Equal(expected, OrderMath.CouponDiscountAmount(total, percent));
    }

    [Theory]
    [InlineData(1_000_000, 50_000, 100_000, 850_000)]
    [InlineData(1_000_000, 700_000, 500_000, 0)]
    [InlineData(500_000, 500_000, 1, 0)]
    [InlineData(500_000, -100_000, -50_000, 500_000)]
    [InlineData(0, 10_000, 10_000, 0)]
    [InlineData(-100_000, 0, 0, 0)]
    public void OrderMath_GrandTotal_ClampsNonNegative(long subtotal, long membershipDiscount, long couponDiscount, long expected)
    {
        Assert.Equal(expected, OrderMath.GrandTotal(subtotal, membershipDiscount, couponDiscount));
    }

    [Theory]
    [InlineData(500_000, 1, 500_000, 0)]
    [InlineData(500_000, 2, 1_000_000, -100_000)]
    [InlineData(500_000, 1, 0, 100_000)]
    [InlineData(0, 1, 500_000, 500_000)]
    [InlineData(500_000, -1, 500_000, 500_000)]
    public void OrderMath_RefundAmount_ReturnsZeroWhenOrderDiscountedTotalOrInputsNonPositive(
        long unitPrice, int quantity, long orderTotal, long orderDiscountedTotal)
    {
        Assert.Equal(0, OrderMath.RefundAmount(unitPrice, quantity, orderTotal, orderDiscountedTotal));
    }

    // =========================================================================
    // 2. StockService hardening tests (in-memory SQLite relational DB)
    // =========================================================================

    private static (SqliteConnection Connection, AppDbContext Db) CreateSqliteDb()
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(connection)
            .Options;
        var db = new AppDbContext(options);
        db.Database.Migrate();
        return (connection, db);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(-100)]
    public async Task StockService_CanSellAndDeduct_RejectNonPositiveQty(int badQty)
    {
        var (conn, db) = CreateSqliteDb();
        await using var _ = db;
        using var __ = conn;

        var product = new Product { Name = "Sony WH-1000XM5", Price = 7_990_000, Stock = 10 };
        var variant = new ProductVariant { Product = product, SKU = "XM5-BLK", Color = "Black", Stock = 10, PriceType = "fixed", Price = 7_990_000 };
        product.Variants.Add(variant);
        db.Products.Add(product);
        await db.SaveChangesAsync();

        var service = new StockService(db);

        Assert.False(await service.CanSellAsync(product.Id, 0, badQty));
        Assert.False(await service.CanSellAsync(product.Id, variant.Id, badQty));
        Assert.True(await service.CanSellAsync(product.Id, variant.Id, 1));

        var (okProduct, errProduct) = await service.DeductForSaleAsync(product, 0, badQty, "ORD-1", "tester", "u1");
        Assert.False(okProduct);
        Assert.False(string.IsNullOrWhiteSpace(errProduct));

        var (okVariant, errVariant) = await service.DeductForSaleAsync(product, variant.Id, badQty, "ORD-2", "tester", "u1");
        Assert.False(okVariant);
        Assert.False(string.IsNullOrWhiteSpace(errVariant));

        // Verify no stock mutation and no logs created
        var reloadedProduct = await db.Products.Include(p => p.Variants).FirstAsync(p => p.Id == product.Id);
        Assert.Equal(10, reloadedProduct.Stock);
        Assert.Equal(10, reloadedProduct.Variants.Single().Stock);
        Assert.Empty(await db.StockLogs.ToListAsync());
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(-50)]
    public async Task StockService_AdjustAsync_RejectsNegativeNewStock(int negativeStock)
    {
        var (conn, db) = CreateSqliteDb();
        await using var _ = db;
        using var __ = conn;

        var product = new Product { Name = "AirPods Pro 2", Price = 5_990_000, Stock = 8 };
        var variant = new ProductVariant { Product = product, SKU = "APP2-WHT", Color = "White", Stock = 8, PriceType = "fixed", Price = 5_990_000 };
        product.Variants.Add(variant);
        db.Products.Add(product);
        await db.SaveChangesAsync();

        var service = new StockService(db);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            service.AdjustAsync(product.Id, 0, negativeStock, "admin", "u1", "bad adjust"));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            service.AdjustAsync(product.Id, variant.Id, negativeStock, "admin", "u1", "bad variant adjust"));

        Assert.Equal(8, (await db.Products.AsNoTracking().FirstAsync(p => p.Id == product.Id)).Stock);
        Assert.Equal(8, (await db.ProductVariants.AsNoTracking().FirstAsync(v => v.Id == variant.Id)).Stock);
        Assert.Empty(await db.StockLogs.ToListAsync());
    }

    [Fact]
    public async Task StockService_ReturnOnCancelAsync_RestoresProductStockWhenVariantWasDeleted()
    {
        var (conn, db) = CreateSqliteDb();
        await using var _ = db;
        using var __ = conn;

        var product = new Product { Name = "Sennheiser HD 600", Price = 8_500_000, Stock = 4 };
        db.Products.Add(product);
        await db.SaveChangesAsync();

        // ISSUE-DB-007: legacy orphan VariantId is normalized to NULL by migration;
        // the historical VariantInfo snapshot remains for display/audit.
        var order = new Order
        {
            Id = 42,
            ShippingName = "Nguyen Van A",
            ShippingAddress = "123 Le Loi",
            ShippingPhone = "0901234567",
            OrderItems = new List<OrderItem>
            {
                new()
                {
                    ProductId = product.Id,
                    VariantId = null,
                    VariantInfo = "Đen - Mặc định (variant đã xóa)",
                    Quantity = 3,
                    UnitPrice = 8_500_000
                }
            }
        };

        var service = new StockService(db);
        await service.ReturnOnCancelAsync(order, "admin", "u-admin");
        await db.SaveChangesAsync();

        var updatedProduct = await db.Products.AsNoTracking().FirstAsync(p => p.Id == product.Id);
        Assert.Equal(7, updatedProduct.Stock);

        var log = Assert.Single(await db.StockLogs.AsNoTracking().ToListAsync());
        Assert.Equal(product.Id, log.ProductId);
        Assert.Null(log.VariantId);
        Assert.Equal(3, log.ChangeQty);
        Assert.Equal(4, log.OldStock);
        Assert.Equal(7, log.NewStock);
        Assert.Equal(StockChangeType.CancelReturn, log.Type);
        Assert.Equal("Order#42", log.ReferenceId);
        Assert.Contains("Hủy đơn #42", log.Note);
    }

    // =========================================================================
    // 3. UploadValidator hardening tests
    // =========================================================================

    private static IFormFile CreateFormFile(string fileName, byte[] content)
    {
        var stream = new MemoryStream(content);
        return new FormFile(stream, 0, content.Length, "file", fileName);
    }

    [Fact]
    public void UploadValidator_RejectsSpoofedJpgWithInvalidMagicBytes()
    {
        var maliciousPayload = Encoding.UTF8.GetBytes("<script>alert('xss')</script> not a jpeg");
        var spoofedJpg = CreateFormFile("spoofed.jpg", maliciousPayload);

        var error = UploadValidator.Validate(spoofedJpg);
        Assert.NotNull(error);

        // PNG bytes disguised as .jpg should also be rejected
        var pngBytes = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D };
        var pngAsJpg = CreateFormFile("wrong-ext.jpg", pngBytes);
        Assert.NotNull(UploadValidator.Validate(pngAsJpg));
    }

    [Fact]
    public void UploadValidator_AcceptsValidPngAndJpegMagicBytes()
    {
        var validPng = CreateFormFile("headphone.png",
            [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D]);
        var validJpg = CreateFormFile("headphone.jpg",
            [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0x00, 0x01]);
        var validJpeg = CreateFormFile("headphone.JPEG",
            [0xFF, 0xD8, 0xFF, 0xE1, 0x00, 0x10, 0x45, 0x78, 0x69, 0x66, 0x00, 0x00]);

        Assert.Null(UploadValidator.Validate(validPng));
        Assert.Null(UploadValidator.Validate(validJpg));
        Assert.Null(UploadValidator.Validate(validJpeg));
    }

    [Fact]
    public void UploadValidator_ErrorMessagesDoNotEchoRawMaliciousFilenames()
    {
        var maliciousNameBadExt = "<script>alert(1)</script>.exe";
        var badExtFile = CreateFormFile(maliciousNameBadExt, [0x4D, 0x5A, 0x90, 0x00]);
        var extError = UploadValidator.Validate(badExtFile);
        Assert.NotNull(extError);
        Assert.DoesNotContain("<script>", extError, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(maliciousNameBadExt, extError);

        var maliciousNameBadMagic = "\"><img src=x onerror=alert(1)>.jpg";
        var badMagicFile = CreateFormFile(maliciousNameBadMagic, Encoding.UTF8.GetBytes("plain text"));
        var magicError = UploadValidator.Validate(badMagicFile);
        Assert.NotNull(magicError);
        Assert.DoesNotContain("onerror", magicError, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(maliciousNameBadMagic, magicError);

        var maliciousNameTooLarge = "../../etc/passwd<svg>.png";
        var oversizedBytes = new byte[UploadValidator.MaxBytes + 1];
        oversizedBytes[0] = 0x89; oversizedBytes[1] = 0x50; oversizedBytes[2] = 0x4E; oversizedBytes[3] = 0x47;
        var oversizedFile = CreateFormFile(maliciousNameTooLarge, oversizedBytes);
        var sizeError = UploadValidator.Validate(oversizedFile);
        Assert.NotNull(sizeError);
        Assert.DoesNotContain("passwd", sizeError, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(maliciousNameTooLarge, sizeError);
    }

    // =========================================================================
    // 4. ReportExporter hardening tests
    // =========================================================================

    [Fact]
    public void ReportExporter_EmptyRevenueDataset_DoesNotEmitInvalidSumRange()
    {
        var exporter = new ReportExporter();
        var bytes = exporter.ToExcel(
            revenue: new List<RevenueRow>(),
            inventory: new List<InventoryRow>(),
            debts: new List<DebtRow>(),
            from: new DateTime(2026, 12, 1),
            to: new DateTime(2026, 12, 16));

        using var ms = new MemoryStream(bytes);
        using var wb = new XLWorkbook(ms);
        var ws = wb.Worksheet("Doanh thu");

        Assert.Equal("TỔNG", ws.Cell(4, 1).GetString());
        Assert.False(ws.Cell(4, 2).HasFormula);
        Assert.False(ws.Cell(4, 3).HasFormula);
        Assert.DoesNotContain("SUM(B4:B3)", ws.Cell(4, 2).FormulaA1 ?? string.Empty);
        Assert.DoesNotContain("SUM(C4:C3)", ws.Cell(4, 3).FormulaA1 ?? string.Empty);
        Assert.Equal(0, ws.Cell(4, 2).GetValue<int>());
        Assert.Equal(0, ws.Cell(4, 3).GetValue<long>());
    }

    [Theory]
    [InlineData("=SUM(1,1)", "'=SUM(1,1)")]
    [InlineData("+cmd", "'+cmd")]
    [InlineData("-1", "'-1")]
    [InlineData("@A1", "'@A1")]
    [InlineData("\t=1+1", "'\t=1+1")]
    [InlineData("\r=1+1", "'\r=1+1")]
    [InlineData("Normal text", "Normal text")]
    [InlineData("", "")]
    [InlineData(null, "")]
    public void ReportExporter_SanitizeExcelCell_PrefixesFormulaInjectionPayloads(string? input, string expected)
    {
        Assert.Equal(expected, ReportExporter.SanitizeExcelCell(input));
    }

    [Fact]
    public void ReportExporter_ToExcel_SanitizesFormulaInjectionInInventoryAndDebtsSheets()
    {
        var exporter = new ReportExporter();
        var inventory = new List<InventoryRow>
        {
            new("=SUM(1,1)", "+cmd", 5, 1_000_000, 5_000_000, false),
            new("-1", "@A1", 2, 500_000, 1_000_000, true)
        };
        var debts = new List<DebtRow>
        {
            new(101, new DateTime(2026, 12, 15), "=HYPERLINK(\"http://evil\")", "+84901234567", "-COD", "@Pending", 2_000_000, 1)
        };

        var bytes = exporter.ToExcel(new List<RevenueRow>(), inventory, debts, new DateTime(2026, 12, 1), new DateTime(2026, 12, 16));

        using var ms = new MemoryStream(bytes);
        using var wb = new XLWorkbook(ms);

        var wsInv = wb.Worksheet("Ton kho");
        AssertSanitizedExcelCell(wsInv.Cell(4, 1), "=SUM(1,1)");
        AssertSanitizedExcelCell(wsInv.Cell(4, 2), "+cmd");
        AssertSanitizedExcelCell(wsInv.Cell(5, 1), "-1");
        AssertSanitizedExcelCell(wsInv.Cell(5, 2), "@A1");

        var wsDebt = wb.Worksheet("Cong no");
        AssertSanitizedExcelCell(wsDebt.Cell(4, 3), "=HYPERLINK(\"http://evil\")");
        AssertSanitizedExcelCell(wsDebt.Cell(4, 4), "+84901234567");
        AssertSanitizedExcelCell(wsDebt.Cell(4, 5), "-COD");
        AssertSanitizedExcelCell(wsDebt.Cell(4, 6), "@Pending");
    }

    private static void AssertSanitizedExcelCell(IXLCell cell, string rawPayload)
    {
        Assert.False(cell.HasFormula);
        Assert.Equal(XLDataType.Text, cell.DataType);
        // ClosedXML stores a leading '\'' as OOXML quotePrefix="1" (Style.IncludeQuotePrefix)
        // and strips the prefix from GetString(), or keeps it literal in GetString().
        var text = cell.GetString();
        Assert.True(
            cell.Style.IncludeQuotePrefix || text == "'" + rawPayload,
            $"Expected cell to be quote-prefixed text for payload '{rawPayload}', got IncludeQuotePrefix={cell.Style.IncludeQuotePrefix}, Text='{text}'.");
        Assert.Equal(rawPayload, cell.Style.IncludeQuotePrefix ? text : text[1..]);
    }

    // =========================================================================
    // 5. JwtService hardening tests
    // =========================================================================

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("-1440")]
    public void JwtService_NonPositiveExpireMinutes_FallsBackToPositiveDefaultExpiry(string configuredExpireMinutes)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Jwt:Key"] = "ThisIsATestSecretKeyWithAtLeast32Chars!",
                ["Jwt:Issuer"] = "TaiNgheVN-Test",
                ["Jwt:Audience"] = "TaiNgheVN-Test-Mobile",
                ["Jwt:ExpireMinutes"] = configuredExpireMinutes
            })
            .Build();

        var jwt = new JwtService(config);

        Assert.True(jwt.IsEnabled);
        Assert.Equal(JwtService.DefaultExpireMinutes, jwt.ExpireMinutes);
        Assert.True(jwt.ExpireMinutes > 0);

        var before = DateTime.UtcNow;
        var tokenString = jwt.CreateToken("user-123", "test@tainghevn.local", new[] { "Customer" });
        var after = DateTime.UtcNow;

        Assert.False(string.IsNullOrWhiteSpace(tokenString));

        var parsed = new JwtSecurityTokenHandler().ReadJwtToken(tokenString);
        Assert.True(parsed.ValidTo > after, $"Expected token ValidTo ({parsed.ValidTo:O}) to be in the future.");
        Assert.InRange(
            parsed.ValidTo,
            before.AddMinutes(JwtService.DefaultExpireMinutes - 1),
            after.AddMinutes(JwtService.DefaultExpireMinutes + 1));
        Assert.Equal("user-123", parsed.Subject);
        Assert.Contains(parsed.Claims, c => c.Type == JwtRegisteredClaimNames.Email && c.Value == "test@tainghevn.local");
        Assert.Contains(parsed.Claims, c => c.Type == ClaimTypes.Role && c.Value == "Customer");
    }
}

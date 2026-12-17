using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using ClosedXML.Excel;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Web.Areas.Admin.Controllers;
using TaiNgheVN.Web.Services;

namespace TaiNgheVN.Tests;

/// <summary>
/// Regression tests for ISSUE-ADMIN-009: ReportExporter.ToPdf must not silently
/// truncate detail tables (old Take(40)/Take(30)/Take(40) caps) while summary
/// totals are computed over the full input lists. PDF details must include every
/// row and agree with Excel/UI totals.
/// </summary>
public class AuditFix_ISSUE_ADMIN_009_Tests
{
    private static string N0(long value) => value.ToString("N0", CultureInfo.CurrentCulture);

    private static List<string> PdfLines(byte[] bytes)
    {
        var text = PdfText.Extract(bytes);
        return text.Split('\n')
            .Select(l => l.Trim())
            .Where(l => l.Length > 0)
            .ToList();
    }

    [Fact]
    public void ToPdf_RevenueBeyond40Rows_RendersEveryRowAndMatchingTotal()
    {
        const int rowCount = 60;
        var revenue = Enumerable.Range(0, rowCount)
            .Select(i => new RevenueRow(
                new DateTime(2026, 1, 1).AddDays(i),
                (i % 3) + 1,
                1_000_000L + i * 123_457L))
            .ToList();
        var totalRev = revenue.Sum(r => r.Revenue);

        var bytes = new ReportExporter().ToPdf(
            revenue,
            new List<InventoryRow>(),
            new List<DebtRow>(),
            new DateTime(2026, 1, 1),
            new DateTime(2026, 3, 1));

        Assert.True(bytes.Length > 4);
        Assert.Equal("%PDF", Encoding.ASCII.GetString(bytes, 0, 4));

        var lines = PdfLines(bytes);
        var dateLines = lines.Where(l => Regex.IsMatch(l, @"^\d{2}/\d{2}$")).ToList();

        Assert.Equal(rowCount, dateLines.Count);
        Assert.Equal(
            revenue.Select(r => r.Date.ToString("dd/MM")).ToList(),
            dateLines);

        foreach (var row in revenue)
            Assert.Contains(N0(row.Revenue), lines);

        Assert.Contains(lines, l =>
            l.Contains($"Tong doanh thu: {N0(totalRev)} d", StringComparison.Ordinal) &&
            l.Contains($"Ton kho: {N0(0)} d", StringComparison.Ordinal) &&
            l.Contains($"Cong no: {N0(0)} d", StringComparison.Ordinal));
    }

    [Fact]
    public void ToPdf_LowStockInventoryBeyond30Rows_RendersEveryLowStockProductAndSubtotal()
    {
        var lowStock = Enumerable.Range(1, 35)
            .Select(i => new InventoryRow(
                $"INVROW{i:0000}",
                $"SKU-{i:0000}",
                i % 5,
                100_000L + i * 1_000L,
                (long)(i % 5) * (100_000L + i * 1_000L),
                true))
            .ToList();
        var healthy = Enumerable.Range(1, 5)
            .Select(i => new InventoryRow(
                $"INVOK{i:0000}",
                $"SKU-OK-{i:0000}",
                50,
                500_000L,
                25_000_000L,
                false))
            .ToList();
        var inventory = lowStock.Concat(healthy).ToList();
        var totalStockVal = inventory.Sum(i => i.Value);
        var lowStockVal = lowStock.Sum(i => i.Value);

        var bytes = new ReportExporter().ToPdf(
            new List<RevenueRow>(),
            inventory,
            new List<DebtRow>(),
            new DateTime(2026, 1, 1),
            new DateTime(2026, 3, 1));

        var lines = PdfLines(bytes);

        foreach (var row in lowStock)
            Assert.Contains(row.Name, lines);

        Assert.Equal(35, lines.Count(l => l.StartsWith("INVROW", StringComparison.Ordinal)));
        Assert.DoesNotContain(lines, l => l.StartsWith("INVOK", StringComparison.Ordinal));
        Assert.Contains(lines, l =>
            l.Contains($"Tong doanh thu: {N0(0)} d", StringComparison.Ordinal) &&
            l.Contains($"Ton kho: {N0(totalStockVal)} d", StringComparison.Ordinal));
        Assert.Contains(lines, l =>
            l.Contains($"Tong gia tri ton kho sap het: {N0(lowStockVal)} d", StringComparison.Ordinal) &&
            l.Contains("(35 dong)", StringComparison.Ordinal));
    }

    [Fact]
    public void ToPdf_DebtsBeyond40Rows_RendersEveryDebtRowAndMatchingTotal()
    {
        var debts = Enumerable.Range(1, 45)
            .Select(i => new DebtRow(
                10000 + i,
                new DateTime(2026, 1, 1).AddDays(i - 1),
                $"DEBTROW{i:0000}",
                $"090000{i:0000}",
                "COD",
                "Pending",
                500_000L + i * 7_777L,
                i % 10))
            .ToList();
        var totalDebt = debts.Sum(d => d.Amount);

        var bytes = new ReportExporter().ToPdf(
            new List<RevenueRow>(),
            new List<InventoryRow>(),
            debts,
            new DateTime(2026, 1, 1),
            new DateTime(2026, 3, 1));

        var lines = PdfLines(bytes);
        var idLines = lines.Where(l => l.StartsWith("#", StringComparison.Ordinal)).ToList();

        Assert.Equal(45, idLines.Count);
        Assert.Equal(debts.Select(d => $"#{d.OrderId}").ToList(), idLines);

        foreach (var row in debts)
        {
            Assert.Contains(row.Customer, lines);
            Assert.Contains(N0(row.Amount), lines);
        }

        Assert.Contains(lines, l =>
            l.Contains($"Cong no: {N0(totalDebt)} d", StringComparison.Ordinal));
    }

    [Fact]
    public void ToPdf_EmptyDatasets_StillRenderEmptyPlaceholders()
    {
        var bytes = new ReportExporter().ToPdf(
            new List<RevenueRow>(),
            new List<InventoryRow>(),
            new List<DebtRow>(),
            new DateTime(2026, 1, 1),
            new DateTime(2026, 1, 2));

        var lines = PdfLines(bytes);
        Assert.Contains("(khong co SP sap het)", lines);
        Assert.Contains("(khong co cong no)", lines);
        Assert.Contains(lines, l =>
            l.Contains($"Tong doanh thu: {N0(0)} d", StringComparison.Ordinal) &&
            l.Contains($"Ton kho: {N0(0)} d", StringComparison.Ordinal) &&
            l.Contains($"Cong no: {N0(0)} d", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ReportsController_ExportPdf_Index_ExportExcel_AgreeBeyondOldCaps()
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();
        using var _ = connection;
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(connection)
            .Options;
        await using var db = new AppDbContext(options);
        await db.Database.MigrateAsync();

        // Real migrations apply HasData catalog seed rows; remove them so row counts
        // and totals in this test are fully determined by the fixture below.
        db.ProductVariants.RemoveRange(db.ProductVariants);
        db.Products.RemoveRange(db.Products);
        await db.SaveChangesAsync();

        var from = new DateTime(2026, 1, 1);
        var to = new DateTime(2026, 3, 1);

        // 60 confirmed orders on 60 distinct local days: every day is a revenue row
        // and every order is also a debt row (not delivered / not cancelled).
        var orders = Enumerable.Range(0, 60)
            .Select(i => new Order
            {
                OrderDate = LocalNoonToUtc(from.AddDays(i)),
                Status = OrderStatus.Confirmed,
                DiscountedTotal = 2_000_000L + i * 1_000L,
                ShippingName = $"DEBTROW{i + 1:0000}",
                ShippingAddress = "Test Address",
                ShippingPhone = "0900000000"
            })
            .ToList();
        db.Orders.AddRange(orders);

        // 35 low-stock products (crosses the old Take(30) cap) + 4 healthy products.
        var lowProducts = Enumerable.Range(1, 35)
            .Select(i => new Product
            {
                Name = $"LOWINV{i:0000}",
                Price = 100_000L + i * 1_000L,
                Stock = i % 5
            })
            .ToList();
        var healthyProducts = Enumerable.Range(1, 4)
            .Select(i => new Product
            {
                Name = $"FULLINV{i:0000}",
                Price = 500_000L,
                Stock = 50
            })
            .ToList();
        db.Products.AddRange(lowProducts);
        db.Products.AddRange(healthyProducts);
        await db.SaveChangesAsync();

        var controller = new ReportsController(db, new ReportExporter())
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

        var indexResult = await controller.Index(from, to);
        Assert.IsType<ViewResult>(indexResult);

        var expectedRevenue = orders.Sum(o => o.DiscountedTotal);
        var expectedDebt = orders.Sum(o => o.DiscountedTotal);
        var expectedStockValue = lowProducts.Concat(healthyProducts)
            .Sum(p => (long)p.Stock * p.CurrentPrice);

        Assert.Equal(expectedRevenue, controller.ViewData["TotalRevenue"]);
        Assert.Equal(60, controller.ViewData["TotalOrders"]);
        Assert.Equal(expectedDebt, controller.ViewData["TotalDebt"]);
        Assert.Equal(expectedStockValue, controller.ViewData["StockValue"]);
        Assert.Equal(35, controller.ViewData["LowCount"]);
        Assert.Equal(60, Assert.IsType<List<RevenueRow>>(controller.ViewData["Revenue"]).Count);

        var pdfResult = await controller.ExportPdf(from, to);
        var pdfFile = Assert.IsType<FileContentResult>(pdfResult);
        Assert.Equal("application/pdf", pdfFile.ContentType);
        Assert.Equal("baocao-20260101-20260301.pdf", pdfFile.FileDownloadName);

        var pdfLines = PdfLines(pdfFile.FileContents);
        Assert.Equal(60, pdfLines.Count(l => Regex.IsMatch(l, @"^\d{2}/\d{2}$")));
        Assert.Equal(
            orders.OrderByDescending(o => o.OrderDate).Select(o => $"#{o.Id}").ToList(),
            pdfLines.Where(l => l.StartsWith("#", StringComparison.Ordinal)).ToList());

        foreach (var o in orders)
            Assert.Contains(o.ShippingName, pdfLines);
        foreach (var p in lowProducts)
            Assert.Contains(p.Name, pdfLines);
        Assert.DoesNotContain(pdfLines, l => l.StartsWith("FULLINV", StringComparison.Ordinal));

        Assert.Contains(pdfLines, l =>
            l.Contains($"Tong doanh thu: {N0(expectedRevenue)} d", StringComparison.Ordinal) &&
            l.Contains($"Ton kho: {N0(expectedStockValue)} d", StringComparison.Ordinal) &&
            l.Contains($"Cong no: {N0(expectedDebt)} d", StringComparison.Ordinal));

        var excelResult = await controller.ExportExcel(from, to);
        var excelFile = Assert.IsType<FileContentResult>(excelResult);
        using var ms = new MemoryStream(excelFile.FileContents);
        using var wb = new XLWorkbook(ms);

        var revenueSheet = wb.Worksheet("Doanh thu");
        Assert.Equal(60, revenueSheet.RowsUsed().Count(r => r.RowNumber() >= 4) - 1); // exclude TỔNG row
        var revenueSum = 0L;
        for (int row = 4; row < 64; row++)
            revenueSum += revenueSheet.Cell(row, 3).GetValue<long>();
        Assert.Equal(expectedRevenue, revenueSum);

        var inventorySheet = wb.Worksheet("Ton kho");
        Assert.Equal(39, inventorySheet.RowsUsed().Count(r => r.RowNumber() >= 4));

        var debtSheet = wb.Worksheet("Cong no");
        Assert.Equal(60, debtSheet.RowsUsed().Count(r => r.RowNumber() >= 4));
    }

    private static DateTime LocalNoonToUtc(DateTime localDate)
        => DateTime.SpecifyKind(localDate.AddHours(12), DateTimeKind.Local).ToUniversalTime();

    /// <summary>
    /// Minimal text extractor for QuestPDF output: reads page /Contents streams,
    /// maps Identity-H glyph codes through each font's /ToUnicode CMap and emits
    /// text in drawing order (newline per ET cell block). Only used by these tests.
    /// </summary>
    private static class PdfText
    {
        public static string Extract(byte[] pdf)
        {
            var raw = Encoding.Latin1.GetString(pdf);
            var objects = ParseObjects(pdf, raw);
            var pageIds = ResolvePageIds(objects);

            var sb = new StringBuilder();
            foreach (var pid in pageIds)
            {
                if (!objects.TryGetValue(pid, out var page)) continue;

                var fontMap = new Dictionary<string, Dictionary<int, string>>();
                var fontDict = Regex.Match(page.Dict, @"/Font\s*<<(.*?)>>", RegexOptions.Singleline);
                if (fontDict.Success)
                {
                    foreach (Match fm in Regex.Matches(fontDict.Groups[1].Value, @"/(F\d+)\s+(\d+)\s+0\s+R"))
                    {
                        var fname = fm.Groups[1].Value;
                        var fid = int.Parse(fm.Groups[2].Value, CultureInfo.InvariantCulture);
                        fontMap[fname] = LoadCMap(objects, fid);
                    }
                }

                foreach (var cid in ContentStreamIds(page.Dict))
                {
                    if (!objects.TryGetValue(cid, out var contentObj)) continue;
                    var content = DecodeStream(contentObj);
                    sb.Append(DecodeContent(content, fontMap));
                }
            }
            return sb.ToString();
        }

        private static List<int> ResolvePageIds(Dictionary<int, Obj> objects)
        {
            var result = new List<int>();
            var pagesObj = objects.Values.FirstOrDefault(o => Regex.IsMatch(o.Dict, @"/Type\s*/Pages\b"));
            if (pagesObj != null)
                ExpandPageNode(pagesObj.Id, objects, result, new HashSet<int>());
            if (result.Count == 0)
            {
                result = objects.Values
                    .Where(o => Regex.IsMatch(o.Dict, @"/Type\s*/Page\b"))
                    .Select(o => o.Id)
                    .OrderBy(x => x)
                    .ToList();
            }
            return result;
        }

        private static void ExpandPageNode(int id, Dictionary<int, Obj> objects, List<int> result, HashSet<int> visited)
        {
            if (!visited.Add(id) || !objects.TryGetValue(id, out var obj)) return;
            if (Regex.IsMatch(obj.Dict, @"/Type\s*/Pages\b"))
            {
                var kids = Regex.Match(obj.Dict, @"/Kids\s*\[([^\]]*)\]", RegexOptions.Singleline);
                foreach (Match km in Regex.Matches(kids.Groups[1].Value, @"(\d+)\s+0\s+R"))
                    ExpandPageNode(int.Parse(km.Groups[1].Value, CultureInfo.InvariantCulture), objects, result, visited);
            }
            else
            {
                result.Add(id);
            }
        }

        private static IEnumerable<int> ContentStreamIds(string pageDict)
        {
            var single = Regex.Match(pageDict, @"/Contents\s+(\d+)\s+0\s+R");
            if (single.Success)
            {
                yield return int.Parse(single.Groups[1].Value, CultureInfo.InvariantCulture);
                yield break;
            }
            var array = Regex.Match(pageDict, @"/Contents\s*\[([^\]]*)\]", RegexOptions.Singleline);
            if (!array.Success) yield break;
            foreach (Match m in Regex.Matches(array.Groups[1].Value, @"(\d+)\s+0\s+R"))
                yield return int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
        }

        private static Dictionary<int, string> LoadCMap(Dictionary<int, Obj> objects, int fontObjId)
        {
            var map = new Dictionary<int, string>();
            if (!objects.TryGetValue(fontObjId, out var font)) return map;
            var tu = Regex.Match(font.Dict, @"/ToUnicode\s+(\d+)\s+0\s+R");
            if (!tu.Success) return map;
            var cmapText = DecodeStream(objects[int.Parse(tu.Groups[1].Value, CultureInfo.InvariantCulture)]);

            foreach (Match block in Regex.Matches(cmapText, @"beginbfchar(.*?)endbfchar", RegexOptions.Singleline))
            {
                foreach (Match m in Regex.Matches(block.Groups[1].Value, @"<([0-9A-Fa-f]+)>\s*<([0-9A-Fa-f]+)>"))
                    map[Convert.ToInt32(m.Groups[1].Value, 16)] = HexUtf16(m.Groups[2].Value);
            }
            foreach (Match block in Regex.Matches(cmapText, @"beginbfrange(.*?)endbfrange", RegexOptions.Singleline))
            {
                foreach (Match m in Regex.Matches(block.Groups[1].Value, @"<([0-9A-Fa-f]+)>\s*<([0-9A-Fa-f]+)>\s*<([0-9A-Fa-f]+)>"))
                {
                    int start = Convert.ToInt32(m.Groups[1].Value, 16);
                    int end = Convert.ToInt32(m.Groups[2].Value, 16);
                    int dst = Convert.ToInt32(m.Groups[3].Value, 16);
                    for (int c = start; c <= end; c++)
                        map[c] = HexUtf16((dst + (c - start)).ToString("X4", CultureInfo.InvariantCulture));
                }
                foreach (Match m in Regex.Matches(block.Groups[1].Value, @"<([0-9A-Fa-f]+)>\s*<([0-9A-Fa-f]+)>\s*\[(.*?)\]", RegexOptions.Singleline))
                {
                    int start = Convert.ToInt32(m.Groups[1].Value, 16);
                    var items = Regex.Matches(m.Groups[3].Value, @"<([0-9A-Fa-f]+)>");
                    for (int i = 0; i < items.Count; i++)
                        map[start + i] = HexUtf16(items[i].Groups[1].Value);
                }
            }
            return map;
        }

        private static string HexUtf16(string hex)
        {
            if (hex.Length % 2 != 0) hex = "0" + hex;
            return Encoding.BigEndianUnicode.GetString(Convert.FromHexString(hex));
        }

        private static string DecodeContent(string content, Dictionary<string, Dictionary<int, string>> fontMap)
        {
            var sb = new StringBuilder();
            Dictionary<int, string>? current = null;
            foreach (Match m in Regex.Matches(content, @"/(F\d+)\s+[\d.]+\s+Tf|<([0-9A-Fa-f]+)>\s*Tj|\bET\b"))
            {
                if (m.Groups[1].Success)
                {
                    fontMap.TryGetValue(m.Groups[1].Value, out current);
                }
                else if (m.Groups[2].Success)
                {
                    var hex = m.Groups[2].Value;
                    for (int i = 0; i + 4 <= hex.Length; i += 4)
                    {
                        int code = Convert.ToInt32(hex.Substring(i, 4), 16);
                        if (current != null && current.TryGetValue(code, out var ch)) sb.Append(ch);
                        else sb.Append('?');
                    }
                }
                else
                {
                    sb.Append('\n');
                }
            }
            return sb.ToString();
        }

        private sealed class Obj
        {
            public int Id;
            public string Dict = "";
            public byte[]? Stream;
        }

        private static Dictionary<int, Obj> ParseObjects(byte[] pdf, string raw)
        {
            var result = new Dictionary<int, Obj>();
            int pos = 0;
            while (pos < raw.Length)
            {
                var m = Regex.Match(raw.Substring(pos), @"(\d+)\s+0\s+obj\b");
                if (!m.Success) break;
                int objStart = pos + m.Index;
                int id = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                int bodyStart = objStart + m.Length;
                int endObjIdx = raw.IndexOf("endobj", bodyStart, StringComparison.Ordinal);
                if (endObjIdx < 0) break;
                int streamIdx = raw.IndexOf("stream", bodyStart, StringComparison.Ordinal);
                var obj = new Obj { Id = id };
                if (streamIdx >= 0 && streamIdx < endObjIdx)
                {
                    obj.Dict = raw.Substring(bodyStart, streamIdx - bodyStart).Trim();
                    int dataStart = streamIdx + 6;
                    if (dataStart < raw.Length && raw[dataStart] == '\r') dataStart++;
                    if (dataStart < raw.Length && raw[dataStart] == '\n') dataStart++;
                    var lenMatch = Regex.Match(obj.Dict, @"/Length\s+(\d+)");
                    int len = lenMatch.Success
                        ? int.Parse(lenMatch.Groups[1].Value, CultureInfo.InvariantCulture)
                        : endObjIdx - dataStart;
                    obj.Stream = pdf[dataStart..(dataStart + len)];
                    int after = raw.IndexOf("endobj", dataStart + len, StringComparison.Ordinal);
                    pos = after + 6;
                }
                else
                {
                    obj.Dict = raw.Substring(bodyStart, endObjIdx - bodyStart).Trim();
                    pos = endObjIdx + 6;
                }
                result[id] = obj;
            }
            return result;
        }

        private static string DecodeStream(Obj obj)
        {
            if (obj.Stream == null) return obj.Dict;
            var data = obj.Stream;
            if (obj.Dict.Contains("/FlateDecode", StringComparison.Ordinal))
            {
                using var ms = new MemoryStream(data);
                using var z = new ZLibStream(ms, CompressionMode.Decompress);
                using var outMs = new MemoryStream();
                z.CopyTo(outMs);
                data = outMs.ToArray();
            }
            return Encoding.Latin1.GetString(data);
        }
    }
}

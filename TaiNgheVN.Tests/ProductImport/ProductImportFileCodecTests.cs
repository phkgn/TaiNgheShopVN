using System.Text;
using ClosedXML.Excel;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Web.Services.ProductImport;

namespace TaiNgheVN.Tests.ProductImport;

public class ProductImportFileCodecTests
{
    private static MemoryStream Utf8(string text) =>
        new(Encoding.UTF8.GetBytes(text));

    [Theory]
    [InlineData("abc")]
    [InlineData("=SUM(A1:A2)")]
    [InlineData("+84901234567")]
    [InlineData("-COD")]
    [InlineData("@A1")]
    [InlineData("'=abc")]
    [InlineData("'abc")]
    [InlineData("a,b")]
    [InlineData("a\"b")]
    [InlineData("line1\nline2")]
    [InlineData("Tai nghe, \"cao cấp\"")]
    public void Csv_field_roundtrip_preserves_value_and_blocks_formula_trigger(string value)
    {
        var encoded = ProductImportFileCodec.EscapeCsvCell(value);
        var parsed = ProductImportFileCodec.ParseDataFile(
            Utf8($"sku,description\r\nSKU-1,{encoded}\r\n"),
            "data.csv");

        Assert.Null(parsed.FileError);
        var row = Assert.Single(parsed.Rows);
        Assert.Null(row.ParseError);
        Assert.Equal(value, row.Get(ProductImportColumns.Description));
    }

    [Fact]
    public void Csv_escape_prefixes_apostrophe_for_trigger_and_preserves_quotes()
    {
        Assert.Equal("\"'=SUM(A1)\"", ProductImportFileCodec.EscapeCsvCell("=SUM(A1)"));
        Assert.Equal("\"''=SUM(A1)\"", ProductImportFileCodec.EscapeCsvCell("'=SUM(A1)"));
        Assert.Equal("\"a\"\"b\"", ProductImportFileCodec.EscapeCsvCell("a\"b"));
    }

    [Fact]
    public void Csv_parse_handles_bom_quoted_newlines_and_row_numbers()
    {
        var csv =
            "\uFEFFsku,product_name,description,stock\r\n" +
            "SKU-1,\"Tai nghe, mới\",\"Dòng 1\nDòng 2\",10\r\n" +
            "SKU-2,Tai nghe B,Mô tả,5\r\n";
        var parsed = ProductImportFileCodec.ParseDataFile(Utf8(csv), "data.csv");

        Assert.Null(parsed.FileError);
        Assert.Equal(2, parsed.Rows.Count);
        Assert.Equal(2, parsed.Rows[0].RowNumber);
        Assert.Equal("Tai nghe, mới", parsed.Rows[0].Get(ProductImportColumns.ProductName));
        Assert.Equal("Dòng 1\nDòng 2", parsed.Rows[0].Get(ProductImportColumns.Description));
        Assert.Equal(4, parsed.Rows[1].RowNumber);
    }

    [Fact]
    public void Csv_parse_unescapes_symmetric_apostrophe_rule()
    {
        var parsed = ProductImportFileCodec.ParseDataFile(
            Utf8("sku,brand\nSKU-1,'=abc\nSKU-2,''abc\n"),
            "data.csv");

        Assert.Null(parsed.FileError);
        Assert.Equal("=abc", parsed.Rows[0].Get(ProductImportColumns.Brand));
        Assert.Equal("'abc", parsed.Rows[1].Get(ProductImportColumns.Brand));
    }

    [Fact]
    public void Csv_parse_rejects_missing_sku_header()
    {
        var parsed = ProductImportFileCodec.ParseDataFile(
            Utf8("product_name,stock\nA,1\n"),
            "data.csv");

        Assert.NotNull(parsed.FileError);
        Assert.Contains("sku", parsed.FileError, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Xlsx_parse_reads_text_sku_and_flags_formula_cells()
    {
        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add("Data");
        ws.Cell(1, 1).Value = "sku";
        ws.Cell(1, 2).Value = "product_name";
        ws.Cell(1, 3).Value = "stock";
        ws.Cell(2, 1).Value = "00123";
        ws.Cell(2, 2).Value = "Tai nghe A";
        ws.Cell(2, 3).Value = 5;
        ws.Cell(3, 1).Value = "SKU-2";
        ws.Cell(3, 2).Value = "Tai nghe B";
        ws.Cell(3, 3).FormulaA1 = "1+1";
        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        ms.Position = 0;

        var parsed = ProductImportFileCodec.ParseDataFile(ms, "data.xlsx");

        Assert.Null(parsed.FileError);
        Assert.Equal(2, parsed.Rows.Count);
        Assert.Equal("00123", parsed.Rows[0].Get(ProductImportColumns.Sku));
        Assert.Null(parsed.Rows[0].ParseError);
        Assert.NotNull(parsed.Rows[1].ParseError);
        Assert.Contains("công thức", parsed.Rows[1].ParseError, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Xlsx_export_roundtrip_keeps_formula_like_text_safe_and_exact()
    {
        var product = new Product
        {
            Id = 1,
            Name = "=HYPERLINK(\"http://evil\",\"x\")",
            Brand = "-Brand",
            Price = 4990000,
            Variants = new List<ProductVariant>
            {
                new() { SKU = "00123", Color = "Bạc", OptionName = "3.5mm", PriceType = "fixed", Price = 4990000, Stock = 10 }
            }
        };

        var bytes = ProductImportFileCodec.ExportProducts(new[] { product }, xlsx: true);
        using var wb = new XLWorkbook(new MemoryStream(bytes));
        var ws = wb.Worksheet(1);
        var nameCell = ws.Cell(2, 2);
        Assert.False(nameCell.HasFormula);
        Assert.Equal("=HYPERLINK(\"http://evil\",\"x\")", nameCell.GetString());

        using var ms = new MemoryStream(bytes);
        var parsed = ProductImportFileCodec.ParseDataFile(ms, "export.xlsx");
        Assert.Null(parsed.FileError);
        var row = Assert.Single(parsed.Rows);
        Assert.Equal("=HYPERLINK(\"http://evil\",\"x\")", row.Get(ProductImportColumns.ProductName));
        Assert.Equal("00123", row.Get(ProductImportColumns.Sku));
    }

    [Fact]
    public void Csv_export_protects_formula_cells_and_roundtrips()
    {
        var product = new Product
        {
            Id = 1,
            Name = "=SUM(A1)",
            Price = 1000,
            Variants = new List<ProductVariant>
            {
                new() { SKU = "100", Color = "Đen", OptionName = "Mặc định", PriceType = "fixed", Price = 1000, Stock = 2 }
            }
        };

        var bytes = ProductImportFileCodec.ExportProducts(new[] { product }, xlsx: false);
        var text = Encoding.UTF8.GetString(bytes);
        Assert.Contains("\"'=SUM(A1)\"", text);
        Assert.Contains("\"100\"", text);

        var parsed = ProductImportFileCodec.ParseDataFile(new MemoryStream(bytes), "export.csv");
        Assert.Null(parsed.FileError);
        var row = Assert.Single(parsed.Rows);
        Assert.Equal("=SUM(A1)", row.Get(ProductImportColumns.ProductName));
        Assert.Equal("100", row.Get(ProductImportColumns.Sku));
    }

    [Fact]
    public void Template_xlsx_contains_all_headers_and_category_sheet()
    {
        var categories = new[] { new Category { Id = 1, Name = "IEM Có dây" } };

        var bytes = ProductImportFileCodec.ExportTemplate(categories, xlsx: true);
        using var wb = new XLWorkbook(new MemoryStream(bytes));
        var ws = wb.Worksheet(1);
        for (int i = 0; i < ProductImportColumns.Ordered.Length; i++)
            Assert.Equal(ProductImportColumns.Ordered[i], ws.Cell(1, i + 1).GetString());
        Assert.True(wb.TryGetWorksheet("DanhMuc", out var catSheet));
        Assert.Contains(catSheet.CellsUsed().Select(c => c.GetString()), v => v == "IEM Có dây");
    }

    [Fact]
    public void Unsupported_extension_returns_file_error()
    {
        var parsed = ProductImportFileCodec.ParseDataFile(Utf8("sku\nA\n"), "data.txt");
        Assert.NotNull(parsed.FileError);
    }
}

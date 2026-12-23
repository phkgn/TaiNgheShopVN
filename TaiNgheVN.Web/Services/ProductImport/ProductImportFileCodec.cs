using System.Globalization;
using System.Text;
using System.Text.Json;
using ClosedXML.Excel;
using TaiNgheVN.Core.Entities;

namespace TaiNgheVN.Web.Services.ProductImport;

public static class ProductImportFileCodec
{
    private static readonly byte[] Utf8Bom = [0xEF, 0xBB, 0xBF];
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static ParsedImportFile ParseDataFile(Stream stream, string fileName)
    {
        ArgumentNullException.ThrowIfNull(stream);

        var extension = Path.GetExtension(fileName ?? string.Empty).ToLowerInvariant();
        if (extension is not (".csv" or ".xlsx"))
            return new ParsedImportFile(Array.Empty<ParsedImportRow>(), "Chỉ hỗ trợ file dữ liệu .csv hoặc .xlsx.");

        var bytes = ReadAtMost(stream, ProductImportLimits.MaxDataFileBytes);
        if (bytes is null)
            return new ParsedImportFile(Array.Empty<ParsedImportRow>(), "File dữ liệu vượt quá 2MB.");
        if (bytes.Length == 0)
            return new ParsedImportFile(Array.Empty<ParsedImportRow>(), "File dữ liệu rỗng.");

        try
        {
            return extension == ".csv" ? ParseCsv(bytes) : ParseXlsx(bytes);
        }
        catch (Exception ex) when (ex is InvalidDataException or DecoderFallbackException or FormatException)
        {
            return new ParsedImportFile(Array.Empty<ParsedImportRow>(), "Không đọc được file dữ liệu. Vui lòng kiểm tra định dạng CSV/XLSX.");
        }
    }

    private static byte[]? ReadAtMost(Stream stream, long maxBytes)
    {
        using var ms = new MemoryStream();
        var buffer = new byte[8192];
        long total = 0;
        while (true)
        {
            var read = stream.Read(buffer, 0, buffer.Length);
            if (read == 0) break;
            total += read;
            if (total > maxBytes) return null;
            ms.Write(buffer, 0, read);
        }
        return ms.ToArray();
    }

    private static ParsedImportFile ParseCsv(byte[] bytes)
    {
        var offset = bytes.AsSpan().StartsWith(Utf8Bom) ? 3 : 0;
        var text = StrictUtf8.GetString(bytes, offset, bytes.Length - offset);
        var records = ParseCsvRecords(text);
        if (records.Count == 0)
            return new ParsedImportFile(Array.Empty<ParsedImportRow>(), "File CSV không có dữ liệu.");

        var header = records[0];
        var headerMap = BuildHeaderMap(header.Fields, out var headerError);
        if (headerError is not null)
            return new ParsedImportFile(Array.Empty<ParsedImportRow>(), headerError);

        var rows = new List<ParsedImportRow>();
        foreach (var record in records.Skip(1))
        {
            if (record.Fields.All(string.IsNullOrWhiteSpace)) continue;
            if (rows.Count >= ProductImportLimits.MaxDataRows)
                return new ParsedImportFile(Array.Empty<ParsedImportRow>(), "File dữ liệu vượt quá 1.000 dòng.");

            var row = new ParsedImportRow { RowNumber = record.StartLine };
            foreach (var (column, index) in headerMap)
            {
                var raw = index < record.Fields.Count ? record.Fields[index] : string.Empty;
                row.Cells[column] = UnescapeCsvCell(raw);
            }
            rows.Add(row);
        }

        if (rows.Count == 0)
            return new ParsedImportFile(Array.Empty<ParsedImportRow>(), "File dữ liệu không có dòng nào.");
        return new ParsedImportFile(rows, null);
    }

    private static ParsedImportFile ParseXlsx(byte[] bytes)
    {
        using var ms = new MemoryStream(bytes);
        using var wb = new XLWorkbook(ms);
        var ws = wb.Worksheets.FirstOrDefault();
        if (ws is null)
            return new ParsedImportFile(Array.Empty<ParsedImportRow>(), "File XLSX không có sheet dữ liệu.");

        var lastRow = ws.LastRowUsed()?.RowNumber() ?? 0;
        var lastColumn = ws.LastColumnUsed()?.ColumnNumber() ?? 0;
        if (lastRow == 0 || lastColumn == 0)
            return new ParsedImportFile(Array.Empty<ParsedImportRow>(), "File XLSX không có dữ liệu.");
        if (lastRow > ProductImportLimits.MaxUsedRowsIncludingHeader || lastColumn > ProductImportLimits.MaxUsedColumns)
            return new ParsedImportFile(Array.Empty<ParsedImportRow>(),
                $"Vùng dữ liệu XLSX vượt quá giới hạn {ProductImportLimits.MaxDataRows} dòng × {ProductImportLimits.MaxUsedColumns} cột.");

        var headerCells = new List<string>(lastColumn);
        for (var col = 1; col <= lastColumn; col++)
        {
            var cell = ws.Cell(1, col);
            if (cell.HasFormula)
                return new ParsedImportFile(Array.Empty<ParsedImportRow>(), "Tiêu đề cột không được chứa công thức.");
            headerCells.Add(XlsxCellText(cell));
        }

        var headerMap = BuildHeaderMap(headerCells, out var headerError);
        if (headerError is not null)
            return new ParsedImportFile(Array.Empty<ParsedImportRow>(), headerError);

        var rows = new List<ParsedImportRow>();
        for (var rowNumber = 2; rowNumber <= lastRow; rowNumber++)
        {
            var cells = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var hasFormula = false;
            var allEmpty = true;
            foreach (var (column, index) in headerMap)
            {
                var cell = ws.Cell(rowNumber, index + 1);
                if (cell.HasFormula)
                {
                    hasFormula = true;
                    continue;
                }
                var value = XlsxCellText(cell);
                cells[column] = value;
                if (!string.IsNullOrWhiteSpace(value)) allEmpty = false;
            }

            if (allEmpty && !hasFormula) continue;
            if (rows.Count >= ProductImportLimits.MaxDataRows)
                return new ParsedImportFile(Array.Empty<ParsedImportRow>(), "File dữ liệu vượt quá 1.000 dòng.");

            rows.Add(new ParsedImportRow
            {
                RowNumber = rowNumber,
                Cells = cells,
                ParseError = hasFormula ? "Ô chứa công thức không được phép trong vùng dữ liệu." : null
            });
        }

        if (rows.Count == 0)
            return new ParsedImportFile(Array.Empty<ParsedImportRow>(), "File dữ liệu không có dòng nào.");
        return new ParsedImportFile(rows, null);
    }

    private static string XlsxCellText(IXLCell cell)
    {
        if (cell.IsEmpty()) return string.Empty;
        var value = cell.Value;
        return value.Type switch
        {
            XLDataType.Text => value.GetText().TrimEnd('\0'),
            XLDataType.Blank => string.Empty,
            XLDataType.Boolean => value.GetBoolean() ? "TRUE" : "FALSE",
            _ => value.ToString(CultureInfo.InvariantCulture)
        };
    }

    private static Dictionary<string, int> BuildHeaderMap(IReadOnlyList<string> headerCells, out string? error)
    {
        var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var seenHeaders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < headerCells.Count; i++)
        {
            var normalized = ProductImportColumns.NormalizeHeader(headerCells[i]);
            if (normalized.Length == 0) continue;
            if (!seenHeaders.Add(normalized))
            {
                error = $"Tiêu đề cột bị trùng: \"{normalized}\".";
                return map;
            }
            if (ProductImportColumns.Known.Contains(normalized))
                map[normalized] = i;
        }

        if (!map.ContainsKey(ProductImportColumns.Sku))
        {
            error = "Thiếu cột bắt buộc \"sku\" trong tiêu đề file.";
            return map;
        }
        error = null;
        return map;
    }

    private static List<(List<string> Fields, int StartLine)> ParseCsvRecords(string text)
    {
        var records = new List<(List<string> Fields, int StartLine)>();
        var fields = new List<string>();
        var field = new StringBuilder();
        var inQuotes = false;
        var line = 1;
        var recordStartLine = 1;
        var i = 0;

        while (i < text.Length)
        {
            var ch = text[i];
            if (inQuotes)
            {
                if (ch == '"')
                {
                    if (i + 1 < text.Length && text[i + 1] == '"')
                    {
                        field.Append('"');
                        i += 2;
                        continue;
                    }
                    inQuotes = false;
                    i++;
                    continue;
                }
                if (ch == '\r')
                {
                    if (i + 1 < text.Length && text[i + 1] == '\n')
                    {
                        field.Append("\r\n");
                        i += 2;
                    }
                    else
                    {
                        field.Append('\r');
                        i++;
                    }
                    line++;
                    continue;
                }
                if (ch == '\n')
                {
                    field.Append('\n');
                    line++;
                    i++;
                    continue;
                }
                field.Append(ch);
                i++;
                continue;
            }

            switch (ch)
            {
                case '"' when field.Length == 0:
                    inQuotes = true;
                    i++;
                    break;
                case ',':
                    fields.Add(field.ToString());
                    field.Clear();
                    i++;
                    break;
                case '\r':
                case '\n':
                    fields.Add(field.ToString());
                    field.Clear();
                    records.Add((fields, recordStartLine));
                    fields = new List<string>();
                    if (ch == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i += 2;
                    else i++;
                    line++;
                    recordStartLine = line;
                    break;
                default:
                    field.Append(ch);
                    i++;
                    break;
            }
        }

        if (inQuotes)
            throw new InvalidDataException("CSV có dấu ngoặc kép không đóng.");

        if (field.Length > 0 || fields.Count > 0)
        {
            fields.Add(field.ToString());
            records.Add((fields, recordStartLine));
        }
        return records;
    }

    private static bool IsFormulaTrigger(char c) => c is '=' or '+' or '-' or '@' or '\t' or '\r';

    /// <summary>
    /// Escapes CSV fields for Excel safety and keeps an invertible convention:
    /// values starting with apostrophe OR formula trigger get exactly one leading apostrophe.
    /// </summary>
    public static string EscapeCsvCell(string? value)
    {
        var s = value ?? string.Empty;
        if (s.Length > 0 && (s[0] == '\'' || IsFormulaTrigger(s[0])))
            s = "'" + s;
        return "\"" + s.Replace("\"", "\"\"") + "\"";
    }

    public static string UnescapeCsvCell(string? value)
    {
        var s = value ?? string.Empty;
        return s.Length > 0 && s[0] == '\'' ? s[1..] : s;
    }

    public static string CsvCellEscape(string? value) => EscapeCsvCell(value);

    public static string CsvCellUnescape(string? value) => UnescapeCsvCell(value);

    public static byte[] ExportTemplate(IEnumerable<Category> categories, bool xlsx)
    {
        var cats = categories?.OrderBy(c => c.Name).ToList() ?? new List<Category>();
        if (xlsx)
        {
            using var wb = new XLWorkbook();
            var ws = wb.Worksheets.Add("San pham");
            WriteHeader(ws, ProductImportColumns.Ordered);
            ws.Cell(2, 1).Value = "TANCHJIM-ORIGIN-35";
            ws.Cell(2, 2).Value = "Tai nghe Tanchjim Origin";
            ws.Cell(2, 3).Value = "Tanchjim";
            ws.Cell(2, 4).Value = cats.FirstOrDefault()?.Name ?? "IEM Có dây";
            ws.Cell(2, 5).Value = "Mô tả sản phẩm";
            ws.Cell(2, 6).Value = "Trở kháng: 32 Ohm; Độ nhạy: 105 dB";
            ws.Cell(2, 7).Value = 4990000;
            ws.Cell(2, 8).Value = "Bạc";
            ws.Cell(2, 9).Value = "3.5mm";
            ws.Cell(2, 10).Value = "fixed";
            ws.Cell(2, 11).Value = 4990000;
            ws.Cell(2, 13).Value = 10;
            FormatProductSheet(ws);
            var catSheet = wb.Worksheets.Add("DanhMuc");
            catSheet.Cell(1, 1).Value = "Tên danh mục";
            for (var i = 0; i < cats.Count; i++)
                catSheet.Cell(i + 2, 1).Value = SafeText(cats[i].Name);
            catSheet.Column(1).AdjustToContents();
            return SaveWorkbook(wb);
        }

        var sb = new StringBuilder();
        sb.AppendLine(string.Join(",", ProductImportColumns.Ordered));
        sb.AppendLine(string.Join(",",
            "TANCHJIM-ORIGIN-35", "Tai nghe Tanchjim Origin", "Tanchjim",
            EscapeCsvCell(cats.FirstOrDefault()?.Name ?? "IEM Có dây"), EscapeCsvCell("Mô tả sản phẩm"),
            EscapeCsvCell("Trở kháng: 32 Ohm; Độ nhạy: 105 dB"), "4990000", "Bạc", "3.5mm",
            "fixed", "4990000", "", "10"));
        return WithBom(sb.ToString());
    }

    public static byte[] ExportProducts(IEnumerable<Product> products, bool xlsx)
    {
        var list = products?.OrderBy(p => p.Id).ToList() ?? new List<Product>();
        if (xlsx)
        {
            using var wb = new XLWorkbook();
            var ws = wb.Worksheets.Add("San pham");
            WriteHeader(ws, ProductImportColumns.Ordered);
            var row = 2;
            foreach (var product in list)
            {
                foreach (var variant in product.Variants.OrderBy(v => v.Id))
                {
                    var values = BuildExportValues(product, variant);
                    for (var i = 0; i < ProductImportColumns.Ordered.Length; i++)
                    {
                        var column = ProductImportColumns.Ordered[i];
                        var value = values[column];
                        if (column is ProductImportColumns.ProductPrice or ProductImportColumns.Price or ProductImportColumns.ExtraPrice or ProductImportColumns.Stock
                            && !string.IsNullOrEmpty(value))
                            ws.Cell(row, i + 1).Value = long.Parse(value, CultureInfo.InvariantCulture);
                        else
                            SetTextCell(ws.Cell(row, i + 1), value);
                    }
                    row++;
                }
            }
            FormatProductSheet(ws);
            return SaveWorkbook(wb);
        }

        var sb = new StringBuilder();
        sb.AppendLine(string.Join(",", ProductImportColumns.Ordered));
        foreach (var product in list)
        {
            foreach (var variant in product.Variants.OrderBy(v => v.Id))
            {
                var values = BuildExportValues(product, variant);
                sb.AppendLine(string.Join(",",
                    ProductImportColumns.Ordered.Select(c => EscapeCsvCell(values[c]))));
            }
        }
        return WithBom(sb.ToString());
    }

    private static Dictionary<string, string> BuildExportValues(Product product, ProductVariant variant)
    {
        var priceType = string.IsNullOrWhiteSpace(variant.PriceType) ? "fixed" : variant.PriceType.Trim().ToLowerInvariant();
        return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [ProductImportColumns.Sku] = variant.SKU ?? string.Empty,
            [ProductImportColumns.ProductName] = product.Name ?? string.Empty,
            [ProductImportColumns.Brand] = product.Brand ?? string.Empty,
            [ProductImportColumns.CategoryName] = product.Category?.Name ?? string.Empty,
            [ProductImportColumns.Description] = product.Description ?? string.Empty,
            [ProductImportColumns.TechSpecs] = FormatTechSpecs(product.TechSpecsJson),
            [ProductImportColumns.ProductPrice] = product.Price.ToString(CultureInfo.InvariantCulture),
            [ProductImportColumns.Color] = variant.Color ?? string.Empty,
            [ProductImportColumns.OptionName] = variant.OptionName ?? string.Empty,
            [ProductImportColumns.PriceType] = priceType,
            [ProductImportColumns.Price] = priceType == "fixed" ? variant.Price.ToString(CultureInfo.InvariantCulture) : string.Empty,
            [ProductImportColumns.ExtraPrice] = priceType == "extra" ? variant.ExtraPrice.ToString(CultureInfo.InvariantCulture) : string.Empty,
            [ProductImportColumns.Stock] = variant.Stock.ToString(CultureInfo.InvariantCulture)
        };
    }

    public static string FormatTechSpecs(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return string.Empty;
        try
        {
            var dict = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
            if (dict is null || dict.Count == 0) return string.Empty;
            return string.Join("; ", dict.Select(kv => $"{kv.Key}: {kv.Value}"));
        }
        catch (JsonException)
        {
            return string.Empty;
        }
    }

    public static byte[] BuildResultCsv(IEnumerable<ParsedImportRow> rows, IReadOnlyDictionary<int, string>? errorsByRowNumber)
    {
        var sb = new StringBuilder();
        sb.AppendLine(string.Join(",", ProductImportColumns.Ordered.Append(ProductImportColumns.Error)));
        foreach (var row in rows)
        {
            var fields = ProductImportColumns.Ordered.Select(c => EscapeCsvCell(row.Get(c))).ToList();
            var error = row.ParseError;
            if (errorsByRowNumber is not null && errorsByRowNumber.TryGetValue(row.RowNumber, out var mapped) && !string.IsNullOrWhiteSpace(mapped))
                error = string.IsNullOrWhiteSpace(error) ? mapped : $"{error} {mapped}";
            fields.Add(EscapeCsvCell(error));
            sb.AppendLine(string.Join(",", fields));
        }
        return WithBom(sb.ToString());
    }

    private static void WriteHeader(IXLWorksheet ws, IEnumerable<string> headers)
    {
        var col = 1;
        foreach (var header in headers)
        {
            ws.Cell(1, col).Value = header;
            ws.Cell(1, col).Style.Font.Bold = true;
            col++;
        }
        ws.SheetView.FreezeRows(1);
    }

    private static void FormatProductSheet(IXLWorksheet ws)
    {
        ws.Column(1).Style.NumberFormat.Format = "@";
        ws.Column(1).Style.IncludeQuotePrefix = true;
        ws.Columns().AdjustToContents();
    }

    private static void SetTextCell(IXLCell cell, string value)
    {
        if (string.IsNullOrEmpty(value)) return;
        cell.Style.NumberFormat.Format = "@";
        if (value[0] is '=' or '+' or '-' or '@' or '\t' or '\r')
        {
            cell.Value = value;
            cell.Style.IncludeQuotePrefix = true;
        }
        else
        {
            cell.Value = value;
        }
    }

    private static string SafeText(string? value)
    {
        var s = value ?? string.Empty;
        if (s.Length > 0 && s[0] is '=' or '+' or '-' or '@' or '\t' or '\r')
            s = "'" + s;
        return s;
    }

    private static byte[] SaveWorkbook(XLWorkbook wb)
    {
        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return ms.ToArray();
    }

    private static byte[] WithBom(string text)
    {
        var body = Encoding.UTF8.GetBytes(text);
        return [.. Utf8Bom, .. body];
    }
}

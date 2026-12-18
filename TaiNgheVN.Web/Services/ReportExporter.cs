using ClosedXML.Excel;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;
using TaiNgheVN.Core;
using TaiNgheVN.Core.Entities;

namespace TaiNgheVN.Web.Services;

public record RevenueRow(DateTime Date, int Orders, long Revenue);
public record InventoryRow(string Name, string? Sku, int Stock, long Price, long Value, bool IsLow);
/// <summary>Date là ngày giờ cửa hàng VN (UTC+7) đã quy đổi từ Order.OrderDate UTC.</summary>
public record DebtRow(int OrderId, DateTime Date, string Customer, string Phone, string Payment, string Status, long Amount, int DaysOverdue);

/// <summary>Xuất báo cáo Excel (ClosedXML) + PDF (QuestPDF).</summary>
public class ReportExporter
{
    static ReportExporter() => QuestPDF.Settings.License = LicenseType.Community;

    public static string SanitizeExcelCell(string? value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        return value[0] is '=' or '+' or '-' or '@' or '\t' or '\r'
            ? "'" + value
            : value;
    }

    public byte[] ToExcel(List<RevenueRow> revenue, List<InventoryRow> inventory, List<DebtRow> debts, DateTime from, DateTime to)
    {
        using var wb = new XLWorkbook();
        var ws1 = wb.Worksheets.Add("Doanh thu");
        ws1.Cell(1, 1).Value = $"Doanh thu {from:dd/MM/yyyy} - {to:dd/MM/yyyy}";
        ws1.Cell(3, 1).Value = "Ngày"; ws1.Cell(3, 2).Value = "Đơn"; ws1.Cell(3, 3).Value = "Doanh thu (đ)";
        int r = 4;
        foreach (var x in revenue) { ws1.Cell(r, 1).Value = x.Date.ToString("dd/MM/yyyy"); ws1.Cell(r, 2).Value = x.Orders; ws1.Cell(r, 3).Value = x.Revenue; r++; }
        ws1.Cell(r, 1).Value = "TỔNG";
        if (revenue.Count > 0)
        {
            ws1.Cell(r, 2).FormulaA1 = $"SUM(B4:B{r - 1})";
            ws1.Cell(r, 3).FormulaA1 = $"SUM(C4:C{r - 1})";
        }
        else
        {
            ws1.Cell(r, 2).Value = 0;
            ws1.Cell(r, 3).Value = 0;
        }
        ws1.Columns().AdjustToContents();

        var ws2 = wb.Worksheets.Add("Ton kho");
        ws2.Cell(1, 1).Value = "Tồn kho hiện tại";
        ws2.Cell(3, 1).Value = "Sản phẩm"; ws2.Cell(3, 2).Value = "SKU/variant"; ws2.Cell(3, 3).Value = "SL"; ws2.Cell(3, 4).Value = "Giá (đ)"; ws2.Cell(3, 5).Value = "Giá trị (đ)"; ws2.Cell(3, 6).Value = "Cảnh báo";
        r = 4;
        foreach (var x in inventory) { ws2.Cell(r, 1).Value = SanitizeExcelCell(x.Name); ws2.Cell(r, 2).Value = SanitizeExcelCell(x.Sku); ws2.Cell(r, 3).Value = x.Stock; ws2.Cell(r, 4).Value = x.Price; ws2.Cell(r, 5).Value = x.Value; ws2.Cell(r, 6).Value = x.IsLow ? "SAP HET" : ""; r++; }
        ws2.Columns().AdjustToContents();

        var ws3 = wb.Worksheets.Add("Cong no");
        ws3.Cell(1, 1).Value = "Công nợ phải thu (đơn đã xác nhận, chưa thanh toán)";
        ws3.Cell(2, 1).Value = "Chỉ gồm đơn COD đã xác nhận/đang xử lý/đang giao nhưng chưa thanh toán; không gồm Chờ xử lý (Pending) hoặc đơn online đã thanh toán. Quá hạn tính từ mốc fulfillment gần nhất + 7 ngày.";
        ws3.Cell(3, 1).Value = "Đơn"; ws3.Cell(3, 2).Value = "Ngày"; ws3.Cell(3, 3).Value = "Khách"; ws3.Cell(3, 4).Value = "SĐT"; ws3.Cell(3, 5).Value = "TT"; ws3.Cell(3, 6).Value = "Trạng thái"; ws3.Cell(3, 7).Value = "Tiền (đ)"; ws3.Cell(3, 8).Value = "Quá hạn (ngày)";
        r = 4;
        foreach (var x in debts) { ws3.Cell(r, 1).Value = x.OrderId; ws3.Cell(r, 2).Value = x.Date.ToString("dd/MM/yyyy"); ws3.Cell(r, 3).Value = SanitizeExcelCell(x.Customer); ws3.Cell(r, 4).Value = SanitizeExcelCell(x.Phone); ws3.Cell(r, 5).Value = SanitizeExcelCell(x.Payment); ws3.Cell(r, 6).Value = SanitizeExcelCell(x.Status); ws3.Cell(r, 7).Value = x.Amount; ws3.Cell(r, 8).Value = x.DaysOverdue; r++; }
        ws3.Columns().AdjustToContents();

        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return ms.ToArray();
    }

    public byte[] ToPdf(List<RevenueRow> revenue, List<InventoryRow> inventory, List<DebtRow> debts, DateTime from, DateTime to)
    {
        var totalRev = revenue.Sum(x => x.Revenue);
        var totalDebt = debts.Sum(x => x.Amount);
        var totalStockVal = inventory.Sum(x => x.Value);
        var lowStock = inventory.Where(i => i.IsLow).ToList();
        var lowStockValue = lowStock.Sum(i => i.Value);
        var doc = Document.Create(c =>
        {
            c.Page(p =>
            {
                p.Size(PageSizes.A4); p.Margin(36); p.DefaultTextStyle(x => x.FontSize(10));
                p.Header().Column(col =>
                {
                    col.Item().Text("TaiNgheVN - Bao cao tong hop").Bold().FontSize(16);
                    col.Item().Text($"{from:dd/MM/yyyy} - {to:dd/MM/yyyy} | Xuat luc {DateTime.UtcNow.UtcToStoreLocal():HH:mm dd/MM/yyyy}").FontSize(9).FontColor(Colors.Grey.Medium);
                });
                p.Content().Column(col =>
                {
                    col.Item().PaddingVertical(8).Text($"Tong doanh thu: {totalRev:N0} d  |  Ton kho: {totalStockVal:N0} d  |  Cong no: {totalDebt:N0} d").Bold();
                    col.Item().Text("1. Doanh thu theo ngay").Bold().FontSize(12);
                    col.Item().Table(t =>
                    {
                        t.ColumnsDefinition(cd => { cd.RelativeColumn(); cd.ConstantColumn(60); cd.ConstantColumn(110); });
                        t.Header(h => { h.Cell().Text("Ngay").Bold(); h.Cell().Text("Don").Bold(); h.Cell().Text("Doanh thu").Bold(); });
                        foreach (var x in revenue)
                        {
                            t.Cell().Text($"{x.Date:dd/MM}"); t.Cell().Text($"{x.Orders}"); t.Cell().Text($"{x.Revenue:N0}");
                        }
                    });
                    col.Item().PaddingTop(10).Text("2. Ton kho sap het").Bold().FontSize(12);
                    col.Item().Table(t =>
                    {
                        t.ColumnsDefinition(cd => { cd.RelativeColumn(3); cd.RelativeColumn(1); cd.RelativeColumn(2); });
                        t.Header(h => { h.Cell().Text("San pham").Bold(); h.Cell().Text("SL").Bold(); h.Cell().Text("Gia tri").Bold(); });
                        foreach (var x in lowStock.DefaultIfEmpty())
                        {
                            if (x is null) { t.Cell().Text("(khong co SP sap het)"); t.Cell().Text(""); t.Cell().Text(""); break; }
                            t.Cell().Text(x.Name); t.Cell().Text($"{x.Stock}"); t.Cell().Text($"{x.Value:N0}");
                        }
                    });
                    if (lowStock.Count > 0)
                    {
                        col.Item().PaddingTop(2).Text($"Tong gia tri ton kho sap het: {lowStockValue:N0} d ({lowStock.Count} dong) | Tong gia tri ton kho tat ca: {totalStockVal:N0} d").FontSize(8).FontColor(Colors.Grey.Darken1);
                    }
                    col.Item().PaddingTop(10).Text("3. Cong no phai thu").Bold().FontSize(12);
                    col.Item().Text("Chi gom don da xac nhan chua thanh toan (COD); khong gom Cho xu ly / don online da thanh toan. Qua han = moc fulfillment gan nhat + 7 ngay.").FontSize(8).FontColor(Colors.Grey.Darken1);
                    col.Item().Table(t =>
                    {
                        t.ColumnsDefinition(cd => { cd.ConstantColumn(50); cd.RelativeColumn(2); cd.RelativeColumn(2); cd.ConstantColumn(80); });
                        t.Header(h => { h.Cell().Text("Don").Bold(); h.Cell().Text("Khach").Bold(); h.Cell().Text("Trang thai").Bold(); h.Cell().Text("Tien").Bold(); });
                        foreach (var x in debts.DefaultIfEmpty())
                        {
                            if (x is null) { t.Cell().Text("-"); t.Cell().Text("(khong co cong no)"); t.Cell().Text(""); t.Cell().Text(""); break; }
                            t.Cell().Text($"#{x.OrderId}"); t.Cell().Text(x.Customer); t.Cell().Text(x.Status); t.Cell().Text($"{x.Amount:N0}");
                        }
                    });
                });
                p.Footer().AlignCenter().Text("TaiNgheVN - Email tu dong").FontSize(8).FontColor(Colors.Grey.Medium);
            });
        });
        return doc.GeneratePdf();
    }
}

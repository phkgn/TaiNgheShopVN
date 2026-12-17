---
id: BR-ADMIN-03
type: business-rule
severity: Medium
status: audited
source_files:
  - TaiNgheVN.Web/Areas/Admin/Controllers/ReportsController.cs
  - TaiNgheVN.Web/Services/ReportExporter.cs
  - TaiNgheVN.Web/Areas/Admin/Views/Reports/Index.cshtml
  - TaiNgheVN.Tests/SwarmHardeningTests.cs
  - TaiNgheVN.Core/Entities/Product.cs
  - TaiNgheVN.Core/Entities/ProductVariant.cs
  - TaiNgheVN.Web/Services/StockService.cs
tags:
  - audit/admin
  - audit/business-rule
  - area/reporting
---

# BR-ADMIN-03 — Tính toàn vẹn báo cáo & export (Excel/PDF)

## Rule statement
Báo cáo xuất ra (Excel, PDF) phải:
- Phản ánh đầy đủ dữ liệu của khoảng ngày đã chọn và khớp tổng hợp (summary) với chi tiết bảng.
- Không chứa công thức độc hại từ dữ liệu người dùng (formula injection).
- Xử lý an toàn tập rỗng (không phát sinh công thức `SUM` không hợp lệ).
- Định giá tồn kho theo đúng giá hiệu lực của variant (`PriceType`/`EffectivePrice`).

## Source of truth
- `ReportsController.BuildAsync` (L25–52), `NormalizeRange` (L54–61), `Index` (L64–77), `ExportExcel`/`ExportPdf` (L79–97).
- `ReportExporter.SanitizeExcelCell` (L18–24), `ToExcel` (L26–64), `ToPdf` (L66–121).
- Test hardening: `TaiNgheVN.Tests/SwarmHardeningTests.cs` L260–328.

## Cross-layer matrix
| Layer | Evidence | Hành vi |
|---|---|---|
| UI | `Views/Reports/Index.cshtml` L28–37 | Nút Export chỉ hiển thị khi `User.IsInRole("Admin")`; Manager chỉ xem. Khớp `[Authorize(Roles="Admin")]` trên `ExportExcel/ExportPdf` (L80, L90). |
| FE | Không có JS export; tải file trực tiếp qua link GET | n/a |
| API | Không có API report | n/a |
| BE | `ReportExporter.ToExcel` L37–38 formula `SUM(B4:B{r-1})`; L51, L58 sanitize ô text; `ToPdf` L68–70 tính tổng toàn bộ nhưng L89/99/110 `Take(40)/Take(30)/Take(40)` | Excel đầy đủ dòng, sanitize đúng; PDF cắt ngầm danh sách. |
| DB | `ReportsController.BuildAsync` L35–44 nạp `Products.Include(p => p.Variants)` | Tồn kho = từng variant (`v.Stock * v.EffectivePrice`) hoặc product không variant (`p.Stock * p.CurrentPrice`). |

## Consistency verdict
- **[Verified] Nhất quán & an toàn:** `SanitizeExcelCell` prefix `'` cho `= + - @ \t \r` (L18–24), áp dụng cho tên SP, SKU (L51) và khách/SĐT/payment/status công nợ (L58); có test bao phủ (`SwarmHardeningTests.cs` L283–328). Tập doanh thu rỗng ghi `0` thay vì `SUM(B4:B3)` (L40–44; test L260–281).
- **[Verified] Nhất quán công thức Excel:** với `n>0`, dòng tổng ở `r = 4+n`, công thức `SUM(B4:B{r-1})`/`SUM(C4:C{r-1})` bao đúng dữ liệu `r=4..4+n-1`.
- **[Verified] Drift PDF:** tổng (`totalRev`, `totalDebt`, `totalStockVal` L68–70) tính trên toàn bộ danh sách, nhưng bảng chỉ in 40 dòng doanh thu / 30 SP sắp hết / 40 công nợ (L89, L99, L110) và không ghi chú giới hạn → [[ISSUE-ADMIN-009_pdf-export-silent-truncation]].
- **[Verified] Drift định dạng ngày công nợ:** `DebtRow.Date` là UTC thô (L49) → [[ISSUE-ADMIN-005_debt-row-date-utc-not-localized]].
- **[Verified] `Index` summary rộng hơn danh sách hiển thị:** `ViewBag.TotalDebt = debts.Sum` trên toàn bộ, view chỉ in `debts.Take(20)` (`ReportsController.cs` L71, 74; `ReportExporter` không cắt Excel). Có nhãn "Công nợ mới nhất"/"Tồn kho thấp nhất" nên chấp nhận được về UI, nhưng Excel/PDF dùng dữ liệu đầy đủ khác với trang xem — cần lưu ý khi đối chiếu.
- **[Verified] Định giá tồn kho:** variant dùng `v.EffectivePrice` (`Core/Entities/ProductVariant.cs` L50–54), product không variant dùng `p.CurrentPrice` (`Product.cs` L48) — nhất quán với catalog.
- **[Verified] Role export:** Manager bị chặn ở BE (403) và UI ẩn nút + ghi chú (`Views/Reports/Index.cshtml` L38–41) — nhất quán.

## Gaps/edge cases
- `BuildAsync` nạp toàn bộ `Products.Include(Variants)` cho báo cáo kể cả khi chỉ xem 20 dòng đầu — chi phí lớn khi catalog tăng; tương tự `Orders` trong khoảng ngày.
- `ReportsController.NormalizeRange` không giới hạn khoảng ngày tối đa (có thể from rất cũ → nạp rất nhiều đơn).
- PDF table doanh thu dùng `x.Date:dd/MM` bỏ năm; khoảng > 1 năm sẽ trùng nhãn ngày.
- Excel: `ws2`/`ws3` không đặt số dòng tổng; người đọc tự cộng.
- Nếu `products` có product vừa có variant vừa có `Stock` product-level, báo cáo chỉ dùng tổng variant; `StockService` đồng bộ `p.Stock = sum(variant.Stock)` nhưng không đảm bảo nếu dữ liệu cũ lệch — xem ghi chú `StockService.ReloadProductWithVariantsAsync`.

## Linked issues
- [[ISSUE-ADMIN-009_pdf-export-silent-truncation]]
- [[ISSUE-ADMIN-007_analytics-date-boundary-server-tz]]
- [[ISSUE-ADMIN-005_debt-row-date-utc-not-localized]]
- [[ISSUE-ADMIN-004_report-range-only-to-swap-bug]]

## Evidence
- `ReportsController.cs` L25–97.
- `ReportExporter.cs` L18–121.
- `Views/Reports/Index.cshtml` L11, 28–41.
- `SwarmHardeningTests.cs` L260–328.
- `Core/Entities/Product.cs` L48–67; `ProductVariant.cs` L50–54.

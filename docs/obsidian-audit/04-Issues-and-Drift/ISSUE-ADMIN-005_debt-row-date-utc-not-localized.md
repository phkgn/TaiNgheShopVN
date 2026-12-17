---
id: ISSUE-ADMIN-005
type: issue
severity: Low
status: open
source_files:
  - TaiNgheVN.Web/Areas/Admin/Controllers/ReportsController.cs
  - TaiNgheVN.Web/Areas/Admin/Views/Reports/Index.cshtml
  - TaiNgheVN.Web/Services/ReportExporter.cs
tags:
  - audit/admin
  - audit/issue
  - drift/cross-layer
  - dimension/edge-cases
---

# ISSUE-ADMIN-005 — Ngày công nợ trong báo cáo dùng UTC thô, lệch ngày so với doanh thu

## Summary
Trong `ReportsController.BuildAsync`, doanh thu được group theo ngày địa phương (`OrderDate.ToLocalFromUtc().Date`), nhưng `DebtRow` lại nhận `o.OrderDate` UTC thô. View Reports và sheet Excel "Cong no" in trực tiếp ngày này (`dd/MM/yyyy`) mà không chuyển sang giờ VN → đơn tạo từ 00:00–06:59 giờ VN hiển thị ngày hôm trước trong công nợ, ngược với ngày doanh thu/đơn hàng ở nơi khác.

## Severity rationale
**Low** — lệch ngày hiển thị (không đổi số tiền/tập đơn), nhưng gây khó đối chiếu sổ sách và bất nhất ngay trong cùng báo cáo.

## Evidence
- `TaiNgheVN.Web/Areas/Admin/Controllers/ReportsController.cs:31-33` — revenue `GroupBy(o => o.OrderDate.ToLocalFromUtc().Date)` [Verified].
- `:49` — `new DebtRow(o.Id, o.OrderDate, ..., o.DiscountedTotal, ...)` truyền `OrderDate` thô (SQLite materialize Kind=Unspecified chứa UTC) [Verified].
- `Views/Reports/Index.cshtml` (bảng "Công nợ mới nhất") hiển thị `@x.Date.ToString("dd/MM/yyyy")` [Verified].
- `ReportExporter.cs:58` — sheet "Cong no" ghi `x.Date.ToString("dd/MM/yyyy")` [Verified]; PDF công nợ không in cột ngày (`:108-113`) nên không lộ.
- So sánh: `DashboardController` view dùng `order.OrderDate.ToLocalFromUtc()` (`Views/Dashboard/Index.cshtml` RecentOrders) và `AuditLogs/Index` cũng convert local [Verified].

## Expected vs Actual
- **Expected:** mọi ngày hiển thị/export trong báo cáo theo múi giờ VN (hoặc ghi rõ UTC); `DebtRow.Date` đã là giờ địa phương.
- **Actual:** công nợ hiển thị ngày UTC thô; đơn đặt lúc 01:00 18/12 giờ VN (= 18:00 UTC 17/12) bị ghi ngày 17/12 trong công nợ, trong khi báo cáo doanh thu/đơn hàng ghi 18/12.

## Failure scenario & impact
1. Khách đặt MoMo lúc 01:30 ngày 18/12 (giờ VN) → `OrderDate` lưu 2026-12-17T18:30Z.
2. Sheet "Cong no" Excel ghi đơn ngày **17/12**; bảng doanh thu (nếu đơn Confirmed) ghi **18/12**.
3. Kế toán đối chiếu theo ngày bị lệch một ngày; có thể tưởng đơn ngoài kỳ lọc khi chọn `from=18/12` (vì query lọc theo UTC đúng kỳ nhưng hiển thị 17/12).

## Drift dimension
Cross-layer/timezone data presentation; consistency giữa các sheet trong cùng báo cáo.

## Recommended fix
- Trong `BuildAsync`: `new DebtRow(o.Id, o.OrderDate.ToLocalFromUtc(), ...)`; tương tự kiểm tra các chỗ format ngày UTC khác trong admin (ví dụ `OrdersController.ExportCsv` đã được worker order ghi nhận tại `ISSUE-ORDER-007`).
- Thêm test với `OrderDate` = 18:30Z kỳ vọng hiển thị 18/12 (giờ VN) khi TZ cố định VN.

## Verification steps
1. Seed đơn `OrderDate = 2026-12-17T18:30:00Z`, trạng thái `Confirmed`.
2. Xem `/Admin/Reports?from=2026-12-18&to=2026-12-18` → đơn xuất hiện trong công nợ với ngày **18/12/2026** (không phải 17/12).
3. Xuất Excel → sheet "Cong no" cùng ngày 18/12.

## Links
- Source rule: [[BR-ADMIN-01_revenue-order-metric-definition]], [[BR-ADMIN-03_report-export-integrity]]
- Related: [[ISSUE-ADMIN-007_analytics-date-boundary-server-tz]]
- Vault: [[01-System-Design-Map]] · [[00-Audit-Dashboard]]

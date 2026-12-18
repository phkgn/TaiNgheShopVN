---
id: ISSUE-ADMIN-005
type: issue
severity: Low
status: fixed
fixed_at: 2026-12-18
fixed_commit: 92f3978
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

## Fix Verification
- **Status:** fixed (batch wave 12-14) · **fix_commit:** `92f3978` · **red_commit:** `84ee2c8` · **baseline:** `27117e9` (branch `fix/admin-date`) · **integrator HEAD:** `04abf31`.
- **Root cause:** `ReportsController.BuildAsync` tạo `DebtRow.Date` từ `OrderDate` UTC raw, không convert store-local → Excel/PDF/view hiển thị ngày công nợ lệch (UTC thay vì VN UTC+7), view bảng công nợ còn thiếu cột Ngày.
- **Fix tóm tắt:** `DebtRow.Date = o.OrderDate.UtcToStoreLocal()` (fixed store timezone VN UTC+7 từ `DateTimeExtensions`, `AsUtc` cho Kind Unspecified) — một điểm convert duy nhất, consumer chỉ format `dd/MM/yyyy`; filter/sort/`DaysOverdue` vẫn tính trên UTC gốc; `Reports/Index.cshtml` thêm cột "Ngày" + cell ngày khớp header 7 cột; `ReportExporter.DebtRow` doc comment ghi rõ Date là store-local; giữ Excel sheet `Cong no` col 2 `dd/MM/yyyy`, PDF không in ngày debt.
- **Files changed (4):** `TaiNgheVN.Web/Areas/Admin/Controllers/ReportsController.cs`, `TaiNgheVN.Web/Areas/Admin/Views/Reports/Index.cshtml`, `TaiNgheVN.Web/Services/ReportExporter.cs`, `TaiNgheVN.Tests/AuditFix_ISSUE-ADMIN-005_Tests.cs` (mới).
- **Commands + raw result:**
  - Red `84ee2c8` (chỉ thêm test file) — red rerun độc lập seq 578 → **4/4 targeted tests fail** trên baseline (UTC raw `18:30` → Excel `17/12/2026`; view thiếu cột Ngày); HEAD → 4/4 pass.
  - Targeted `AuditFix_ISSUE_ADMIN_005` (worktree) → Total 4, Passed 4, Failed 0, Skipped 0; related Report/Admin → 55/55 pass; branch full `dotnet test TaiNgheVN.sln` → Passed 776, Failed 0, Skipped 0, Total 776.
  - Integrator batch wave 12-14 (seq 656, HEAD `04abf31`): build 0 errors (1 pre-existing CS8602 warning `Edit.cshtml:147`), `Passed: 923, Failed: 0, Skipped: 0, Total: 923`; 21 migrations coherent; `has-pending-model-changes` EXIT 0; Web DB 11 applied + 10 pending deploy migrations.
- **Gate confirmations:** prover-med-a PASS (seq 573) · critic-8 PASS (seq 578) · integrator-4 batch wave 12-14 PASS (seq 656) · coordinator duyệt (seq 657).
- **Residual (non-blocking):** `DebtRow.Date` là store-local Kind Unspecified còn `RevenueRow.Date` là server-local `.Date` (cùng format `dd/MM/yyyy`); server-TZ filter/grouping boundary trong `BuildAsync` vẫn dùng server-local pre-existing ([[ISSUE-ADMIN-007_analytics-date-boundary-server-tz]] xử lý riêng); PDF không in ngày công nợ (không đổi); test Excel đọc real workbook qua ClosedXML; view test source-contract.

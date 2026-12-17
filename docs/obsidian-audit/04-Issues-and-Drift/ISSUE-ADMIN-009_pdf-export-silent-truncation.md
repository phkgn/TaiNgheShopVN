---
id: ISSUE-ADMIN-009
type: issue
severity: Medium
status: fixed
fixed_at: 2026-12-17
fixed_commit: e586e47
source_files:
  - TaiNgheVN.Web/Services/ReportExporter.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/ReportsController.cs
tags:
  - audit/admin
  - audit/issue
  - drift/cross-layer
  - dimension/data-integrity
---

# ISSUE-ADMIN-009 — PDF export cắt im lặng chi tiết (40/30/40 dòng) nhưng tổng tính toàn bộ

## Summary
`ReportExporter.ToPdf` tính các con số tổng (`totalRev`, `totalDebt`, `totalStockVal`) trên toàn bộ danh sách truyền vào, nhưng bảng chi tiết chỉ in `revenue.Take(40)`, `inventory.Where(IsLow).Take(30)`, `debts.Take(40)` và không có ghi chú giới hạn. File Excel/`Reports/Index` cùng kỳ có đầy đủ dòng hơn (Excel không Take) → PDF không thể đối chiếu tổng–chi tiết và lệch với Excel.

## Severity rationale
**Medium** — báo cáo PDF dùng để trình ký/đối soát lại thiếu dòng và không cảnh báo, tổng không khớp bảng; sai lệch thông tin tài chính khi in.

## Evidence
- `TaiNgheVN.Web/Services/ReportExporter.cs:68-70` — `totalRev = revenue.Sum`, `totalDebt = debts.Sum`, `totalStockVal = inventory.Sum` [Verified].
- `:89` — `foreach (var x in revenue.Take(40))` [Verified].
- `:99` — `foreach (var x in inventory.Where(i => i.IsLow).Take(30).DefaultIfEmpty())` [Verified].
- `:110` — `foreach (var x in debts.Take(40).DefaultIfEmpty())` [Verified].
- `:83` — dòng tổng "Tong doanh thu ... | Ton kho ... | Cong no ..." in cùng trang, không nêu "(hiển thị N/M)" [Verified].
- `ReportExporter.ToExcel` (`:47-58`) không Take cho inventory/debts; revenue loop toàn bộ (`:33`) [Verified].
- `ReportsController.BuildAsync` tạo `revenue` theo group ngày (có thể 90/365 dòng với range dài), `inventory` mọi variant (có thể >30 SP sắp hết), `debts` mọi đơn chưa giao (`:25-51`) [Verified].

## Expected vs Actual
- **Expected:** PDF liệt kê đủ dữ liệu (QuestPDF hỗ trợ table nhiều trang) hoặc nếu giới hạn phải ghi rõ "Hiển thị 40/N dòng — xem Excel để đầy đủ" và tổng kèm ghi chú rằng tổng tính trên toàn bộ; tổng bảng = tổng summary.
- **Actual:** với range 90 ngày, bảng doanh thu chỉ có 40 dòng đầu (trong code `revenue` đã sort theo ngày, còn thiếu 50 ngày cuối nếu >40) nhưng "Tong doanh thu" cộng đủ 90 ngày; công nợ >40 đơn và >30 SP sắp hết tương tự.

## Failure scenario & impact
1. Admin chọn 90 ngày, có 78 ngày có doanh thu; xuất PDF.
2. Bảng in 40 dòng (40 ngày đầu) nhưng dòng tổng tính cả 78 ngày → cộng tay không khớp; 38 ngày cuối vắng mặt không có cảnh báo.
3. Kế toán ký PDF coi như đủ kỳ → sai lệch số liệu; đối chiếu Excel thấy khác PDF.

## Drift dimension
Cross-layer/export contract (PDF vs Excel vs UI), data completeness.

## Recommended fix
- Bỏ `.Take(...)` và cho phép bảng tự sang trang (QuestPDF) đối với dữ liệu vừa phải; hoặc giữ giới hạn nhưng thêm dòng chú thích rõ số dòng hiển thị/tổng và nút "Xuất Excel đầy đủ".
- Nếu muốn gọn, lọc chỉ các dòng có dữ liệu (`revenue` đã group có doanh thu) và tách phụ lục; không cắt im lặng.
- Test sinh PDF với >40 doanh thu/30 tồn thấp/40 công nợ: kiểm tra không mất dòng hoặc có note.

## Verification steps
1. Seed dữ liệu 60 ngày có doanh thu, 41 dòng công nợ, 35 sản phẩm low-stock.
2. Xuất PDF: đếm số dòng bảng = 60/41/35 (hoặc có ghi chú "40/60" kèm tổng tương ứng).
3. So sánh tổng cộng từng dòng bảng với dòng "Tong ..." ở header (phải khớp khi không cắt, hoặc ghi rõ).

## Links
- Source rule: [[BR-ADMIN-03_report-export-integrity]]
- Related: [[ISSUE-ADMIN-004_report-range-only-to-swap-bug]]
- Vault: [[01-System-Design-Map]] · [[00-Audit-Dashboard]]

## Fix Verification
- **Status:** fixed (wave 7C) · **fix_commit:** `e586e47` + rework `5ac9d2f` (test-harness only) · **red_commit:** `9d7d7e4` · **baseline:** `a1c3bd6` (branch `fix/admin-pdf`, worktree `fix-admin-pdf`) · **merge HEAD:** `422ea41`.
- **Root cause:** `ReportExporter.ToPdf` cắt im lặng chi tiết bằng `revenue.Take(40)`, `inventory.Where(IsLow).Take(30)`, `debts.Take(40)` trong khi tổng header tính trên full list → PDF không khớp tổng/Excel/UI.
- **Fix tóm tắt:** bỏ toàn bộ cap trong `ToPdf`: render full `revenue`/`debts`/`lowStock` (QuestPDF flow table tự phân trang); giữ placeholder rỗng qua `DefaultIfEmpty`; tổng `totalRev`/`totalDebt`/`totalStockVal` vẫn trên full input; thêm `lowStockValue = lowStock.Sum(Value)` và note `Tong gia tri ton kho sap het: X d (N dong) | Tong gia tri ton kho tat ca: Y d` khi có low-stock (ẩn khi 0); Excel/UI/controller không đổi.
- **Files changed (2):** `TaiNgheVN.Web/Services/ReportExporter.cs`, `TaiNgheVN.Tests/AuditFix_ISSUE-ADMIN-009_Tests.cs` (mới).
- **Integrator-fail → rework:** integrator lần đầu FAIL seq 353 (HEAD `1d3e88f`): `Failed: 1, Passed: 531, Total: 532` — guard DB-011 bắt `EnsureCreated()` tại dòng ~190 của test harness mới. Rework `5ac9d2f` (test-only, 2 dòng) đổi `db.Database.EnsureCreated()` → `await db.Database.MigrateAsync()` (+ comment); không đổi assertion/behavior; prover-med-b recheck PASS seq 361, critic-8 recheck PASS seq 365.
- **Commands + raw result:**
  - Red `9d7d7e4` (chỉ thêm test file) — red proof bởi code inspection: baseline cắt 40/30/40 nên test 60 revenue/35 low-stock/45 debts fail 4 test (row 41+/31+/41+ bị drop, tổng không khớp).
  - Targeted `AuditFix_ISSUE_ADMIN_009` (worktree) → Total 5, Passed 5, Failed 0, Skipped 0; test dùng QuestPDF thật + parse PDF text đa trang + SQLite controller E2E đối chiếu UI/Excel.
  - Pre-integration full `dotnet test TaiNgheVN.sln` (worktree) → Passed 510, Failed 0, Skipped 0, Total 510.
  - Integrator wave 7C lần đầu FAIL seq 353 (lý do trên); sau rework integrator PASS seq 364 (HEAD `422ea41`): build succeeded 0 errors (incremental; full compile chỉ còn 1 pre-existing CS8602 warning `Edit.cshtml:147`), `Passed: 532, Failed: 0, Skipped: 0, Total: 532`; 15 migrations coherent; `has-pending-model-changes` EXIT 0; Web DB 11 applied + 4 pending deploy migrations.
- **Gate confirmations:** prover-med-b PASS (seq 348), recheck PASS (seq 361) · critic-7 PASS (seq 351), critic-8 recheck PASS (seq 365) · integrator-4 wave 7C PASS (seq 364; sau FAIL seq 353 → rework) · coordinator duyệt (seq 366).
- **Residual (non-blocking):** không có visual/layout screenshot check (chỉ extracted PDF text, row completeness, multi-page pagination); helper `PdfText` trong test regex-parse cấu trúc PDF/ToUnicode CMap (cần bảo trì nếu QuestPDF đổi format); export rất lớn giờ sinh PDF không giới hạn số trang (đúng khuyến nghị issue; Excel vốn đã unbounded), chưa có cảnh báo size cap; nhãn ASCII không dấu theo style PDF hiện hữu; low-stock table không có SKU/price (layout pre-existing).

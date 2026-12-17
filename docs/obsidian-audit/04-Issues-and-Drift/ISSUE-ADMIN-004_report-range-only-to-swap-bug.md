---
id: ISSUE-ADMIN-004
type: issue
severity: Medium
status: open
source_files:
  - TaiNgheVN.Web/Areas/Admin/Controllers/ReportsController.cs
  - TaiNgheVN.Web/Areas/Admin/Views/Reports/Index.cshtml
tags:
  - audit/admin
  - audit/issue
  - drift/business-logic
  - dimension/edge-cases
---

# ISSUE-ADMIN-004 — `ReportsController.NormalizeRange` sai khoảng ngày khi chỉ truyền `to`

## Summary
`NormalizeRange(from, to)` tính mặc định `from = localToday.AddDays(-29)`, `to = localToday`, sau đó hoán đổi nếu `from > to`. Nếu admin chỉ chọn "Đến ngày" (`to` có giá trị, `from` null) và `to` ở quá khứ, hàm lấy `from = hôm nay - 29` > `to` rồi hoán đổi, tạo khoảng `[to, hôm nay - 29]` thay vì cửa sổ 30 ngày kết thúc tại `to`.

## Severity rationale
**Medium** — báo cáo/export hiển thị sai khoảng thời gian, dữ liệu tổng hợp lớn hơn/khác dự kiến (có thể kéo theo hàng ngàn dòng/đơn ngoài ý muốn); không sửa dữ liệu.

## Evidence
- `TaiNgheVN.Web/Areas/Admin/Controllers/ReportsController.cs:54-61`:
  - `:56` `var localToday = DateTime.UtcNow.ToLocalFromUtc().Date;`
  - `:57` `var f = (from ?? localToday.AddDays(-29)).Date;`
  - `:58` `var t = (to ?? localToday).Date;`
  - `:59` `if (f > t) (f, t) = (t, f);` [Verified]
- `Views/Reports/Index.cshtml` form GET chỉ có `from`, `to`; không JS tự điền `from` khi chọn `to` (không thấy ràng buộc HTML `required`/`min`) [Verified].
- `ReportsController.Index` L66–75 và `ExportExcel/ExportPdf` L81–96 đều dùng `NormalizeRange` [Verified].

## Expected vs Actual
- **Expected:** khi chỉ có `to`, `from = to.Date.AddDays(-29)` (30 ngày kết thúc tại `to`); khi chỉ có `from`, `to` hợp lý (≥ from, có thể hôm nay); khoảng quá lớn thì cảnh báo/chặn.
- **Actual:** chỉ có `to` → `from` mặc định theo hôm nay rồi swap → khoảng từ `to` đến `hôm nay - 29`, ví dụ `to = 2026-01-01`, hôm nay 2026-12-17 → khoảng **2026-01-01 → 2026-11-18** (322 ngày) thay vì **2025-12-03 → 2026-01-01** (30 ngày).

## Failure scenario & impact
1. Admin muốn xem báo cáo tháng trước, chỉ nhập "Đến ngày" = 31/10/2026 (bỏ trống "Từ ngày").
2. Hệ thống trả báo cáo từ 31/10/2026 đến 18/11/2026 (nếu hôm nay 17/12) — phạm vi không liên quan; cột "Từ ngày" hiển thị ngày bị đảo.
3. Export Excel/PDF xuất dữ liệu sai kỳ, có thể rất lớn (nếu `to` cũ hơn nhiều so với hôm nay) → chậm/timeout.

## Drift dimension
Business logic/edge case (xử lý tham số ngày) + cross-layer (form chỉ gửi một phía, BE tự bù sai).

## Recommended fix
- Xử lý từng trường hợp:
  - `from == null && to != null` → `f = to.Date.AddDays(-29)`, `t = to.Date`.
  - `from != null && to == null` → `t = Max(from.Date, localToday)` (hoặc `from.Date` nếu muốn đúng 1 ngày).
  - Cả hai null → 30 ngày gần nhất.
  - Nếu `f > t` → trả lỗi validation hoặc hoán đổi có ghi chú.
- Thêm unit tests cho `(null, date)`, `(date, null)`, `(null, null)`, `(date1, date2)` đảo.
- Có thể chặn khoảng quá lớn (ví dụ > 366 ngày) hoặc phân trang.

## Verification steps
1. Gọi `/Admin/Reports?to=2026-01-01` (bỏ `from`), giả sử hôm nay 2026-12-17: `ViewBag.From` phải là 2025-12-03, `ViewBag.To` = 2026-01-01 (30 ngày).
2. Kiểm tra tương tự với chỉ `from`; và `from > to` xử lý nhất quán.
3. Chạy test `NormalizeRange` (hiện chưa có test cho nhánh này — grep `NormalizeRange` trong `TaiNgheVN.Tests` không thấy).

## Links
- Source rule: [[BR-ADMIN-01_revenue-order-metric-definition]]
- Related: [[ISSUE-ADMIN-003_dashboard-unbounded-orders-load]]
- Vault: [[01-System-Design-Map]] · [[00-Audit-Dashboard]]

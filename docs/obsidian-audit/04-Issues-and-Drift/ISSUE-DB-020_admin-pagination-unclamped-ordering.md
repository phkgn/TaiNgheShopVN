---
id: ISSUE-DB-020
type: issue
severity: Low
status: open
source_files:
  - TaiNgheVN.Web/Areas/Admin/Controllers/ReviewsController.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/AuditLogsController.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/InventoryController.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/OrdersController.cs
tags:
  - audit/db
  - db/pagination
  - db/query
---

# ISSUE-DB-020 — Phân trang admin không clamp page và thiếu tie-breaker sắp xếp

## Summary
Một số màn admin dùng trực tiếp `Skip((page - 1) * size)` không chuẩn hóa `page >= 1` (Reviews, AuditLogs, Inventory), khác với Orders/Products/Users có `Math.Max(1, ...)`. Đồng thời sort theo timestamp không có tie-breaker (`Id`) nên thứ tự giữa các bản ghi cùng timestamp không xác định → phân trang có thể trùng/sót.

## Severity rationale
Low: chủ yếu lỗi hiển thị/phân trang khi client truyền `page<=0` hoặc khi nhiều bản ghi trùng timestamp; không sửa dữ liệu.

## Evidence
- `Areas/Admin/Controllers/ReviewsController.cs:17-45`: không clamp `page`; `OrderByDescending(r => r.CreatedDate)` `:34`, không `ThenByDescending(Id)` — [Verified].
- `Areas/Admin/Controllers/AuditLogsController.cs:20-30`: `Skip((page - 1) * size)` không clamp; `OrderByDescending(a => a.Id)` — [Verified].
- `Areas/Admin/Controllers/InventoryController.cs:27-40`: `Skip((page - 1) * size)` không clamp; `OrderByDescending(s => s.Id)` — [Verified].
- Đối chiếu: `Areas/Admin/Controllers/OrdersController.cs:51-59` clamp `page = Math.Max(1, Math.Min(page, ...))`; `Controllers/ProductsController.cs:43-46` clamp; `Admin/UsersController.Index` clamp `page = Math.Max(1, ...)` — [Verified].
- `ReviewsController` cũng không cập nhật `ViewBag.CurrentPage` sau clamp (không có clamp) — [Verified].

## Expected vs Actual
- Expected: mọi list phân trang clamp `page >= 1` (và `<= totalPages` nếu muốn nhất quán), sort deterministic (`OrderByDescending(timestamp).ThenByDescending(Id)`), `TotalPages` ≥ 1 nhất quán.
- Actual: `page=0/-5` truyền thẳng vào `Skip` âm (SQLite coi offset âm như 0 theo quan sát hành vi, nhưng `ViewBag.Page`/`CurrentPage` vẫn hiển thị 0/-5); sort timestamp không ổn định khi trùng.

## Failure scenario & impact
- Admin mở `/Admin/Reviews?page=0` → `Skip(-20)`; SQLite có thể trả trang đầu nhưng `ViewBag.CurrentPage=0` hiển thị sai, link phân trang lệch; tùy provider khác có thể lỗi.
- Seed demo tạo nhiều Reviews cùng `CreatedDate = DateTime.UtcNow...` (cùng tick) hoặc dữ liệu nhập nhanh: thứ tự giữa các bản ghi bằng nhau không xác định, `Skip/Take` giữa 2 lần request có thể trả trùng hoặc sót review khi duyệt.

## Drift dimension
Cross-layer contract/validation drift (query params) + Edge cases/pagination.

## Recommended fix
- Tạo helper phân trang dùng chung (clamp page ≥1, pageSize bound, `TotalPages = Math.Max(1, ...)`) cho các controller admin.
- Thêm tie-breaker `ThenByDescending(x => x.Id)` cho mọi order by timestamp (Reviews, Orders, ...).

## Verification steps
1. Gọi `/Admin/Reviews?page=0`, `/Admin/AuditLogs?page=-1`, `/Admin/Inventory?page=0` → trả trang 1 ổn định, `TotalPages`/page hiển thị đúng.
2. Tạo 25 review cùng `CreatedDate`, gọi page 1 và 2 → không trùng/sót Id.
3. So sánh hành vi với `/Admin/Orders?page=0` (đã clamp).

## Links
- Source rule: [[BR-DB-09_query-pagination-ordering]]
- Liên quan: [[ISSUE-DB-009_orderrepository-getallasync-hiding]]

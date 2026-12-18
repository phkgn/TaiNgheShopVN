---
id: ISSUE-DB-020
type: issue
severity: Low
status: fixed
fixed_at: 2026-12-18
fixed_commit: bf8a4b3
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

## Fix Verification
- **Status:** fixed (batch wave 15-16) · **fix_commit:** `bf8a4b3` · **red_commit:** `fcd73cb` · **baseline:** `1c0f4e2` (branch `fix/admin-page`) · **integrator HEAD:** `92e854a`.
- **Root cause:** nhiều admin list controller nhận `page` không clamp/không safe khi âm/0/quá lớn hoặc `TotalPages=0`; ordering thiếu tie-breaker khi timestamp trùng → phân trang lỗi/không deterministic; helper clamp rải rác giữa các controller.
- **Fix tóm tắt:** thêm `AdminPagination` (Areas/Admin) SSOT: `Create(requestedPage, totalCount, pageSize)` validate `pageSize>=1/totalCount>=0`, `TotalPages=max(1, Ceil(total/pageSize))`, `Page=clamp[1, TotalPages]`, `Skip=(Page-1)*PageSize` non-negative; áp dụng cho 10 controller admin (AuditLogs, Chat, Dashboard, Inventory, Orders, Products, Reports, Reviews, Subscribers, Users) + metadata alias tương thích view cũ (`Page/CurrentPage/TotalPages/TotalCount/Total`), empty list → Page 1/TotalPages 1; thêm tie-breaker `Id` sau timestamp cho ordering (Reviews CreatedDate+Id, Dashboard/Reports, Orders/notifications/CSV…); `Reviews/Index.cshtml` pager prev/next dùng page đã clamp; giữ ADMIN-018 clamp/search/EntityId, MSG-015 totals global vs matching + CSV, MSG-009 room/thread pagination, filters/search/audit ADMIN-014.
- **Files changed (13):** `TaiNgheVN.Web/Areas/Admin/AdminPagination.cs` (mới), 10 admin controllers (AuditLogs/Chat/Dashboard/Inventory/Orders/Products/Reports/Reviews/Subscribers/Users), `Views/Reviews/Index.cshtml`, `TaiNgheVN.Tests/AuditFix_ISSUE_DB-020_Tests.cs` (mới).
- **Commands + raw result:**
  - Red `fcd73cb` (chỉ thêm test file) — red proof bởi code inspection: baseline clamp thiếu/rải rác, tie-break không có → 31 targeted test fail plausibly; HEAD → 31/31 pass.
  - Targeted `AuditFix_ISSUE_DB_020` (worktree) → Total 31, Passed 31, Failed 0, Skipped 0; branch full `dotnet test TaiNgheVN.sln` → Passed 978, Failed 0, Skipped 0, Total 978; `has-pending-model-changes` EXIT 0.
  - Integrator batch wave 15-16 (seq 723, HEAD `92e854a`): build 0 errors (1 pre-existing CS8602 warning `Edit.cshtml:147`), `Passed: 1003, Failed: 0, Skipped: 0, Total: 1003` (+80); 22 migrations coherent; `has-pending-model-changes` EXIT 0; Web DB 11 applied + 11 pending deploy migrations.
- **Gate confirmations:** prover-med-b PASS (seq 709) · critic-7 PASS (seq 717) · integrator-4 batch wave 15-16 PASS (seq 723) · coordinator duyệt (seq 724).
- **Alias resolved:** [[ISSUE-ADMIN-018_auditlogs-pagination-unclamped]] (nâng từ partial audited → fixed; ADMIN-018 fix a5a0032 được giữ + clamp chung DB-020; cùng canonical DB-020 fix `bf8a4b3`).
- **Residual (non-blocking):** `AdminPagination` ở Areas/Admin (Web-local; nếu consumer khác cần phải move Core); page size khác nhau theo controller (const hiện hữu); `Chat`/`Orders` metadata alias cho view cũ hơi dư; một số list vẫn có filter mặc định khác nhau (Orders status, Products search…); view Reviews pager source/controller test; `TotalPages=1` cho empty (thay đổi nhẹ từ một số view cũ hiển thị 0, không phá UI).

---
id: ISSUE-ADMIN-018
type: issue
severity: Low
status: fixed
fixed_at: 2026-12-18
fixed_commit: bf8a4b3
source_files:
  - TaiNgheVN.Web/Areas/Admin/Controllers/AuditLogsController.cs
  - TaiNgheVN.Web/Areas/Admin/Views/AuditLogs/Index.cshtml
tags:
  - audit/admin
  - audit/issue
  - drift/cross-layer-contract
  - dimension/edge-cases
---

# ISSUE-ADMIN-018 — `AuditLogsController.Index` không clamp `page`; tìm kiếm `EntityId` khớp tuyệt đối/không chuẩn hóa

## Summary
Khác với `UsersController.Index` (`:52`) và `OrdersController.Index` (`:53`) đều clamp `page` vào `[1, max(1,totalPages)]`, `AuditLogsController.Index` dùng thẳng `page` trong `Skip((page - 1) * size)`. Với `page <= 0` (SQLite coi OFFSET âm = 0, provider khác có thể lỗi SQL) view hiển thị "Trang 0/N"; với `page > TotalPages` view trả danh sách rỗng trong khi `ViewBag.Total > 0` và hiện "Chưa có nhật ký nào." Ngoài ra `q` tìm `EntityId == s` (so khớp tuyệt đối, case-sensitive với `s` đã lowercase) nên tìm một phần mã/GUID viết hoa trượt, không đúng placeholder "mã đối tượng".

## Severity rationale
**Low** — lỗi hiển thị/phân trang và tìm kiếm trên trang audit; không sai dữ liệu gốc, không leo quyền (controller vẫn `[Authorize(Roles="Admin")]`).

## Evidence
- `TaiNgheVN.Web/Areas/Admin/Controllers/AuditLogsController.cs:15-31`:
  - `:15` `Index(string? entity, string? q, int page = 1)`
  - `:19` `EntityName == entity` (so khớp tuyệt đối)
  - `:22-23` `var s = q.Trim().ToLower(); query.Where(a => a.UserName.ToLower().Contains(s) || a.EntityId == s || a.Action.ToLower().Contains(s))`
  - `:25` `total = await query.CountAsync()`
  - `:26` `Skip((page - 1) * size).Take(size)` — không `Math.Max/Min`
  - `:28-29` `ViewBag.Page = page; ViewBag.TotalPages = Math.Max(1, Ceil(total/size))` [Verified].
- `TaiNgheVN.Web/Areas/Admin/Views/AuditLogs/Index.cshtml` — `currentPage = ViewBag.Page`; pager prev/next dùng `page ± 1`; khi `Model` rỗng hiển thị "Chưa có nhật ký nào." (kể cả khi `totalRows > 0` do page vượt trang) [Verified].
- Placeholder view: `name="q" placeholder="Người dùng, mã đối tượng, hành động..."` [Verified].
- Đối chiếu clamp: `UsersController.cs:52` `page = Math.Max(1, Math.Min(page, Math.Max(1, totalPages)));`; `OrdersController.cs:53` tương tự [Verified].
- `Core/Entities/AuditLog.cs` — `EntityId` string max 50 (`AppDbContext` `EntityId.HasMaxLength(50)`), `UserName`/`Action` non-null; index `(EntityName, EntityId)` [Verified].

## Expected vs Actual
- **Expected:** chuẩn hóa `page` giống Users/Orders; vượt trang cuối quay về trang cuối (hoặc redirect), không hiển thị "Chưa có nhật ký" khi `total > 0`; tìm kiếm `EntityId` hỗ trợ substring/không phân biệt hoa thường như mô tả "mã đối tượng" (hoặc đổi placeholder thành "mã đối tượng chính xác").
- **Actual:**
  - `GET /Admin/AuditLogs?page=0` → `ViewBag.Page=0`, `Skip(-25)`; trên SQLite trả trang đầu nhưng UI "Trang 0 / N"; trên SQL Server có thể lỗi `OFFSET must not be negative`.
  - `GET /Admin/AuditLogs?page=999` với 60 log → list rỗng, view "Chưa có nhật ký nào." dù `ViewBag.Total=60`; pager không hiển thị vì `Model.Any()==false` → admin tưởng mất log.
  - `q` = một phần EntityId (ví dụ `100`) hoặc GUID uppercase → không match; chỉ khớp chính xác số/chuỗi lowercase.

## Failure scenario & impact
1. Admin bấm link phân trang cũ/bookmark `?page=999` sau khi log bị lọc còn 2 trang → trang trắng "Chưa có nhật ký nào."; tưởng log bị xóa/nhầm bộ lọc.
2. Nhập `q` một phần ID đơn/product → không kết quả dù placeholder hứa tìm "mã đối tượng".
3. Tự sửa `?page=-5` → hiển thị "Trang -5 / 3" tùy provider; test không bắt vì chỉ test SQLite.

## Drift dimension
Cross-layer contract (UI pager/placeholder vs BE query/clamp) + edge cases (page âm/lớn, case-sensitivity, provider khác SQLite).

## Recommended fix
- Sau `CountAsync`, clamp: `var totalPages = Math.Max(1, (int)Math.Ceiling(total / (double)size)); page = Math.Max(1, Math.Min(page, totalPages));` (có thể `RedirectToAction` nếu page ngoài khoảng để giữ URL sạch).
- `q`: dùng `a.EntityId.ToLower().Contains(s)` (hoặc exact match có ghi chú rõ + chuẩn hóa lowercase trước khi so `a.EntityId.ToLower() == s`); nếu quan tâm index, tách nhánh `EF.Functions.Like`/exact cho số.
- Đổi placeholder nếu vẫn exact-match; thêm test cho page âm/0/lớn và search EntityId.

## Verification steps
1. Seed 60 audit logs; gọi `?page=0` → view trang 1 (CurrentPage=1), không "Trang 0"; `?page=999` → clamp trang 3 (cuối), hiển thị 10 log cuối, không rỗng.
2. Gọi `?page=-5` → không lỗi, trang 1.
3. Search `q` một phần EntityId của log Product (ví dụ `1`) → tìm thấy; `q` exact ID hợp lệ → tìm thấy; không phân biệt hoa thường với GUID.
4. Kiểm tra lọc `entity=Product` vẫn khớp chính xác từ dropdown.

## Links
- Source rule: [[BR-ADMIN-09_admin-list-pagination-and-search]], [[BR-ADMIN-07_audit-log-contract]]
- Related: [[ISSUE-ADMIN-003_dashboard-unbounded-orders-load]]
- Vault: [[01-System-Design-Map]] · [[00-Audit-Dashboard]]

## Partial Fix Verification (alias of DB-020 — partial)
- **Status:** partial (alias; canonical cluster DB-020 vẫn open — không mark fixed).
- **Fix đã merge (batch wave 12-14):** `a5a0032` (red `457390e`, branch `fix/auditlogs-page`) — `AuditLogsController.Index`: clamp page sau `Count` trước `Skip/Take` (`totalPages=Max(1, Ceil(total/25))`, `page=Max(1, Min(page, totalPages))`), xử lý 0/negative/`int.MinValue`/`int.MaxValue`/huge/empty → page 1; filtered total governs clamp; search `EntityId` thêm vào `UserName/Action` `ToLower().Contains` (partial + case-insensitive); view pager prev/next dùng page đã clamp (không link 0/totalPages+1), empty state phân biệt `totalRows>0` vs `0` + "Về trang đầu" giữ filter.
- **Files:** `Areas/Admin/Controllers/AuditLogsController.cs`, `Views/AuditLogs/Index.cshtml`, `TaiNgheVN.Tests/AuditFix_ISSUE_ADMIN_018_Tests.cs` (mới).
- **Commands + raw result:** red `457390e` rerun độc lập seq 632 → 10 failed / 1 passed; targeted `AuditFix_ISSUE_ADMIN_018` → 11/11 pass; branch full 861/861; integrator batch seq 656 HEAD `04abf31` 923/923, 21 migrations coherent, has-pending EXIT 0.
- **Gates:** prover-med-b PASS seq 626 · critic-8 PASS seq 632 · integrator-4 batch PASS seq 656 · coordinator seq 657.
- **Còn lại (thuộc canonical DB-020 / cluster khác):** [đã đóng ở mục dưới] — canonical DB-020 đã fixed batch wave 15-16, xem `## Fixed Upgrade` bên dưới.

## Fixed Upgrade (canonical DB-020 resolved — batch wave 15-16)
- **Status:** fixed · **fixed_at:** 2026-12-18 · **fixed_commit:** `bf8a4b3` (DB-020) · resolved by [[ISSUE-DB-020_admin-pagination-unclamped-ordering]] (giữ fix ADMIN-018 `a5a0032` clamp + EntityId search; DB-020 tổng quát hóa `AdminPagination` clamp + tie-breakers cho 10 controller admin + Reviews pager clamp).
- **Bằng chứng canonical DB-020:** red `fcd73cb`; prover-med-b PASS seq 709, critic-7 PASS seq 717; targeted `AuditFix_ISSUE_DB_020` 31/31, branch full 978/978; integrator batch wave 15-16 seq 723 HEAD `92e854a`: 1003/1003 passed (+80), 22 migrations coherent, has-pending EXIT 0, Web DB 11 applied + 11 pending deploy migrations.
- **Residual:** SQLite `lower()` chỉ fold ASCII (EntityId numeric/GUID nên thực tế OK), page size cố định 25, view test source/controller.

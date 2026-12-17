---
id: BR-ADMIN-09
type: business-rule
severity: Low
status: audited
source_files:
  - TaiNgheVN.Web/Areas/Admin/Controllers/AuditLogsController.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/UsersController.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/OrdersController.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/CouponsController.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/SubscribersController.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/BannersController.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/CategoriesController.cs
  - TaiNgheVN.Web/Areas/Admin/Views/AuditLogs/Index.cshtml
  - TaiNgheVN.Web/Areas/Admin/Views/Users/Index.cshtml
tags:
  - audit/admin
  - audit/business-rule
  - area/pagination
---

# BR-ADMIN-09 — Phân trang, lọc & tìm kiếm danh sách back-office

## Rule statement
Mọi danh sách admin phải:
- Chuẩn hóa `page` về `[1, max(1,totalPages)]` (hoặc ít nhất chặn `page < 1`) trước khi `Skip/Take`; vượt quá trang cuối phải quay về trang cuối thay vì trả danh sách rỗng khó hiểu.
- Không cắt im lặng dữ liệu (nếu giới hạn phải hiển thị tổng thật + thông báo).
- Tìm kiếm `q` khớp đúng mô tả placeholder (không phân biệt hoa thường cho tên/email; tìm một phần mã đối tượng nếu mô tả là "mã").
- Bộ lọc trạng thái/entity khớp giữa UI dropdown và BE.

## Source of truth
- `AuditLogsController.Index` (L15–32), `Views/AuditLogs/Index.cshtml` (pager + placeholder "Người dùng, mã đối tượng, hành động...").
- `UsersController.Index` (L38–58, L64), `Views/Users/Index.cshtml` pager.
- `OrdersController.Index` (L33–59) — mẫu clamp chuẩn.
- `CouponsController.Index` (L16–25) — `q` Code contains, không paging.
- `SubscribersController.Index` L18 `Take(500)` — đã được worker messaging kiểm toán tại `ISSUE-MSG-015` (không tạo trùng ở đây).
- `BannersController.Index` L26, `CategoriesController.Index` L16–24 — không paging.

## Cross-layer matrix
| Layer | Evidence | Hành vi |
|---|---|---|
| UI | `Views/AuditLogs/Index.cshtml`: nút prev/next với class `disabled`, vẫn render `page-1`/`page+1`; placeholder tìm "Người dùng, mã đối tượng, hành động...". `Views/Users/Index.cshtml`: pager + `TotalPages > 1`. | Người dùng nhập `?page=0`/`999` trực tiếp URL hoặc link disabled bị bỏ qua style. |
| FE | Không JS clamp page | n/a |
| API | Không có API admin list | n/a |
| BE | `UsersController.Index` L52 clamp `[1, max(1,totalPages)]`; `OrdersController.Index` L53 clamp tương tự. `AuditLogsController.Index` L26 `Skip((page - 1) * size)` **không clamp**; L22–23 `q` = `UserName.ToLower().Contains(s) || EntityId == s || Action.ToLower().Contains(s)`; `EntityName == entity` so khớp tuyệt đối. `CouponsController.Index` L19 `Code.Contains(q)` không `Trim/ToUpper`, không paging. | AuditLogs không chuẩn hóa page; search EntityId exact & case-sensitive; Coupons search phụ thuộc case. |
| DB | `AuditLog` index `(EntityName, EntityId)` (composite) — filter `EntityName ==` dùng index; `EntityId == s` kết hợp? `OR` với `UserName/Action` nên có thể full scan. SQLite `lower()` chỉ ASCII (tên tiếng Việt có dấu hoa không match). | `OrderByDescending(Id)` + skip/take không index phù hợp (PK desc ok). |

## Consistency verdict
- **[Verified] Nhất quán:** `UsersController.Index` và `OrdersController.Index` clamp `page` đúng; tổng `totalUsers`/`totalOrders` tính trước skip; view hiển thị `CurrentPage/TotalPages` khớp. `CouponsController.Index` trả toàn bộ nên không lỗi cắt.
- **[Verified] Drift AuditLogs:** `page` không clamp → `page=0/âm` tạo `Skip` âm (SQLite coi như 0 theo tài liệu SQLite; provider SQL Server sẽ lỗi SQL) và view hiển thị "Trang 0 / N"; `page` > `TotalPages` trả rỗng trong khi `ViewBag.Total > 0` và view hiện "Chưa có nhật ký nào." → [[ISSUE-ADMIN-018_auditlogs-pagination-unclamped]].
- **[Verified] Search drift AuditLogs:** `EntityId == s` chỉ khớp tuyệt đối; `s` đã lowercase còn `EntityId` (UUID/số) có thể chứa chữ hoa → tìm theo một phần mã hoặc GUID viết hoa trượt; `UserName`/`Action` match substring lowercase. Cùng trong [[ISSUE-ADMIN-018_auditlogs-pagination-unclamped]].
- **[Verified] Subscribers Take(500)** trùng kiểm toán của worker messaging (`ISSUE-MSG-015`) — ghi nhận, không tạo file trùng; xem Gaps.

## Gaps/edge cases
- `AuditLogsController.Index`: `ViewBag.Entities` query `_db.AuditLogs.Select(a => a.EntityName).Distinct()` nạp scan cả bảng mỗi lần mở trang (index `(EntityName,EntityId)` có thể giúp nhưng vẫn phụ thuộc optimize).
- `AuditLogsController`: `entity` filter không trim/không chuẩn hóa case; dropdown lấy đúng value DB nên ổn khi dùng UI.
- `CouponsController.Index` `c.Code.Contains(q)` không uppercase → nhập "sale" không thấy "SALE15" (DB lưu uppercase); UI placeholder "Tìm theo mã...," không nói phân biệt hoa thường → edge UX; không tạo issue riêng.
- `UsersController.Index` search `Email!.ToLower()`: `Email` có thể null với tài khoản ngoại lai (Identity cho phép UserName khác Email) → `u.Email!.ToLower()` dịch SQL `lower(Email)` trả null an toàn (WHERE false), không ném; ổn.
- `Banners/Categories` không phân trang: chấp nhận vì số lượng nhỏ, nhưng Banners hiện là dead feature (xem BR-ADMIN-08).
- `UsersController.Index` N+1 `GetRolesAsync` (L62–64) — 10 user/trang = 10 truy vấn; không tạo issue riêng, ghi để tối ưu (có thể join `UserRoles`/`Roles`).

## Linked issues
- [[ISSUE-ADMIN-018_auditlogs-pagination-unclamped]]

## Evidence
- `AuditLogsController.cs` L15–32; `Views/AuditLogs/Index.cshtml` (placeholder, pager).
- `UsersController.cs` L38–58, 64; `Views/Users/Index.cshtml` pager.
- `OrdersController.cs` L33–59.
- `CouponsController.cs` L16–25.
- `SubscribersController.cs` L18 (đã có `ISSUE-MSG-015` từ worker messaging).

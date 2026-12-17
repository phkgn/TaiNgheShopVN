---
id: ISSUE-ADMIN-014
type: issue
severity: Medium
status: open
source_files:
  - TaiNgheVN.Web/Areas/Admin/Controllers/UsersController.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/CouponsController.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/BannersController.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/CategoriesController.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/SubscribersController.cs
  - TaiNgheVN.Web/Services/AuditLogger.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/AuditLogsController.cs
tags:
  - audit/admin
  - audit/issue
  - security/audit
  - dimension/business-logic
---

# ISSUE-ADMIN-014 — Thiếu AuditLog cho thao tác quản trị user, coupon, banner, category

## Summary
`AuditLogger` chỉ được gọi trong `InventoryController`, `OrdersController`, `ReturnsController`, `ProductsController` (grep `AuditLogger` toàn repo). Các mutation nhạy cảm khác của back-office — `UsersController` (Create/EditRole/ToggleLock/Delete), `CouponsController` (Create/Edit/Toggle/Delete), `BannersController` (Create/Edit/Delete/ToggleActive), `CategoriesController` (Create/Edit/Delete) — không ghi `AuditLog`. Trang `/Admin/AuditLogs` được giới thiệu là "nhật ký kiểm toán tập trung" nhưng không có vết cho các thay đổi này.

## Severity rationale
**Medium** — mất khả năng truy vết ai đã đổi quyền/khóa/xóa tài khoản hoặc sửa mã giảm giá/banner/danh mục; ảnh hưởng điều tra sự cố và kiểm toán nội bộ. (Subscriber mutations đã được worker messaging ghi tại `ISSUE-MSG-013`; review moderation tại `ISSUE-STOCK-012` — không lặp lại.)

## Evidence
- Grep `AuditLogger|_audit\.` trong `TaiNgheVN.Web/Areas/Admin/Controllers/*.cs`: chỉ `InventoryController`, `OrdersController`, `ReturnsController` (và `Web/Controllers/ProductsController.cs:453`) [Verified].
- `UsersController.cs:14-28` — constructor chỉ nhận `UserManager`, `RoleManager`, `AppDbContext`; không có `AuditLogger`; `Create` L99–143, `EditRole` L172–216, `ToggleLock` L221–262, `Delete` L267–300 đều không ghi log [Verified].
- `CouponsController.cs:14-16` — chỉ `AppDbContext`; `Create/Edit/Toggle/Delete` (L30–114) không log [Verified].
- `BannersController.cs:15-22` — `AppDbContext`, `IFileStorageService`; `Create/Edit/Delete/ToggleActive` (L55–137) không log [Verified].
- `CategoriesController.cs:11-14` — chỉ `AppDbContext`; `Create/Edit/Delete` (L28–80) không log [Verified].
- `AuditLogsController.Index` L15–32 & `Views/AuditLogs/Index.cshtml` hiển thị log; `AuditLog` entity đã hỗ trợ `Action` mọi chuỗi (`Create/Update/Delete/StatusChange...`) [Verified].

## Expected vs Actual
- **Expected:** mọi thao tác back-office làm thay đổi quyền, trạng thái tài khoản, coupon, banner, category (và subscriber — đã có issue riêng) đều ghi `AuditLog` với actor, IP, thời gian UTC, old/new values (che PII nếu cần).
- **Actual:** không có bản ghi nào cho các thao tác trên; chỉ sửa sản phẩm/đơn/kho/hoàn trả có log. Nếu một Admin bị xóa hoặc bị gỡ quyền, không có bằng chứng ai làm.

## Failure scenario & impact
1. Tài khoản Manager bị hạ quyền hoặc bị khóa bất thường; không có `AuditLog` nào cho `EditRole`/`ToggleLock` → không xác định được ai, khi nào, từ role nào sang role nào.
2. Mã giảm giá bị sửa `DiscountPercent` từ 10% lên 80% gây thất thoát; không có log thay đổi; `AuditLogs` trống liên quan Coupon.
3. Banner/category bị xóa; không truy vết; kiểm toán nội bộ coi hệ thống log là không đầy đủ/tin cậy thấp.

## Drift dimension
Security/audit coverage + business logic (audit contract chỉ áp dụng một phần hệ thống) + cross-layer (trang AuditLogs kỳ vọng tập trung).

## Recommended fix
- Inject `AuditLogger` vào `UsersController`, `CouponsController`, `BannersController`, `CategoriesController`.
- Ghi log trong từng mutation (dùng `AddLog`/transaction nếu sửa ISSUE-ADMIN-013 trước):
  - User: `Create` (email, role), `EditRole` (old/new roles), `ToggleLock` (locked/unlocked), `Delete` (email, role).
  - Coupon: Create/Update/Toggle/Delete với `Code`, `IsActive`, `DiscountPercent`, `MaxUsage`, `ExpiryDate`.
  - Banner: Create/Update/Delete/ToggleActive với `Title`, `IsActive`, `SortOrder`, `ImageUrl` (không log binary).
  - Category: Create/Update/Delete với `Name`, `SortOrder`.
- Không log mật khẩu/token; tránh PII quá mức hoặc che bớt email/phone nếu policy yêu cầu.
- Đồng bộ với `ISSUE-MSG-013` (Subscribers) và `ISSUE-STOCK-012` (Reviews).
- Test: mỗi action thành công tạo đúng 1 `AuditLog` với `Action/EntityName/EntityId/UserId/UserName`.

## Verification steps
1. Thực hiện lần lượt: tạo user, đổi role, khóa user, xóa user; tạo/sửa/xóa coupon; tạo/sửa/xóa banner; tạo/sửa/xóa category.
2. Mở `/Admin/AuditLogs`: mỗi thao tác có row với actor/IP/thời gian (local khi hiển thị) và Old/New JSON tương ứng; lọc theo `Entity` thấy đủ.

## Links
- Source rule: [[BR-ADMIN-07_audit-log-contract]]
- Related: [[ISSUE-ADMIN-013_audit-log-nonatomic-outside-tx]], [[ISSUE-ADMIN-012_role-update-ignores-result-nonatomic]]
- Vault: [[01-System-Design-Map]] · [[00-Audit-Dashboard]]

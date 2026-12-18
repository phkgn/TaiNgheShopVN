---
id: ISSUE-MSG-013
type: issue
severity: Low
status: fixed
fixed_at: 2026-12-18
fixed_commit: 5af9f1b
source_files:
  - TaiNgheVN.Web/Areas/Admin/Controllers/SubscribersController.cs
  - TaiNgheVN.Web/Services/AuditLogger.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/InventoryController.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/OrdersController.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/ReturnsController.cs
tags:
  - audit/msg
  - audit/issue
  - dimension/architecture-ssot
  - dimension/security
---

# ISSUE-MSG-013 — Toggle/Delete subscriber không ghi `AuditLog` dù là thao tác admin trên danh sách PII

## Summary
`SubscribersController.Toggle` và `Delete` sửa/xóa email người đăng ký (dữ liệu PII) nhưng không inject/không gọi `AuditLogger`. Trong khi đó các controller admin khác (Inventory, Orders, Returns) đều ghi `AuditLog` cho mutation quan trọng, và `/Admin/AuditLogs` được quảng bá là nhật ký kiểm toán tập trung. Không có dấu vết ai bật/tắt/xóa subscriber.

## Severity rationale
**Low** — không trực tiếp gây lỗi chức năng hay leo thang quyền; là khoảng trống audit/truy vết đối với dữ liệu PII trong back-office. Rủi ro tuân thủ/điều tra nội bộ, không phải Critical.

## Evidence
- `TaiNgheVN.Web/Areas/Admin/Controllers/SubscribersController.cs:11-14` — constructor chỉ inject `AppDbContext`, không có `AuditLogger` [Verified].
- `:22-30` — `Toggle(int id)`: đảo `IsActive` + `SaveChangesAsync`, không log [Verified].
- `:32-40` — `Delete(int id)`: `Remove` + `SaveChangesAsync`, không log [Verified].
- Đối chiếu chuẩn hiện có: `Areas/Admin/Controllers/InventoryController.cs:86,108,125,138`, `OrdersController.cs:180`, `ReturnsController.cs:101,124,138` đều gọi `_audit.LogAsync/LogStatusChangeAsync` [Verified].
- `TaiNgheVN.Web/Services/AuditLogger.cs:18-35` — `LogAsync` lưu `Action`, `EntityName`, `EntityId`, `Old/NewValuesJson`, `UserId`, `UserName`, `IpAddress`, `UtcNow` — sẵn sàng dùng [Verified].
- `PROJECT_OVERVIEW.md:481` liệt kê AuditLog cho Products/Orders/Inventory (không nêu Subscribers) — xác nhận đây là khoảng trống nhất quán, không phải vi phạm tài liệu rõ ràng [Verified].

## Expected vs Actual
- **Expected:** mọi mutation admin trên dữ liệu người dùng (bật/tắt/xóa subscriber) ghi AuditLog kèm giá trị cũ/mới và người thực hiện, để đối soát khi có sự cố/xóa nhầm.
- **Actual:** không có bản ghi AuditLog nào cho Toggle/Delete; xóa subscriber là vĩnh viễn (`Remove`), không thể truy vết ai xóa/khi nào.

## Failure scenario & impact
1. Một Manager xóa nhầm hàng loạt subscriber hoặc tắt `IsActive` của danh sách lớn.
2. Khiếu nại từ khách/đối soát nội bộ: `/Admin/AuditLogs` không có bản ghi nào liên quan `Subscriber`; không biết ai làm, lúc nào, giá trị trước đó.
3. Không có khả năng phát hiện hành vi lạm dụng quyền admin trên danh sách email PII.

## Drift dimension
Architecture/SSOT (audit pattern áp dụng không đồng nhất giữa các admin controller) + security/accountability.

## Recommended fix
- Inject `AuditLogger` vào `SubscribersController`; trong `Toggle` log `"Update"/"Subscriber"` với old/new `IsActive`; trong `Delete` log `"Delete"/"Subscriber"` với email (che bớt một phần nếu muốn hạn chế PII trong log) + `IsActive`.
- Cân nhắc thêm mềm hóa xóa hoặc audit trước khi xóa; đồng bộ với các controller admin khác.

## Verification steps
1. Admin bấm Toggle 1 subscriber → `/Admin/AuditLogs` xuất hiện bản ghi `Update Subscriber` với Old/New `IsActive` và UserName admin.
2. Admin Delete 1 subscriber → có bản ghi `Delete Subscriber`; xóa user không tồn tại trả 404 không log.
3. Anti-forgery vẫn bắt buộc (400 nếu thiếu token).

## Links
- Source rule: [[BR-MSG-05_newsletter-subscribers]]
- Related: [[ISSUE-MSG-015_subscribers-admin-list-truncated-500]]
- Vault: [[01-System-Design-Map]] · [[00-Audit-Dashboard]]
- Resolved by: [[ISSUE-ADMIN-014_audit-coverage-gaps]]

> **Resolved by [[ISSUE-ADMIN-014_audit-coverage-gaps]]** — cùng fix `5af9f1b` (batch wave 12-14): `SubscribersController` Toggle/Delete stage `AuditLog` atomic trong transaction qua `AuditLogger.AddLog`; xem `## Fix Verification` trong canonical.

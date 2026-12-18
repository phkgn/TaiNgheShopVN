---
id: ISSUE-STOCK-012
type: issue
severity: Low
status: fixed
fixed_at: 2026-12-18
fixed_commit: 5af9f1b
source_files:
  - TaiNgheVN.Web/Areas/Admin/Controllers/ReviewsController.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/InventoryController.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/OrdersController.cs
tags:
  - audit/stock
  - issue
  - audit-trail
---

# ISSUE-STOCK-012 — Duyệt/ẩn/xóa đánh giá không ghi `AuditLog` (không nhất quán với các thao tác admin khác)

## Summary
`Areas/Admin/Controllers/ReviewsController.ToggleApprove` và `Delete` chỉ sửa `Reviews` rồi `SaveChangesAsync`, không gọi `AuditLogger`. Các thao tác back-office khác (PO Import/Cancel, Adjust stock, đổi giá/stock sản phẩm, đổi trạng thái đơn, ReturnRequest) đều ghi `AuditLog`. Việc ẩn/xóa review (tác động trực tiếp rating hiển thị/social proof) không để lại vết ai làm gì, khi nào. [Verified]

## Severity rationale
Low: không gây lỗi dữ liệu/không bypass quyền (vẫn yêu cầu role Admin/Manager + antiforgery), chỉ thiếu audit trail phục vụ truy vết/giải trình. [Verified]

## Evidence
- `TaiNgheVN.Web/Areas/Admin/Controllers/ReviewsController.cs:47-69`: `ToggleApprove` → `review.IsApproved = !review.IsApproved; await _db.SaveChangesAsync();`; `Delete` → `_db.Reviews.Remove(review); await _db.SaveChangesAsync();` — không inject `AuditLogger`, không ghi log.
- Đối chiếu pattern: `InventoryController.cs:86-87` (PO Create), `:108-109` (PO Import), `:125` (PO Cancel), `:138-139` (Adjust) gọi `_audit.LogAsync(...)`; `OrdersController.cs:180` gọi `_audit.LogStatusChangeAsync(...)`. [Verified]
- `AuditLogger` được đăng ký DI và dùng rộng rãi; không có lý do kỹ thuật để ReviewsController thiếu (constructor chỉ nhận `AppDbContext`, `ReviewsController.cs:14`). [Verified]

## Expected vs Actual
- **Expected**: Mỗi lần admin duyệt/ẩn/xóa review tạo 1 `AuditLog` entity `Review`, `EntityId = review.Id`, `Action = "Update"/"Delete"`, Old/New `IsApproved` (hoặc snapshot nội dung), `UserId/UserName` từ `User`.
- **Actual**: Không có bản ghi nào; thay đổi rating hiển thị trên storefront có thể xảy ra mà không truy vết được ai thực hiện.

## Failure scenario & impact
- Khiếu nại "đánh giá 5 sao của tôi bị ẩn/xóa": admin không thể tra `AuditLogs` để biết ai ẩn lúc nào, vì sao; các thao tác back-office khác đều tra được nên tạo cảm giác thiếu minh bạch/khó điều tra sự cố tài khoản admin bị lộ.
- Nếu review bị xóa, user có thể đánh giá lại (unique index row đã mất) — không có log để biết review cũ từng tồn tại. [Verified logic]

## Drift dimension
Architecture/SSOT (audit trail không áp dụng đồng nhất) + authorization/security (truy vết hành động moderation).

## Recommended fix
- Inject `AuditLogger` vào `ReviewsController`; trong `ToggleApprove` ghi `LogAsync("Update","Review", id, old {IsApproved}, new {IsApproved}, uid, name)`; trong `Delete` ghi trước/sau khi xóa với snapshot `{ProductId, UserId, Rating, IsApproved, Comment (cắt ngắn)}`, action `"Delete"`.
- Giữ `SaveChangesAsync` thành công rồi mới log (giống InventoryController) hoặc ghi trong cùng transaction nếu cần atomic.

## Verification steps
1. Login Admin, toggle approve 1 review → `/Admin/AuditLogs` có bản ghi entity `Review`, id tương ứng, old/new `IsApproved`.
2. Xóa review → có bản ghi `Delete` kèm snapshot; không có bản ghi khi SaveChanges thất bại (mô phỏng id không tồn tại → 404).

## Links
- [[BR-STOCK-07_review-moderation-and-visibility]]
- [[BR-STOCK-06_review-eligibility-and-submission]]
- Resolved by: [[ISSUE-ADMIN-014_audit-coverage-gaps]]

> **Resolved by [[ISSUE-ADMIN-014_audit-coverage-gaps]]** — cùng fix `5af9f1b` (batch wave 12-14): `ReviewsController` ToggleApprove/Delete stage `AuditLog` atomic trong transaction qua `AuditLogger.AddLog`; xem `## Fix Verification` trong canonical.

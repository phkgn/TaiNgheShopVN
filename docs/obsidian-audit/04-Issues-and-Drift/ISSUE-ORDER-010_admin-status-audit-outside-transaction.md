---
id: ISSUE-ORDER-010
type: issue
severity: Low
status: fixed
fixed_at: 2026-12-18
fixed_commit: 28875b2
source_files:
  - TaiNgheVN.Web/Areas/Admin/Controllers/OrdersController.cs
  - TaiNgheVN.Web/Services/AuditLogger.cs
tags:
  - audit/order
  - audit/issue
  - dimension/data-integrity
  - dimension/transaction
---

# ISSUE-ORDER-010 — `AuditLog` ghi ngoài transaction đổi trạng thái đơn; lỗi audit → HTTP 500 dù trạng thái đã commit

## Summary
`Areas.Admin.OrdersController.UpdateStatus` commit transaction đổi trạng thái + hoàn kho/coupon/points + `OrderLog` (`178-179`), **sau đó** mới gọi `_audit.LogStatusChangeAsync(...)` (`180`). `AuditLogger.LogAsync` dùng cùng `AppDbContext` và gọi `SaveChangesAsync()` (`AuditLogger.cs:34`) không nằm trong transaction. Nếu bước audit ném exception (DB busy, lỗi serialize, lỗi context), action trả HTTP 500 dù đơn đã đổi trạng thái thật → admin tưởng thất bại bấm lại (bị từ chối do transition/oldStatus cũ) và `AuditLogs` thiếu bản ghi trạng thái; ngược lại nếu transaction rollback do lỗi trước đó thì audit không được ghi (đúng), còn non-relational path chạy `SaveChanges` ở `178` cũng không có tx nhưng vẫn tách audit.

## Severity rationale
Low: không sai dữ liệu đơn (trạng thái đã commit đúng), nhưng phá tính nguyên tử của audit trail và gây phản hồi 500 gây nhầm lẫn vận hành; audit là yêu cầu kiểm toán của admin.

## Evidence (`[Verified]`)
- `TaiNgheVN.Web/Areas/Admin/Controllers/OrdersController.cs:112-129` — bọc transaction + `ExecuteUpdate` CAS.
- `OrdersController.cs:166-179` — thêm `OrderLog`, `SaveChangesAsync`, `tx.CommitAsync()`.
- `OrdersController.cs:180` — `await _audit.LogStatusChangeAsync("Order", orderId.ToString(), oldStatus.ToString(), newStatus.ToString(), currentUser?.Id, performedBy);` nằm **sau** `CommitAsync()` và không nằm trong tx.
- `TaiNgheVN.Web/Services/AuditLogger.cs:18-35` — `LogAsync` thêm `AuditLog` vào `_db.AuditLogs` rồi `await _db.SaveChangesAsync();` (line `34`), có thể throw.
- Không có `try/catch` quanh `_audit.LogStatusChangeAsync` trong `UpdateStatus` (`180-183`).
- So sánh: `Areas/Admin/Controllers/ReturnsController.cs:99-102` cũng audit sau commit (`100` rồi `101-102`) — cùng pattern (ngoài phạm vi ORDER, ghi nhận).

## Expected vs Actual
- **Expected**: AuditLog của thay đổi trạng thái nằm trong cùng transaction (hoặc ghi bằng outbox/retry an toàn) để hoặc cả hai cùng commit, hoặc không cái nào; lỗi audit không biến response thành 500 sau khi đã commit.
- **Actual**: Audit ghi sau commit; exception → 500 sau khi đơn đã đổi; audit có thể thiếu mà không có cảnh báo.

## Failure scenario & impact
1. Admin bấm "Đã giao" (Shipped→Delivered): tx commit (status Delivered, points cộng, OrderLog) thành công.
2. `AuditLogger.LogAsync` ném lỗi tạm thời (ví dụ SQLite `database is locked` do truy vấn/ghi đồng thời) → request 500.
3. Admin thấy lỗi 500, kiểm tra đơn thấy đã Delivered; `AuditLogs` không có bản ghi StatusChange; nếu admin bấm lại nhận thông báo "Không thể chuyển từ Đã giao sang Đã giao" → không rõ trạng thái nào thực sự xảy ra.

## Drift dimension
- **Edge cases / data integrity (transaction, error handling)**
- **Audit consistency** giữa `OrderLog` (trong tx) và `AuditLog` (ngoài tx).

## Recommended fix
- Thêm `AuditLog` vào cùng `AppDbContext` **trước** `SaveChangesAsync()`/`CommitAsync()` trong transaction của `UpdateStatus` (ví dụ thêm helper `AuditLogger.AddLog(...)` không SaveChanges, hoặc gọi `LogAsync` trước commit khi tx đang mở — vì cùng context nên SaveChanges trong tx sẽ commit cùng).
- Nếu muốn audit độc lập: bọc `LogStatusChangeAsync` trong `try/catch` + log warning, không trả 500 sau commit; hoặc dùng outbox/background retry.

## Verification steps
1. Viết test/inject logger ném exception sau `SaveChangesAsync` audit → trước fix controller throw, đơn đã đổi và audit thiếu; sau fix trạng thái + audit rollback cùng nhau hoặc response không 500.
2. Đổi trạng thái đơn bình thường → kiểm tra cả `OrderLogs` và `AuditLogs` có bản ghi cùng timestamp/nội dung, atomic khi một bước lỗi.
3. Áp dụng tương tự cho các nơi audit sau commit (Returns/RMA) nếu đồng ý.

## Links
- [[FLOW-ORDER-02_order-status-state-machine]]
- [[01-System-Design-Map]]
- [[00-Audit-Dashboard]]
- Resolved by: [[ISSUE-ADMIN-013_audit-log-nonatomic-outside-tx]]

> **Resolved by [[ISSUE-ADMIN-013_audit-log-nonatomic-outside-tx]]** — cùng fix `28875b2` (wave 11): `AuditLogger` staging-only `AddStatusChange` trước business `SaveChanges`/commit trong cùng transaction (Orders `UpdateStatus`/`ConfirmLegacyOnlinePayment`); audit insert fail rollback cả business; xem `## Fix Verification` trong canonical.

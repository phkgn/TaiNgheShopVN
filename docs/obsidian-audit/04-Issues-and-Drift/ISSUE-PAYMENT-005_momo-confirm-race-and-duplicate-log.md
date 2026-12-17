---
id: ISSUE-PAYMENT-005
type: issue
severity: High
status: fixed
fixed_at: 2026-12-17
fixed_commit: 66ccb10
source_files:
  - TaiNgheVN.Web/Controllers/CheckoutController.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/OrdersController.cs
  - TaiNgheVN.Web/Services/StockService.cs
  - TaiNgheVN.Web/Controllers/AccountController.cs
tags:
  - audit/payment
  - drift/concurrency
  - drift/data-integrity
  - drift/transactions
---

# ISSUE-PAYMENT-005 — `ConfirmMoMoOrderIfPendingAsync` không transaction/conditional update → race với Admin Cancel và log trùng khi IPN/Return/Query đồng thời

## Summary
[Verified] Hàm confirm MoMo kiểm tra `order.Status == Pending` trên entity tracked rồi set `Status = Confirmed`, thêm `OrderLog` và `SaveChangesAsync` — không transaction, không conditional `WHERE Status = 'Pending'`, không concurrency token trên `Order`. Hai hệ quả:
1. **Race với Admin Cancel**: `Admin/OrdersController.UpdateStatus` dùng conditional `ExecuteUpdateAsync` + transaction, hoàn kho (`ReturnOnCancelAsync`), trả coupon rồi commit `Cancelled`. Nếu MoMo confirm đã đọc entity `Pending` trước đó và `SaveChangesAsync` chạy sau, EF ghi `UPDATE Orders SET Status='Confirmed' WHERE Id=@id` (không có điều kiện status) → ghi đè `Cancelled`; kho đã hoàn và coupon đã trả nhưng đơn `Confirmed` → oversell/lợi coupon.
2. **Log trùng**: `MoMoReturn`, `MoMoIpn`, `PaymentStatus`/`Success` query sync có thể gọi confirm đồng thời khi order còn `Pending`; cả hai cùng đọc `Pending`, cùng thêm `OrderLog` "Thanh toán MoMo thành công" → 2 log cho cùng 1 giao dịch.

## Severity rationale
High (đồng bộ canonical [[ISSUE-ORDER-002_momo-confirm-nonatomic-overwrite-cancelled]]): race confirm ghi đè `Cancelled → Confirmed` sau khi kho đã hoàn và coupon đã trả gây oversell + sai lệch tài chính/doanh thu; xảy ra ở điều kiện thực tế (IPN/Return/Query đến gần lúc khách hoặc admin hủy) và không có guard DB nào chặn. Đây là cùng defect với canonical ISSUE-ORDER-002 (High) và [[ISSUE-DB-019_momo-confirm-non-atomic]] (Medium); giữ đồng bộ mức High theo canonical.

## Evidence
- `TaiNgheVN.Web/Controllers/CheckoutController.cs:668-687`:
  - `670-671`: guard đọc `order.Status != Pending` từ entity trong memory.
  - `674`: `order.Status = OrderStatus.Confirmed;`
  - `675-683`: `_db.OrderLogs.Add(...)` mỗi lần gọi.
  - `685`: `await _db.SaveChangesAsync(cancellationToken);` — không transaction, không `ExecuteUpdateAsync` điều kiện, không reload.
- Ba nguồn gọi độc lập: `MoMoReturn` (`756`), `MoMoIpn` (`798`), `TrySyncMoMoOrderStatusAsync` từ `Success` (`1205`) và `PaymentStatus` (`985`) → `620`.
- `TaiNgheVN.Web/Areas/Admin/Controllers/OrdersController.cs:112-133`: transaction + `ExecuteUpdateAsync` chỉ update khi `o.Status == oldStatus`; `136-155`: khi `Cancelled` gọi `_stock.ReturnOnCancelAsync(...)` (`138`) + decrement coupon (`140-154`) + save/commit (`178-179`).
- `TaiNgheVN.Core/Entities/Order.cs:5-65` và `AppDbContext.cs:80-101`: không có `RowVersion`/concurrency token cho `Order`.
- `TaiNgheVN.Web/Controllers/AccountController.cs:475-527`: customer cancel cũng dùng conditional update + hoàn kho/coupon + log trong transaction; cùng rủi ro bị MoMo confirm ghi đè nếu confirm đã đọc Pending trước đó.

## Expected vs Actual
- Expected: chuyển `Pending→Confirmed` phải atomic (`UPDATE Orders SET Status='Confirmed' WHERE Id=@id AND Status='Pending'` + check rows affected, trong transaction cùng OrderLog/payment record); nếu rows=0 thì không ghi log, trả về "already processed"; khi race với cancel, một bên thua sạch sẽ và có compensating action/log rõ ràng.
- Actual: read-check-write không khóa; `SaveChanges` ghi đè trạng thái; mỗi caller thêm log trước khi biết mình có phải bên thắng hay không.

## Failure scenario & impact
[Verified code path; kết quả race cụ thể [Unverified] tùy thứ tự transaction và provider DB]:
- T0: MoMo IPN request bắt đầu, load `order.Status = Pending`.
- T1: Admin bấm Hủy → transaction hoàn kho, trả coupon, set `Cancelled`, commit.
- T2: IPN `SaveChanges` ghi `Status = Confirmed` (không guard) + log MoMo → đơn `Confirmed` sau khi đã hoàn kho/trả coupon. Kho có thể bán lại hàng đã xuất; coupon dùng vượt `MaxUsage`; báo cáo doanh thu tính đơn đã hủy thành đã xác nhận.
- Trường hợp 2 callback đồng thời: 2 OrderLog "Thanh toán MoMo thành công" với cùng transId → audit nhiễu, báo cáo log sai; không ảnh hưởng status cuối.

## Drift dimension
Edge cases/data integrity (concurrency, transaction boundary) + architecture (logic chuyển trạng thái nằm rải ở controller, không có domain service/state guard tập trung).

## Recommended fix
1. Chuyển confirm sang một method/service dùng chung, mở transaction (hoặc `ExecuteUpdateAsync` điều kiện `Status == Pending` + `PaymentMethod == MoMo`):
   - Nếu relational: `Where(o => o.Id == id && o.Status == Pending && o.PaymentMethod == MoMo).ExecuteUpdateAsync(Status=Confirmed)`; nếu affected==0 → return false, không thêm log.
   - Thêm `PaymentTransaction` record/transId unique (xem [[ISSUE-PAYMENT-002_no-payment-state-status-conflation]]).
   - Chỉ thêm `OrderLog` khi update thành công, trong cùng transaction.
2. Với SQLite/lock: dựa vào conditional update là đủ; tránh `SaveChanges` ghi đè toàn entity.
3. Đảm bảo Admin/Customer cancel cũng dùng cùng guard trạng thái (đã có) và nếu confirm thắng trước thì cancel nhận thông báo "đơn đã thanh toán/đã xác nhận".

## Verification steps
- Integration test đa luồng (2 connection): bắt đầu confirm (đọc Pending) rồi xen kẽ cancel commit trước confirm save → assert trạng thái cuối nhất quán (một bên thắng), không có case `Cancelled` bị overwrite `Confirmed` sau khi stock/coupon đã hoàn; nếu confirm thắng thì cancel phải rollback/không hoàn kho.
- Gọi đồng thời IPN + Return + Query cho cùng order Pending → đúng 1 `OrderLog` MoMo, 1 cập nhật status.
- Test IPN lặp lại sau khi đã Confirmed → không thêm log, trả 204 idempotent.

## Links
- Source flows: [[FLOW-PAYMENT-01_momo-sandbox-payment]], [[FLOW-PAYMENT-03_cod-online-order-state-effects]]
- Liên quan: [[ISSUE-PAYMENT-002_no-payment-state-status-conflation]], [[ISSUE-PAYMENT-003_momo-multiple-transactions-double-pay]]
- Trùng lặp (canonical): [[ISSUE-ORDER-002_momo-confirm-nonatomic-overwrite-cancelled]], [[ISSUE-DB-019_momo-confirm-non-atomic]]
- Tổng hợp: [[00-Audit-Dashboard]]

## Resolved By
> **Resolved by [[ISSUE-ORDER-002_momo-confirm-nonatomic-overwrite-cancelled]]** — cùng fix `66ccb10` (wave 7C): `ProcessMoMoPaidEventAsync` mở transaction `Serializable`, reload fresh + CAS `ExecuteUpdate` (chỉ `Pending→Confirmed`/chưa `Paid`), 1 `OrderLog` + `PaymentTransaction` trong cùng tx, replay/different-transId → Replay/Duplicate không ghi đè; race với Admin/Customer cancel và duplicate log IPN/Return/Query được đóng. Xem `## Fix Verification` trong canonical.

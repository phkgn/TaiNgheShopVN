---
id: ISSUE-DB-019
type: issue
severity: Medium
status: fixed
fixed_at: 2026-12-17
fixed_commit: 66ccb10
source_files:
  - TaiNgheVN.Web/Controllers/CheckoutController.cs
  - TaiNgheVN.Infrastructure/Data/AppDbContext.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/OrdersController.cs
tags:
  - audit/db
  - db/race
  - db/transactions
  - db/payment
---

# ISSUE-DB-019 — `ConfirmMoMoOrderIfPendingAsync` không atomic: có thể overwrite trạng thái Cancelled hoặc ghi trùng OrderLog

## Summary
Xác nhận thanh toán MoMo (IPN / Return / Query) kiểm tra `order.Status != Pending` trong bộ nhớ rồi gán `Confirmed` + thêm `OrderLog` + `SaveChanges` không transaction/conditional update. Chạy đồng thời với admin/customer hủy đơn (đã hoàn kho/trả coupon) có thể ghi đè `Cancelled` → `Confirmed`; nhiều callback đồng thời ghi trùng log.

## Severity rationale
Medium: cần race giữa callback thanh toán và hủy đơn hoặc nhiều callback cùng lúc; hậu quả trạng thái đơn mâu thuẫn kho/coupon (đơn Confirmed nhưng kho đã hoàn) và log trùng; ảnh hưởng đối soát thanh toán.

## Evidence
- `CheckoutController.cs:668-687` `ConfirmMoMoOrderIfPendingAsync`: check `order.PaymentMethod != MoMo || order.Status != Pending` (`:670-671`); `order.Status = Confirmed` (`:674`); `_db.OrderLogs.Add` (`:675-683`); `SaveChangesAsync` (`:685`) — [Verified].
- Gọi từ `MoMoReturn` (`:754-759`), `MoMoIpn` (`:796-799`), `TrySyncMoMoOrderStatusAsync` (`:591-629`, `:620`) không transaction/không conditional update — [Verified].
- `Order` không có concurrency token (`AppDbContext.cs:80-101`); so sánh `Admin/OrdersController.UpdateStatus` (`:112-128`) dùng conditional `ExecuteUpdate` `WHERE Status = oldStatus`, nhưng `ConfirmMoMo` không dùng — [Verified].
- Hủy đơn Pending đã hoàn kho + trả coupon (`AccountController.cs:475-526`; `Admin/OrdersController.cs:136-155`) — [Verified].

## Expected vs Actual
- Expected: confirm chỉ thành công nếu DB hiện tại vẫn `Pending` (và chưa Cancelled), thực hiện atomic; callback lặp lại là idempotent, không thêm log trùng.
- Actual: check trên snapshot đã load; SaveChanges UPDATE `Orders SET Status='Confirmed' WHERE Id=...` không kiểm tra trạng thái hiện tại; nhiều callback đều thêm OrderLog.

## Failure scenario & impact
1) Khách bấm hủy đơn (Pending→Cancelled, hoàn kho, trả coupon) đúng lúc MoMo IPN đến. IPN request đã load order Pending trước khi hủy commit; sau khi hủy commit, IPN SaveChanges ghi đè `Status=Confirmed`. Kết quả: đơn Confirmed nhưng kho đã hoàn và coupon đã trả → có thể bán lại hàng đã hứa cho đơn MoMo, sai tồn kho. 2) IPN và Return/Query cùng lúc: cả hai thấy Pending, tạo 2 OrderLog "Thanh toán MoMo thành công", gây nhiễu audit/đối soát.

## Drift dimension
Edge cases/data integrity (race, status guard) + Business logic consistency (Order status vs stock/coupon).

## Recommended fix
- Trong transaction: `ExecuteUpdateAsync` `WHERE Id==order.Id AND Status==Pending AND PaymentMethod==MoMo` set `Status=Confirmed`; nếu affected==0 thì không thêm log/trả kết quả idempotent; chỉ thêm OrderLog khi affected==1 (hoặc dùng unique key `(OrderId, PerformedBy, Note)`/idempotency theo `TransId`).
- Lưu `TransId`/payment state trên Order hoặc bảng PaymentTransaction unique để chống callback trùng.

## Verification steps
1. Test 2 callback MoMo (IPN + Return) đồng thời trên cùng order Pending → 1 OrderLog, Status Confirmed một lần.
2. Test callback IPN đồng thời với `CancelOrder` → chỉ một thắng; nếu Cancel thắng thì IPN không đổi trạng thái và không ghi Confirmed; kho/coupon khớp trạng thái cuối.
3. Test IPN lặp lại sau khi Confirmed → không thêm log, trả 204.

## Links
- Source rule: [[BR-DB-04_transactional-atomicity-multi-write]]
- Liên quan: [[ISSUE-DB-004_return-approve-not-idempotent]]
- Resolved by: [[ISSUE-ORDER-002_momo-confirm-nonatomic-overwrite-cancelled]]

> **Resolved by [[ISSUE-ORDER-002_momo-confirm-nonatomic-overwrite-cancelled]]** — cùng fix `66ccb10` (wave 7C): confirm MoMo dùng transaction `Serializable` + CAS `ExecuteUpdate WHERE Status=Pending/PaymentStatus!=Paid`, single `OrderLog`/tx trong cùng transaction, replay idempotent; không còn ghi đè `Cancelled` hay ghi trùng log. Xem `## Fix Verification` trong canonical.

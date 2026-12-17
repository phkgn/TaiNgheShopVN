---
id: ISSUE-ORDER-002
type: issue
severity: High
status: open
source_files:
  - TaiNgheVN.Web/Controllers/CheckoutController.cs
  - TaiNgheVN.Web/Controllers/AccountController.cs
  - TaiNgheVN.Core/Entities/Order.cs
  - TaiNgheVN.Infrastructure/Data/AppDbContext.cs
tags:
  - audit/order
  - audit/issue
  - dimension/data-integrity
  - dimension/race
---

# ISSUE-ORDER-002 — `ConfirmMoMoOrderIfPendingAsync` không atomic, ghi đè `Cancelled → Confirmed` và tạo log trùng

## Summary
Luồng xác nhận thanh toán MoMo (`ConfirmMoMoOrderIfPendingAsync`) kiểm tra `Status == Pending` trên entity in-memory rồi gán `Status = Confirmed` và `SaveChangesAsync()` **không có** transaction/`ExecuteUpdate ... WHERE Status='Pending'` và `Order.Status` **không có concurrency token**. Khi chạy song song với `Account.CancelOrder` (hoặc `Admin.UpdateStatus` hủy), câu `UPDATE` của MoMo ghi đè trạng thái `Cancelled` vừa commit → đơn "hồi sinh" thành `Confirmed` dù kho/coupon đã hoàn. Ngoài ra IPN + Return + Query đồng thời cùng đọc `Pending` đều thêm `OrderLog` → log trùng.

## Severity rationale
High: race làm sai trạng thái đơn và tồn kho (đơn Confirmed nhưng kho đã hoàn → oversell), sai lệch tài chính; xảy ra ở điều kiện thực tế (IPN và Return/Query đến gần nhau, hoặc khách bấm hủy cùng lúc IPN về). Không có guard DB nào chặn.

## Evidence (`[Verified]`)
- `TaiNgheVN.Web/Controllers/CheckoutController.cs:668-687`:
  - `670-671`: chỉ check `order.PaymentMethod != MoMo || order.Status != Pending` trên entity đã load.
  - `674`: `order.Status = OrderStatus.Confirmed;`
  - `675-683`: thêm `OrderLog` với `OldStatus = oldStatus`.
  - `685`: `await _db.SaveChangesAsync(cancellationToken);` — EF sinh `UPDATE Orders SET Status='Confirmed' WHERE Id=@id` không kèm predicate `Status` (không có transaction, không reload/so sánh DB).
- `TaiNgheVN.Infrastructure/Data/AppDbContext.cs:81-101` — cấu hình `Order` chỉ có `Status`/`PaymentMethod`/... `HasConversion<string>()`, **không** `.IsConcurrencyToken()` (chỗ duy nhất dùng concurrency token là `ConcurrencyStamp` của Identity, dòng `63-64`).
- Đối thủ race: `TaiNgheVN.Web/Controllers/AccountController.cs:475-479` — `ExecuteUpdateAsync` `WHERE Status == Pending` (atomic) đặt `Cancelled`, sau đó hoàn kho `507` và trả coupon `509-514` trong transaction; tương tự `Areas/Admin/Controllers/OrdersController.cs:118-120` + `135-155` (hủy + hoàn kho).
- `CheckoutController.cs:617-620` — `TrySyncMoMoOrderStatusAsync` load `tracked` rồi gọi `ConfirmMoMoOrderIfPendingAsync` (cùng lỗ hổng); `796-799` (IPN) và `754-756` (Return) là 2 nguồn gọi song song.
- So sánh: các path khác (`Admin.UpdateStatus`, `Account.CancelOrder`) đều dùng `ExecuteUpdate ... WHERE Status == oldStatus` trong transaction — chỉ path MoMo confirm thiếu guard atomic.

## Expected vs Actual
- **Expected**: Mọi transition `Pending → Confirmed` của MoMo phải là atomic compare-and-set (`WHERE Id=@id AND Status='Pending'`) trong transaction, nếu 0 row cập nhật thì không thêm log/không báo thành công; log chỉ ghi 1 lần (idempotent theo `transId`).
- **Actual**: Check-then-act in-memory + unconditional `UPDATE`; có thể ghi đè `Cancelled` → `Confirmed`; nhiều request đồng thời cùng tạo `OrderLog`.

## Failure scenario & impact
1. Đơn #X MoMo `Pending`, kho đã trừ lúc tạo đơn.
2. Khách bấm Hủy: `CancelOrder` commit `Cancelled`, hoàn kho + coupon (transaction commit).
3. Cùng lúc đó request `Success`/poll (`PaymentStatus`) hoặc IPN đã load đơn từ trước ở trạng thái `Pending` → gọi `ConfirmMoMoOrderIfPendingAsync`:
   - Điều kiện in-memory vẫn `Pending` → gán `Confirmed` → `SaveChanges` ghi đè DB thành `Confirmed`.
4. Kết quả: đơn `Confirmed` nhưng tồn kho đã hoàn → có thể bán vượt tồn (oversell), coupon bị trả lượt nhưng đơn vẫn tính doanh thu; `OrderLog` có thể có 2 dòng `Pending→Confirmed` trùng timestamp; `TrySyncMoMoOrderStatusAsync` còn remove session/query cache (`624-626`).
5. Trường hợp IPN + Return + Query đồng thời: cả 3 cùng thêm `OrderLog` (3 dòng trùng), cùng ghi `Confirmed` (idempotent về trạng thái nhưng log sai).

## Drift dimension
- **Edge cases / data integrity (race, transaction)**
- **Architecture/SSOT**: chỉ một transition endpoint thiếu pattern atomic đã áp dụng ở 2 endpoint còn lại.

## Recommended fix
- Viết lại `ConfirmMoMoOrderIfPendingAsync` dùng atomic CAS trong transaction: `ExecuteUpdateAsync(s => s.SetProperty(o => o.Status, Confirmed))` với `Where(o => o.Id == order.Id && o.Status == Pending && o.PaymentMethod == MoMo)`; chỉ khi `updated == 1` mới thêm `OrderLog` (cùng transaction) và trả `true`.
- Chống trùng log: unique constraint/kiểm tra `OrderLogs.Any(l => l.OrderId == id && l.PerformedBy == source && l.NewStatus == Confirmed)` hoặc lưu `MoMoTransId` theo đơn.
- Cân nhắc thêm concurrency token cho `Order.Status` hoặc bắt buộc mọi status change đi qua một service duy nhất dùng CAS.

## Verification steps
1. Viết test race với SQLite in-memory/file: đặt đơn MoMo `Pending`; mở 2 thao tác song song (cancel commit trước; confirm đọc bản ghi cũ rồi save) — trước fix đơn thành `Confirmed` dù đã hoàn kho; sau fix `updated == 0` và trạng thái giữ `Cancelled`.
2. Gọi `ConfirmMoMoOrderIfPendingAsync` 3 lần song song cho cùng đơn `Pending` → chỉ 1 `OrderLog` xuất hiện.
3. Chạy lại `ProductionHardeningTests` + thêm test mới.

## Links
- [[FLOW-ORDER-02_order-status-state-machine]]
- [[FLOW-ORDER-01_checkout-order-finalization]]
- [[01-System-Design-Map]]
- [[00-Audit-Dashboard]]

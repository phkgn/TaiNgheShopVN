---
id: ISSUE-ORDER-002
type: issue
severity: High
status: fixed
fixed_at: 2026-12-17
fixed_commit: 66ccb10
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

## Fix Verification
- **Status:** fixed (wave 7C) · **fix_commit:** `66ccb10` + rework `cae32e0` (test-harness only) · **red_commit:** `59abf8e` · **baseline:** `a1c3bd6` (branch `fix/order-confirm`, worktree `fix-order-confirm`) · **merge HEAD:** `422ea41`.
- **Root cause:** `ProcessMoMoPaidEventAsync` dùng check in-memory trên entity tracked rồi `SaveChanges` vô điều kiện, không transaction/concurrency token → race với cancel có thể ghi đè `Cancelled → Confirmed` (resurrect đơn đã hoàn kho/coupon) và IPN/Return/Query đồng thời tạo duplicate `OrderLog`.
- **Fix tóm tắt:** mỗi lần confirm mở transaction SQLite `Serializable` (`BEGIN IMMEDIATE`), reload fresh `Order`/`PaymentTransaction` bằng `AsNoTracking` trong tx, rồi CAS bằng `ExecuteUpdate` với `WHERE Id AND PaymentMethod=MoMo AND PaymentStatus!=Paid AND (Status=Pending hoặc Status=expectedStatus)` set `Status=Confirmed` (chỉ từ Pending), `PaymentStatus=Paid`, `PaidAtUtc`, `PaidAmount=DiscountedTotal`, `ProviderTransactionId`, `ProviderOrderId`; cập nhật/insert `PaymentTransaction` Paid + supersede các Pending MoMo tx khác + 1 `OrderLog` trong cùng tx; affected=0 → rollback + retry (tối đa 3) rồi Error; `DbUpdateException` → rollback/Error; nhánh Cancelled không chạm Order (ghi orphan tx + log idempotent); replay cùng transId idempotent; transId khác trên đơn đã Paid → tx `Duplicate` + warning log, không ghi đè payment fields; caller refresh entity sau commit.
- **Files changed (2):** `TaiNgheVN.Web/Controllers/CheckoutController.cs`, `TaiNgheVN.Tests/AuditFix_ISSUE-ORDER-002_Tests.cs` (mới).
- **Integrator-fail → rework:** integrator lần đầu FAIL seq 353 (HEAD `1d3e88f`): `Failed: 1, Passed: 531, Total: 532` — guard của [[ISSUE-DB-011_tests-ensurecreated-mask-drift]] bắt `EnsureCreated()` trong `AuditFix_ISSUE-ORDER-002_Tests.cs` (4 chỗ). Rework `cae32e0` (test-only, `66ccb10..cae32e0` = 1 file, 4 dòng) đổi 4 `EnsureCreated()` → `await Database.MigrateAsync()`; không đổi assertion/logic; prover-order2 recheck PASS seq 359, critic-8 recheck PASS seq 360, critic-8 xác nhận simulate merged state guard PASS.
- **Commands + raw result:**
  - Red `59abf8e` (chỉ thêm test file) — targeted `AuditFix_ISSUE_ORDER_002` → 4 tests, **3 failed / 1 passed** trên baseline (stale cancel ghi đè `Confirmed`; stale concurrent same-transId tạo 2 Confirmed; different transIds sai log/tx); `Concurrent_IpnReturnAndQuery_SameTransId` pass 1 lần trên baseline (timing caveat); 3 test deterministic là red proof.
  - Targeted (worktree) → Total 4, Passed 4, Failed 0, Skipped 0 (lặp 10/10 runs pass); regression subset ORDER-001/PAYMENT-001/002/003/MoMoPaymentService/ProductionHardening → 96/96 pass.
  - Pre-integration full `dotnet test TaiNgheVN.sln` (worktree) → Passed 509, Failed 0, Skipped 0, Total 509.
  - Integrator wave 7C lần đầu FAIL seq 353 (lý do trên); sau rework integrator PASS seq 364 (HEAD `422ea41`): build succeeded 0 errors (incremental; full compile chỉ còn 1 pre-existing CS8602 warning `Edit.cshtml:147`), `Passed: 532, Failed: 0, Skipped: 0, Total: 532`; 15 migrations coherent; `has-pending-model-changes` EXIT 0; Web DB 11 applied + 4 pending deploy migrations.
- **Gate confirmations:** prover-order2 PASS (seq 344), recheck PASS (seq 359) · critic-7 PASS (seq 350), critic-8 recheck PASS (seq 360) · integrator-4 wave 7C PASS (seq 364; sau FAIL seq 353 → rework) · coordinator duyệt (seq 366).
- **Alias resolved:** [[ISSUE-DB-019_momo-confirm-non-atomic]], [[ISSUE-PAYMENT-005_momo-confirm-race-and-duplicate-log]] (cùng fix `66ccb10`).
- **Residual (non-blocking):** `MoMoIpn` vẫn trả 204 bất kể outcome Error/retry (baseline); chỉ catch `DbUpdateException` — `SqliteException` busy/timeout propagate 500 (SQLite busy timeout mặc định); CAS không loại `PaymentStatus=Refunded` (callback muộn trên đơn Refunded có thể set lại Paid — pre-existing); duplicate transId khác ghi đè row Paid tx hiện có thành `Duplicate` in-place (Order.ProviderTransactionId giữ gốc); nhánh legacy txRow null + Paid + matching transId trả Replay kể cả đơn Cancelled (baseline); test concurrency phụ thuộc SQLite locking cho 1 scenario (các test stale/CAS deterministic cover invariant chính); paid-then-admin-cancelled replay giờ phân loại Orphan (Error trên MoMoReturn, nhất quán manual refund); không thêm concurrency token toàn cục cho Order (CAS chỉ ở path confirm MoMo).

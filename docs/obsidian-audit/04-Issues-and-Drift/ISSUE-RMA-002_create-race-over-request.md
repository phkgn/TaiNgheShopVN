---
id: ISSUE-RMA-002
type: issue
severity: High
status: fixed
fixed_at: 2026-12-17
fixed_commit: cf6d35f
source_files:
  - TaiNgheVN.Web/Controllers/ReturnsController.cs
  - TaiNgheVN.Infrastructure/Data/AppDbContext.cs
  - TaiNgheVN.Infrastructure/Migrations/20261027084435_AddRmaAndChat.cs
  - TaiNgheVN.Web/Controllers/CheckoutController.cs
tags:
  - audit/rma
  - issue
  - race-condition
  - data-integrity
---

# ISSUE-RMA-002 — Create check-then-insert race cho phép tạo request chồng số lượng vượt đã mua

## Summary
`POST /Returns/Create` đọc các request trước (`prior`) rồi INSERT request mới mà không có transaction/isolation hay idempotency key, cũng không có unique constraint ở DB. Hai request đồng thời (double-submit, 2 tab, script) cùng đọc `prior = 0` và đều được chấp nhận với số lượng đầy đủ → tổng SL yêu cầu vượt số đã mua. Đây là trigger cho [[ISSUE-RMA-001_approve-double-refund-no-atomic-guard]].

## Severity rationale
- **High**: bước sau (Approve) không kiểm tra lũy kế nên race này trực tiếp dẫn tới hoàn tiền + nhập kho nhiều lần; khách chỉ cần bấm submit 2 lần hoặc gửi 2 request song song.

## Evidence
- `TaiNgheVN.Web/Controllers/ReturnsController.cs:78-84` — query `prior` các ReturnRequest `Status != Rejected` và cộng dồn `priorQty` từ `ItemsJson`.
- `TaiNgheVN.Web/Controllers/ReturnsController.cs:86-108` — clamp theo `priorQty` đọc ở trên rồi `_db.ReturnRequests.Add(...)` + một `SaveChangesAsync()`; không `BeginTransactionAsync`, không khóa, không re-check sau khi ghi.
- `TaiNgheVN.Web/Controllers/ReturnsController.cs:59` — POST chỉ có `[ValidateAntiForgeryToken]`, không chống double-submit/idempotency (đối chiếu: Checkout có `idempotencyKey`, `CheckoutController.cs:344,356-363`).
- `TaiNgheVN.Infrastructure/Data/AppDbContext.cs:305-315` — cấu hình `ReturnRequest` chỉ có index thường `OrderId`, `UserId`; không unique/constraint nào biểu diễn tổng SL theo item.
- `TaiNgheVN.Infrastructure/Migrations/20261027084435_AddRmaAndChat.cs:33-65,114-122` — schema SQLite: `ItemsJson TEXT` tự do, `IX_ReturnRequests_OrderId`/`IX_ReturnRequests_UserId` non-unique.
- `TaiNgheVN.Core/Entities/ReturnRequest.cs:22-23` — items lưu JSON `[{OrderItemId, Quantity}]`, DB không thể enforce tổng SL.

## Expected vs Actual
- **Expected**: tại mọi thời điểm, tổng SL các request chưa bị Rejected cho mỗi `OrderItemId` ≤ `OrderItem.Quantity`; submit lặp không tạo request trùng.
- **Actual**: kiểm tra và ghi tách rời (TOCTOU). Hai POST đồng thời đều thấy `priorQty = 0` → tạo 2 request `Pending` mỗi request full SL.

## Failure scenario & impact
- Khách mở 2 tab / double click "Gửi yêu cầu" (hoặc script gửi 2 POST đồng thời) cho đơn Delivered trong 7 ngày, chọn 1 item SL 2.
- Cả 2 request đều được insert với `Quantity = 2` (clamp không thấy prior).
- Admin duyệt lần lượt cả 2 → refund 4 món, restock +4, trừ điểm 2 lần (xem ISSUE-RMA-001).
- **Impact**: thất thoát tài chính và tồn kho; dữ liệu RMA không còn phản ánh số đã mua.

## Drift dimension
- Edge cases/data integrity (race, duplicate request); business logic consistency.

## Recommended fix
1. Thực hiện read-prior + insert trong transaction có khóa ghi (SQLite `BEGIN IMMEDIATE` hoặc transaction serializable; với provider khác dùng `SELECT ... FOR UPDATE`/rowversion trên Order) và re-validate tổng SL ngay trước khi commit.
2. Thêm idempotency token (hidden field/session key như Checkout `idempotencyKey`) để chặn double-submit tạo request trùng.
3. Chuẩn hóa dữ liệu: tách bảng `ReturnRequestItem(ReturnRequestId, OrderItemId, Quantity)` có FK + unique/index để query/cap tổng SL bằng SQL thay vì parse `ItemsJson`.
4. Trả lỗi rõ ràng khi SL yêu cầu vượt phần còn lại thay vì clamp im lặng (liên quan [[ISSUE-RMA-008_form-prior-qty-silent-clamp]]).

## Verification steps
- Test 2 POST `Create` song song (Task.WhenAll với 2 DbContext/HTTP client) cho cùng order/item SL 2 → assert chỉ 1 request được tạo hoặc tổng SL ≤ 2.
- Kiểm tra DB sau test: `SUM(quantity)` các request `Status != Rejected` theo item ≤ `OrderItems.Quantity`.
- Test double-submit cùng idempotency key → không tạo bản ghi thứ 2.

## Links
- Source flow: [[FLOW-RMA-01_return-request-creation]]
- Related: [[ISSUE-RMA-001_approve-double-refund-no-atomic-guard]], [[ISSUE-RMA-008_form-prior-qty-silent-clamp]]
- Alias resolved: [[ISSUE-DB-005_return-create-quantity-race]]

## Fix Verification
- **Status:** fixed (wave 6) · **fix_commit:** `cf6d35f` · **red_commit:** `38ea097` · **baseline:** `0b4b3c1` (branch `fix/rma-create`).
- **Files changed:** `TaiNgheVN.Core/Entities/ReturnRequest.cs` (thêm `IdempotencyKey` nullable), `TaiNgheVN.Infrastructure/Data/AppDbContext.cs` (unique composite index `(UserId, IdempotencyKey)`, max length 64), migration mới `TaiNgheVN.Infrastructure/Migrations/20261217135109_AddReturnRequestIdempotencyKey.cs` + `.Designer.cs` + `AppDbContextModelSnapshot.cs` (chỉ thêm cột nullable `IdempotencyKey` + unique index; không sửa migration lịch sử), `TaiNgheVN.Web/Controllers/ReturnsController.cs` (POST Create bọc toàn bộ đọc order/eligibility + prior qty + idempotency lookup + validate + insert trong transaction `IsolationLevel.Serializable` = SQLite `BEGIN IMMEDIATE`; reject rõ ràng khi vượt số còn lại thay vì `Math.Min` clamp; replay cùng key/order trả Success redirect, key tái dùng khác order bị reject; fallback `DbUpdateException` với key non-null rollback + re-check), `TaiNgheVN.Web/Views/Returns/Create.cshtml` (hidden `idempotencyKey`), `TaiNgheVN.Tests/AuditFix_ISSUE_RMA-002_Tests.cs` (mới, 9 case cuối: race đồng thời, overflow reject, idempotent replay, unique index/NULL).
- **Commands + raw result:**
  - Red rerun độc lập (export `38ea097`, worktree không đổi) → Total 4, Passed 1, **Failed 3**, Skipped 0, EXIT 1: `Create_ConcurrentOverQuantityRequests_AtMostOneSucceedsAndTotalQtyWithinOrdered` ("Cumulative requested qty 4 exceeded ordered qty 2 (requests: 2)"), `Create_RequestExceedingRemainingQuantity_IsRejectedNotSilentlyClamped`, `Create_RequestExceedingOrderedQuantityWithoutPrior_IsRejectedNotClamped`; pass = `PartialQuantityWithinRemaining`.
  - Targeted `AuditFix_RMA002` (worktree) → Total 9, Passed 9, Failed 0, Skipped 0.
  - Pre-integration full `dotnet test TaiNgheVN.sln` (worktree) → Failed 0, Passed 429, Skipped 0, Total 429.
  - `dotnet ef migrations has-pending-model-changes --no-build` (worktree) → "No changes have been made to the model since the last migration." EXIT 0.
  - Fresh temp SQLite migrate → 13 migrations applied (12 cũ + `AddReturnRequestIdempotencyKey`); `Down` về `AddReturnRequestPointsRevoked` rồi `Up` lại EXIT 0; `ReturnRequests.IdempotencyKey` nullable TEXT(64), unique index `IX_ReturnRequests_UserId_IdempotencyKey` trên `(UserId, IdempotencyKey)`; nhiều NULL hợp lệ trên SQLite.
  - Integrator wave 6 (seq 246, HEAD `8fc17be`): build succeeded 0 errors (1 pre-existing CS8602 warning `Edit.cshtml:147`), `Passed: 438, Failed: 0, Skipped: 0, Total: 438`; same 13 migrations coherent, `has-pending-model-changes` EXIT 0, fresh DB migrate 2 lần ổn định; Web DB hiện 11 applied + 2 pending deploy migrations (`AddReturnRequestPointsRevoked`, `AddReturnRequestIdempotencyKey`).
- **Gate confirmations:** prover-rma2 PASS (seq 241) · critic-6 PASS (seq 244) · integrator-3 wave 6 PASS (seq 246).
- **Alias resolved:** [[ISSUE-DB-005_return-create-quantity-race]] (cùng fix `cf6d35f`).
- **Residual (non-blocking):** `ItemsJson` vẫn opaque nên DB constraint chỉ enforce idempotency key, không enforce tổng cumulative qty cho direct/seeder/Admin writes (controller path đã serialize); `IdempotencyKey` optional trên POST nên submit thiếu key vẫn có atomic cumulative guard nhưng partial-qty replay không dedupe (form chuẩn luôn gửi hidden token); `catch(DbUpdateException)` với key non-null bắt mọi `DbUpdateException` nên có thể che lỗi DB không liên quan thành redirect lỗi chung; unique nullable composite đúng trên SQLite (app SQLite-only); GET form vẫn hiển thị `max` theo ordered qty thay vì remaining ([[ISSUE-RMA-008_form-prior-qty-silent-clamp]] vẫn open) nhưng POST reject overflow kèm remaining count; validate reason length < 10 chạy trước ownership/eligibility lookup (order không tồn tại/bị reject trả redirect thay vì 404, không lộ tồn tại order); `BeginTransactionAsync` timeout khi lock > 30s nằm ngoài try/catch (500); nhánh catch fallback chưa được test chạm tới; Web DB cần apply 2 pending migrations khi deploy.

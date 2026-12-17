---
id: ISSUE-PAYMENT-003
type: issue
severity: High
status: fixed
fixed_at: 2026-12-17
fixed_commit: 61d66bd
source_files:
  - TaiNgheVN.Infrastructure/Services/MoMoPaymentService.cs
  - TaiNgheVN.Web/Controllers/CheckoutController.cs
  - TaiNgheVN.Web/Views/Checkout/Success.cshtml
  - TaiNgheVN.Core/Interfaces/IMoMoPaymentService.cs
tags:
  - audit/payment
  - drift/idempotency
  - drift/data-integrity
  - security/financial
---

# ISSUE-PAYMENT-003 — Mỗi lần tạo/retry MoMo sinh giao dịch mới; không hủy/không truy vết giao dịch cũ → double-charge không được phát hiện

## Summary
[Verified] `CreatePaymentAsync` sinh `OrderId = TNV_{order.Id}_{timestamp}` mới mỗi lần gọi. `PlaceOrder`, `PlaceOrderJson`, `PayWithMoMo`, `CreatePayment` đều có thể gọi lại cho cùng một order đang `Pending`; server chỉ giữ **một** `MoMoPay_{orderId}` trong Session và một entry `LatestMoMoOrderIds[orderId]` (ghi đè). Callback/IPN/Query của giao dịch cũ vẫn hợp lệ về chữ ký và amount nên vẫn có thể confirm; nếu hai giao dịch cùng được trả tiền, giao dịch thứ hai bị bỏ qua im lặng (`ConfirmMoMoOrderIfPendingAsync` trả false, IPN vẫn trả 204) — không log cảnh báo, không hoàn tiền, không lưu transId thứ hai.

## Severity rationale
High: rủi ro khách bị trừ tiền 2 lần khi bấm "Tạo lại mã MoMo" hoặc mở lại QR cũ và thanh toán, không có cơ chế phát hiện/đối soát. Hiện README ghi MoMo Sandbox nên tiền thật chưa bị ảnh hưởng, nhưng thiết kế này không thể chuyển production an toàn.

## Evidence
- `TaiNgheVN.Infrastructure/Services/MoMoPaymentService.cs:64-66`: `timestamp = UtcNow.ToUnixTimeMilliseconds(); momoOrderId = $"{OrderIdPrefix}{order.Id}_{timestamp}"` — luôn tạo orderId mới theo thời điểm gọi.
- `TaiNgheVN.Core/Interfaces/IMoMoPaymentService.cs:14-18`: `CreatePaymentAsync(Order order, ...)` không nhận idempotency/không tái sử dụng provider order id.
- `TaiNgheVN.Web/Controllers/CheckoutController.cs:690-721` (`PayWithMoMo`): chỉ check `Status==Pending` rồi gọi `CreatePaymentAsync` mới; không tra giao dịch Pending cũ, không gọi API cancel của MoMo.
- `TaiNgheVN.Web/Controllers/CheckoutController.cs:536-548` (`PlaceOrder`), `1159-1174` (`PlaceOrderJson`), `954-966` (`CreatePayment`): đều có nhánh tạo giao dịch mới.
- `TaiNgheVN.Web/Controllers/CheckoutController.cs:570-576` (`StoreMoMoSession`): `HttpContext.Session.SetString($"MoMoPay_{orderId}", ...)` ghi đè; `LatestMoMoOrderIds[orderId] = result.MoMoOrderId` ghi đè — mất `momoOrderId` cũ.
- `TaiNgheVN.Web/Controllers/CheckoutController.cs:734-760` (`MoMoReturn`): chỉ xác thực chữ ký + amount + status Pending, không đối chiếu `payload.OrderId` với giao dịch hiện tại.
- `TaiNgheVN.Web/Controllers/CheckoutController.cs:796-804` (`MoMoIpn`): `ResultCode==0` gọi `ConfirmMoMoOrderIfPendingAsync`; nếu order đã `Confirmed`, hàm trả `false` (`670-671`) nhưng IPN vẫn trả `204` (`807`) và không log giao dịch thứ hai.
- `TaiNgheVN.Web/Controllers/CheckoutController.cs:668-687` (`ConfirmMoMoOrderIfPendingAsync`): chỉ lưu `transId` vào Note của một log duy nhất.

## Expected vs Actual
- Expected: mỗi order có tối đa một giao dịch "current" (hoặc lưu danh sách giao dịch với trạng thái); retry phải tái sử dụng/hủy giao dịch cũ hoặc đánh dấu superseded; callback/IPN của giao dịch đã thanh toán nhưng không phải current phải được ghi nhận (log/DB) và cảnh báo/hoàn tiền; không mở QR mới khi đã có giao dịch pending còn hiệu lực.
- Actual: tạo vô hạn giao dịch độc lập, ghi đè tham chiếu duy nhất, callback giao dịch cũ vẫn confirm bình thường, giao dịch trả tiền thứ hai bị nuốt im lặng.

## Failure scenario & impact
[Verified code; kịch bản MoMo cho phép nhiều giao dịch/QR cùng order là hành vi gateway [Unverified]]:
1. Khách tạo đơn MoMo → QR1 (`TNV_42_t1`).
2. Khách bấm "Tạo lại mã MoMo" (`Success.cshtml:271-277`) hoặc `PayWithMoMo` → QR2 (`TNV_42_t2`), session/static chỉ còn QR2.
3. Khách quét QR1 (còn lưu trong tab cũ) → thanh toán thành công → IPN1/Return1 confirm đơn `Confirmed`; transId1 ghi vào Note.
4. Khách (hoặc người khác) tiếp tục quét QR2 → MoMo thu tiền lần 2 → IPN2 `ResultCode=0` nhưng order không `Pending` → server trả 204, bỏ qua; shop nhận 2 lần tiền, hệ thống chỉ biết 1 giao dịch; không có cảnh báo/hoàn.
Ngoài ra nếu khách mở QR1 từ tab cũ và thanh toán sau khi QR2 đã được tạo nhưng trước khi QR2 thanh toán, server query chỉ theo QR2 nên poll `PaymentStatus` không thấy QR1 đã trả (IPN mới cứu được nếu cấu hình IpnBaseUrl).

## Drift dimension
Architecture/state sync (single-slot session/static thay vì payment record) + edge case/data integrity (idempotency, double payment, late callback) + financial security.

## Recommended fix
1. Lưu giao dịch MoMo theo order (bảng `PaymentTransactions`: `OrderId`, `ProviderOrderId` unique, `RequestId`, `Amount`, `Status`, `TransId`, `CreatedAt`) — thay cho session/static dict.
2. Trước khi tạo mới: nếu đã có giao dịch `Pending` chưa hết hạn → trả lại PayUrl/QR cũ (idempotent) hoặc hủy giao dịch cũ trước; ghi rõ giao dịch `Superseded`.
3. Trong callback/IPN/Query: nếu giao dịch hợp lệ nhưng order đã `Confirmed` và `transId` khác giao dịch đã ghi nhận → log warning + lưu bản ghi `DuplicatePayment` + (production) tạo yêu cầu hoàn/đối soát.
4. Không cho `CreatePayment` tạo giao dịch khi order không `Pending` (xem [[ISSUE-PAYMENT-004_createpayment-missing-status-guard]]).

## Verification steps
- Test unit `MoMoPaymentService`/controller: gọi tạo thanh toán 2 lần cho cùng order → DB chỉ có 1 giao dịch active hoặc giao dịch cũ được đánh dấu superseded; response lần 2 tái sử dụng QR cũ hoặc từ chối.
- Mô phỏng IPN1 thành công rồi IPN2 thành công khác `transId` cùng order → có log/DB duplicate payment, không im lặng; `PaymentStatus` không bị sai.
- Kiểm tra `MoMoPay_{id}`/`LatestMoMoOrderIds` bị loại khỏi luồng quyết định.

## Links
- Source flows: [[FLOW-PAYMENT-01_momo-sandbox-payment]]
- Liên quan: [[ISSUE-PAYMENT-002_no-payment-state-status-conflation]], [[ISSUE-PAYMENT-004_createpayment-missing-status-guard]], [[ISSUE-PAYMENT-009_static-session-momo-state]]
- Tổng hợp: [[00-Audit-Dashboard]]

## Fix Verification
- **Status:** fixed (wave 7B) · **fix_commit:** `61d66bd` · **red_commit:** `5a82f42` · **baseline:** `855e149` (branch `fix/momo-tx`, worktree `fix-pay3`) · **merge HEAD:** `a1c3bd6`.
- **Root cause:** checkout MoMo chỉ giữ 1 slot `Session MoMoPay_{orderId}` + static `LatestMoMoOrderIds`; mỗi lần PlaceOrder/PlaceWithMoMo/CreatePayment gọi `CreatePaymentAsync` với `TNV_{id}_{timestamp}` mới và ghi đè reference cũ; `ConfirmMoMoOrderIfPendingAsync` trả false khi đơn đã Paid/Cancelled (IPN vẫn 204) nên giao dịch QR cũ bị mất/không được lưu vết.
- **Fix tóm tắt:** thêm entity `PaymentTransaction` (OrderId, Provider, unique `ProviderOrderId`, RequestId, Amount, Status `Pending/Paid/Superseded/Failed/Duplicate`, TransId, PayUrl/QrCodeUrl/DeepLink, ResultCode, Note, CreatedAt/CompletedAt) + DbSet/config/index + migration `20261217154042_AddPaymentTransactions` (backfill legacy Paid MoMo từ `ProviderTransactionId` + legacy Pending từ `ProviderOrderId`, `Down` drop table); `IMoMoPaymentService` thêm overload deterministic providerOrderId/requestId; `EnsureMoMoPaymentAsync` chạy trong transaction Serializable: tái sử dụng Pending tx còn hạn (không gọi gateway), quá 15 phút → `Superseded` (giữ ref/PayUrl), in-flight <2 phút → retryable lỗi; callback IPN/Return/Query resolve theo persisted `ProviderOrderId`, verify chữ ký/ownership/PaymentMethod/amount với cả order và tx; replay cùng `transId` idempotent, giao dịch thứ 2 trên đơn đã Paid → lưu row `Duplicate` + `OrderLog` cảnh báo đối soát + `LogWarning`, không ghi đè payment fields của Order; đơn Cancelled → tx Paid + orphan log (giữ hành vi [[ISSUE-ORDER-001_momo-cancel-pending-order-paid-orphan]]); query đọc persisted tx thay Session/static; xóa `LatestMoMoOrderIds`/`LastMoMoQueryAt`/`StoreMoMoSession` khỏi quyết định.
- **Files changed (9):** `TaiNgheVN.Core/Entities/PaymentTransaction.cs` (mới), `TaiNgheVN.Core/Interfaces/IMoMoPaymentService.cs`, `TaiNgheVN.Infrastructure/Data/AppDbContext.cs`, `TaiNgheVN.Infrastructure/Migrations/20261217154042_AddPaymentTransactions.cs` + `.Designer.cs` (mới), `TaiNgheVN.Infrastructure/Migrations/AppDbContextModelSnapshot.cs`, `TaiNgheVN.Infrastructure/Services/MoMoPaymentService.cs`, `TaiNgheVN.Web/Controllers/CheckoutController.cs`, `TaiNgheVN.Tests/AuditFix_ISSUE_PAYMENT-003_Tests.cs` (mới, chỉ ở red commit).
- **Commands + raw result:**
  - Red `5a82f42` — targeted `AuditFix_ISSUE_PAYMENT_003` → Total 13, **Failed 13** (raw: `SQLite Error 1: 'no such table: PaymentTransactions'`; migration assert table exists False).
  - Targeted (worktree) → Total 13, Passed 13, Failed 0, Skipped 0.
  - Pre-integration full `dotnet test TaiNgheVN.sln` (worktree) → Passed 471, Failed 0, Skipped 0, Total 471 (+13 từ 458); regression subset `AuditFix_ISSUE_PAYMENT_002|ORDER_001|PAYMENT_001` → Passed 56, Failed 0.
  - `dotnet ef migrations has-pending-model-changes --no-build` → "No changes have been made to the model since the last migration." EXIT 0.
  - Fresh temp SQLite migrate → 15 migrations applied incl `20261217154042_AddPaymentTransactions`, EXIT 0; chạy lại → "No migrations were applied. The database is already up to date." EXIT 0; test cover unique `IX_PaymentTransactions_ProviderOrderId`, backfill, `Down` giữ `Orders`, re-`Up`.
  - Integrator wave 7B (seq 312, HEAD `a1c3bd6`): build succeeded 0 errors (1 pre-existing CS8602 warning `Edit.cshtml:147`), `Passed: 505, Failed: 0, Skipped: 0, Total: 505` (+47 từ wave 7A); 15 migrations coherent; `has-pending-model-changes` EXIT 0; fresh temp DB migrate 2 lần ổn định; Web DB hiện 11 applied + **4 pending** deploy migrations (`AddReturnRequestPointsRevoked`, `AddReturnRequestIdempotencyKey`, `AddOrderPaymentState`, `AddPaymentTransactions`).
- **Gate confirmations:** prover-pay3 PASS (seq 308) · critic-7 PASS (seq 310) · integrator-4 wave 7B PASS (seq 312) · coordinator duyệt (seq 313).
- **Residual (non-blocking):** concurrent IPN/Return cùng tx hoặc 2 Paid tx cùng đơn vẫn dùng tracked `SaveChanges` không conditional update/concurrency token → có thể duplicate `OrderLog`/last-writer-wins ([[ISSUE-ORDER-002_momo-confirm-nonatomic-overwrite-cancelled]], [[ISSUE-PAYMENT-005_momo-confirm-race-and-duplicate-log]] vẫn open); đã bỏ throttle 2s `LastMoMoQueryAt` nên polling `PaymentStatus` (3s) + Success load gọi `QueryPaymentAsync` không throttle (rủi ro rate/cost gateway); query chỉ chọn tx Pending mới nhất nên QR cũ đã Superseded bị trả tiền chỉ phát hiện qua IPN/Return, không qua poll; reservation commit trước khi gọi gateway — crash để lại Pending tới timeout 2 phút mới Failed; callback paid đến nhanh lúc `Ensure` chưa xong có thể bị ghi đè Pending (hẹp, cùng nhóm race trên); legacy Confirmed-unpaid MoMo vẫn dùng `ConfirmLegacyOnlinePayment` (7A); đơn Paid bị Admin hủy khi replay MoMoReturn gốc vẫn flash Success (manual refund residual); duplicate reconciliation chỉ có tx `Duplicate` + OrderLog + warning, chưa có workflow/UI hoàn tiền riêng; `Success.cshtml` không được render test (model/DB assertions); deploy cần apply 4 pending migrations cho Web DB.

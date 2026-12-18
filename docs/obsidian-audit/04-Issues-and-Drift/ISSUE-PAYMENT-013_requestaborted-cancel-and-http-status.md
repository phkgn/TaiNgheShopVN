---
id: ISSUE-PAYMENT-013
type: issue
severity: Low
status: fixed
fixed_at: 2026-12-18
fixed_commit: 9987a04
source_files:
  - TaiNgheVN.Web/Controllers/CheckoutController.cs
  - TaiNgheVN.Infrastructure/Services/MoMoPaymentService.cs
  - TaiNgheVN.Web/Program.cs
tags:
  - audit/payment
  - drift/error-handling
  - drift/edge-cases
  - security/payment-integrity
---

# ISSUE-PAYMENT-013 — Ghi nhận thanh toán dùng `HttpContext.RequestAborted` và client MoMo không kiểm tra HTTP status

## Summary
[Verified] Các lời gọi MoMo (`CreatePaymentAsync`, `QueryPaymentAsync`) và các lần ghi DB xác nhận thanh toán (`ConfirmMoMoOrderIfPendingAsync` → `SaveChangesAsync(cancellationToken)`) đều truyền `HttpContext.RequestAborted` / `cancellationToken`. Nếu client (trình duyệt hoặc MoMo) đóng kết nối giữa lúc xử lý, token bị hủy và:
- `MoMoPaymentService` chỉ catch `TaskCanceledException` khi `!cancellationToken.IsCancellationRequested` → khi bị abort, exception lan ra thay vì trả failure có kiểm soát (đơn đã tạo/commit trước đó).
- `ConfirmMoMoOrderIfPendingAsync` có thể bị hủy ngay tại `SaveChangesAsync` → không lưu `Status=Confirmed` dù tiền đã được MoMo thu trong callback/IPN đó (phụ thuộc MoMo retry IPN hoặc poll sau).
Ngoài ra `MoMoPaymentService` dùng `PostAsJsonAsync` rồi parse JSON bất kể HTTP status (4xx/5xx), không phân biệt response thành công/lỗi HTTP; response JSON lỗi có `resultCode` mặc định 0 (record init default 0) có thể bị hiểu nhầm là thành công nếu thiếu field (hiện chặn bởi amount check ở query và payUrl rỗng ở create — nên là phòng thủ nhiều lớp, không phải khai thác trực tiếp).

## Severity rationale
Low: đa số trường hợp được bù bởi MoMo IPN retry hoặc query polling sau; rủi ro cao hơn khi request bị abort đúng lúc IPN xác nhận trong môi trường MoMo không retry đủ hoặc user đóng tab ngay khi MoMo redirect. Không tạo lỗi bảo mật trực tiếp.

## Evidence
- `TaiNgheVN.Web/Controllers/CheckoutController.cs:539, 712, 963, 1162`: truyền `HttpContext.RequestAborted` vào `CreatePaymentAsync` (sau khi order đã commit ở `PlaceOrder`; ở `PayWithMoMo` order đã tồn tại).
- `TaiNgheVN.Web/Controllers/CheckoutController.cs:756` (`MoMoReturn`): `ConfirmMoMoOrderIfPendingAsync(order, payload.TransId, "MoMo Return", HttpContext.RequestAborted)`; `798` (`MoMoIpn`): `... HttpContext.RequestAborted`; `685`: `await _db.SaveChangesAsync(cancellationToken);`.
- `TaiNgheVN.Web/Controllers/CheckoutController.cs:605` (`TrySyncMoMoOrderStatusAsync`): `QueryPaymentAsync(momoOrderId, cancellationToken)` với token từ `Success`/`PaymentStatus` (`1205`, `985`).
- `TaiNgheVN.Infrastructure/Services/MoMoPaymentService.cs:143-152` & `204-213`: `catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)` — nếu token đã bị hủy, không catch, exception nổi lên; `HttpRequestException` được catch nhưng OperationCanceled/exception khác không.
- `TaiNgheVN.Infrastructure/Services/MoMoPaymentService.cs:106-121` (create) và `182-203` (query): `PostAsJsonAsync` không kiểm tra `response.IsSuccessStatusCode`; deserialize ngay; `MoMoCreateResponse.ResultCode`/`MoMoQueryResponse.ResultCode` mặc định `0` khi field vắng mặt (`365-372`, `357-363`).
- `TaiNgheVN.Infrastructure/Services/MoMoPaymentService.cs:57-62`: validate amount chỉ ở service, sau khi order đã commit ([[ISSUE-PAYMENT-007_unpaid-pending-order-no-expiry]]).
- `TaiNgheVN.Web/Program.cs:196-199`: HttpClient timeout 15s (TaskCanceledException khi timeout nội bộ, filter hoạt động vì RequestAborted chưa hủy).

## Expected vs Actual
- Expected: thanh toán/IPN confirmation phải dùng `CancellationToken.None` (hoặc token server có deadline riêng, không phải request-aborted của bên gọi) để không hủy ghi nhận giao dịch khi client ngắt kết nối; gateway client nên kiểm tra `response.IsSuccessStatusCode`, yêu cầu field `resultCode` hiện diện (nullable/default -1) và log body rút gọn khi HTTP lỗi; lỗi abort khi tạo giao dịch phải trả kết quả "đang xử lý/không rõ" thay vì throw 500, và không phụ thuộc vào operation đã bị hủy.
- Actual: token client hủy có thể làm mất lần ghi confirm/save; HTTP status bị bỏ qua; default resultCode=0 dễ gây hiểu nhầm nếu body JSON lỗi/thiếu field.

## Failure scenario & impact
[Verified theo code; hậu quả cụ thể tùy timing/provider]:
- **MoMo Ipn**: MoMo gửi POST; app bắt đầu `SaveChangesAsync` với `RequestAborted`; MoMo timeout/đóng kết nối (hoặc client abort) → token hủy → SaveChanges ném `OperationCanceledException` → status không được ghi; MoMo có thể retry (nếu có) hoặc không; nếu không, đơn đã trả tiền vẫn Pending tới khi khách quay lại Success/poll (mà nếu session/static mất thì không query được — [[ISSUE-PAYMENT-009_static-session-momo-state]]).
- **Tạo giao dịch bị client đóng tab**: khách bấm đặt hàng MoMo rồi đóng tab ngay → server đang chờ MoMo create (tối đa 15s) nhận abort → OperationCanceledException không được service bắt → request pipeline log lỗi/không lưu PayUrl; MoMo có thể đã tạo giao dịch thực tế (không rõ); đơn Pending, kho/coupon giữ.
- **Response HTTP 4xx/5xx có JSON**: code chỉ dựa `resultCode`; nếu gateway/proxy trả `{}` cho query → `resultCode=0, amount=0` → `IsPaid` true (vì `IsQuerySuccess=true`) nhưng amount check `0 != DiscountedTotal` chặn confirm (trừ khi DiscountedTotal=0 — không xảy ra với đơn có hàng; nếu có thì rủi ro). Với create, `payUrl` rỗng chặn success. Nên chỉ là phòng thủ thiếu, log kém.

## Drift dimension
Edge cases/error handling (cancellation, HTTP status) + data integrity (ghi nhận thanh toán có thể bị hủy) + external contract robustness.

## Recommended fix
1. Dùng `CancellationToken.None` hoặc token nội bộ có timeout cho `ConfirmMoMoOrderIfPendingAsync` (đặc biệt IPN/Return/Query) — không truyền `HttpContext.RequestAborted` vào DB commit xác nhận thanh toán; nếu request bị abort, vẫn hoàn tất ghi state.
2. Trong `MoMoPaymentService`: kiểm tra `response.IsSuccessStatusCode` trước khi deserialize; đổi `ResultCode` response DTO thành `int?` (null = lỗi response) hoặc default -1; log body/status (che secrets) khi lỗi; catch `OperationCanceledException` khi token bị hủy và trả `Failure("Yêu cầu bị hủy")` (hoặc rethrow có chủ đích nhưng controller phải xử lý thành trạng thái "không rõ" thay vì 500).
3. Trong `PlaceOrder`: xử lý exception từ `CreatePaymentAsync` (try/catch) để không ném 500 sau khi đã tạo đơn; thông báo khách kiểm tra đơn/retry.
4. Query: coi `momoResponse.ResultCode` thiếu là lỗi, không mặc định 0.

## Verification steps
- Unit test `MoMoPaymentService` với HTTP 500 body JSON `{}` → trả failure, không có `IsPaid=true`; HTTP 500 HTML → failure "không hợp lệ" (đã có).
- Test: gọi `ConfirmMoMoOrderIfPendingAsync` với `CancellationToken` đã hủy / abort token (hoặc integration IPN ngắt kết nối giữa chừng) → trạng thái vẫn được lưu (hoặc retry an toàn), không mất confirm.
- Test tạo giao dịch với HTTP client chậm rồi abort request → controller trả/ghi nhận trạng thái rõ ràng, không unhandled exception; order vẫn có đường retry.
- Kiểm tra `CreatePaymentAsync` có timeout 15s trả message timeout như cũ.

## Links
- Source flows: [[FLOW-PAYMENT-01_momo-sandbox-payment]], [[FLOW-PAYMENT-04_payment-polling-legacy-gateway]]
- Liên quan: [[ISSUE-PAYMENT-005_momo-confirm-race-and-duplicate-log]], [[ISSUE-PAYMENT-009_static-session-momo-state]], [[ISSUE-PAYMENT-014_momo-return-unconditional-success]]
- Tổng hợp: [[00-Audit-Dashboard]]

## Fix Verification
- **Status:** fixed (batch wave 32 FINAL) · **fix_commit:** `9987a04` · **red_commit:** `36338c2` · **baseline:** `2f94e63` (branch `fix/momo-abort`) · **integrator HEAD:** `0022f7d`.
- **Root cause:** các path ghi nhận/xác nhận thanh toán MoMo (`MoMoReturn`/`MoMoIpn`/`TrySync`/`SyncPaymentStatus`/`PayWithMoMo`/`EnsureMoMoPaymentAsync`) dùng `HttpContext.RequestAborted` → khi client ngắt kết nối giữa transaction/HTTP call gateway, thao tác bị `OperationCanceledException` giữa chừng (có thể để reservation/Paid record dở dang); `MoMoPaymentService` deserialize body mà không check `IsSuccessStatusCode`/resultCode thiếu, log có thể lộ secret/URL.
- **Fix tóm tắt:** `CheckoutController` dùng `CancellationToken.None` cho toàn bộ MoMo confirmation/payment recording paths (reservation tx, SaveChanges, provider create, ProcessMoMoPaidEvent, RecordMoMoFailure, TrySync/Query); chỉ còn `RequestAborted` ở read-only Success GET queries; `EnsureMoMoPaymentAsync` catch `OperationCanceledException` → Failure có kiểm soát + mark reservation Failed; `PlaceOrder/PlaceOrderJson/PayWithMoMo` bọc post-commit Ensure trong try/catch giữ đơn `Pending`/stock đã commit + redirect/JSON retry graceful; `MoMoPaymentService` check `IsSuccessStatusCode` trước deserialize, log status + body sanitized/truncated/redacted (accessKey/secretKey/signature/payUrl/qrCodeUrl/deeplink/token, tối đa 300 ký tự), `int? ResultCode` bắt buộc create/query (missing → fail), query `resultCode=0` yêu cầu `amount>0 && transId>0`, `OperationCanceledException` phân biệt timeout message vs caller-canceled controlled failure; sửa 1 assertion trong file test mới (`Total==450000` + `DiscountedTotal>=450000` do shipping) — justified.
- **Files changed (3):** `TaiNgheVN.Web/Controllers/CheckoutController.cs`, `TaiNgheVN.Infrastructure/Services/MoMoPaymentService.cs`, `TaiNgheVN.Tests/AuditFix_ISSUE_PAYMENT-013_Tests.cs` (mới, 22 test cases).
- **Commands + raw result:**
  - Red `36338c2` (chỉ thêm test file) — red proof: **16/22 test fail genuine** trên baseline (RequestAborted cancellation, non-success body, resultCode missing, log leak); HEAD → 22/22 pass.
  - Targeted `AuditFix_ISSUE_PAYMENT_013` (worktree, real SQLite `MigrateAsync` + MoMo service/serializer) → Total 22, Passed 22, Failed 0, Skipped 0; related 325/325 pass; branch full `dotnet test TaiNgheVN.sln` → Passed 1510, Failed 0, Skipped 0, Total 1510; `has-pending-model-changes` EXIT 0.
  - Integrator batch wave 32 FINAL (seq 1069, HEAD `0022f7d`): build 0 errors (1 pre-existing CS8602 warning `Views/Products/Edit.cshtml:148`), `Passed: 1510, Failed: 0, Skipped: 0, Total: 1510` (+22 từ batch 31); 26 migrations coherent (không đổi); `has-pending-model-changes` EXIT 0; fresh DB migrate 26/26, no-op, downgrade to `20261218163346_AddOrderShippingZoneSnapshot`, re-up; Web DB 11 applied + 15 pending deploy migrations.
- **Gate confirmations:** prover-med-a PASS (seq 1065) · critic-8 PASS (seq 1067) · integrator-4 batch wave 32 FINAL PASS (seq 1069) · coordinator duyệt (seq 1070).
- **Residual (non-blocking):** `OperationCanceledException` không phải do caller/hết hạn trong `Ensure` vẫn có thể leak in-flight tới timeout (kiểm soát qua Failure/timeout); sanitizer dựa regex JSON key + truncate 300 ký tự (có thể bỏ sót format lạ); query `resultCode=0` thiếu amount/transId → `IsQuerySuccess=false` (fail-closed); `Total==450000` assertion mới được điều chỉnh do shipping; không migration/model; test 22 fact real DB; path read-only GET vẫn dùng `RequestAborted` (đúng — không ghi dữ liệu).

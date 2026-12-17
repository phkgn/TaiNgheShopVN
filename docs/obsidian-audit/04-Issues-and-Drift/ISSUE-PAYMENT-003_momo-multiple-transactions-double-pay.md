---
id: ISSUE-PAYMENT-003
type: issue
severity: High
status: open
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

---
id: ISSUE-PAYMENT-004
type: issue
severity: Medium
status: open
source_files:
  - TaiNgheVN.Web/Controllers/CheckoutController.cs
  - TaiNgheVN.Web/Controllers/Api/OrdersApiController.cs
tags:
  - audit/payment
  - drift/authorization
  - drift/state-integrity
---

# ISSUE-PAYMENT-004 — `Checkout/CreatePayment` thiếu guard trạng thái đơn và không lưu phiên MoMo để query/confirm

## Summary
[Verified] `CheckoutController.CreatePayment` (POST `/Checkout/CreatePayment`, không phải `/api/payment/create` như comment) chỉ kiểm tra ownership, **không** kiểm tra `order.Status`, `PaymentMethod` có khớp nhánh hay không, và với MoMo không lưu `momoOrderId` vào Session/static (không gọi `StoreMoMoSession`). Vì vậy một order đã `Cancelled`/`Delivered` (hoặc `Confirmed`) vẫn xin được PayUrl mới; nếu khách trả tiền, IPN/Return không thể chuyển trạng thái (guard `Status==Pending`) và server cũng không thể query sync qua `PaymentStatus` vì không resolve được `momoOrderId`.

## Severity rationale
Medium: endpoint không được UI/JS nào gọi (grep không thấy tham chiếu ngoài controller), nên rủi ro thực tế đến từ client tự gọi; tuy nhiên đây là route công khai với user đã đăng nhập + antiforgery, có thể gây charge không có state đối ứng và làm sai lệch đối soát.

## Evidence
- `TaiNgheVN.Web/Controllers/CheckoutController.cs:952-971` (`CreatePayment`):
  - `954`: `[HttpPost, ValidateAntiForgeryToken]`, không `EnableRateLimiting("checkout")`.
  - `956-959`: chỉ `GetByIdWithItemsAsync` + `user is null || order.UserId != user.Id` → không check `Status`.
  - `960-966`: MoMo tạo giao dịch mới, trả JSON `paymentUrl/qrCodeUrl`; không gọi `StoreMoMoSession`.
  - `968-970`: mọi phương thức khác gọi `_paymentGateway.ProcessPayment(order)` (mock luôn success) cho bất kỳ status nào.
- So sánh `PayWithMoMo` (`CheckoutController.cs:690-721`) có guard `PaymentMethod != MoMo` (`699-703`) và `Status != Pending` (`705-709`) — chứng tỏ guard bị thiếu ở `CreatePayment`.
- `TrySyncMoMoOrderStatusAsync` (`CheckoutController.cs:596-598`) chỉ resolve được `momoOrderId` từ `ReadMoMoSession(order.Id)` hoặc `LatestMoMoOrderIds`; `CreatePayment` không ghi cả hai → không sync được.
- Grep toàn `TaiNgheVN.Web`: `CreatePayment` chỉ xuất hiện trong `CheckoutController.cs` (định nghĩa), không có call site UI/JS.

## Expected vs Actual
- Expected: mọi endpoint tạo phiên thanh toán phải dùng chung guard (`PaymentMethod` hợp lệ, `Status==Pending`, amount/limit) và lưu đầy đủ session/transaction để query/confirm; endpoint mock/legacy không tồn tại hoặc bị giới hạn Development.
- Actual: endpoint tạo giao dịch mới cho order bất kỳ trạng thái nào, không lưu vết, dùng mock gateway cho non-MoMo.

## Failure scenario & impact
[Verified code; khai thác cần user sở hữu order]:
- Khách có đơn MoMo đã `Cancelled` (hoặc `Delivered` từ đơn COD đổi PaymentMethod không thể vì PaymentMethod cố định lúc tạo; nhưng `Confirmed`/`Delivered` của MoMo có thể) gọi POST `/Checkout/CreatePayment?orderId=...` → nhận PayUrl hợp lệ với `DiscountedTotal`, thanh toán tại MoMo → IPN `ResultCode=0` nhưng `ConfirmMoMoOrderIfPendingAsync` trả false do status ≠ Pending → tiền bị thu, đơn không cập nhật, không log duplicate.
- Với đơn MoMo Pending bình thường, nếu client dùng `CreatePayment` thay `PayWithMoMo`: PayUrl trả về trực tiếp cho client, nhưng server không có `momoOrderId` cục bộ → `PaymentStatus` poll không query MoMo, chỉ dựa vào IPN/Return (Return phụ thuộc trình duyệt quay lại; nếu client là app/ẩn browser, đơn treo tới khi IPN tới hoặc không bao giờ nếu thiếu `IpnBaseUrl`).

## Drift dimension
Authorization/business guard inconsistency (hai endpoint cùng chức năng, một có guard một không) + state sync (không lưu transaction) + cross-layer contract (comment `api/payment/create` vs route MVC).

## Recommended fix
1. Gộp logic tạo thanh toán vào một service dùng chung `IPaymentService.StartAsync(orderId, userId)` có guard `Status==Pending` + `PaymentMethod` + ownership + idempotency, lưu transaction vào DB.
2. `CreatePayment`: thêm check `Status==Pending`; lưu qua `StoreMoMoSession`/DB; hoặc loại bỏ endpoint legacy nếu không dùng (xem [[ISSUE-PAYMENT-011_legacy-mock-webhook-route-drift]]).
3. Thêm `EnableRateLimiting("checkout")` cho endpoint còn lại.
4. Cập nhật route/comment rõ ràng (`/Checkout/CreatePayment`) hoặc chuyển sang API controller nếu mobile cần.

## Verification steps
- Gọi `POST /Checkout/CreatePayment` với order `Cancelled`/`Delivered` (owner) → phải trả 400/409 và không gọi MoMo.
- Với order MoMo Pending: sau khi gọi, `PaymentStatus` phải query được MoMo (resolve được `momoOrderId`).
- Kiểm tra rate limit endpoint (429 sau ngưỡng).
- Xác nhận không còn call site nào phụ thuộc hành vi cũ.

## Links
- Source flows: [[FLOW-PAYMENT-01_momo-sandbox-payment]], [[FLOW-PAYMENT-04_payment-polling-legacy-gateway]]
- Liên quan: [[ISSUE-PAYMENT-003_momo-multiple-transactions-double-pay]], [[ISSUE-PAYMENT-009_static-session-momo-state]], [[ISSUE-PAYMENT-011_legacy-mock-webhook-route-drift]]
- Tổng hợp: [[00-Audit-Dashboard]]

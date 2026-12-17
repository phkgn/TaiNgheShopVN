---
id: ISSUE-PAYMENT-006
type: issue
severity: Medium
status: open
source_files:
  - TaiNgheVN.Web/Views/Checkout/Success.cshtml
  - TaiNgheVN.Web/Controllers/CheckoutController.cs
tags:
  - audit/payment
  - drift/cross-layer
  - drift/ui-contract
---

# ISSUE-PAYMENT-006 — Polling trang Success coi mọi trạng thái khác `Pending` (kể cả `Cancelled`) là "Thanh toán thành công"

## Summary
[Verified] Script trong `Success.cshtml` poll `GET /Checkout/PaymentStatus?orderId` mỗi 3 giây; điều kiện coi là đã thanh toán chỉ là `data.status !== 'Pending'`. Vì `PaymentStatus` trả `order.Status.ToString()` cho mọi trạng thái, khi đơn chuyển sang `Cancelled` (khách hủy ở tab khác, admin hủy, hoặc job tương lai) trong lúc trang Success đang mở, UI gọi `markPaid('Cancelled')` → tiêu đề "Thanh toán thành công", icon check, xóa panel QR/thanh toán, toast "Đơn hàng đã được xác nhận thanh toán!". `PaymentStatus` cũng không trả bất kỳ cờ `isPaid`/`paymentStatus` nào để FE phân biệt.

## Severity rationale
Medium: không làm hỏng dữ liệu DB nhưng hiển thị sai sự thật cho khách về giao dịch tiền (báo đã thanh toán cho đơn đã hủy), xóa QR/nút thanh toán lại; gây khiếu nại, khách tưởng đã trả tiền trong khi đơn bị hủy. Có thể gây hiểu nhầm đặc biệt với đơn MoMo Pending bị admin hủy hoặc BankTransfer Pending.

## Evidence
- `TaiNgheVN.Web/Views/Checkout/Success.cshtml:320-331` (`markPaid`): đặt `heading.textContent = 'Thanh toán thành công'`, subtitle xác nhận thanh toán, xóa `momoPanel`, `vietQrPanel`, `retryForm`, đổi icon check, toast "Đơn hàng đã được xác nhận thanh toán!".
- `TaiNgheVN.Web/Views/Checkout/Success.cshtml:333-343` (`checkStatus`): `if (data && data.success && data.status && data.status !== 'Pending') { markPaid(data.status); }` — không kiểm tra `Confirmed`/`Delivered`/`Paid`.
- `TaiNgheVN.Web/Views/Checkout/Success.cshtml:353-355`: `setInterval(checkStatus, 3000)`; `348-351`: gọi lại khi focus/visibilitychange.
- `TaiNgheVN.Web/Controllers/CheckoutController.cs:975-989` (`PaymentStatus`): trả `new { success = true, orderId, status = order.Status.ToString(), total = order.DiscountedTotal }` — không có trường payment riêng; `status` có thể là `Cancelled`, `Confirmed`, `Processing`, `Shipped`, `Delivered`.
- `TaiNgheVN.Web/Controllers/CheckoutController.cs:68-82`/`Order.cs:67-75`: `OrderStatus` gồm `Cancelled=5`.

## Expected vs Actual
- Expected: FE chỉ hiển thị "thanh toán thành công" khi BE xác nhận payment đã thu (payment status `Paid`/`Confirmed` do thanh toán, không phải `Cancelled`); với `Cancelled` hiển thị trạng thái hủy (không xóa QR âm thầm, hướng dẫn liên hệ nếu đã chuyển tiền).
- Actual: mọi status khác `Pending` đều được vẽ thành thanh toán thành công, kể cả `Cancelled`.

## Failure scenario & impact
[Verified theo code]:
1. Khách tạo đơn MoMo (Pending), trang Success mở poll mỗi 3s.
2. Ở tab/thiết bị khác (hoặc admin) đơn bị `Cancelled` (khách vào MyOrders bấm hủy Pending — `AccountController.cs:477-479`; hoặc admin hủy).
3. Lần poll kế tiếp nhận `{status:"Cancelled"}` → `markPaid("Cancelled")`: tiêu đề "Thanh toán thành công", subtitle "Đơn hàng #N đã được xác nhận thanh toán", toast success, QR bị xóa; `orderStatusText` hiển thị "Cancelled" (vì `statusName === 'Confirmed' ? ... : statusName`), tạo mâu thuẫn trực tiếp trên cùng trang.
4. Khách tin đã thanh toán/đơn được xác nhận, không thử lại, không liên hệ; nếu khách đã quét QR trước đó thì tiền có thể trừ mà đơn đã hủy.

## Drift dimension
Cross-layer contract drift (BE trả `OrderStatus` thô, FE suy diễn payment success) + business logic consistency (thiếu payment state — [[ISSUE-PAYMENT-002_no-payment-state-status-conflation]]).

## Recommended fix
1. BE: `PaymentStatus` trả thêm payment state rõ ràng (vd `paymentStatus: "Pending"|"Paid"|"Failed"|"Cancelled"`, `orderStatus`, `isPaid`) từ payment transaction/status (xem [[ISSUE-PAYMENT-002_no-payment-state-status-conflation]]); hoặc tối thiểu `isPaid = order.Status != Pending && order.Status != Cancelled` chỉ cho online đã xác nhận thanh toán (không dùng cho COD).
2. FE: `checkStatus` chỉ gọi `markPaid` khi `data.isPaid === true` (hoặc `paymentStatus==='Paid'`); thêm nhánh `Cancelled` → dừng poll, hiển thị "Đơn hàng đã hủy" và hướng dẫn nếu đã chuyển khoản.
3. Với COD: không dùng `markPaid` từ polling (trang COD không poll vì `isPendingOnline=false`, nhưng API vẫn cần semantics rõ).

## Verification steps
- Tạo đơn MoMo Pending, mở Success, hủy đơn từ MyOrders ở tab khác → sau ≤3s trang phải hiện trạng thái "Đã hủy", KHÔNG hiện "Thanh toán thành công", không toast success.
- Tương tự với `PaymentStatus` JSON: với Cancelled phải có `isPaid=false` / `paymentStatus='Cancelled'`.
- Đơn MoMo thanh toán thật (IPN/Return success) → `isPaid=true` và UI hiển thị thành công.
- Kiểm tra focus/visibilitychange không kích hoạt markPaid sai.

## Links
- Source flows: [[FLOW-PAYMENT-01_momo-sandbox-payment]], [[FLOW-PAYMENT-04_payment-polling-legacy-gateway]]
- Liên quan: [[ISSUE-PAYMENT-002_no-payment-state-status-conflation]], [[ISSUE-PAYMENT-005_momo-confirm-race-and-duplicate-log]]
- Tổng hợp: [[00-Audit-Dashboard]]

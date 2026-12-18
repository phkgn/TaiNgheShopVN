---
id: ISSUE-ORDER-004
type: issue
severity: Low
status: fixed
fixed_at: 2026-12-18
fixed_commit: 14a499e
source_files:
  - TaiNgheVN.Web/Views/Checkout/Success.cshtml
  - TaiNgheVN.Web/Controllers/CheckoutController.cs
tags:
  - audit/order
  - audit/issue
  - dimension/cross-layer
  - dimension/security
---

# ISSUE-ORDER-004 — UI báo "Thanh toán thành công" dựa trên `status != Pending` và query string `PaymentCallback`, không xác thực giao dịch

## Summary
Hai điểm trên trang Success/Checkout làm khách tin đã thanh toán khi chưa chắc:
1. Polling JS ở `Views/Checkout/Success.cshtml:333-342`: gọi `Checkout/PaymentStatus`, nếu `data.status !== 'Pending'` thì gọi `markPaid(data.status)` → hiển thị tiêu đề "Thanh toán thành công". Nếu đơn bị **Cancelled** (admin/khách hủy) status cũng khác `Pending` nên UI báo thanh toán thành công.
2. `CheckoutController.PaymentCallback` (`811-821`) là GET nhận `status`/`txnId` từ query string (do `PaymentSimulator/BankGateway` redirect), **không** xác minh giao dịch, **không** đổi trạng thái đơn, nhưng đặt `TempData["Success"] = "Thanh toán thành công! Mã giao dịch: ..."` theo bất kỳ query `status=Success` nào (khách tự mở URL cũng thấy).

## Severity rationale
Low: không trực tiếp đổi trạng thái DB hay ghi nhận tiền (trạng thái thật do MoMo/admin quyết định), nhưng gây nhầm lẫn khách hàng và che giấu thất bại/hủy đơn; liên quan trực tiếp ISSUE-ORDER-001 (khách tưởng đã thanh toán khi đơn bị hủy).

## Evidence (`[Verified]`)
- `TaiNgheVN.Web/Views/Checkout/Success.cshtml:339-341`:
  `if (data && data.success && data.status && data.status !== 'Pending') { markPaid(data.status); }`
- `Success.cshtml:320-331` — `markPaid` đổi heading thành "Thanh toán thành công", subtitle "đã được xác nhận thanh toán" và toast thành công.
- `TaiNgheVN.Web/Controllers/CheckoutController.cs:988` — `PaymentStatus` trả `status = order.Status.ToString()` cho mọi trạng thái (kể cả `Cancelled`, `Confirmed` do admin xác nhận tay, `Shipped`…).
- `CheckoutController.cs:810-821` — `PaymentCallback(int orderId, string status, string? txnId)` (GET, không antiforgery): `if (status == "Success") { TempData["Success"] = $"Thanh toán thành công! Mã giao dịch: {txnId}"; ... }` — không kiểm tra giao dịch, không cập nhật DB.
- `CheckoutController.cs:551-560,557-559` — luồng BankTransfer không có VietQR cấu hình redirect sang `PaymentSimulator/BankGateway` với `returnUrl = PaymentCallback`, nên mọi lần bấm đều quay về với `status=Success` dù không có thanh toán thật (simulator).

## Expected vs Actual
- **Expected**: UI chỉ báo đã thanh toán khi `status == Confirmed` (hoặc có cờ payment confirmed riêng); các trạng thái khác phản ánh trung thực (Cancelled → "Đơn đã hủy"); callback giả lập cũng phải nhất quán hoặc ghi rõ là mô phỏng, không tuyên bố "đã thanh toán" nếu chưa có state transition.
- **Actual**: Mọi status khác Pending (kể cả Cancelled) → "Thanh toán thành công"; `?status=Success&txnId=...` tùy ý tạo banner thành công.

## Failure scenario & impact
1. Đơn VietQR/MoMo Pending; khách hoặc admin hủy đơn.
2. Tab Success đang poll (3s) nhận `status = "Cancelled"` → `!== 'Pending'` → UI hiển thị "Thanh toán thành công / Đơn hàng #X đã được xác nhận thanh toán" (mâu thuẫn ISSUE-001: đơn Cancelled, có thể tiền đã bị trừ hoặc chưa).
3. Khách tự mở `/Checkout/PaymentCallback?orderId=5&status=Success&txnId=FAKE` thấy banner thành công mà đơn vẫn Pending → gửi support khiếu nại; hoặc dừng bước chuyển khoản vì tưởng đã xong.

## Drift dimension
- **Cross-layer contract (BE status ↔ FE hiển thị)**.
- **Business logic / security**: tin dữ liệu client (query string/status suy diễn) cho thông báo thanh toán.

## Recommended fix
- `Success.cshtml`: chỉ gọi `markPaid` khi `data.status === 'Confirmed'` (hoặc trả thêm field `paid: true/false` từ BE); với `Cancelled` hiển thị thông báo hủy đơn.
- `PaymentCallback`: không set "Thanh toán thành công" chỉ vì query; kiểm tra trạng thái đơn/giao dịch phía server (và nếu là simulator, ghi nhãn "Mô phỏng"); cân nhắc `[ValidateAntiForgeryToken]`/POST hoặc bỏ hẳn banner thành công giả.
- Nếu BankTransfer thiếu VietQR (simulator): cập nhật đơn/log rõ trạng thái mô phỏng hoặc chuyển nhánh admin reconciliation.

## Verification steps
1. Tạo đơn BankTransfer Pending; gọi `PaymentStatus?orderId=...` trả `status:"Cancelled"` (sau khi cancel) → mở Success, xác nhận không hiển thị "Thanh toán thành công" sau fix.
2. GET `/Checkout/PaymentCallback?orderId=<pending>&status=Success&txnId=TEST` → không còn TempData success giả; đơn vẫn Pending và không có log thanh toán.
3. Gọi `PaymentStatus` với đơn Confirmed → UI hiển thị đúng.

## Links
- [[FLOW-ORDER-03_order-views-and-api]]
- [[ISSUE-ORDER-001_momo-cancel-pending-order-paid-orphan]]
- [[FLOW-ORDER-02_order-status-state-machine]]
- [[01-System-Design-Map]]
- [[00-Audit-Dashboard]]
- Resolved by: [[ISSUE-PAYMENT-006_success-polling-cancelled-marked-paid]], [[ISSUE-PAYMENT-001_simulator-noop-callback]]

> **Resolved by [[ISSUE-PAYMENT-006_success-polling-cancelled-marked-paid]]** (part 1: Success polling Cancelled/Refunded không còn hiển thị "Thanh toán thành công"; fix `14a499e`, wave 11) + **[[ISSUE-PAYMENT-001_simulator-noop-callback]]** (part 2: simulator callback; fix `d554490`, wave 2). Alias spans 2 clusters đã đóng; xem `## Fix Verification` trong 2 canonical.

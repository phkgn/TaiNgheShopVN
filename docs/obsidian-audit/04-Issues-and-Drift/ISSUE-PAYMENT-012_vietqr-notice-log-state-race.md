---
id: ISSUE-PAYMENT-012
type: issue
severity: Low
status: open
source_files:
  - TaiNgheVN.Web/Controllers/CheckoutController.cs
  - TaiNgheVN.Web/Views/Checkout/Success.cshtml
  - TaiNgheVN.Web/Controllers/AccountController.cs
tags:
  - audit/payment
  - drift/ssot
  - drift/concurrency
  - drift/data-integrity
---

# ISSUE-PAYMENT-012 — Trạng thái "khách đã báo chuyển khoản" dùng chuỗi `OrderLog.PerformedBy == "Customer VietQR"` làm cờ, check-then-add không transaction → trùng log/SignalR

## Summary
[Verified] `ConfirmBankTransferNotice` xác định đã báo CK bằng truy vấn `OrderLogs.AnyAsync(l => l.OrderId == id && l.PerformedBy == "Customer VietQR")`, rồi mới `Add` log và gửi SignalR; không transaction/lock/unique constraint. Hai POST đồng thời (hoặc double click/retry mạng) có thể cùng thấy `alreadyNotified = false`, cùng thêm `OrderLog` và cùng gửi thông báo admin trùng. Đồng thời dùng chính audit log string này làm state (Success view `1227`, action `1248`) là SSOT mờ, không xóa/không phân biệt với log khác, Admin xác nhận/hủy không cập nhật cờ; CancelOrder của khách không xét cờ này (`AccountController.cs:477-479`).

## Severity rationale
Low: dữ liệu không sai tiền, chủ yếu trùng log/SignalR và mô hình state mong manh; tăng nhẹ khả năng gây nhiễu admin/khó đối soát. Nếu kết hợp hủy đơn sau báo CK ([[ISSUE-PAYMENT-002_no-payment-state-status-conflation]]) thì rủi ro tiền cao hơn nhưng gốc ở thiếu payment state.

## Evidence
- `TaiNgheVN.Web/Controllers/CheckoutController.cs:1248-1249`: `var alreadyNotified = await _db.OrderLogs.AnyAsync(l => l.OrderId == order.Id && l.PerformedBy == "Customer VietQR"); if (!alreadyNotified) { ... }` — không transaction, không unique index/khóa.
- `TaiNgheVN.Web/Controllers/CheckoutController.cs:1252-1261`: `_db.OrderLogs.Add(new OrderLog { PerformedBy = "Customer VietQR", OldStatus = order.Status, NewStatus = order.Status, ... }); await _db.SaveChangesAsync();`
- `TaiNgheVN.Web/Controllers/CheckoutController.cs:1263-1279`: gửi SignalR `Clients.Group("Admins").SendAsync("NewOrder", ...)` — có thể bắn 2 lần khi race, và payload `itemCount = 0`, `paymentMethod = "VietQR"` khác payload `NewOrder` chuẩn (`826-835`).
- `TaiNgheVN.Web/Controllers/CheckoutController.cs:1227`: `ViewBag.BankTransferNotified = await _db.OrderLogs.AnyAsync(l => ... && l.PerformedBy == "Customer VietQR");` — đọc state từ log.
- `TaiNgheVN.Web/Views/Checkout/Success.cshtml:90-105`: hiển thị/ẩn nút "Tôi đã chuyển khoản" theo cờ trên; `43-45` badge.
- `TaiNgheVN.Infrastructure/Data/AppDbContext.cs:119-136`: `OrderLog` không có unique/index theo `(OrderId, PerformedBy)`; chỉ cấu hình FK/length/convert.
- `TaiNgheVN.Web/Controllers/AccountController.cs:477-479`: CancelOrder chỉ check `o.UserId == user.Id && o.Status == Pending` — khách vẫn hủy được dù đã có log "Customer VietQR"; hoàn kho + trả coupon (`505-514`) trong khi tiền CK có thể đang về.

## Expected vs Actual
- Expected: "khách báo đã CK" là một trạng thái/field ghi nhận trên payment/order (hoặc OrderLog có unique constraint + insert-if-not-exists atomic) kèm thời điểm; Admin thấy cảnh báo; khi khách cố hủy đơn đã báo CK thì chặn hoặc cần Admin xác nhận chưa nhận tiền. SignalR chỉ gửi một lần.
- Actual: cờ suy ra từ chuỗi log tự do, đọc-kiểm tra-ghi không khóa → race; payload SignalR lệch chuẩn; hủy đơn không xét cờ.

## Failure scenario & impact
[Verified theo code]:
- **Double click / retry**: 2 request `POST /Checkout/ConfirmBankTransferNotice` đồng thời: cả hai `AnyAsync == false` → 2 `OrderLog` "Customer VietQR" (Note giống nhau) + 2 SignalR "NewOrder" tới Admins → admin nhận 2 thông báo, log trùng; UI vẫn hiển thị "Đã báo shop" (không sai trạng thái cuối).
- **Hủy sau báo CK**: khách báo CK rồi vào MyOrders bấm hủy (PENDING) → order Cancelled + stock/coupon hoàn; log "Customer VietQR" vẫn còn, tiền CK có thể vẫn chuyển vào tài khoản shop; admin phải tự phát hiện qua sao kê, hệ thống không cảnh báo.
- **Admin confirm thủ công**: không có liên kết trạng thái "đã báo" ↔ "đã xác nhận nhận tiền", log admin chỉ là status log chung.

## Drift dimension
SSOT/state (dùng log string làm state) + concurrency/transactions (check-then-insert) + data integrity/UX contract (SignalR payload lệch; cancel sau notice).

## Recommended fix
1. Thêm field/trạng thái `TransferNotifiedAtUtc`/`TransferNotifiedBy` trên Order/payment (hoặc `PaymentStatus = AwaitingReconciliation` + `CustomerNotifiedAt`), cập nhật atomic (`ExecuteUpdate` điều kiện `TransferNotifiedAt == null`) và chỉ gửi SignalR khi affected==1; giữ OrderLog làm audit.
2. Chuẩn hóa payload SignalR `NewOrder` dùng chung helper (itemCount thực, paymentMethod theo format enum/chuẩn FE).
3. `CancelOrder`: nếu đã có `TransferNotifiedAt` hoặc payment `AwaitingReconciliation` → chặn/ẩn nút hủy, yêu cầu liên hệ Admin (hoặc ghi log cảnh báo + vẫn giữ đơn chờ đối soát).

## Verification steps
- Gửi 2 POST ConfirmBankTransferNotice đồng thời (2 connection) cho cùng order → đúng 1 log "Customer VietQR" (hoặc 1 notification flag) và đúng 1 SignalR; status trả về idempotent.
- Báo CK xong → thử `POST /Account/CancelOrder`: bị chặn (hoặc yêu cầu admin), stock/coupon không đổi.
- Admin nhận SignalR có `itemCount` đúng số sản phẩm.
- Test DB constraint/unique nếu dùng log thuần.

## Links
- Source flows: [[FLOW-PAYMENT-02_vietqr-bank-transfer-simulator]], [[FLOW-PAYMENT-03_cod-online-order-state-effects]]
- Liên quan: [[ISSUE-PAYMENT-002_no-payment-state-status-conflation]]
- Tổng hợp: [[00-Audit-Dashboard]]

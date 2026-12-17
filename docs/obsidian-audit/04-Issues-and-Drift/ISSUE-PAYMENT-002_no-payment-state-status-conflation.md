---
id: ISSUE-PAYMENT-002
type: issue
severity: High
status: open
source_files:
  - TaiNgheVN.Core/Entities/Order.cs
  - TaiNgheVN.Core/Entities/OrderLog.cs
  - TaiNgheVN.Infrastructure/Data/AppDbContext.cs
  - TaiNgheVN.Web/Controllers/CheckoutController.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/OrdersController.cs
  - TaiNgheVN.Web/Controllers/AccountController.cs
tags:
  - audit/payment
  - drift/ssot
  - drift/business-logic
---

# ISSUE-PAYMENT-002 — Không có payment state/transaction riêng; `Order.Status` bị dùng lẫn cho thanh toán và xử lý đơn

## Summary
[Verified] `Order` không có trường nào biểu diễn trạng thái thanh toán (`PaymentStatus`, `PaidAt`, `TransactionId`, `PaidAmount`, ...). Hệ thống dùng `Order.Status` cho cả vòng đời xử lý đơn và kết quả thanh toán; MoMo confirm đặt `Status=Confirmed`; Admin chuyển `Pending→Confirmed` cho BankTransfer mà không có bằng chứng nhận tiền; `transId` MoMo chỉ nằm trong chuỗi `OrderLog.Note`; thông báo CK VietQR là một `OrderLog.PerformedBy` string.

## Severity rationale
High: không thể phân biệt đơn `Confirmed` đã thu tiền hay chưa (COD/BankTransfer/MoMo), không thể đối soát/hoàn tiền/audit chính xác, Admin có thể giao hàng cho đơn online chưa thanh toán; các luồng khác (hủy đơn, điểm, báo cáo doanh thu) dựa trên `Status` đều bị ảnh hưởng.

## Evidence
- `TaiNgheVN.Core/Entities/Order.cs:5-65`: các field tiền (`Total`, `DiscountedTotal`, discounts, `ShippingFee`, `PointsEarned`), `Status` (37), `PaymentMethod` (56) — không có payment status/transaction/paid time.
- `TaiNgheVN.Infrastructure/Data/AppDbContext.cs:80-101`: cấu hình `Order` chỉ map `Status` và `PaymentMethod` string, không có cột payment.
- `TaiNgheVN.Web/Controllers/CheckoutController.cs:668-687` (`ConfirmMoMoOrderIfPendingAsync`): MoMo IPN/Return/Query đặt `order.Status = OrderStatus.Confirmed` (674); `transId` chỉ ghi vào `OrderLog.Note` (681).
- `TaiNgheVN.Web/Areas/Admin/Controllers/OrdersController.cs:292-305` (`IsValidTransition`): cho phép `Pending→Confirmed` cho mọi `PaymentMethod`, không kiểm tra trạng thái/chứng từ thanh toán; `89-184` ghi log trạng thái nhưng không ghi thanh toán.
- `TaiNgheVN.Web/Controllers/CheckoutController.cs:1248-1261` (`ConfirmBankTransferNotice`): chỉ ghi `OrderLog` với `PerformedBy="Customer VietQR"`, `OldStatus=NewStatus=order.Status`; `1227` và `1248` query string này như state flag.
- `TaiNgheVN.Web/Controllers/AccountController.cs:477-479` (`CancelOrder`): chỉ kiểm tra `Status==Pending`; khách vẫn hủy được sau khi đã báo CK (log tồn tại nhưng không được xét).
- `TaiNgheVN.Web/Controllers/CheckoutController.cs:570-584` (`StoreMoMoSession`/`ResolveMoMoOrderId`): `MoMoOrderId` chỉ lưu Session + static dictionary, không lưu DB.

## Expected vs Actual
- Expected: tách `PaymentStatus` (Unpaid/Pending/Paid/Failed/Refunded) + `PaidAt/PaidAmount/ProviderTransactionId/MoMoOrderId` (hoặc bảng `PaymentTransaction` riêng) để mọi luồng (confirm, cancel, refund, báo cáo, RMA) tham chiếu thống nhất.
- Actual: chỉ có `Order.Status`; Admin `Confirmed` không phân biệt COD (chưa thu) vs BankTransfer (chờ CK) vs MoMo (đã trả); không có nguồn sự thật cho giao dịch.

## Failure scenario & impact
[Verified logic; kịch bản vận hành suy luận] Admin nhìn danh sách `Pending` gồm cả BankTransfer chưa CK và MoMo chưa trả; bấm xác nhận → `Confirmed`, không có cảnh báo chưa thanh toán → giao hàng/đóng gói. Báo cáo doanh thu tính `Confirmed/Processing/Shipped/Delivered` (theo `ReportsController.cs:23`) nên ghi nhận cả đơn chưa thu tiền. Khi cần hoàn tiền MoMo, không có `transId`/`transId` bị chôn trong `OrderLog.Note` (có thể bị cắt 500 ký tự — `AppDbContext.cs:129`), không truy vấn được. Khách hủy đơn sau khi báo CK → hoàn kho/trả coupon trong khi tiền có thể đã về tài khoản shop. Đơn MoMo đã trả mà khách yêu cầu hoàn/hủy cũng không có trạng thái paid để chặn/hoàn đúng.

## Drift dimension
Architecture/SSOT + business logic consistency + cross-layer contract (Controller tự đặt Status, Admin/Reports/Account suy diễn từ một enum duy nhất) + data integrity.

## Recommended fix
1. Thêm model payment tối thiểu: `Order.PaymentStatus`, `PaidAtUtc`, `PaidAmount`, `ProviderTransactionId`, `ProviderOrderId` (unique index cho `ProviderTransactionId`/`ProviderOrderId`) hoặc bảng `PaymentTransactions` (orderId, provider, providerOrderId unique, transId unique, amount, resultCode, rawNote, createdAt).
2. `ConfirmMoMoOrderIfPendingAsync` cập nhật payment status + order status trong điều kiện idempotent; lưu transId/amount; không chỉ ghi Note.
3. `ConfirmBankTransferNotice` chuyển sang trạng thái `AwaitingReconciliation` (hoặc payment state riêng); Admin xác nhận kèm mã giao dịch ngân hàng bắt buộc; chặn Customer Cancel khi payment đang chờ đối soát (hoặc cần Admin).
4. Cập nhật Reports/Dashboard dùng payment state cho doanh thu thuần nếu cần; giữ backward-compatible với dữ liệu cũ (migration + fallback).

## Verification steps
- Tạo đơn BankTransfer, gọi `ConfirmBankTransferNotice`: DB/API cho thấy payment state `PendingConfirmation`, không chỉ log.
- Admin xác nhận BankTransfer không nhập mã giao dịch → phải bị chặn; có mã → lưu `ProviderTransactionId` và `PaidAt`.
- Gửi IPN MoMo thành công: `ProviderTransactionId/Amount/PaidAt` được lưu; API `/api/orders` (hoặc Admin Details) hiển thị được trạng thái thanh toán.
- Thử CancelOrder sau khi đã báo CK: bị chặn hoặc cần admin/hoàn tất đối soát.

## Links
- Source flows: [[FLOW-PAYMENT-03_cod-online-order-state-effects]], [[FLOW-PAYMENT-01_momo-sandbox-payment]], [[FLOW-PAYMENT-02_vietqr-bank-transfer-simulator]]
- Liên quan: [[ISSUE-PAYMENT-003_momo-multiple-transactions-double-pay]], [[ISSUE-PAYMENT-005_momo-confirm-race-and-duplicate-log]], [[ISSUE-PAYMENT-012_vietqr-notice-log-state-race]]
- Tổng hợp: [[00-Audit-Dashboard]]

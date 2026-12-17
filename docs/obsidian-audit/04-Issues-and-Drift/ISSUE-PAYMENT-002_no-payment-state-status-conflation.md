---
id: ISSUE-PAYMENT-002
type: issue
severity: High
status: fixed
fixed_at: 2026-12-17
fixed_commit: 8d38561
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

## Fix Verification
- **Status:** fixed (wave 7A) · **fix_commit:** `8d38561` (rework; prior `9c273a5`) · **red_commit:** `7b7b8a5` + follow-up `f75cf9a` · **baseline:** `ee964d2` (branch `fix/payment-state`, worktree `fix-pay2`) · **merge HEAD:** `855e149`.
- **Root cause:** `Order` không có payment state riêng; `Order.Status` vừa biểu diễn fulfillment vừa bị dùng làm kết quả thanh toán (MoMo confirm đặt `Confirmed`, `transId` chỉ nằm trong `OrderLog.Note`, bank notice chỉ là chuỗi `PerformedBy`, Admin `Pending→Confirmed` không có chứng từ, cancel/API/views/reports suy diễn từ `Status`/log).
- **Fix tóm tắt:** thêm `PaymentStatus` SSOT (`Unpaid/Pending/PendingConfirmation/Paid/Failed/Refunded`) + `PaidAtUtc/PaidAmount/ProviderTransactionId/ProviderOrderId` với unique index; init COD=`Unpaid` / online=`Pending`; `ConfirmBankTransferNotice` lưu `PendingConfirmation` atomic/idempotent; Admin `UpdateStatus` yêu cầu mã CK unique cho BankTransfer `Pending→Confirmed`, chặn mọi chuyển fulfillment khi online chưa `Paid` (COD không đổi, `Paid` khi Delivered); thêm `ConfirmLegacyOnlinePayment` cho settlement legacy BankTransfer/MoMo `Confirmed/Processing/Shipped/Delivered`; MoMo confirm lưu `Paid/transId/ProviderOrderId/PaidAmount/PaidAtUtc` kèm replay idempotence + dedup (giữ nhánh orphan của [[ISSUE-ORDER-001_momo-cancel-pending-order-paid-orphan]]); Customer `CancelOrder` kiểm tra payment state; Admin/customer views, `/api/orders`, `paymentStatus` JSON, Checkout Success polling (`paymentStatus==='Paid'`) và `DemoDataSeeder` expose/set payment state; migration backfill legacy COD/MoMo/BankTransfer không tự bịa `Paid`, có `Down` reversible.
- **Files changed (18):** `TaiNgheVN.Core/Entities/PaymentStatus.cs` (mới), `TaiNgheVN.Core/Entities/Order.cs`, `TaiNgheVN.Core/Entities/OrderCancellationPolicy.cs`, `TaiNgheVN.Infrastructure/Data/AppDbContext.cs`, `TaiNgheVN.Infrastructure/Migrations/20261217150433_AddOrderPaymentState.cs` + `.Designer.cs` (mới), `TaiNgheVN.Infrastructure/Migrations/AppDbContextModelSnapshot.cs`, `TaiNgheVN.Web/Areas/Admin/Controllers/OrdersController.cs`, `TaiNgheVN.Web/Areas/Admin/Views/Orders/Details.cshtml`, `TaiNgheVN.Web/Areas/Admin/Views/Orders/Index.cshtml`, `TaiNgheVN.Web/Controllers/AccountController.cs`, `TaiNgheVN.Web/Controllers/Api/OrdersApiController.cs`, `TaiNgheVN.Web/Controllers/CheckoutController.cs`, `TaiNgheVN.Web/Data/DemoDataSeeder.cs`, `TaiNgheVN.Web/Views/Account/MyOrders.cshtml`, `TaiNgheVN.Web/Views/Account/OrderDetails.cshtml`, `TaiNgheVN.Web/Views/Checkout/Success.cshtml`, `TaiNgheVN.Tests/AuditFix_ISSUE_PAYMENT-002_Tests.cs` (mới).
- **Reject → rework (đã đóng):** critic-7 REJECT (seq 265) nêu 2 blocking findings: (1) legacy MoMo backfill `Unpaid` + fulfillment `Confirmed/Processing/Shipped/Delivered` bị kẹt vĩnh viễn (không action settle, `ConfirmBankTransferPayment` từ chối non-BankTransfer, không có transition cancel từ Shipped); (2) `ConfirmBankTransferPayment` chấp nhận crafted POST cho đơn BankTransfer `Pending` → tạo state `Pending+Paid` và bỏ qua bắt buộc mã CK ở `UpdateStatus`. Rework `8d38561` (red `f75cf9a`): generalize thành `ConfirmLegacyOnlinePayment` cho legacy BankTransfer + MoMo `Confirmed/Processing/Shipped/Delivered` (trim ref non-empty ≤100, chặn trùng ref pre-check + unique index + rollback, conditional `ExecuteUpdate`, audit log, giữ nguyên fulfillment `Status`), từ chối `Pending/Cancelled/COD` cả ở pre-check lẫn predicate; Admin Details ẩn các transition bất khả thi cho online unpaid và render form settlement cho cả BankTransfer/MoMo legacy; xóa dead helpers. Prover-pay2 PASS seq 263, recheck seq 267; critic-7 PASS seq 269.
- **Commands + raw result:**
  - Red ban đầu `7b7b8a5` — targeted `AuditFix_ISSUE_PAYMENT_002_Tests` → Total 18, **Failed 18** (lỗi `SQLite Error 1: no such column: "PaymentStatus"`, `Assert.Contains` không thấy `"paymentStatus":"PendingConfirmation"`, expected `PendingConfirmation` actual `null`).
  - Red rework `f75cf9a` — targeted → Total 20, Passed 18, **Failed 2**, EXIT 1 (2 test mới fail đúng dead-end legacy MoMo + Pending BankTransfer bypass trên `9c273a5`).
  - Targeted (worktree) → Total 20 (14 Facts + 2 Theories ×3), Passed 20, Failed 0, Skipped 0.
  - Pre-integration full `dotnet test TaiNgheVN.sln` (worktree) → Passed 458, Failed 0, Skipped 0, Total 458.
  - `dotnet ef migrations has-pending-model-changes --no-build` (worktree) → "No changes have been made to the model since the last migration." EXIT 0.
  - Fresh temp SQLite migrate → 14 migrations applied incl `20261217150433_AddOrderPaymentState`, EXIT 0; chạy lại → "No migrations were applied. The database is already up to date." EXIT 0; test migration cover legacy `Up` backfill + `Down` + re-`Up`.
  - Integrator wave 7A (seq 271, HEAD `855e149`): build succeeded 0 errors (1 pre-existing CS8602 warning `Edit.cshtml:147`), `Passed: 458, Failed: 0, Skipped: 0, Total: 458` (+20 từ wave 6); 14 migrations coherent; `has-pending-model-changes` EXIT 0; fresh temp DB migrate 2 lần ổn định; Web DB hiện 11 applied + **3 pending** deploy migrations (`AddReturnRequestPointsRevoked`, `AddReturnRequestIdempotencyKey`, `AddOrderPaymentState`).
- **Gate confirmations:** prover-pay2 PASS (seq 263), recheck PASS (seq 267) · critic-7 PASS (seq 269; sau reject seq 265 → rework `8d38561`) · integrator-4 wave 7A PASS (seq 271) · coordinator duyệt (seq 272).
- **Residual (non-blocking):** concurrent MoMo IPN/Return/Query cùng đơn vẫn có thể tạo duplicate `OrderLog` ([[ISSUE-PAYMENT-005_momo-confirm-race-and-duplicate-log]] vẫn open; unique index chỉ dedup `transId` giữa các đơn, replay tuần tự đã idempotent); `ConfirmBankTransferNotice` cập nhật `PaymentStatus` bằng `ExecuteUpdate` rồi insert `OrderLog` ở SaveChanges riêng (không cùng transaction — hiếm khi mất audit log); Reports/Dashboard vẫn theo `Order.Status` (BR-ADMIN-01) nên không dùng `PaymentStatus`, đơn legacy `Confirmed` chưa thu vẫn bị tính; Admin hủy đơn online đã `Paid` giữ `PaymentStatus=Paid` (không có transition `Refunded`, [[ISSUE-RMA-007_return-not-synced-order-reports]] vẫn open); migration unique index sẽ fail nếu dữ liệu legacy có duplicate MoMo `transId` giữa các đơn (backfill chọn log khớp sớm nhất); `ConfirmLegacyOnlinePayment` tin mã giao dịch do Admin nhập (by design); test view là model + source assertions, không render Razor đầy đủ; deploy cần apply 3 pending migrations cho Web DB.

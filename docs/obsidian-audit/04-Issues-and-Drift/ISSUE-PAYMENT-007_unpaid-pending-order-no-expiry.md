---
id: ISSUE-PAYMENT-007
type: issue
severity: Medium
status: fixed
fixed_at: 2026-12-18
fixed_commit: e2b5503
source_files:
  - TaiNgheVN.Web/Controllers/CheckoutController.cs
  - TaiNgheVN.Web/Services/StockService.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/OrdersController.cs
  - TaiNgheVN.Web/Controllers/AccountController.cs
  - TaiNgheVN.Core/Entities/Order.cs
  - TaiNgheVN.Infrastructure/Data/AppDbContext.cs
tags:
  - audit/payment
  - drift/edge-cases
  - drift/data-integrity
  - drift/operations
---

# ISSUE-PAYMENT-007 — Đơn online Pending không có hạn chót/cleanup: kho, lượt coupon và đơn bị giữ vô thời hạn

## Summary
[Verified] `CreateOrderAsync` commit giao dịch trừ kho + tăng `Coupon.TimesUsed` + tạo `Order(Status=Pending)` **trước khi** gọi cổng thanh toán (MoMo) hoặc chờ khách chuyển khoản. Không có cơ chế hết hạn/reservation TTL, không có background job hủy đơn Pending (repo không có `IHostedService`/`BackgroundService`), `Order` không có field hết hạn. Mọi thất bại/ bỏ dở/ không thanh toán (MoMo lỗi cấu hình, timeout, amount ngoài `[1.000, 50.000.000]`, khách đóng tab, BankTransfer không chuyển khoản) để lại đơn Pending giữ kho + coupon đến khi khách hoặc admin thủ công hủy.

## Severity rationale
Medium: rủi ro vận hành/bán hàng (hết hàng ảo, coupon `MaxUsage` bị chiếm, flash sale cạn kho do đơn treo) và trải nghiệm (khách không tìm lại được luồng thanh toán sau khi cart đã clear); không mất tiền trực tiếp nhưng có thể gây oversell giả/bán không được ở sự kiện sale. Cao hơn nếu nguồn hàng ít.

## Evidence
- `TaiNgheVN.Web/Controllers/CheckoutController.cs:275-331` (`CreateOrderAsync`): transaction trừ kho (`279-288`), coupon `TimesUsed+1` (`291-320`), tạo `Order` `Status = Pending` (`257`), `SaveChanges` + `Commit` (`325-331`).
- `TaiNgheVN.Web/Controllers/CheckoutController.cs:524-528` (`PlaceOrder`): sau khi tạo order thì `_cart.ClearCart()`, xóa coupon khỏi Session ngay, trước khi gọi MoMo (`536-548`).
- `TaiNgheVN.Web/Controllers/CheckoutController.cs:536-548`: MoMo create thất bại (chưa cấu hình, timeout, network, amount limit) → chỉ `TempData["Error"] = "... Đơn hàng #N đã được tạo, bạn có thể thử thanh toán lại"` + redirect Success; order vẫn Pending, kho/coupon đã trừ.
- `TaiNgheVN.Web/Controllers/CheckoutController.cs:551-560` & `1175-1180`: BankTransfer Pending chờ khách chuyển khoản/admin; không có expiry.
- `TaiNgheVN.Core/Entities/Order.cs:5-65`: không có `ExpiresAt`, `PaymentDeadline`, reservation.
- `TaiNgheVN.Infrastructure/Data/AppDbContext.cs:80-101`: mapping Order không có field hạn/trạng thái payment.
- Không có `BackgroundService|IHostedService|PeriodicTimer` trong `*.cs` (grep toàn repo rỗng).
- Chỉ hoàn kho/trả coupon qua hủy thủ công: `Admin/OrdersController.cs:136-155` (`ReturnOnCancelAsync` + coupon), `AccountController.cs:505-514` (customer CancelOrder).
- `OrderMath`/README không có quy định TTL đơn online.

## Expected vs Actual
- Expected: đơn online chưa thanh toán phải có TTL (vd 15–30 phút) và job/quét định kỳ: quá hạn → `Cancelled` + hoàn kho + trả coupon + hủy giao dịch MoMo (nếu có); hoặc không trừ kho thật đến khi thanh toán (reservation/2-phase) tùy mô hình. Nếu không định nghĩa expiry thì ít nhất không giữ coupon/kho cho đơn chưa trả.
- Actual: giữ vô thời hạn; chỉ giải phóng khi có người thủ công hủy.

## Failure scenario & impact
[Verified theo code]:
- **Flash sale / hàng hiếm**: khách tạo đơn MoMo nhưng MoMo chưa cấu hình/khách bỏ ngang; 30 phút sau kho vẫn bị trừ; khách khác thấy hết hàng; coupon `MaxUsage` cạn dù chưa bán được.
- **MoMo create lỗi sau commit**: khách nhận message "Đã tạo đơn... thử thanh toán lại" nhưng cart trống, trang Success (nếu MoMo chưa cấu hình) hiển thị generic "Đặt hàng thành công", dễ hiểu nhầm; để thử lại phải vào MyOrders/OrderDetails bấm "Thanh toán MoMo" (`OrderDetails.cshtml:127-133`) — không có nút tự động trên Success vì `isPendingMoMo` cần `momoPayUrl`.
- **BankTransfer**: khách chọn CK, thấy QR VietQR (nếu cấu hình) nhưng không chuyển khoản → đơn treo Pending mãi; tồn kho bị khóa.
- **Tích lũy**: bảng Order rác Pending, admin unpaid queue lẫn COD, báo cáo/lọc Pending rối.

## Drift dimension
Edge cases/data integrity (transaction tách rời payment result, không compensation/TTL) + business logic consistency (reservation giữ kho không có SLA) + operations.

## Recommended fix
1. Thêm `Order.PaymentExpiresAtUtc` (set khi tạo đơn online; COD không cần) hoặc `PendingExpiresAtUtc`, migration + index.
2. Triển khai `BackgroundService` định kỳ (vd mỗi 1–5 phút, có lock) hủy đơn online Pending quá hạn trong transaction: conditional `Status: Pending→Cancelled`, gọi `StockService.ReturnOnCancelAsync`, decrement coupon, thêm `OrderLog` "Hết hạn thanh toán", (tùy chọn) gọi MoMo cancel; bỏ qua đơn vừa confirm race bằng conditional update (liên quan [[ISSUE-PAYMENT-005_momo-confirm-race-and-duplicate-log]]).
3. Hiển thị countdown/hạn thanh toán trên Success/OrderDetails; không clear cart hoặc có thể khôi phục cart khi thanh toán thất bại trước khi đặt lại.
4. Với MoMo create thất bại ngay sau khi tạo đơn: cân nhắc rollback/hủy đơn ngay (hoàn kho + coupon) thay vì để treo Pending, hoặc lưu lỗi payment state để retry rõ ràng.

## Verification steps
- Tạo đơn MoMo/BankTransfer với `PaymentExpiresAtUtc` = now+N phút (test override), chạy job → order `Cancelled`, stock tăng lại, `Coupon.TimesUsed` giảm, có `OrderLog` lý do hết hạn, `StockLog CancelReturn`.
- Đơn COD Pending không bị job hủy.
- Đơn vừa được MoMo IPN confirm đồng thời với job → conditional update đảm bảo đúng một bên thắng, không hoàn kho cho đơn đã thanh toán.
- MoMo create fail (config rỗng) → không để lại Pending reservation kẹt (nếu chọn rollback) hoặc có TTL giải phóng.

## Links
- Source flows: [[FLOW-PAYMENT-03_cod-online-order-state-effects]], [[FLOW-PAYMENT-01_momo-sandbox-payment]], [[FLOW-PAYMENT-02_vietqr-bank-transfer-simulator]]
- Liên quan: [[ISSUE-PAYMENT-002_no-payment-state-status-conflation]], [[ISSUE-PAYMENT-005_momo-confirm-race-and-duplicate-log]], [[ISSUE-PAYMENT-008_unconfigured-methods-still-offered]]
- Tổng hợp: [[00-Audit-Dashboard]]

## Fix Verification
- **Status:** fixed (batch wave 21) · **fix_commit:** `e2b5503` (rework; prior `110ed0c`) · **red_commit:** `78c3ec8` + rework `33307bf` · **baseline:** `d371f6e` (branch `fix/payment-expiry`) · **integrator HEAD:** `740141f`.
- **Root cause:** đơn online `Pending` chưa thanh toán không có deadline/expiry → giữ tồn kho/coupon reservation vô hạn, không tự giải phóng; không có job dọn đơn quá hạn.
- **Fix tóm tắt:** thêm `Order.PaymentExpiresAtUtc` (nullable) + composite index `(Status, PaymentExpiresAtUtc)` qua migration `20261218152724_AddOrderPaymentExpiresAtUtc`; `PaymentOptions` default 20 phút + bounds validate; `Checkout` set deadline chỉ cho non-COD (COD null) dùng `TimeProvider`; `PendingOrderExpiryService` CAS transaction `ExecuteUpdate` expire đơn `Pending` online quá hạn với `PaymentStatus in (Unpaid, Pending, Failed)` (loại `PendingConfirmation`/Paid/Refunded) → trả stock (`ReturnOnCancelAsync`), reconcile coupon (`CouponUsageReconciler`), mark `PaymentTransaction` Pending → Failed, ghi `OrderLog` + `AuditLog` idempotent, batch bounded; `HostedService` `PeriodicTimer` + scoped DI + cancellation; 3 view hint (Checkout/Success, Account/OrderDetails, Admin/Orders/Details) thêm điều kiện `PaymentStatus != PendingConfirmation`; COD/Paid/Refunded/Confirmed/PendingConfirmation/future/legacy null không bị chạm.
- **Files changed (16):** `Order.cs`, `AppDbContext.cs`, migration `20261218152724_AddOrderPaymentExpiresAtUtc.cs` + `.Designer.cs` (mới), `AppDbContextModelSnapshot.cs`, `PaymentOptions.cs`, `CheckoutController.cs`, `PendingOrderExpiryService.cs` (mới), `PendingOrderExpiryHostedService.cs` (mới), `Program.cs`, `appsettings.json`, views `Checkout/Success.cshtml`, `Account/OrderDetails.cshtml`, `Areas/Admin/Views/Orders/Details.cshtml`, `TaiNgheVN.Tests/AuditFix_ISSUE_PAYMENT_007_Tests.cs` (mới), DB-007 fixture adaptation.
- **Reject → rework (đã đóng):** critic-7 REJECT seq 879: cleanup job auto-cancel cả đơn BankTransfer `PendingConfirmation` (đang chờ Admin đối soát) sau TTL → mất đơn/hoàn kho khi khách đã báo CK. Rework red `33307bf` / fix `e2b5503`: candidate query + relational CAS predicate + non-relational guard dùng cùng allowlist `Unpaid/Pending/Failed` (loại `PendingConfirmation`/Paid/Refunded/unknown), 3 view hint thêm `PaymentStatus != PendingConfirmation`; critic-7 recheck PASS seq 892 + critic-8 recheck PASS seq 895; prover-med-b final PASS seq 887 (prover-med-a recheck seq 893).
- **Commands + raw result:**
  - Red `78c3ec8` (chỉ thêm test file); rework red `33307bf` (chỉ thêm 161 dòng test; 4 failed/6 passed trên `110ed0c` — PendingConfirmation bị cancel); targeted `AuditFix_ISSUE_PAYMENT_007` (worktree) → Total 10, Passed 10, Failed 0, Skipped 0; DB-007 regression 13/13 pass; related 542/542 pass; branch full `dotnet test TaiNgheVN.sln` → Passed 1284, Failed 0, Skipped 0, Total 1284.
  - `has-pending-model-changes` EXIT 0; integrator batch wave 21 (seq 896, HEAD `740141f`): 24 migrations coherent incl `20261218152724_AddOrderPaymentExpiresAtUtc`; fresh temp DB migrate 24/24, no-op, down to `20261218121817_AddChatMessageUserForeignKeys`, re-up; `Passed: 1298, Failed: 0, Skipped: 0, Total: 1298` (+24); build 0 errors (1 pre-existing CS8602 warning `Edit.cshtml:148`); Web DB 11 applied + 13 pending deploy migrations.
- **Gate confirmations:** prover-med-b PASS recheck (seq 887; prover-med-a recheck seq 893) · critic-7 POS rework (seq 892; sau reject seq 879 → rework `e2b5503`) + critic-8 recheck PASS seq 895 · integrator-4 batch wave 21 PASS (seq 896) · coordinator duyệt (seq 897).
- **Residual (non-blocking):** `PendingConfirmation` (BankTransfer khách đã báo CK) giữ reservation chờ Admin đối soát thủ công — không auto-expire (đúng rework; cần quy trình Admin); job chạy `PeriodicTimer` interval (đơn quá hạn được dọn trong khoảng interval, không tức thời); legacy đơn `Pending` không có `PaymentExpiresAtUtc` (null) không bị expire (cần Admin xử lý); `ExecuteUpdate` CAS + transaction, idempotent; XML comment stale nhỏ (ghi nhận non-blocking); `PaymentOptions` bounds validate startup; `TimeProvider` inject cho test; 3 view hint chỉ ẩn text auto-cancel khi PendingConfirmation (không đổi badge/notice); deploy cần apply 13 pending migrations cho Web DB.

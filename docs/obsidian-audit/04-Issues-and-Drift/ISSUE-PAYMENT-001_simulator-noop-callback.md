---
id: ISSUE-PAYMENT-001
type: issue
severity: High
status: fixed
fixed_at: 2026-12-17
fixed_commit: d554490
source_files:
  - TaiNgheVN.Web/Controllers/CheckoutController.cs
  - TaiNgheVN.Web/Controllers/PaymentSimulatorController.cs
  - TaiNgheVN.Web/Views/PaymentSimulator/BankGateway.cshtml
  - TaiNgheVN.Web/appsettings.json
  - TaiNgheVN.Web/appsettings.Production.json
tags:
  - audit/payment
  - drift/cross-layer
  - drift/state-integrity
---

# ISSUE-PAYMENT-001 — PaymentSimulator dùng được ở mọi môi trường, PaymentCallback "thành công" ảo và không đổi trạng thái đơn

## Summary
[Verified] Khi `VietQR` chưa cấu hình, `PlaceOrder`/`PlaceOrderJson` redirect mọi đơn `BankTransfer` sang `PaymentSimulator/BankGateway`. Simulator auto gửi `status=Success` sau 3s tới `Checkout/PaymentCallback`, nhưng callback chỉ set `TempData` rồi redirect `Success`, **không** cập nhật `Order.Status`/`OrderLog`. Controller simulator không gate theo environment, trong khi chính view ghi là cổng mô phỏng cho môi trường phát triển.

## Severity rationale
High: với cấu hình mặc định trong repo (`VietQR:AccountNo/AccountName` rỗng trong `appsettings.json`, `appsettings.Production.json` không bổ sung), đường thanh toán BankTransfer thật của production rơi vào trang ngân hàng giả, báo thành công ảo, đơn mãi `Pending` (kho + coupon bị giữ) và admin không có tín hiệu gì. Rủi ro thực tế phụ thuộc deploy có đặt env/user-secrets hay không [Unverified].

## Evidence
- `TaiNgheVN.Web/Controllers/CheckoutController.cs:551-560` (`PlaceOrder`): `if (_vietQrOptions.IsConfigured) ... else RedirectToAction("BankGateway", "PaymentSimulator", ...)`.
- `TaiNgheVN.Web/Controllers/CheckoutController.cs:1175-1180` (`PlaceOrderJson`): nhánh tương tự.
- `TaiNgheVN.Web/Controllers/PaymentSimulatorController.cs:14-46`: `[Authorize]` nhưng không kiểm tra `IWebHostEnvironment.IsDevelopment()`; trả view cho mọi môi trường.
- `TaiNgheVN.Web/Views/PaymentSimulator/BankGateway.cshtml:105` ("Cổng thanh toán mô phỏng cho môi trường phát triển"), `148-153`, `174-181` (auto `complete('Success')` sau 3s), `202-205` (redirect `PaymentCallback?...status=Success&txnId=...`).
- `TaiNgheVN.Web/Controllers/CheckoutController.cs:810-821` (`PaymentCallback`): chỉ `TempData["Success"]`/`TempData["Error"]` + `RedirectToAction(nameof(Success))`; không truy cập `_db`, không kiểm tra signature/ownership/amount.
- `TaiNgheVN.Web/appsettings.json:44-50` (VietQR trống); `TaiNgheVN.Web/appsettings.Production.json:1-21` (không cấu hình VietQR).

## Expected vs Actual
- Expected: môi trường không phải Development không được phục vụ cổng giả; callback thành công phải xác nhận thanh toán (hoặc ít nhất ghi nhận/reconcile) và cập nhật trạng thái đơn có kiểm soát; fallback config phải rõ ràng/fail-fast.
- Actual: simulator phục vụ mọi môi trường; callback success không thay đổi bất kỳ state nào; đơn vẫn `Pending` nhưng UI chuyển sang Success (và `TempData["Success"]` còn bị Success view bỏ qua — `Success.cshtml` không render TempData).

## Failure scenario & impact
[Verified theo code + config mặc định] Khách chọn "Chuyển khoản ngân hàng (VietQR)" → đơn Pending, kho bị trừ, coupon tăng `TimesUsed` → trình duyệt mở trang "VN Fake Bank" với QR ngẫu nhiên → 3s sau tự redirect `PaymentCallback?status=Success` → khách thấy trang "Đặt hàng thành công" (heading mặc định vì VietQR không cấu hình, `Success.cshtml:10-29`), đơn vẫn "Chờ xử lý". Khách tưởng đã trả tiền, không chuyển khoản thật; shop mất đơn/giữ kho ảo. Nếu khách bấm "Tôi đã chuyển khoản" trên trang Success thì không xuất hiện vì panel VietQR chỉ render khi `isPendingVietQr` (cần `VietQrImageUrl`). Ở production đây là lỗi doanh thu/trải nghiệm nghiêm trọng.

## Drift dimension
Cross-layer contract drift (UI/BE/DB) + architecture (mock giao diện production không được cô lập) + data integrity (state không được ghi nhận).

## Recommended fix
1. Chặn `PaymentSimulatorController` và `PaymentCallback` khi `!env.IsDevelopment()` (trả 404) — hoặc chỉ đăng ký route ở Development.
2. Khi `PaymentMethod=BankTransfer` và `VietQR` chưa cấu hình ở môi trường thật: fail-fast trước khi tạo đơn (hoặc ẩn option + trả lỗi rõ ràng), không fallback simulator.
3. Nếu muốn giữ simulator cho test: callback phải có endpoint POST xác nhận (antiforgery/ownership/signed token) và ghi nhận payment state theo mô hình payment riêng (xem [[ISSUE-PAYMENT-002_no-payment-state-status-conflation]]), không chỉ `TempData`.

## Verification steps
- Chạy app với `ASPNETCORE_ENVIRONMENT=Production` và không set VietQR: `GET /PaymentSimulator/BankGateway?orderId=1` phải trả 404; `POST /Checkout/PlaceOrder` với `BankTransfer` phải báo lỗi cấu hình và không tạo Order/không trừ kho.
- Ở Development với VietQR chưa cấu hình: xác nhận `PaymentCallback` không còn là đường "thành công" duy nhất; nếu giữ simulator, sau callback order status phải được cập nhật qua service payment có transaction/idempotency.
- Kiểm tra `appsettings.json` mặc định không âm thầm route sang simulator khi thiếu config.

## Links
- Source flows: [[FLOW-PAYMENT-02_vietqr-bank-transfer-simulator]]
- Liên quan: [[ISSUE-PAYMENT-002_no-payment-state-status-conflation]], [[ISSUE-PAYMENT-008_unconfigured-methods-still-offered]]
- Tổng hợp: [[00-Audit-Dashboard]]

## Fix Verification
- **Status:** fixed (wave 2) · **fix commit:** `d554490` · **red commit:** `cc659da` · **branch:** `fix/payment-sim`
- **Files changed (summary):** `TaiNgheVN.Web/Controllers/CheckoutController.cs` (chặn fallback simulator ngoài Development, xử lý callback có kiểm soát), `TaiNgheVN.Web/Controllers/PaymentSimulatorController.cs` (gate theo environment), `TaiNgheVN.Web/Views/PaymentSimulator/BankGateway.cshtml`, `TaiNgheVN.Web/Views/Checkout/Success.cshtml`, `TaiNgheVN.Web/appsettings.json`, `TaiNgheVN.Tests/AuditFix_ISSUE_PAYMENT-001_Tests.cs` (mới).
- **Commands + raw result:**
  - Targeted `AuditFix_ISSUE_PAYMENT_001_Tests` → Total 8, Passed 8, Failed 0, Skipped 0.
  - Integrator wave 2 (seq 153, HEAD `277355a`): build succeeded 0 errors (1 warning CS8602 có sẵn), `Passed: 326, Failed: 0, Skipped: 0, Total: 326`; 12 migrations coherent.
- **Gate confirmations:** prover-payment PASS (seq 139) · critic-1 PASS (seq 141) · integrator-test wave 2 PASS (seq 153).
- **Aliases resolved:** none.

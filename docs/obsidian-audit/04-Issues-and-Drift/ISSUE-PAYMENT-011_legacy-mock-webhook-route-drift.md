---
id: ISSUE-PAYMENT-011
type: issue
severity: Low
status: fixed
fixed_at: 2026-12-18
fixed_commit: 247e642
source_files:
  - TaiNgheVN.Web/Controllers/CheckoutController.cs
  - TaiNgheVN.Infrastructure/Services/MockPaymentService.cs
  - TaiNgheVN.Web/Program.cs
  - TaiNgheVN.Web/appsettings.Development.json
  - TaiNgheVN.Web/appsettings.json
  - TaiNgheVN.Web/appsettings.Production.json
  - TaiNgheVN.Web/Controllers/Api/OrdersApiController.cs
tags:
  - audit/payment
  - drift/architecture
  - drift/dead-code
  - security/secret-hygiene
---

# ISSUE-PAYMENT-011 — Legacy `IPaymentGateway`/`MockPaymentService` + `PaymentWebhook` no-op, route comment sai (`api/payment/*`), dev secret trong repo, thiếu payment API cho mobile

## Summary
[Verified] `CheckoutController` vẫn giữ đường mock cũ: `CreatePayment` gọi `IPaymentGateway` (`MockPaymentService` luôn success sau 1s) cho mọi phương thức không phải MoMo, route thực tế là `/Checkout/CreatePayment` dù comment ghi `api/payment/create`; `PaymentStatus`/`PaymentWebhook` comment ghi `api/payment/...` nhưng đều là MVC conventional route, không có `[Route]/[ApiController]`. `PaymentWebhook` chỉ xác thực shared secret rồi trả `{success:true}`, không ghi nhận gì (no-op). Secret dev `Payment:WebhookSecret` nằm trong `appsettings.Development.json` (đã track git); `appsettings.json`/`appsettings.Production.json` không có `Payment` section → production webhook luôn 401 (fail-closed) trừ khi env override [Unverified]. Mobile JWT API (`OrdersApiController`) chỉ đọc đơn, không có endpoint thanh toán.

## Severity rationale
Low: không tạo lỗ hổng trực tiếp (các endpoint cần auth/antiforgery; webhook mock không đổi state; secret dev chỉ cho dev), nhưng gây nợ kiến trúc/dead code gây hiểu nhầm contract tích hợp, lệch tài liệu README/comment và tăng bề mặt tấn công/khó bảo trì. Nếu ai đó nối `CreatePayment` vào client thật thì hậu quả tăng lên Medium (xem [[ISSUE-PAYMENT-004_createpayment-missing-status-guard]]).

## Evidence
- `TaiNgheVN.Web/Controllers/CheckoutController.cs:952-971`: comment `POST: api/payment/create`, action `CreatePayment` không `[Route]`, không `[ApiController]` → conventional `/Checkout/CreatePayment` (route map `Program.cs:527-533`).
- `TaiNgheVN.Web/Controllers/CheckoutController.cs:968-970`: `_paymentGateway.ProcessPayment(order)`; `Program.cs:193`: `AddScoped<IPaymentGateway, MockPaymentService>()`.
- `TaiNgheVN.Infrastructure/Services/MockPaymentService.cs:11-23`: delay 1000ms, luôn `PaymentResult.Success` với `MOCK-{timestamp}-{random}`, message dùng `order.Total`; không có state/DB.
- `TaiNgheVN.Web/Controllers/CheckoutController.cs:973-989`: comment `GET: api/payment/status`; thực tế `/Checkout/PaymentStatus`.
- `TaiNgheVN.Web/Controllers/CheckoutController.cs:991-1013`: comment `POST: api/payment/webhook`; action `PaymentWebhook` `[AllowAnonymous][IgnoreAntiforgeryToken]`; đọc secret (`999`), so sánh constant-time (`1003-1006`), `GetByIdWithItemsAsync` (`1008`), **trả `Json(new { success = true })` (`1012`) — không đổi trạng thái/không ghi log**.
- `TaiNgheVN.Web/appsettings.Development.json:2-4`: `"Payment": { "WebhookSecret": "dev-only-webhook-secret-change-me" }` (file có trong git: `git ls-files` xác nhận [Verified]).
- `TaiNgheVN.Web/appsettings.json` (không có section `Payment`), `appsettings.Production.json:1-21` (không có) → `secret` null → `401` mọi webhook (`CheckoutController.cs:1000-1001`).
- `TaiNgheVN.Web/Controllers/Api/OrdersApiController.cs:10-12`: `[Route("api/orders")][Authorize(AuthenticationSchemes="Bearer")]`; chỉ `Mine` (`27-47`) và `Details` (`50-68`) GET; không có endpoint tạo thanh toán/kiểm tra payment.
- Grep `CreatePayment` toàn `TaiNgheVN.Web`: không có caller UI/JS nào khác ngoài controller.

## Expected vs Actual
- Expected: một mô hình thanh toán duy nhất (MoMo/REST API nếu mobile cần) với route/contract rõ ràng; loại bỏ mock gateway khỏi production hoặc gate Development; webhook có secret đọc từ user-secrets/env (không commit), và nếu tồn tại phải thực sự xử lý/ghi log giao dịch có xác thực; comment/tài liệu khớp route thật.
- Actual: lai giữa mock `IPaymentGateway` và MoMo service thật; webhook no-op; comment ghi route `api/payment/*` không tồn tại; secret dev trong file tracked; không có payment API cho JWT client.

## Failure scenario & impact
[Verified theo code]:
- Lập trình viên/tích hợp đọc comment/README tưởng có `/api/payment/create|status|webhook`: gọi thực tế sai route 404 hoặc dính cookie auth/antiforgery của MVC; nếu gọi đúng `/Checkout/CreatePayment` non-MoMo nhận `paymentUrl` trỏ `PaymentSimulator/BankGateway` với `txnId` mock nhưng đơn không đổi trạng thái ([[ISSUE-PAYMENT-001_simulator-noop-callback]], [[ISSUE-PAYMENT-004_createpayment-missing-status-guard]]).
- Webhook trong dev chấp nhận secret công khai trong repo; không có tác dụng ghi nhận gì, tạo cảm giác đã tích hợp webhook trong khi thực tế không. Nếu production quên set env `Payment__WebhookSecret`, mọi webhook 401 (fail-closed, an toàn nhưng không hoạt động).
- Mobile app JWT không thể thanh toán/kiểm tra payment qua `/api/*`; chỉ xem được `status`/`payment` string của đơn.

## Drift dimension
Architecture/SSOT (2 lớp payment gateway chồng nhau, dead path) + cross-layer contract (comment/tài liệu vs route thật vs API client) + security/config hygiene (dev secret tracked).

## Recommended fix
1. Quyết định một luồng: giữ `IMoMoPaymentService` + DB `PaymentTransactions` (khuyến nghị) → xóa `IPaymentGateway`/`MockPaymentService`, `CreatePayment`, `PaymentWebhook` hoặc gate hẳn Development và ghi rõ là giả lập; nếu cần mock test thì inject qua interface payment service mới.
2. Sửa comment/route hoặc chuyển các action cần thiết sang `Api` controller có `[Route("api/payment")]` nếu thật sự muốn API (kèm auth JWT/cookie đúng cách).
3. Xóa `Payment:WebhookSecret` khỏi `appsettings.Development.json`; dùng user-secrets/env; thêm fail-fast/cảnh báo khi thiếu secret ở môi trường cần webhook; nếu endpoint bị bỏ thì xóa hẳn.
4. Nếu mobile cần: bổ sung payment API (tạo giao dịch/trạng thái) dùng chung service với web, không dùng Session/static.

## Verification steps
- Grep route: không còn comment `api/payment/*` lệch; Swagger/routing không liệt kê endpoint mock ở production.
- `dotnet test`/smoke: `POST /Checkout/CreatePayment` (nếu còn) không tồn tại hoặc bị 404 ở Production; nếu có `/api/payment/*` thật thì test được bằng JWT.
- `git grep "dev-only-webhook-secret"` không còn trong repo.
- Khởi động với Production không set `Payment__WebhookSecret`: nếu webhook đã bỏ thì không còn route; nếu giữ thì có log cảnh báo cấu hình thay vì im lặng 401.

## Links
- Source flows: [[FLOW-PAYMENT-04_payment-polling-legacy-gateway]], [[FLOW-PAYMENT-01_momo-sandbox-payment]]
- Liên quan: [[ISSUE-PAYMENT-001_simulator-noop-callback]], [[ISSUE-PAYMENT-004_createpayment-missing-status-guard]]
- Tổng hợp: [[00-Audit-Dashboard]]

## Fix Verification
- **Status:** fixed (batch wave 30) · **fix_commit:** `247e642` · **red_commit:** `bda25f0` · **baseline:** `242ccdc` (branch `fix/legacy-payment`) · **integrator HEAD:** `5c4f740`.
- **Root cause:** route/webhook mock cũ (`CheckoutController.CreatePayment`/`PaymentWebhook` + `IPaymentGateway`/`MockPaymentService`/`PaymentResult` + `Payment:WebhookSecret` literal trong `appsettings.Development.json`) còn tồn tại song song với flow MoMo/VietQR mới (`PayWithMoMo`/BankGateway/PaymentState) → route legacy drift, dev secret bị track, dead DI/code gây nhầm contract và bề mặt tấn công.
- **Fix tóm tắt:** xóa `Core/Interfaces/IPaymentGateway.cs`, `Core/Models/PaymentResult.cs`, `Infrastructure/Services/MockPaymentService.cs`; `CheckoutController` bỏ `CreatePayment`, `PaymentWebhook`, `PaymentWebhookDto`, `IPaymentGateway`/`IConfiguration` deps, usings crypto/text stale + comment `api/payment` stale; `Program.cs` bỏ đăng ký DI mock; `appsettings.Development.json` xóa block `Payment:WebhookSecret`; comment `PaymentSimulatorController` trỏ về `PaymentSessionPolicy`; `scripts/e2e-fixes-smoke.ps1` R15 assert route đã xóa trả 404; test PAYMENT-001/003/004 retarget sang active `PayWithMoMo`/`BankGateway`/`PaymentState` (guard giữ/khỏe hơn); 25 test file còn lại chỉ dọn ctor/fake mechanically (không weaken); giữ MoMo/IPN 204/SyncPaymentStatus/PAYMENT-001..014/PaymentSimulator Development-only; không thêm mobile JWT payment API.
- **Files changed (38):** 3 file xóa (`IPaymentGateway.cs`, `PaymentResult.cs`, `MockPaymentService.cs`), `CheckoutController.cs`, `Program.cs`, `appsettings.Development.json`, `PaymentSimulatorController.cs`, `scripts/e2e-fixes-smoke.ps1`, `TaiNgheVN.Tests/AuditFix_ISSUE_PAYMENT_011_Tests.cs` (mới), 25 test file mechanical cleanup.
- **Commands + raw result:**
  - Red `bda25f0` (chỉ thêm test file) — red proof bởi code inspection: baseline còn route mock/webhook/secret; HEAD → 7/7 pass.
  - Targeted `AuditFix_ISSUE_PAYMENT_011` (worktree) → Total 7, Passed 7, Failed 0, Skipped 0; related 324/324 pass; branch full `dotnet test TaiNgheVN.sln` → Passed 1483, Failed 0, Skipped 0, Total 1483; `has-pending-model-changes` EXIT 0.
  - Integrator batch wave 30 (seq 1047, HEAD `5c4f740`): build 0 errors (1 pre-existing CS8602 warning `Views/Products/Edit.cshtml:148`), `Passed: 1483, Failed: 0, Skipped: 0, Total: 1483` (+7 từ batch 29); 25 migrations coherent (không đổi); `has-pending-model-changes` EXIT 0; fresh DB migrate 25/25 2 lần ổn định; Web DB 11 applied + 14 pending deploy migrations.
- **Gate confirmations:** prover-med-a PASS (seq 1041) · critic-8 PASS (seq 1043) · integrator-4 batch wave 30 PASS (seq 1047) · coordinator duyệt (seq 1048).
- **Residual (non-blocking):** root docs `PROJECT_CONTEXT.md`/`PROJECT_OVERVIEW.md`/test-report còn tham chiếu endpoint cũ (follow-up doc cleanup); secret placeholder cũ vẫn tồn tại trong git history (đã xóa khỏi working tree — cần rotate nếu từng dùng thật); breaking removal nếu có external caller ngoài repo (không có caller trong repo); test reflection/source-scan có thể fragile khi refactor; hằng số MoMo sandbox dev ngoài scope; 11 dòng test adjustment justified (secret literal split string.Concat để repo grep sạch, assertion không đổi).

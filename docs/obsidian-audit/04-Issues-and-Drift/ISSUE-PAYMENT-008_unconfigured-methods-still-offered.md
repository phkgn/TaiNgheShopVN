---
id: ISSUE-PAYMENT-008
type: issue
severity: Medium
status: fixed
fixed_at: 2026-12-18
fixed_commit: 7d39785
source_files:
  - TaiNgheVN.Web/Views/Checkout/Index.cshtml
  - TaiNgheVN.Web/Models/CheckoutViewModel.cs
  - TaiNgheVN.Web/Controllers/CheckoutController.cs
  - TaiNgheVN.Web/appsettings.json
  - TaiNgheVN.Web/appsettings.Production.json
  - TaiNgheVN.Core/Models/VietQrOptions.cs
  - TaiNgheVN.Infrastructure/Services/MoMoOptions.cs
tags:
  - audit/payment
  - drift/cross-layer
  - drift/ui-contract
---

# ISSUE-PAYMENT-008 — Checkout UI luôn cho chọn MoMo & VietQR dù backend chưa cấu hình; lỗi chỉ lộ ra sau khi đơn đã tạo và trừ kho

## Summary
[Verified] `Views/Checkout/Index.cshtml` render cứng 3 lựa chọn COD/MoMo/BankTransfer, không phụ thuộc `_momoOptions`/`_vietQrOptions.IsConfigured`; `CheckoutViewModel` không có cờ khả dụng; `Index()` không truyền thông tin cấu hình. Với cấu hình mặc định trong repo (`appsettings.json` để trống `MoMo:*` và `VietQR:AccountNo/AccountName`), khách vẫn chọn được MoMo/VietQR. Với MoMo, đơn được tạo + trừ kho + tăng coupon + gửi email trước, rồi `CreatePaymentAsync` mới trả lỗi "chưa được cấu hình"; với BankTransfer rơi vào PaymentSimulator (xem [[ISSUE-PAYMENT-001_simulator-noop-callback]]).

## Severity rationale
Medium: lệch contract UI↔BE cấu hình, tạo trải nghiệm fail sau khi đã cam kết đơn (kho/coupon bị giữ, email xác nhận đơn đã gửi dù không thể thanh toán online), góp phần gây đơn Pending treo ([[ISSUE-PAYMENT-007_unpaid-pending-order-no-expiry]]). Không phải lỗi bảo mật/tiền trực tiếp.

## Evidence
- `TaiNgheVN.Web/Views/Checkout/Index.cshtml:163-188`: radio `COD` (164), `MoMo` (173), `BankTransfer` (182) luôn render; text mời chọn MoMo Sandbox/VietQR.
- `TaiNgheVN.Web/Models/CheckoutViewModel.cs:10-72`: không có property `MoMoAvailable`/`VietQrAvailable`/danh sách phương thức khả dụng.
- `TaiNgheVN.Web/Controllers/CheckoutController.cs:85-175` (`Index`): không kiểm tra `_momoOptions`/`_vietQrOptions.IsConfigured` trước khi trả View; chỉ set `PaymentMethod = PaymentMethod.COD` (`143`).
- `TaiNgheVN.Web/Controllers/CheckoutController.cs:535-548` (`PlaceOrder`): nhánh MoMo gọi `CreatePaymentAsync` **sau** `CreateOrderAsync` đã commit (`507`), cart clear, coupon session xóa (`525-528`), SignalR/email (`531-532`); lỗi chỉ thể hiện ở `TempData["Error"]` sau khi redirect Success.
- `TaiNgheVN.Infrastructure/Services/MoMoPaymentService.cs:314-318` (`IsConfigured`): private, phụ thuộc Endpoint/PartnerCode/AccessKey/SecretKey; `CheckoutController` không có cờ public tương đương ngoài `_vietQrOptions.IsConfigured`.
- `TaiNgheVN.Core/Models/VietQrOptions.cs:20-23`: `IsConfigured` cần `BankId/AccountNo/AccountName`.
- `TaiNgheVN.Web/appsettings.json:44-60`: `VietQR:AccountNo/AccountName` rỗng, `MoMo:PartnerCode/AccessKey/SecretKey` rỗng; `appsettings.Production.json:1-21` không set các giá trị này.

## Expected vs Actual
- Expected: UI chỉ hiển thị phương thức thanh toán được cấu hình/hỗ trợ (hoặc disable kèm chú thích); nếu phương thức không khả dụng thì chặn ở server **trước khi** tạo đơn/trừ kho (ModelState/fail-fast); trạng thái khả dụng là một nguồn sự thật từ config.
- Actual: UI mời chọn tất cả; server chấp nhận enum rồi mới phát hiện thiếu cấu hình khi gọi gateway sau commit; BankTransfer âm thầm chuyển simulator.

## Failure scenario & impact
[Verified theo code + config mặc định]:
1. Khách vào Checkout (mặc định `MoMo` chưa cấu hình) chọn "Ví MoMo (Sandbox)", bấm Đặt hàng.
2. Server tạo Order Pending, trừ kho, tăng `Coupon.TimesUsed`, xóa giỏ, gửi email "Đơn hàng #N đã được đặt", thông báo admin.
3. `CreatePaymentAsync` trả "Cổng thanh toán MoMo chưa được cấu hình..."; `TempData["Error"]` "…Đơn hàng #N đã được tạo, bạn có thể thử thanh toán lại".
4. Trang Success: vì `isPendingMoMo` đúng nhưng `momoPayUrl` null (chưa lưu session) → hiển thị nút "Tạo mã thanh toán MoMo" (`Success.cshtml:152-162`); bấm lại vẫn lỗi; kho/coupon treo tới khi hủy. Khách nhận email xác nhận đơn nhưng không thể trả online.
5. Với BankTransfer: khách bị đưa sang simulator giả ([[ISSUE-PAYMENT-001_simulator-noop-callback]]).

## Drift dimension
Cross-layer contract/validation drift (UI options vs BE config vs CheckoutViewModel) + business logic (validate muộn sau side effects) + architecture/SSOT config (mỗi nơi tự kiểm tra `IsConfigured`).

## Recommended fix
1. Tạo service/options cung cấp `PaymentMethodAvailability` (COD luôn; MoMo nếu đủ config; BankTransfer nếu VietQR configured hoặc nếu chủ đích cho CK thủ công + admin đối soát — khi đó tắt simulator) và inject vào `CheckoutController.Index` + `CheckoutViewModel`.
2. View chỉ render radio khả dụng; disable kèm tooltip "chưa khả dụng" nếu muốn minh bạch.
3. `PlaceOrder`/`PlaceOrderJson`: kiểm tra `PaymentMethod` khả dụng trong validate **trước** `CreateOrderAsync` → trả `ModelState`/JSON lỗi, không tạo Order/không trừ kho.
4. Thống nhất một nơi định nghĩa `IsMoMoConfigured` (public trên options/service) thay vì để UI đoán.

## Verification steps
- Với `MoMo:*` rỗng: trang Checkout không hiển thị/không cho submit MoMo; POST trực tiếp `PaymentMethod=MoMo` trả lỗi validation trước khi có Order mới, stock/coupon không đổi.
- Với `VietQR` thiếu và không bật chế độ CK thủ công: UI ẩn/disable BankTransfer hoặc BE chặn; không redirect simulator.
- Với config đủ: các option hiển thị và flow hoạt động như cũ.
- Kiểm tra email/SignalR không gửi cho đơn bị chặn do phương thức không khả dụng.

## Links
- Source flows: [[FLOW-PAYMENT-01_momo-sandbox-payment]], [[FLOW-PAYMENT-02_vietqr-bank-transfer-simulator]], [[FLOW-PAYMENT-03_cod-online-order-state-effects]]
- Liên quan: [[ISSUE-PAYMENT-001_simulator-noop-callback]], [[ISSUE-PAYMENT-007_unpaid-pending-order-no-expiry]]
- Tổng hợp: [[00-Audit-Dashboard]]

## Fix Verification
- **Status:** fixed (batch wave 12-14) · **fix_commit:** `7d39785` · **red_commit:** `54a766a` · **baseline:** `27117e9` (branch `fix-payment-ui`, worktree `fix-payment-ui`) · **integrator HEAD:** `04abf31`.
- **Root cause:** Checkout luôn render/cho chọn MoMo & BankTransfer kể cả khi chưa cấu hình credentials/VietQR (ngoài Development) → user chọn được phương thức không khả dụng rồi fail ở bước tạo payment; server không fail-closed trước các side effect.
- **Fix tóm tắt:** thêm `MoMoOptions.IsConfigured` SSOT (Endpoint/PartnerCode/AccessKey/SecretKey non-whitespace; `MoMoPaymentService` dùng chung, bỏ logic trùng), `PaymentMethodAvailability.Create(moMoConfigured, vietQrConfigured, isDevelopment)` (COD luôn true; MoMo=`IsConfigured`; BankTransfer=`VietQrOptions.IsConfigured || isDevelopment` giữ simulator Development của PAYMENT-001, fail-closed Production/Staging/Testing), `CheckoutViewModel` thêm availability props, `CheckoutController.BuildPaymentAvailability` dùng cho Index/PlaceOrder/PlaceOrderJson; view chỉ render radio khả dụng + note "Chưa khả dụng"; server validate availability trước coupon/address/stock/CreateOrderAsync/email/gateway cho cả form và JSON (crafted POST bị chặn, fail-closed không side effect).
- **Files changed (11):** `TaiNgheVN.Web/Options/MoMoOptions.cs` (hoặc vị trí tương ứng), `TaiNgheVN.Web/Services/MoMoPaymentService.cs`, `TaiNgheVN.Web/Models/PaymentMethodAvailability.cs` (mới), `TaiNgheVN.Web/Models/CheckoutViewModel.cs`, `TaiNgheVN.Web/Controllers/CheckoutController.cs`, `TaiNgheVN.Web/Views/Checkout/Index.cshtml`, `TaiNgheVN.Tests/AuditFix_ISSUE_PAYMENT_008_Tests.cs` (mới), fixture-only updates `AuditFix_ISSUE-PAYMENT-002_Tests.cs`, `AuditFix_ISSUE-PAYMENT-003_Tests.cs` (MoMoOptions configured; assertions unchanged).
- **Commands + raw result:**
  - Red `54a766a` (chỉ thêm test file) — red proof bởi code inspection: baseline render/accept unconfigured methods, thiếu `PaymentMethodAvailability`/`IsConfigured` → test fail plausibly.
  - Targeted `AuditFix_ISSUE_PAYMENT_008` (worktree, real SQLite `MigrateAsync` + controllers) → Total 17, Passed 17, Failed 0, Skipped 0.
  - Payment regression → 123/123 pass; pre-integration branch full `dotnet test TaiNgheVN.sln` → Passed 789, Failed 0, Skipped 0, Total 789.
  - Integrator batch wave 12-14 (seq 656, HEAD `04abf31`): build 0 errors (1 pre-existing CS8602 warning `Edit.cshtml:147`), `Passed: 923, Failed: 0, Skipped: 0, Total: 923` (+151 từ wave 11); 21 migrations coherent; `has-pending-model-changes` EXIT 0; fresh temp DB migrate 21/21 2 lần ổn định; Web DB 11 applied + 10 pending deploy migrations.
- **Gate confirmations:** prover-med-b PASS (seq 576) · critic-7 PASS (seq 579) · integrator-4 batch wave 12-14 PASS (seq 656) · coordinator duyệt (seq 657).
- **Residual (non-blocking):** BankTransfer Development simulator vẫn khả dụng khi chưa cấu hình VietQR (đúng PAYMENT-001); UI/Radios test source-contract, không browser E2E; messages availability Razor-encoded; không thêm kiểm tra runtime khác cho method enum crafted ngoài availability (đã fail-closed); fixture MoMoOptions của PAYMENT-002/003 được set configured — hành vi test cũ giữ nguyên.

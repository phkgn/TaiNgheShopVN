---
id: ISSUE-PAYMENT-008
type: issue
severity: Medium
status: open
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

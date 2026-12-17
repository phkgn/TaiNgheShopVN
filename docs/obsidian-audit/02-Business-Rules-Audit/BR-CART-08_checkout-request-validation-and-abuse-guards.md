---
id: BR-CART-08
type: business-rule
severity: Medium
status: audited
source_files:
  - TaiNgheVN.Web/Program.cs
  - TaiNgheVN.Web/Controllers/CheckoutController.cs
  - TaiNgheVN.Web/Controllers/CartController.cs
  - TaiNgheVN.Web/Controllers/AddressesController.cs
  - TaiNgheVN.Web/Views/Checkout/Index.cshtml
  - TaiNgheVN.Web/Models/CheckoutViewModel.cs
tags:
  - audit/cart
  - audit/cart/security
  - dimension/security
  - dimension/cross-layer
---

# BR-CART-08 — Bảo vệ request checkout/cart: CSRF, rate limit, idempotency key, validate thanh toán và parity form/JSON

## Rule statement
- Mọi POST thay đổi state ở Cart/Addresses/Checkout phải có antiforgery token; ngoại lệ duy nhất là webhook server-to-server có cơ chế ký/secret riêng (`MoMoIpn`, `PaymentWebhook`).
- Các action đặt hàng/thanh toán lại phải chịu rate limit `checkout` (15 req/phút/IP); login/register chịu `auth` (10 req/phút/IP); rate limit phải dựa trên IP client không giả mạo được.
- Double-submit checkout phải được chặn tối thiểu bằng in-flight lock + idempotency key; `PaymentMethod` phải là enum hợp lệ; `PlaceOrder` và `PlaceOrderJson` phải có cùng bộ điều kiện/validate.
- Validate FE (pattern/JS) không được mâu thuẫn với rule server (VnPhone, required, length).

## Source of truth
- `Program.cs:62-109` rate limiter global/auth/checkout; `:51-56` `ForwardedHeadersOptions` clear KnownNetworks/KnownProxies; `:387` UseForwardedHeaders; `:501` UseRateLimiter.
- `CheckoutController.cs:343,690,1024,1234` `[ValidateAntiForgeryToken, EnableRateLimiting("checkout")]`; `:768-771,994-997` webhook `[AllowAnonymous][IgnoreAntiforgeryToken]`; `:406-415` validate enum PaymentMethod; `:496-515,1127-1143` in-flight lock; `:356-363,1032-1038` idempotency cache.
- `CartController.cs` mọi POST có `[HttpPost, ValidateAntiForgeryToken]`; `AddressesController.cs:33,72,97,110` tương tự.

## Cross-layer matrix [UI | FE | API | BE | DB]
| Layer | Evidence | Verdict |
| :--- | :--- | :--- |
| UI | `Checkout/Index.cshtml:48-50` form có `@Html.AntiForgeryToken`, hidden `idempotencyKey`; radio `PaymentMethod` values COD/MoMo/BankTransfer (`:163-188`) | [Verified] khớp enum |
| FE | `Checkout/Index.cshtml:261,352` lấy token từ hidden input gửi header `RequestVerificationToken` cho ApplyCouponJson; `:367` sinh `crypto.randomUUID()`; `:370-387` disable nút sau khi form hợp lệ | [Verified] FE gửi token đúng cho form/JSON fetch; riêng `PlaceOrderJson` không có caller |
| API | `PlaceOrderJson` `[FromBody]` + `[ValidateAntiForgeryToken]` (`:1024-1025`): muốn gọi phải có cookie + token header — không có code FE/JS nào gửi (`grep` toàn repo chỉ thấy định nghĩa) | [Verified] endpoint mồ côi + trùng logic → [[ISSUE-CART-010_placeorderjson-unused-duplicate-validation-drift]] |
| BE | 16/16 POST của Cart, 4/4 của Addresses, 6/6 của Checkout (trừ 2 webhook có chủ đích) có ValidateAntiForgeryToken. `PaymentMethod` check `Enum.IsDefined` (`:406-415`) và JSON `TryParse + IsDefined` (`:1068`). `ClientIp` lấy `Connection.RemoteIpAddress` (`Program.cs:74-75`) sau `UseForwardedHeaders` | [Verified] CSRF ổn; IP rate limit bị bypass bằng X-Forwarded-For → [[ISSUE-CART-009_rate-limit-ip-spoof-via-trusted-xff]] |
| DB | Không lưu idempotency key trong DB; cache ở Session + static `ConcurrentDictionary` trong process (`CheckoutController.cs:180,509-510,1034-1037,1128-1138`) | [Verified] không bền, không đa-instance; đã được ghi nhận ở phạm vi ORDER |

## Consistency verdict
**CSRF/antiforgery: đạt [Verified]** — không tìm thấy POST thiếu token trong phạm vi cart/address/checkout; webhook loại trừ có chủ đích.

**Rate limit: có lỗ hổng tin cậy IP [Verified theo config]** — `KnownNetworks`/`KnownProxies` bị clear nên `UseForwardedHeaders` chấp nhận `X-Forwarded-For` từ mọi client; mỗi giá trị XFF tạo partition rate limit mới → vô hiệu hoá giới hạn `checkout` 15/phút và `auth` 10/phút → [[ISSUE-CART-009_rate-limit-ip-spoof-via-trusted-xff]]. (Chồng lấn phạm vi AUTH; giữ ở đây vì ảnh hưởng trực tiếp checkout anti-abuse.)

**Parity form/JSON & FE/BE: chưa đạt** — `PlaceOrderJson` mồ côi và thiếu validate length địa giới/Detail → [[ISSUE-CART-010_placeorderjson-unused-duplicate-validation-drift]]; FE `pattern` điện thoại chặt hơn server → [[ISSUE-CART-012_fe-phone-pattern-blocks-formatted-phone-accepted-by-be]].

## Gaps / edge cases
- [Verified] `InFlightOrders` (static) chỉ chặn theo `(userId, idempotencyKey)` khi key không rỗng; nhiều instance/restart không chia sẻ — đã thuộc ISSUE-ORDER-003, không tạo trùng.
- [Verified] `PlaceOrder` không bắt buộc `idempotencyKey` (tham số optional `string? = null`), client gửi thiếu key vẫn tạo đơn bình thường.
- [Verified] Rate limit `checkout` áp cho `PlaceOrder`, `PlaceOrderJson`, `PayWithMoMo`, `ConfirmBankTransferNotice`; **không** áp cho `SummaryJson`/`CreatePayment`/`PaymentStatus`; global 200/phút/IP vẫn bảo vệ thô.
- [Verified] `PaymentWebhook`/`MoMoIpn` không CSRF nhưng xác thực bằng shared secret constant-time (`:999-1006`) / chữ ký MoMo (`:727,773`).
- [Unverified/Assumed] Chưa có test tích hợp kiểm tra rate limit thực tế với XFF; cần verify bằng curl/Playwright theo steps của ISSUE-CART-009.

## Linked issues
- [[ISSUE-CART-006_address-phone-unvalidated-checkout-reinject-bypasses-vnphone]]
- [[ISSUE-CART-009_rate-limit-ip-spoof-via-trusted-xff]]
- [[ISSUE-CART-010_placeorderjson-unused-duplicate-validation-drift]]
- [[ISSUE-CART-012_fe-phone-pattern-blocks-formatted-phone-accepted-by-be]]

## Evidence
- `Program.cs:51-56,62-109,387,501`; `CheckoutController.cs:180,343-363,406-415,496-515,690,768-771,994-1006,1023-1069,1127-1143,1234`; `CartController.cs` toàn bộ attribute POST; `AddressesController.cs:33,72,97,110`; `Views/Checkout/Index.cshtml:48-50,149,163-188,248-259,261,352,367-387`.

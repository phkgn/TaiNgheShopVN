---
id: BR-AUTH-07
type: business-rule
severity: High
status: audited
source_files:
  - TaiNgheVN.Web/Controllers/AccountController.cs
  - TaiNgheVN.Web/Controllers/CheckoutController.cs
  - TaiNgheVN.Web/Controllers/WishlistController.cs
  - TaiNgheVN.Web/Controllers/CompareController.cs
  - TaiNgheVN.Web/Services/ControllerUrlHelpers.cs
  - TaiNgheVN.Web/Program.cs
  - TaiNgheVN.Infrastructure/Services/MoMoPaymentService.cs
tags:
  - audit/auth
  - audit/auth/csrf
---

# BR-AUTH-07 — CSRF/Antiforgery & chống Open Redirect

## Rule statement
Mọi POST/PUT/DELETE dạng form/AJAX dùng cookie auth phải có `[ValidateAntiForgeryToken]` (hoặc token hợp lệ
trong header `RequestVerificationToken`); chỉ webhook server-to-server được miễn antiforgery và phải xác thực
chữ ký/secret constant-time. Mọi redirect từ input người dùng phải qua `Url.IsLocalUrl` hoặc helper same-host.

## Source of truth
- Quét toàn bộ `[HttpPost]` trong `Controllers/*.cs`, `Controllers/Api/*.cs`, `Areas/Admin/Controllers/*.cs`:
  chỉ 3 ngoại lệ không có `ValidateAntiForgeryToken`: `CheckoutController.cs:768-771` (`MoMoIpn`),
  `:994-997` (`PaymentWebhook`) và `AuthApiController.cs:28` (API JSON, không cookie).
- Cookie: `Program.cs:146,219` `SameSite=Lax`; `HttpOnly=true`; `SecurePolicy=Always` ngoài Development (`:147-149,220-222`).

## Cross-layer matrix [UI | FE | API | BE | DB]
| Layer | Evidence | Verdict |
| :--- | :--- | :--- |
| UI | Mọi form POST trong Views/Admin Views có `@Html.AntiForgeryToken()` (quét `Views/**/*.cshtml`, `Areas/Admin/Views/**/*.cshtml`); token ẩn toàn cục `_Layout.cshtml:70`, `_AdminLayout.cshtml:28` | [Verified] khớp |
| FE | AJAX gửi header `RequestVerificationToken` lấy từ hidden input: `Cart/Index.cshtml:222-225`, `Checkout/Index.cshtml:261,352`, `Wishlist/Index.cshtml:62`, `_AdminLayout.cshtml:273-284`, `site.js`, `Dashboard/Index.cshtml:489-493` | [Verified] khớp |
| API | `/api/auth/token` JSON, không dùng cookie → không cần antiforgery; `/api/orders` Bearer | [Verified] ổn |
| BE | Ngoại lệ webhook: MoMo `VerifyCallbackSignature` HMAC + `FixedTimeEquals` + kiểm tra `PartnerCode` (`MoMoPaymentService.cs:216-244`), gọi tại `CheckoutController.cs:773,727`; `PaymentWebhook` so sánh secret constant-time (`CheckoutController.cs:997-1006`) và chỉ ack (không đổi trạng thái) | [Verified] ổn |
| DB | Không có bảng/trạng thái nào bị thay đổi bởi webhook chưa ký (MoMo chỉ confirm khi chữ ký hợp lệ) | [Verified] ổn |

## Open redirect
- `Url.IsLocalUrl` được kiểm tra trước mọi `Redirect(returnUrl)`/`RedirectToAction` từ input: `AccountController.cs:87-88,160-161,235-236,301-302,698-699,715-716`; `WishlistController.cs:67-68`.
- `CompareController.cs:216-217` dùng `SafeRedirectBack` (`ControllerUrlHelpers.cs:12-36`); `PaymentSimulatorController.cs:36-39` dùng `SafeLocalReturnUrl` (`ControllerUrlHelpers.cs:42-55`) + so prefix `PaymentCallback`.
- `AccountController.cs:776-787` — mọi redirect là action nội bộ cố định. **Không tìm thấy open redirect đã xác minh.**

## Consistency verdict
**Tốt.** Phủ antiforgery toàn bộ POST MVC (đã quét tĩnh), ngoại lệ webhook có chữ ký/secret constant-time và
không thay đổi trạng thái; không có open redirect.

## Gaps / edge cases
- [Verified] `MoMoReturn` (`CheckoutController.cs:723-765`) là GET nhưng có side-effect (chuyển `Pending → Confirmed`) —
  được bảo vệ bằng verify chữ ký HMAC, không cần antiforgery; chấp nhận được nhưng GET có side-effect là mùi thiết kế.
- [Verified] `AuthApiController` không có antiforgery nhưng không dùng cookie; nếu sau này thêm cookie auth cho API phải rà lại.
- [Unverified/Assumed] `TempData` cookie được DataProtection bảo vệ (keys persist qua `DataProtection:KeysPath`, `Program.cs:41-48`).

## Linked issues
- Không có issue AUTH (CSRF/open-redirect nhất quán).

## Evidence
- Quét `[HttpPost]` trên toàn bộ controllers; `CheckoutController.cs:723-771,991-1013`; `MoMoPaymentService.cs:216-244`; `ControllerUrlHelpers.cs:12-55`; `Program.cs:146-149,219-222`.

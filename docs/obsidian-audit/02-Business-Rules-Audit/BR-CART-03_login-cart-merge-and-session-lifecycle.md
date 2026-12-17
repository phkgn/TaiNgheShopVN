---
id: BR-CART-03
type: business-rule
severity: High
status: audited
source_files:
  - TaiNgheVN.Web/Controllers/AccountController.cs
  - TaiNgheVN.Web/Services/DbCartService.cs
  - TaiNgheVN.Web/Controllers/CartController.cs
  - TaiNgheVN.Web/Controllers/CheckoutController.cs
tags:
  - audit/cart
  - audit/cart/session-sync
  - dimension/state-sync
  - dimension/edge-cases
---

# BR-CART-03 — Merge giỏ khách vào DB cart khi đăng nhập và cô lập Session khi đăng xuất

## Rule statement
- Khi khách (anonymous) đăng nhập/đăng ký thành công bằng **bất kỳ đường nào** (password, 2FA, recovery code, external OAuth, register auto-sign-in), giỏ Session `ShoppingCart` phải được merge vào `UserCart` của user rồi **xoá khỏi Session**.
- Chỉ merge dòng còn hợp lệ (quantity > 0, product tồn tại, variant hợp lệ; sản phẩm có variant phải có variantId); dòng trùng `(ProductId, VariantId)` cộng dồn quantity an toàn.
- Khi đăng xuất, mọi state gắn với tài khoản trong Session (giỏ, `CouponCode/CouponDiscount/CouponMaxDiscount`, key idempotency…) không được rò rỉ sang khách/người dùng kế tiếp trên cùng trình duyệt.

## Source of truth
- `DbCartService.cs:96-169` — `MergeSessionCartIntoDb` (lọc dòng hợp lệ `116-136`, merge/cộng dồn `144-162`, `Session.Remove(SessionCartKey)` `168`).
- `AccountController.cs:84,158,232,297,696,713` — 6 call site merge sau đăng nhập (password, external, register, 2FA, recovery).
- `AccountController.cs:333-340` — `Logout` chỉ gọi `_signInManager.SignOutAsync()`, không dọn Session.

## Cross-layer matrix [UI | FE | API | BE | DB]
| Layer | Evidence | Verdict |
| :--- | :--- | :--- |
| UI | `Views/Account/Login.cshtml` / external buttons / Register dùng form post chuẩn; sau login redirect `returnUrl` hoặc `/Products` | [Verified] UI không gọi merge riêng |
| FE | Không có JS merge; giỏ khách nằm ở server Session (`CartController.cs:28-30`) | [Verified] |
| API | `/api/auth/token` (JWT) không dùng cart MVC; không có merge cho mobile | [Verified] ngoài phạm vi web cart |
| BE | `AccountController` gọi `_cartService.MergeSessionCartIntoDb()` **ngay trong request đăng nhập**, sau `SignInAsync`/`PasswordSignInAsync`. `DbCartService.GetUserId()` đọc `Http.User` claim (`DbCartService.cs:31-36,98-99`) — `Http.User` là principal của đầu request (AuthenticationMiddleware), `SignInAsync` chỉ ghi cookie, không thay `HttpContext.User` trong cùng request | [Verified theo code + pipeline ASP.NET Core] → merge early-return vì `userId` null → [[ISSUE-CART-001_login-merge-noop-http-user-anonymous]] |
| DB | Unique `UserCart.UserId`; `AddItem` cộng dồn bằng `SafeAdd` nhưng merge không so tồn kho (`DbCartService.cs:144-162`) | [Verified] → [[ISSUE-CART-003_merge-ignores-stock-cap]] |

## Consistency verdict
**Không đạt.** Toàn bộ 6 call site merge nằm trong cùng request đăng nhập nên `GetUserId()` trả `null` ở đầu `MergeSessionCartIntoDb` (`DbCartService.cs:98-99`) → session cart không được merge và không bị xoá. Ở request kế tiếp user đã authenticated nên `GetCart()` chỉ đọc DB cart (rỗng) → **mất giỏ khách vừa thêm**. Hơn nữa, vì session không bị xoá, `Logout` không dọn Session khiến coupon (và session cart nếu merge lỗi) còn lại trên trình duyệt dùng chung → [[ISSUE-CART-002_logout-retains-session-cart-and-coupon]].

Không có test nào bao phủ luồng login→merge: `ProductionHardeningTests.cs` chỉ test `DbCartService` trực tiếp với principal đã dựng sẵn (`MakePrincipal`, dòng 107-117, 137).

## Gaps / edge cases
- [Verified] Merge lọc sản phẩm có variant nhưng `variantId=0` (`DbCartService.cs:131-134`) và variant không thuộc product (`127-130`) → tốt.
- [Verified] Merge không kiểm tra `Product.Stock`/`variant.Stock` và không kiểm tra giá > 0; session cart có thể chứa quantity vượt tồn kho hiện tại (tồn kho giảm sau lúc add) → [[ISSUE-CART-003_merge-ignores-stock-cap]].
- [Verified] `Logout` không gọi `_cartService.ClearCart()` và không `Session.Clear()`; `CouponCode` còn được `CheckoutController` đọc lại (`CheckoutController.cs:419-420,1077`) → [[ISSUE-CART-002_logout-retains-session-cart-and-coupon]].
- [Verified] 2FA login (legacy) không có rate limit riêng trên POST `LoginWith2fa` (`AccountController.cs:679-680` chỉ `[HttpPost, ValidateAntiForgeryToken]`) — ghi nhận cho phạm vi AUTH, không tạo issue CART.
- [Unverified/Assumed] Chưa chạy integration test cookie/session thật để xác nhận `HttpContext.User` vẫn anonymous trong request login; verification steps nằm trong ISSUE-CART-001.

## Linked issues
- [[ISSUE-CART-001_login-merge-noop-http-user-anonymous]]
- [[ISSUE-CART-002_logout-retains-session-cart-and-coupon]]
- [[ISSUE-CART-003_merge-ignores-stock-cap]]
- [[BR-CART-07_checkout-entry-preconditions]]

## Evidence
- `AccountController.cs:78-89,153-162,231-232,294-297,333-340,693-716`; `DbCartService.cs:31-36,91-169`; `Program.cs:503,523`; `CheckoutController.cs:419-420,1077`; `ProductionHardeningTests.cs:107-117,124-148`.

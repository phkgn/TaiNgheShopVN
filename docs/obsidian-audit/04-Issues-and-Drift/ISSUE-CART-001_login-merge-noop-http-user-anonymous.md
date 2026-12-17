---
id: ISSUE-CART-001
type: issue
severity: High
status: open
source_files:
  - TaiNgheVN.Web/Controllers/AccountController.cs
  - TaiNgheVN.Web/Services/DbCartService.cs
  - TaiNgheVN.Web/Controllers/CartController.cs
  - TaiNgheVN.Web/Controllers/CheckoutController.cs
  - TaiNgheVN.Core/Interfaces/ICartService.cs
tags:
  - audit/cart
  - audit/issue
  - dimension/state-sync
  - dimension/business-logic
  - dimension/edge-cases
---

# ISSUE-CART-001 — `MergeSessionCartIntoDb()` chạy khi `HttpContext.User` còn anonymous nên giỏ khách bị mất sau đăng nhập

## Summary
Tất cả 6 call site merge giỏ Session → DB nằm **trong cùng request đăng nhập** (`AccountController.cs:84,158,232,297,696,713`), ngay sau `SignInManager.PasswordSignInAsync`/`SignInAsync`/`ExternalLoginSignInAsync`/`TwoFactor*SignInAsync`. `SignInManager` chỉ ghi cookie xác thực; `HttpContext.User` của request hiện tại vẫn là principal anonymous do `AuthenticationMiddleware` set ở đầu request. `DbCartService.GetUserId()` đọc `Http.User.FindFirstValue(ClaimTypes.NameIdentifier)` (`DbCartService.cs:33-36`) nên trả `null` → `MergeSessionCartIntoDb` return sớm tại `DbCartService.cs:98-99`; session cart không được merge và cũng không bị xoá. Request kế tiếp user đã authenticated, `DbCartService.GetCart()` chỉ đọc DB cart (rỗng) → giỏ khách vừa thêm biến mất khỏi UI; session cart vẫn nằm trong Session đến khi logout/hết hạn.

## Severity rationale
High: phá vỡ luồng mua hàng chính (khách thêm hàng → đăng nhập để checkout → giỏ rỗng, phải thêm lại). Xảy ra trên **mọi** đường đăng nhập (password, 2FA, recovery code, Google/Facebook, register auto-sign-in) và không có test bao phủ. Không gây mất dữ liệu DB/tiền nhưng trực tiếp làm rơi conversion và gây trạng thái giỏ ảo (tái xuất hiện sau logout — xem ISSUE-CART-002).

## Evidence (`[Verified]` theo code trace + pipeline ASP.NET Core)
- `AccountController.cs:78-89` — `PasswordSignInAsync` → `_cartService.MergeSessionCartIntoDb()` trong cùng action POST `/Account/Login`.
- `AccountController.cs:153-162,231-232,294-297,696-716` — external/register/2FA/recovery đều gọi merge ngay sau sign-in.
- `DbCartService.cs:31-36` — `IsAuthenticated`/`GetUserId()` dựa vào `Http.User` claims.
- `DbCartService.cs:96-99` — `var userId = GetUserId(); if (string.IsNullOrEmpty(userId)) return;`.
- `Program.cs:503` — `app.UseAuthentication()` set `HttpContext.User` từ cookie đầu request; không có middleware/claims transformation nào cập nhật `Http.User` sau sign-in (grep `User =`/`IClaimsTransformation` không có).
- `DbCartService.cs:40-45` — request sau login: `GetCart()` → `GetDbCart()` chỉ đọc DB.
- Test hiện có không bao phủ: `ProductionHardeningTests.cs:107-117` dựng sẵn principal authenticated trước khi gọi `DbCartService`; không có test gọi login rồi merge.

## Expected vs Actual
- **Expected**: Sau khi bất kỳ đường đăng nhập thành công, session cart của khách được merge vào DB cart của user mới đăng nhập và key `ShoppingCart` bị xoá; request kế tiếp thấy đủ dòng hàng.
- **Actual**: `MergeSessionCartIntoDb` early-return vì không có `NameIdentifier`; session cart còn nguyên trong Session, DB cart rỗng; UI giỏ hàng trống sau login.

## Failure scenario & impact
1. Khách (chưa login) thêm Sony WH-1000XM5 vào giỏ → `ShoppingCart` JSON trong Session.
2. Khách bấm "Tiến hành đặt hàng" → `[Authorize]` redirect `/Account/Login?ReturnUrl=/Checkout`.
3. Đăng nhập thành công → `AccountController.Login` gọi `_cartService.MergeSessionCartIntoDb()`; `Http.User` vẫn anonymous → return ở `DbCartService.cs:99`; redirect `/Checkout`.
4. `/Checkout/Index` đọc `DbCartService.GetCart()` (authenticated) → DB cart rỗng → redirect `/Cart` với "Giỏ hàng trống".
5. Khách thấy mất hàng đã chọn; nếu đăng xuất, giỏ cũ lại xuất hiện vì Session chưa bị xoá. Nếu khách thêm lại rồi login lần nữa, lỗi lặp lại.

## Drift dimension
- Business logic consistency: rule "merge on sign-in" (`DbCartService.cs:91-95` doc) không đạt ở runtime.
- Architecture/state sync: phụ thuộc `HttpContext.User` snapshot thay vì user vừa đăng nhập.
- Edge cases/state: session cart "mồ côi" ≠ DB cart.

## Recommended fix
- Đổi API merge nhận `userId` tường minh: `MergeSessionCartIntoDb(string userId)` (hoặc truyền `AppUser user` vừa đăng nhập), không đọc `HttpContext.User`; gọi `_cartService.MergeSessionCartIntoDb(user.Id)` ở cả 6 call site.
- Hoặc (tổng quát hơn) thực hiện merge ở request authenticated đầu tiên (middleware sau `UseAuthentication` / `IHttpContextAccessor` + cờ session "PendingCartMerge"), để áp dụng cả JWT/SSO trong tương lai.
- Thêm test integration: HttpContext chưa có principal → gọi login → request sau đọc cart phải thấy item; session `ShoppingCart` bị xoá.

## Verification steps
1. Ẩn danh POST `/Cart/AddJson` (product 1, variant hợp lệ) → kiểm tra Session có `ShoppingCart`.
2. POST `/Account/Login` với tài khoản test (cookie jar) → sau redirect, GET `/Cart/MiniCartJson` phải trả `itemCount > 0` (hiện tại trả 0).
3. GET `/Checkout/Index` phải render form thay vì redirect `/Cart` "Giỏ hàng trống".
4. Kiểm tra Session key `ShoppingCart` đã bị remove sau merge.
5. Lặp lại với 2FA / external login / register auto sign-in.

## Links
- [[BR-CART-03_login-cart-merge-and-session-lifecycle]]
- [[BR-CART-07_checkout-entry-preconditions]]
- [[01-System-Design-Map]]
- [[00-Audit-Dashboard]]

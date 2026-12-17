---
id: ISSUE-CART-001
type: issue
severity: High
status: invalid
resolution: invalid-false-positive
verification_commit: 6a627d9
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

## Invalid / False-Positive Verification
- **Status:** invalid — false-positive/not reproducible trên .NET 8.0.34 · **resolution:** `invalid-false-positive` · **verification_commit:** `6a627d9` (test-only) · **baseline:** `0b4b3c1` (branch `fix/cart-merge`) · **không có production fix commit** (`fixed_commit` không set).
- **Kết luận [Verified]:** tiền đề của issue ("`SignInManager` chỉ ghi cookie, `HttpContext.User` của request hiện tại vẫn anonymous nên `DbCartService.GetUserId()` null → merge early-return") là **sai** trên .NET 8.0.34. `SignInManager<TUser>.SignInWithClaimsAsync` gọi `Context.SignInAsync(...)` rồi gán `Context.User = userPrincipal`; mọi helper đăng nhập (`PasswordSignInAsync`, `ExternalLoginSignInAsync`, `SignInAsync`, `TwoFactorAuthenticatorSignInAsync`/`TwoFactorRecoveryCodeSignInAsync`/`DoTwoFactorSignInAsync`) đều đi qua method này. Do đó `DbCartService.GetUserId()` đã non-null và `MergeSessionCartIntoDb()` merge giỏ Session vào DB + xoá key `ShoppingCart` ngay trong request đăng nhập.
- **Bằng chứng runtime:** harness dùng real `SignInManager`/`UserManager`/`DbCartService`/SQLite; `IAuthenticationService` chỉ ghi nhận cookie issuance và **không** tự set `HttpContext.User`; `AccountController` không gán `User`; ban đầu principal là anonymous — vậy mà cả 6 login path đều merge thành công. Nếu premise đúng thì `GetUserId()` sẽ null và assertion `NotNull(cart)` sẽ fail. Cả 6 call site `MergeSessionCartIntoDb` khớp 1:1 với 6 nhánh login thành công: password, register auto-sign-in, linked OAuth, new-OAuth auto-sign-in, 2FA authenticator, 2FA recovery code. Không có login path nào bị bỏ sót (grep `SignInManager`/`SignInAsync`/`MergeSessionCartIntoDb`; `RefreshSignInAsync` chỉ ở action `[Authorize]` đã authenticated, `ConfirmEmail`/`ResetPassword` không sign-in, `AuthApiController.Token` là JWT stateless không có merge contract).
- **Files changed:** chỉ `TaiNgheVN.Tests/AuditFix_ISSUE_CART-001_Tests.cs` (mới, 599 dòng, 9 case: 6 login-path positives + validity/accumulation invariants + guest-cart session-only control + empty-session no-empty-cart guard). Không sửa production/config/docs.
- **Commands + raw result:**
  - Targeted `AuditFix_ISSUE_CART_001` trên baseline `0b4b3c1` + test-only commit (`--logger "console;verbosity=minimal"`) → Passed 9, Failed 0, Skipped 0, Total 9, EXIT 0.
  - Pre-integration full `dotnet test TaiNgheVN.sln --nologo` → Failed 0, Passed 429, Skipped 0, Total 429, EXIT 0.
  - `dotnet build TaiNgheVN.sln --no-restore` → Build succeeded, 0 Warning(s), 0 Error(s) (incremental; earlier test build chỉ có pre-existing CS8602 warning `Edit.cshtml`).
  - Integrator wave 6 (seq 246, HEAD `8fc17be`): build succeeded 0 errors (1 pre-existing CS8602 warning `Edit.cshtml:147`), `Passed: 438, Failed: 0, Skipped: 0, Total: 438` (+18 so với wave 5: 9 RMA-002 + 9 CART-001 characterization).
  - Red proof: N/A — issue premise không xảy ra trên .NET 8.0.34; không có production diff nên không có red test cho defect này.
- **Gate confirmations:** prover-cart PASS (seq 239, đề xuất `invalid-false-positive`) · critic-5 PASS (seq 243, `invalid-false-positive`) · integrator-3 wave 6 PASS (seq 246).
- **Residual / lưu ý:** [[ISSUE-CART-002_logout-retains-session-cart-and-coupon]] (logout không dọn session cart/coupon) vẫn **open**, không được claim fixed bởi verification này; test harness mô phỏng TOTP verification ở boundary (recovery code chạy real) và mô phỏng request kế tiếp bằng principal swap thay vì cookie round-trip đầy đủ; nếu tương lai code sign-in bằng raw `HttpContext.SignInAsync` thay vì `SignInManager` thì `Context.User` không được set và symptom có thể tái xuất hiện (design note cho BR-CART-03, không phải defect hiện tại); file issue giữ nguyên line-number cũ (stale nhẹ).

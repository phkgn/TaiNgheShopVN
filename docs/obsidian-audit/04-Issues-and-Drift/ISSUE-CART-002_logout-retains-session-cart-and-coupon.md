---
id: ISSUE-CART-002
type: issue
severity: Medium
status: fixed
fixed_at: 2026-12-18
fixed_commit: 31df0c1
source_files:
  - TaiNgheVN.Web/Controllers/AccountController.cs
  - TaiNgheVN.Web/Controllers/CartController.cs
  - TaiNgheVN.Web/Controllers/CheckoutController.cs
  - TaiNgheVN.Web/Services/DbCartService.cs
tags:
  - audit/cart
  - audit/issue
  - dimension/security
  - dimension/state-sync
  - dimension/edge-cases
---

# ISSUE-CART-002 — Logout chỉ xoá cookie auth, không dọn Session: coupon + session cart còn lại cho người dùng kế tiếp

## Summary
`AccountController.Logout` (`AccountController.cs:333-340`) chỉ gọi `_signInManager.SignOutAsync()` rồi redirect; không xoá `ShoppingCart` hay `CouponCode/CouponDiscount/CouponMaxDiscount` trong Session. Session cookie (`Program.cs:214-223`, IdleTimeout 30 phút) vẫn sống trên trình duyệt. Trên máy dùng chung hoặc cùng browser profile, user B đăng nhập sau sẽ thừa hưởng coupon đã áp dụng bởi user A (và session cart nếu còn từ lỗi ISSUE-CART-001), vì `CheckoutController` đọc thẳng `HttpContext.Session.GetString("CouponCode")` không gắn với user.

## Severity rationale
Medium: rò rỉ state gắn tài khoản giữa các user trên cùng trình duyệt (coupon áp nhầm sang đơn người khác, giỏ hàng cũ hiện lại); không lộ dữ liệu nhạy cảm/không chiếm quyền tài khoản nhưng vi phạm cô lập session và có thể gây áp coupon sai/đơn bị từ chối ở checkout. Kết hợp với ISSUE-CART-001 làm giỏ ảo "sống lại" sau logout.

## Evidence (`[Verified]`)
- `AccountController.cs:333-340` — `Logout` chỉ `await _signInManager.SignOutAsync();` không có `Session.Clear()`/`_cartService.ClearCart()`.
- `CartController.cs:273-275,634-636` — lưu coupon vào `HttpContext.Session` (`CouponCode`, `CouponDiscount`, `CouponMaxDiscount`).
- `CheckoutController.cs:419-420,1077` — đọc `Session["CouponCode"]` khi đặt hàng, không kiểm tra chủ sở hữu session/user.
- `CheckoutController.cs:903-905` — `SummaryJson` cũng đọc coupon từ Session.
- `DbCartService.cs:319-329` — session cart lưu key `ShoppingCart` trong cùng Session; `DbCartService.cs:77-83` chỉ xoá session key khi `ClearCart` ở nhánh anonymous.
- `Program.cs:214-223` — session cookie `HttpOnly`, `SameSite=Lax`, IdleTimeout 30 phút, không rotation khi logout/login.
- Session state không được dọn ở `AccountController.ExternalLoginCallback`/`Login` trước khi merge (chỉ merge xoá `ShoppingCart` ở `DbCartService.cs:168`, không đụng coupon).

## Expected vs Actual
- **Expected**: Logout xoá toàn bộ state gắn tài khoản trong Session (cart, coupon, idempotency keys) hoặc ít nhất không cho user kế tiếp thấy coupon/cart của user trước.
- **Actual**: Coupon (và session cart còn sót) tồn tại sau logout; user B đăng nhập trên cùng trình duyệt thấy coupon của A áp dụng cho đơn của B (nếu đủ điều kiện), hoặc thấy session cart cũ sau khi logout về trạng thái ẩn danh.

## Failure scenario & impact
1. User A đăng nhập, thêm hàng, áp `SALE10` tại `/Cart` → Session lưu `CouponCode=SALE10`.
2. A logout nhưng không đóng trình duyệt.
3. User B đăng nhập trên cùng máy → Session vẫn còn `CouponCode=SALE10`; B thêm hàng, checkout: `CheckoutController` tự động áp `SALE10` mà B không nhập → B được (hoặc bị từ chối) giảm giá không thuộc về mình; nếu B không để ý, log/đơn gắn coupon sai chủ đích.
4. Nếu ISSUE-CART-001 đang tồn tại: session cart của khách trước lúc A login vẫn còn; sau A logout, người ẩn danh thấy lại giỏ cũ → rối loạn trạng thái và có thể vô tình merge vào tài khoản sau.

## Drift dimension
- Security/authorization state isolation: state của user A dùng cho user B.
- Architecture/state sync: Session là global theo browser, không partition theo user, không dọn ở logout.

## Recommended fix
- Trong `Logout`: gọi `_cartService.ClearCart()` (nhánh authenticated xoá DB cart chỉ khi muốn xoá giỏ thật — nếu muốn giữ DB cart cho lần sau thì chỉ `Session.Remove("ShoppingCart")` + xoá coupon/idempotency keys, **không** xoá DB cart) và `HttpContext.Session.Clear()` hoặc xoá danh sách key: `ShoppingCart`, `CouponCode`, `CouponDiscount`, `CouponMaxDiscount`, mọi key bắt đầu `Idem_`, `MoMoPay_*`.
- Cân nhắc gắn coupon/state theo user trong Session (key `CouponCode:{userId}`) hoặc lưu coupon ở cookie/DB; dọn khi đăng nhập tài khoản khác.
- Test: set session coupon → logout → login user khác → `SummaryJson`/PlaceOrder không tự áp coupon cũ.

## Verification steps
1. Login A, gọi `POST /Cart/ApplyCouponJson` với mã hợp lệ → response success.
2. `POST /Account/Logout` (cùng cookie jar); kiểm tra response Set-Cookie không xoá session cookie và session vẫn còn key `CouponCode` (qua debug/log hoặc hành vi bước 3).
3. Login B, gọi `GET /Checkout/Index` → hiện tại `Model.CouponCode` vẫn là mã A; sau fix phải null và `SummaryJson.couponCode` null.
4. Thêm hàng khi anonymous trước lúc A login, logout A → `GET /Cart/MiniCartJson` không được trả lại giỏ cũ sau fix.

## Links
- [[BR-CART-03_login-cart-merge-and-session-lifecycle]]
- [[01-System-Design-Map]]
- [[00-Audit-Dashboard]]

## Fix Verification
- **Status:** fixed (batch wave 17) · **fix_commit:** `31df0c1` · **red_commit:** `a47bd5c` · **baseline:** `8a68459` (branch `fix/logout-session`) · **integrator HEAD:** `33939b9`.
- **Root cause:** `Logout` không xóa session (`ShoppingCart`, `CouponCode/CouponDiscount/CouponMaxDiscount`, `Idem_*`, `MoMoPay_*`, `SessionUserId`) → sau logout, guest dùng chung máy vẫn thấy session cart/coupon cũ; đăng nhập user khác có thể kế thừa state session của user trước (cart/coupon/idempotency/MoMo) gây lẫn dữ liệu.
- **Fix tóm tắt:** `Logout` sau rotate SecurityStamp + `SignOutAsync` gọi `Session.Clear()` (xóa toàn bộ ISession: cart tạm, coupon, idem, MoMoPay, 2FA stepup, SessionUserId) nhưng KHÔNG gọi `_cartService.ClearCart()` → DB `UserCart` của user được giữ nguyên; thêm `SessionUserIdKey` + `PrepareSessionForSignedInUser` bind marker trên cả 6 login success paths (password, external linked, external new, register…) → nếu user khác user trước thì clear state cũ (cart session/coupon/idempotency/MoMoPay) trước khi dùng, còn first-login guest cart/coupon được merge/giữ như cũ; giữ CSRF/antiforgery, HttpPost Logout, security stamp rotation AUTH-004.
- **Files changed (2):** `TaiNgheVN.Web/Controllers/AccountController.cs`, `TaiNgheVN.Tests/AuditFix_ISSUE-CART-002_Tests.cs` (mới).
- **Commands + raw result:**
  - Red `a47bd5c` (chỉ thêm test file) — red rerun độc lập seq 753 → **8 failed / 2 passed** (logout clear + 6 cross-user login + after-logout fail; 2 pass = CSRF reflection + guest-first-login preservation); HEAD → 10/10 pass.
  - Targeted `AuditFix_ISSUE_CART_002` (worktree, real SQLite `MigrateAsync`) → Total 10, Passed 10, Failed 0, Skipped 0; branch full `dotnet test TaiNgheVN.sln` → Passed 1025, Failed 0, Skipped 0, Total 1025; `has-pending-model-changes` EXIT 0.
  - Integrator batch wave 17 (seq 770, HEAD `33939b9`): build 0 errors (1 pre-existing CS8602 warning `Edit.cshtml:147`), `Passed: 1065, Failed: 0, Skipped: 0, Total: 1065` (+62); 22 migrations coherent; `has-pending-model-changes` EXIT 0; Web DB 11 applied + 11 pending deploy migrations.
- **Gate confirmations:** prover-med-b PASS (seq 750) · critic-8 PASS (seq 753) · integrator-4 batch wave 17 PASS (seq 770) · coordinator duyệt (seq 771).
- **Residual (non-blocking):** `Session.Clear()` xóa cả 2FA step-up marker và message tạm trong session (đúng ý an toàn); marker `SessionUserId` lưu trong session (nếu session cookie bị copy trước logout, logout clear session server-side bằng `Session.Clear()` có gọi cookie/session store? — Session.Clear() trên ISession xóa dữ liệu session server-side nhưng không destroy session ID; cookie session cũ trỏ tới session rỗng nên an toàn; rotate stamp revoke cookie JWT); cross-user cleanup chỉ chạy trên 6 login success paths (nếu path mới thêm phải gọi `PrepareSessionForSignedInUser`); test login paths dùng controller trực tiếp + real Identity; guest cart merge hành vi giữ nguyên (CART-001 invalid).

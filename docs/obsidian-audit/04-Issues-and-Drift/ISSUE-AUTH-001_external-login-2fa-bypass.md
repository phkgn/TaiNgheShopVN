---
id: ISSUE-AUTH-001
type: issue
severity: High
status: open
source_files:
  - TaiNgheVN.Web/Controllers/AccountController.cs
  - TaiNgheVN.Web/Program.cs
tags:
  - audit/auth
  - audit/auth/2fa
  - audit/auth/oauth
  - security-bypass
---

# ISSUE-AUTH-001 — Đăng nhập Google/Facebook lần đầu bỏ qua 2FA của tài khoản local

## Summary
Ở `AccountController.ExternalLoginCallback`, khi external login chưa từng liên kết với user nào,
`ExternalLoginSignInAsync` trả `Failed`; code rơi xuống tìm user local theo **email** rồi gọi
`_signInManager.SignInAsync(user, isPersistent: false)` trực tiếp (`:231`), bỏ qua hoàn toàn thử thách 2FA
dù tài khoản đã bật `TwoFactorEnabled`.

## Severity rationale
- **High**: 2FA bị vô hiệu trên thực tế với mọi tài khoản đã bật 2FA nhưng chưa liên kết Google/Facebook —
  chỉ cần một external identity có email trùng. Không cần biết mật khẩu/TOTP. Đây là bypass cơ chế bảo vệ
  đăng nhập, không phải chỉ lỗi hiển thị. Chưa Critical vì cần kiểm soát một external account có email
  trùng với email tài khoản local (Google đã verify email) [Unverified/Assumed: Facebook có thể trả email chưa verify].

## Evidence (paths/symbols/lines)
- [Verified] `TaiNgheVN.Web/Controllers/AccountController.cs:153-154` — `ExternalLoginSignInAsync(..., bypassTwoFactor: false)`
  chỉ có tác dụng khi provider login **đã liên kết**; nhánh `RequiresTwoFactor` (`:165-168`) chỉ chạy khi đó.
- [Verified] `AccountController.cs:187-208` — tìm `FindByEmailAsync(email)`, bỏ qua `RequiresTwoFactor`, `AddLoginAsync`.
- [Verified] `AccountController.cs:231` — `SignInAsync(user, isPersistent: false)` cấp cookie đầy đủ, không qua 2FA.
- [Verified] `AccountController.cs:641-649` — `DisableTwoFactor` xác nhận thiết kế coi 2FA là lớp bảo vệ bắt buộc.
- [Unverified/Assumed] `Program.cs:269-304` — provider chỉ bật khi có credentials; khi bật, luồng trên áp dụng.

## Expected vs Actual
- **Expected**: user bật 2FA, đăng nhập qua bất kỳ provider nào cũng phải qua 2FA (hoặc từ chối auto-link và yêu cầu
  đăng nhập local rồi liên kết trong trang Bảo mật).
- **Actual**: provider chưa liên kết + email trùng tài khoản local có 2FA → cookie đăng nhập đầy đủ ngay lập tức.

## Failure scenario & impact
1. User X bật 2FA (`Account/EnableAuthenticator`). Chưa từng liên kết Google.
2. Kẻ kiểm soát (hoặc chiếm được) tài khoản Google dùng email của X, hoặc chính X chọn "Đăng nhập bằng Google".
3. Callback: không tìm thấy login association → tìm user theo email → link → `SignInAsync` → vào trang sản phẩm.
4. Yêu cầu TOTP/recovery code không bao giờ xuất hiện → 2FA mất giá trị bảo vệ.

## Drift dimension
Authorization/security bypass (BE flow), cross-layer auth contract (OAuth ≠ 2FA policy).

## Recommended fix
- Chặn auto-link + auto-sign-in khi user local đã tồn tại mà login chưa liên kết: hoặc (a) yêu cầu đăng nhập local
  trước rồi liên kết từ `Profile`/`TwoFactor` (có kiểm tra mật khẩu/2FA), hoặc (b) nếu vẫn auto-link, sau khi link phải
  kiểm tra `await _userManager.GetTwoFactorEnabledAsync(user)` và chuyển sang thử thách 2FA chuẩn (không gọi
  `SignInAsync` trực tiếp). Tốt nhất: không `SignInAsync` trong nhánh fallback; đưa về `/Account/Login` kèm thông báo.

## Verification steps
1. `dotnet test TaiNgheVN.Tests/TaiNgheVN.Tests.csproj`.
2. Thêm integration test: tạo user local `u@test` + bật 2FA; gọi callback với external info email `u@test`, chưa link;
   assert **không** có cookie `Identity.Application` và response chuyển tới bước `LoginWith2fa`/Login.
3. Kiểm tra luồng đã liên kết vẫn chuyển `LoginWith2fa`.

## Links
- [[BR-AUTH-03_external-oauth-account-linking]]
- [[BR-AUTH-04_two-factor-authentication]]
- Liên quan: [[ISSUE-AUTH-002_external-login-silent-link-prehijack]] (cùng nhánh fallback)

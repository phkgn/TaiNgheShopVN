---
id: ISSUE-AUTH-005
type: issue
severity: Medium
status: open
source_files:
  - TaiNgheVN.Web/Controllers/AccountController.cs
  - TaiNgheVN.Web/Views/Account/TwoFactor.cshtml
  - TaiNgheVN.Web/Views/Account/EnableAuthenticator.cshtml
tags:
  - audit/auth
  - audit/auth/2fa
  - security-bypass
---

# ISSUE-AUTH-005 — Bật 2FA và reset recovery codes không yêu cầu xác thực lại mật khẩu (step-up)

## Summary
`DisableTwoFactor` bắt buộc nhập lại mật khẩu hiện tại (`AccountController.cs:640-645`), nhưng hai hành động
nhạy cảm tương đương là bật 2FA (`EnableAuthenticator` POST) và tạo lại recovery codes (`ResetRecoveryCodes`)
chỉ cần cookie `[Authorize]`, không kiểm tra mật khẩu/2FA. Session bị chiếm có thể đăng ký authenticator mới
(hoặc ghi đè bộ recovery codes) để chiếm quyền bền vững / khoá chủ tài khoản.

## Severity rationale
- **Medium**: yêu cầu kẻ tấn công đã có session hợp lệ (cookie bị đánh cắp qua XSS/máy dùng chung/device mất).
  Nhưng sau khi có session, kẻ tấn công chuyển từ truy cập tạm thời sang kiểm soát lâu dài (2FA của kẻ tấn công,
  recovery codes mới) và có thể khoá chủ tài khoản khỏi 2FA — trái với chính sách step-up đã áp dụng cho việc tắt 2FA.

## Evidence (paths/symbols/lines)
- [Verified] `TaiNgheVN.Web/Controllers/AccountController.cs:634-653` — `DisableTwoFactor` kiểm tra
  `!CheckPasswordAsync(user, currentPassword)` (`:641-645`) → từ chối nếu thiếu/sai.
- [Verified] `AccountController.cs:607-624` — `EnableAuthenticator(string code)` POST: chỉ `GetUserAsync` + `VerifyTwoFactorTokenAsync`
  (`:610-612`) → `SetTwoFactorEnabledAsync(true)` + `GenerateNewTwoFactorRecoveryCodesAsync` (`:618-619`), không yêu cầu mật khẩu.
- [Verified] `AccountController.cs:655-666` — `ResetRecoveryCodes` POST: `GetUserAsync` → `GenerateNewTwoFactorRecoveryCodesAsync(user, 8)`
  (`:660`), không yêu cầu mật khẩu/TOTP hiện tại.
- [Verified] `Views/Account/TwoFactor.cshtml:37-38` — form DisableTwoFactor có trường password; `:33-34` form ResetRecoveryCodes
  không có trường mật khẩu; `Views/Account/EnableAuthenticator.cshtml:27-33` form chỉ có `code`.
- [Verified] `AccountController.cs:576-605` — GET `EnableAuthenticator` khi 2FA chưa bật sẽ sinh/trả `AuthenticatorKey`
  cho bất kỳ session đã đăng nhập (không cần mật khẩu).

## Expected vs Actual
- **Expected**: mọi thay đổi cấu hình 2FA (bật/tắt/secret/recovery codes) đều yêu cầu xác thực lại mật khẩu (và TOTP
  hiện tại nếu đã bật) — như `DisableTwoFactor` đã làm.
- **Actual**: chỉ tắt 2FA yêu cầu mật khẩu; bật 2FA, lấy secret, reset recovery codes chỉ cần cookie.

## Failure scenario & impact
1. Kẻ tấn công chiếm được cookie phiên của nạn nhân (chưa bật 2FA).
2. `GET /Account/EnableAuthenticator` → lấy secret; tự sinh TOTP; `POST /Account/EnableAuthenticator` → bật 2FA với thiết bị của kẻ tấn công.
3. Nạn nhân bị khoá khỏi đăng nhập lại (không có mã), kẻ tấn công giữ quyền truy cập kể cả sau khi cookie hết hạn.
4. Nếu nạn nhân đã bật 2FA: `POST /Account/ResetRecoveryCodes` thay bộ mã recovery hiện có bằng bộ mới hiển thị cho kẻ tấn công.

## Drift dimension
Authorization/security (step-up auth inconsistency trong cùng module Account).

## Recommended fix
- Yêu cầu `currentPassword` (và TOTP hiện tại nếu `TwoFactorEnabled`) cho `EnableAuthenticator` POST và `ResetRecoveryCodes`;
  thêm ô mật khẩu vào `Views/Account/TwoFactor.cshtml:33-34` và `EnableAuthenticator.cshtml:27-33`.
- Cân nhắc chỉ hiển thị secret sau khi xác nhận mật khẩu (bước GET riêng có POST xác thực).

## Verification steps
1. Đăng nhập user chưa bật 2FA, gọi trực tiếp `POST /Account/ResetRecoveryCodes` / `EnableAuthenticator` không kèm mật khẩu
   → sau fix phải bị từ chối, không đổi trạng thái 2FA/recovery.
2. Kèm đúng mật khẩu → thành công.
3. `dotnet test` (test hiện có `ProductionHardeningTests.cs:254-277` cho DisableTwoFactor cần bổ sung tương tự).

## Links
- [[BR-AUTH-04_two-factor-authentication]]
- Liên quan: [[ISSUE-AUTH-001_external-login-2fa-bypass]]

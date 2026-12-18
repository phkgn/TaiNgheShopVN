---
id: ISSUE-AUTH-005
type: issue
severity: Medium
status: fixed
fixed_at: 2026-12-18
fixed_commit: a1bf81f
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

## Fix Verification
- **Status:** fixed (wave 9) · **fix_commit:** `a1bf81f` · **red_commit:** `b79a2a1` · **baseline:** `1964904` (branch `fix/2fa-reauth`, worktree `fix-2fa-reauth`) · **merge HEAD:** `e81a3ea`.
- **Root cause:** `EnableAuthenticator` POST bật 2FA + phát recovery codes, GET `EnableAuthenticator` tạo/hiển thị TOTP secret + QR, `ResetRecoveryCodes` thay recovery codes + rotate SecurityStamp — tất cả chỉ có cookie `[Authorize]`, khác `DisableTwoFactor` yêu cầu `CheckPasswordAsync(currentPassword)`; view không có password field.
- **Fix tóm tắt:** GET `EnableAuthenticator` chỉ provision/hiển thị secret/QR sau khi có step-up marker session 5 phút (`2fa-enable-stepup:{userId}`, user-scoped, reject timestamp tương lai) do `POST ConfirmEnableAuthenticatorPassword` (mới, `[Authorize, HttpPost, ValidateAntiForgeryToken]`) set khi password hiện tại đúng (2FA đã bật → redirect TwoFactor; sai/rỗng → Error không set marker); `EnableAuthenticator` POST yêu cầu `currentPassword` đúng hoặc step-up marker còn hạn (sai/thiếu → Error trước khi verify TOTP/bật 2FA/phát codes/rotate stamp), thành công thì xác minh TOTP, bật 2FA, phát 8 recovery codes, rotate SecurityStamp + `RefreshSignIn`, clear marker; `ResetRecoveryCodes` bắt buộc `currentPassword` đúng (sai/thiếu giữ codes + stamp + không `RecoveryCodes` TempData), thành công thay codes + rotate stamp + `RefreshSignIn` + clear marker; `DisableTwoFactor` giữ password check + clear marker; views `EnableAuthenticator.cshtml` render password-confirm form (required, autocomplete current-password, antiforgery) tới khi step-up, `TwoFactor.cshtml` reset form thêm password field + antiforgery; giữ AUTH-004 stamp rotation + antiforgery + lockout.
- **Files changed (5):** `TaiNgheVN.Web/Controllers/AccountController.cs`, `TaiNgheVN.Web/Views/Account/EnableAuthenticator.cshtml`, `TaiNgheVN.Web/Views/Account/TwoFactor.cshtml`, `TaiNgheVN.Tests/AuditFix_ISSUE-AUTH-005_Tests.cs` (mới), `TaiNgheVN.Tests/AuditFix_ISSUE-AUTH-004_Tests.cs` (chỉ thêm `TestPassword` vào call Enable/Reset; assertions giữ nguyên).
- **Commands + raw result:**
  - Red `b79a2a1` — targeted `AuditFix_ISSUE_AUTH_005` → Total 4, **Failed 4** (enable không password vẫn bật 2FA; reset không password vẫn rotate stamp/thay codes; GET provision secret; view thiếu `currentPassword`).
  - Targeted `AuditFix_ISSUE_AUTH_005` (worktree) → Total 9, Passed 9, Failed 0, Skipped 0; `AuditFix_ISSUE_AUTH_004` regression → 10/10 pass.
  - Pre-integration full `dotnet test TaiNgheVN.sln` (worktree) → Passed 629, Failed 0, Skipped 0, Total 629; `has-pending-model-changes` EXIT 0; không model/schema change.
  - Integrator wave 9 (seq 482, HEAD `e81a3ea`): build succeeded 0 errors (1 pre-existing CS8602 warning `Edit.cshtml:147`), `Passed: 673, Failed: 0, Skipped: 0, Total: 673` (+53 từ wave 8); 18 migrations coherent; `has-pending-model-changes` EXIT 0; fresh DB migrate 2 lần ổn định; Web DB 11 applied + 7 pending deploy migrations.
- **Gate confirmations:** prover-med-a PASS (seq 469) · critic-7 PASS (seq 471) · integrator-4 wave 9 PASS (seq 482) · coordinator duyệt (seq 483).
- **Residual (non-blocking):** không thêm re-auth TOTP cho `ResetRecoveryCodes` (chỉ password, theo policy `DisableTwoFactor` + issue verification); tài khoản external OAuth-only không có local password không thể step-up/enroll/disable 2FA (fail-closed, gap policy/UX cho AUTH-001 external users); step-up marker session-scoped TTL 5 phút (attacker có session cookie sống trong cửa sổ sau khi user confirm có thể reuse; clear khi enable/disable); các action `ConfirmEnableAuthenticatorPassword`/`EnableAuthenticator`/`ResetRecoveryCodes` (và `DisableTwoFactor`/`LoginWith2fa` pre-existing) chưa có `[EnableRateLimiting("auth")]` — chỉ global 200/min (hijacked-session password guessing bounded global, đề xuất follow-up); marker hết hạn khi đang scan QR báo lỗi "Mật khẩu hiện tại không đúng" gây nhầm nhẹ; `ResetRecoveryCodes` trên account 2FA-disabled vẫn cần password (pre-existing); view/two-step test source contract + controller, không browser DOM E2E; enable POST sau marker vẫn cần TOTP hợp lệ từ key hiện có.

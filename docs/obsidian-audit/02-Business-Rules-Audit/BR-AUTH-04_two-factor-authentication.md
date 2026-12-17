---
id: BR-AUTH-04
type: business-rule
severity: Medium
status: audited
source_files:
  - TaiNgheVN.Web/Controllers/AccountController.cs
  - TaiNgheVN.Web/Views/Account/TwoFactor.cshtml
  - TaiNgheVN.Web/Views/Account/EnableAuthenticator.cshtml
  - TaiNgheVN.Web/Views/Account/LoginWith2fa.cshtml
  - TaiNgheVN.Web/Controllers/Api/AuthApiController.cs
tags:
  - audit/auth
  - audit/auth/2fa
---

# BR-AUTH-04 — Xác thực 2 bước (TOTP + recovery codes)

## Rule statement
Bật 2FA bằng authenticator app (TOTP) phải xác minh mã trước khi bật; tắt 2FA phải xác thực lại mật khẩu hiện tại;
mọi đăng nhập của tài khoản bật 2FA phải qua thử thách 2FA (trừ khi cơ chế khác được kiểm soát tương đương);
recovery code dùng một lần, tạo lại 8 mã; không lộ TOTP secret khi 2FA đã bật.

## Source of truth
`TaiNgheVN.Web/Controllers/AccountController.cs:565-722`; `Identity` lockout `Program.cs:126-127` (5 lần/5 phút).

## Cross-layer matrix [UI | FE | API | BE | DB]
| Layer | Evidence | Verdict |
| :--- | :--- | :--- |
| UI | `Views/Account/TwoFactor.cshtml:33-38` form ResetRecoveryCodes & DisableTwoFactor (có input password); `EnableAuthenticator.cshtml:27` form mã; `LoginWith2fa.cshtml:18-20` form mã + hidden returnUrl/rememberMe | [Verified] khớp BE |
| FE | Không xử lý 2FA phía client | [Verified] |
| API | `AuthApiController.cs:38-39` tài khoản bật 2FA bị từ chối cấp JWT (401 `requiresTwoFactor`), không có luồng 2FA cho mobile | [Verified] đóng (fail-closed), là giới hạn chức năng |
| BE | GET `EnableAuthenticator` (`:576-605`) chặn khi đã bật (`:583-587`), chỉ tạo key khi chưa có (`:591-596`); POST (`:607-624`) xác minh TOTP rồi bật + tạo 8 recovery codes; `DisableTwoFactor` (`:634-653`) bắt buộc `CheckPasswordAsync` (`:641-645`); `ResetRecoveryCodes` (`:655-666`) không yêu cầu mật khẩu; `LoginWith2fa` (`:679-722`) dùng `TwoFactorAuthenticatorSignInAsync` + `TwoFactorRecoveryCodeSignInAsync`, xử lý lockout (`:701-708`); `ExternalLoginCallback` (`:231`) bỏ qua 2FA ở nhánh link theo email | [Verified] thiếu step-up auth ở bật 2FA/reset recovery → [[ISSUE-AUTH-005_2fa-enrollment-recovery-no-reauth]]; bypass qua OAuth → [[ISSUE-AUTH-001_external-login-2fa-bypass]] |
| DB | Identity lưu `TwoFactorEnabled`, `AuthenticatorKey`, recovery codes đã hash; `TempData["RecoveryCodes"]` chỉ hiện 1 lần | [Verified] |

## Consistency verdict
**Tạm ổn nhưng còn lỗ hổng.** Luồng TOTP/recovery/login đúng; `DisableTwoFactor` có re-auth nhưng
`EnableAuthenticator` POST và `ResetRecoveryCodes` không có, tạo khoảng trống step-up khi session bị chiếm.

## Gaps / edge cases
- [Verified] `LoginWith2fa` POST không gắn `EnableRateLimiting("auth")` nhưng lockout Identity (5 lần/5 phút) vẫn áp dụng
  cho cả authenticator và recovery code.
- [Verified] `ShowRecoveryCodes` (`:626-632`) đọc từ `TempData` (CookieTempDataProvider đã mã hoá DataProtection) — mã chỉ
  hiện 1 lần; chấp nhận được nhưng là cookie phía client.
- [Verified] Recovery code path (`:710-716`) không truyền `rememberMe`; sai lệch nhỏ chức năng.
- [Unverified/Assumed] OAuth provider coi như đã kiểm tra email — xem [[BR-AUTH-03_external-oauth-account-linking]].

## Linked issues
- [[ISSUE-AUTH-001_external-login-2fa-bypass]]
- [[ISSUE-AUTH-005_2fa-enrollment-recovery-no-reauth]]

## Evidence
- `AccountController.cs:565-722`, `TwoFactor.cshtml:33-38`, `AuthApiController.cs:38-39`, `Program.cs:126-127`, `ProductionHardeningTests.cs:254-277`.

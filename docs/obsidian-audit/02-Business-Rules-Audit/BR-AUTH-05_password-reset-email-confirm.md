---
id: BR-AUTH-05
type: business-rule
severity: Medium
status: audited
source_files:
  - TaiNgheVN.Web/Controllers/AccountController.cs
  - TaiNgheVN.Web/Models/PasswordViewModels.cs
  - TaiNgheVN.Web/Program.cs
  - TaiNgheVN.Web/appsettings.Production.json
tags:
  - audit/auth
  - audit/auth/password
---

# BR-AUTH-05 — Quên/đặt lại mật khẩu, xác thực email, đổi mật khẩu

## Rule statement
Không lộ email tồn tại khi quên mật khẩu; token reset/confirm dùng một lần, encode Base64Url, hết hạn theo Identity;
đổi mật khẩu yêu cầu mật khẩu hiện tại và thu hồi session cũ; link email dùng base URL cấu hình, không tin Host header;
khi `Identity:RequireConfirmedEmail=true` tài khoản chưa xác thực không được đăng nhập.

## Source of truth
- `AccountController.cs:748-822` (Forgot/Reset), `:824-859` (ConfirmEmail), `:724-746` (ChangePassword), `:861-868` (BuildAbsoluteActionUrl).
- `Program.cs:123` (`SignIn.RequireConfirmedEmail` đọc config, default false); `appsettings.Production.json:6-8` (`true`).

## Cross-layer matrix [UI | FE | API | BE | DB]
| Layer | Evidence | Verdict |
| :--- | :--- | :--- |
| UI | `ForgotPassword.cshtml`, `ForgotPasswordConfirmation.cshtml`, `ResetPassword.cshtml`, `ConfirmEmail.cshtml`, `ChangePassword.cshtml` (form anti-forgery) | [Verified] khớp |
| FE | `PasswordViewModels.cs` validate `MinLength 6`, `Compare`; server dùng `[ApiController]`-less MVC + ModelState | [Verified] min length 6 khớp Identity `RequiredLength=6` (`Program.cs:119`) — chính sách yếu (chỉ 6 ký tự) |
| API | `/api/auth/token` áp dụng `PreSignInCheck` của `CheckPasswordSignInAsync` → tài khoản chưa confirm bị 401 | [Verified] |
| BE | `ForgotPassword` luôn redirect confirmation bất kể email tồn tại (`:757-772`); `ResetPassword` decode Base64Url bắt `FormatException` (`:802-811`), `ResetPasswordAsync` cập nhật security stamp; `ChangePassword` (`:729-746`) yêu cầu `CurrentPassword` + `RefreshSignInAsync`; `Register` set `EmailConfirmed = !requireConfirmedEmail` (`:260-292`); `ConfirmEmail` GET decode token (`:843-856`) | [Verified] ổn |
| DB | Token reset/confirm sinh bởi Identity DataProtector (thời hạn mặc định 1 ngày reset / 1 ngày confirm); `SecurityStamp` đổi khi reset/đổi mật khẩu → cookie cũ bị loại trong ≤30s (`Program.cs:133-136`) | [Verified] |

## Consistency verdict
**Tạm ổn.** Chống account enumeration ở ForgotPassword, token reset/confirm đúng chuẩn Identity, đổi mật khẩu có
re-auth, production bật `RequireConfirmedEmail`. Không phát hiện bypass trong luồng này.

## Gaps / edge cases
- [Verified] `BuildAbsoluteActionUrl` (`:861-868`) fallback `Url.Action(..., Request.Scheme)` khi thiếu `Site:BaseUrl` →
  link email phụ thuộc Host header. Production có `Site:BaseUrl`; môi trường khác thiếu cấu hình là rủi ro Host-header
  injection vào link reset (thấp).
- [Verified] `RequireConfirmedEmail` mặc định `false` (`Program.cs:123`, `appsettings.json` không đặt) — chỉ Production
  override; Docker compose đặt `ASPNETCORE_ENVIRONMENT=Production` nên an toàn.
- [Verified] OAuth callback tự set `EmailConfirmed=true` cho tài khoản local → vượt yêu cầu confirm (xem
  [[ISSUE-AUTH-002_external-login-silent-link-prehijack]]).
- [Verified] `ResetRecoveryCodes`/`EnableAuthenticator` không cần re-auth — xem [[BR-AUTH-04_two-factor-authentication]].

## Linked issues
- [[ISSUE-AUTH-002_external-login-silent-link-prehijack]] (vượt RequireConfirmedEmail)

## Evidence
- `AccountController.cs:724-868`, `PasswordViewModels.cs`, `Program.cs:114-136`, `appsettings.Production.json:6-8`, `ProductionHardeningTests.cs:280-341`.

---
id: ISSUE-AUTH-002
type: issue
severity: High
status: fixed
fixed_at: 2026-12-17
fixed_commit: d28a9f1
source_files:
  - TaiNgheVN.Web/Controllers/AccountController.cs
  - TaiNgheVN.Web/appsettings.Production.json
  - TaiNgheVN.Web/Program.cs
tags:
  - audit/auth
  - audit/auth/oauth
  - security-bypass
  - data-integrity
---

# ISSUE-AUTH-002 — OAuth tự liên kết theo email + ép EmailConfirmed=true (pre-account-hijacking)

## Summary
Nhánh fallback của `ExternalLoginCallback` tìm user local theo email, **tự động** `EmailConfirmed = true`,
`AddLoginAsync` và đăng nhập, không có bước xác nhận liên kết. Kết hợp với việc `Register` tạo user
`EmailConfirmed=false` ngay cả khi `Identity:RequireConfirmedEmail=true` (Production), kẻ tấn công có thể
tạo trước tài khoản với email nạn nhân + mật khẩu tự chọn, rồi chờ nạn nhân đăng nhập Google/Facebook để
kích hoạt tài khoản đó.

## Severity rationale
- **High**: chiếm đoạt tài khoản (pre-hijacking) hoạt động ở Production có `RequireConfirmedEmail=true`; đồng thời
  vượt kiểm soát xác thực email (`EmailConfirmed` bị set true mà không có token confirmation). Mọi dữ liệu nạn nhân
  lưu sau đó (đơn hàng, địa chỉ, hồ sơ) nằm trong tài khoản mà kẻ tấn công vẫn giữ mật khẩu.

## Evidence (paths/symbols/lines)
- [Verified] `TaiNgheVN.Web/Controllers/AccountController.cs:260-292` — `Register` tạo user với `EmailConfirmed = !requireConfirmedEmail`
  (Production `true` → user tồn tại nhưng chưa confirmed, không đăng nhập được).
- [Verified] `AccountController.cs:187-208` — `FindByEmailAsync(email)` rồi `user.EmailConfirmed = true; UpdateAsync(user);`
  (`:196-200`) không kiểm tra token/ownership; `AddLoginAsync` (`:202`); `SignInAsync` (`:231`).
- [Verified] `TaiNgheVN.Web/appsettings.Production.json:6-8` — `Identity:RequireConfirmedEmail = true`.
- [Verified] `AccountController.cs:176` — lấy email từ `ClaimTypes.Email` của external principal, không kiểm tra claim
  verified (Google luôn verify; Facebook [Unverified/Assumed]).
- [Verified] `AccountController.cs:179-185` — thiếu email thì từ chối; display name fallback.

## Expected vs Actual
- **Expected**: liên kết external login với tài khoản đã tồn tại phải do chủ tài khoản chủ động thực hiện sau khi
  đăng nhập local (hoặc xác nhận qua email gửi tới chủ sở hữu); không tự đổi `EmailConfirmed`.
- **Actual**: bất kỳ external login nào có email trùng user local đều được tự gắn và đăng nhập; user local bị
  đánh dấu đã xác thực email.

## Failure scenario & impact
1. Kẻ tấn công gọi `POST /Account/Register` với `Email = victim@gmail.com`, mật khẩu tự biết. Tài khoản được tạo
   (`EmailConfirmed=false`), nằm chờ.
2. Nạn nhân thấy không đăng nhập bằng mật khẩu được (hoặc chọn "Đăng nhập bằng Google") → dùng Google cùng email.
3. `ExternalLoginCallback` fallback tìm thấy tài khoản kẻ tấn công đã tạo, set `EmailConfirmed=true`, gắn Google,
   đăng nhập nạn nhân vào tài khoản đó.
4. Nạn nhân mua hàng/lưu địa chỉ; kẻ tấn công đăng nhập bằng mật khẩu đã đặt (email đã confirmed) → xem đơn,
   địa chỉ, sửa hồ sơ, hủy đơn.

## Drift dimension
Cross-layer contract drift (OAuth ↔ Identity email confirmation) + authorization bypass.

## Recommended fix
- Bỏ auto-link/auto-sign-in theo email: nếu tìm thấy user local theo email mà chưa có login association →
  từ chối và hướng dẫn đăng nhập local rồi liên kết trong trang bảo mật (hoặc gửi email xác nhận liên kết).
- Không bao giờ set `EmailConfirmed = true` trong callback; giữ nguyên trạng thái và tôn trọng `RequireConfirmedEmail`.
- Chỉ chấp nhận liên kết khi claim email được provider xác thực (Google `email_verified`, Facebook kiểm tra tương ứng).

## Verification steps
1. Prod config (`RequireConfirmedEmail=true`): đăng ký trước `victim@test` (chưa confirm).
2. Gọi external callback với email `victim@test` → assert không đăng nhập, không đổi `EmailConfirmed`, không tạo
   `AspNetUserLogins`.
3. Luồng đăng nhập local + liên kết chủ động vẫn thành công.
4. `dotnet test TaiNgheVN.Tests/TaiNgheVN.Tests.csproj`.

## Links
- [[BR-AUTH-03_external-oauth-account-linking]]
- [[BR-AUTH-05_password-reset-email-confirm]]
- Liên quan: [[ISSUE-AUTH-001_external-login-2fa-bypass]]

## Fix Verification
- **Status:** fixed (wave 2) · **fix commit:** `d28a9f1` · **red commit:** `3aea5ba` · **branch:** `fix/auth-prehijack` (fix chain dựa trên baseline wave-1 của `AccountController.cs`)
- **Files changed (summary):** `TaiNgheVN.Web/Controllers/AccountController.cs` (bỏ auto-link/auto-confirm theo email trong ExternalLoginCallback; không set `EmailConfirmed=true`; không tạo login association khi chưa liên kết chủ động), `TaiNgheVN.Web/Program.cs`, `TaiNgheVN.Tests/AuditFix_ISSUE_AUTH-002_Tests.cs` (mới).
- **Commands + raw result:**
  - Targeted `AuditFix_ISSUE_AUTH_002_Tests` → Total 9, Passed 9, Failed 0, Skipped 0.
  - Pre-integration full → Passed 272, Failed 0.
  - Integrator wave 2 (seq 153, HEAD `277355a`): build succeeded 0 errors (1 warning CS8602 có sẵn ở `Edit.cshtml:132`), `Passed: 326, Failed: 0, Skipped: 0, Total: 326`; 12 migrations coherent.
- **Gate confirmations:** prover-auth PASS (seq 126) · critic-1 PASS (seq 128) · integrator-test wave 2 PASS (seq 153).
- **Aliases resolved:** none.
- **Residual note:** [[ISSUE-AUTH-001_external-login-2fa-bypass]] là defect OAuth riêng (bypass 2FA external login), vẫn **open** theo coordinator.

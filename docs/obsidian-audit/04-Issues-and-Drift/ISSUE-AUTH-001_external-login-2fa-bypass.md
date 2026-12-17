---
id: ISSUE-AUTH-001
type: issue
severity: High
status: fixed
fixed_at: 2026-12-17
fixed_commit: 51ef4cf
resolved_by: d28a9f1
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

## Fix Verification
- **Status:** fixed (wave 4, closure/verification task) · **fixed_commit:** `51ef4cf` (test-only regression lock, branch `fix/auth-2fa`) · **resolved_by:** `d28a9f1` (root fix ở wave 2 — [[ISSUE-AUTH-002_external-login-silent-link-prehijack]], đã là ancestor của baseline `442db90`).
- **Thay đổi:** không sửa production code trong task này (closure đã có từ `d28a9f1`: bỏ auto-link/auto-confirm + `ExternalLoginSignInAsync(..., bypassTwoFactor: false)` + nhánh 2FA). Commit `51ef4cf` chỉ thêm test hồi quy.
- **Files:** `TaiNgheVN.Tests/AuditFix_ISSUE-AUTH-001_Tests.cs` (mới, 10 case: 3 unlinked-2FA + 5 unlinked-existing-local + 2 linked controls; real SQLite/Identity/SignInManager, chỉ override `GetExternalLoginInfoAsync`). Production code thay đổi bởi root fix: `TaiNgheVN.Web/Controllers/AccountController.cs`, `TaiNgheVN.Web/Program.cs`.
- **Red evidence:** temp export baseline `6254b84` (production code = baseline, test file = HEAD) — targeted 10 tests → Total 10, **Passed 2, Failed 8**, Skipped 0 (8 = 3 unlinked-2FA + 5 unlinked-existing-local fail vì baseline auto-link + `SignInAsync`; 2 linked controls pass).
- **Commands + raw result:**
  - Targeted `dotnet test ... --filter "FullyQualifiedName~AuditFix_ISSUE_AUTH_001"` (worktree `fix/auth-2fa`, HEAD `51ef4cf`) → Total 10, Passed 10, Failed 0, Skipped 0.
  - Pre-integration full `dotnet test TaiNgheVN.sln` (worktree) → Failed 0, Passed 379, Skipped 0, Total 379.
  - Integrator wave 4 (seq 201, HEAD `0304a7b`): build succeeded 0 errors (1 pre-existing CS8602 warning `Edit.cshtml:147`), `Passed: 391, Failed: 0, Skipped: 0, Total: 391`; 12 migrations coherent.
- **Gate confirmations:** prover-auth2 PASS (seq 194) · critic-3 PASS (seq 198) · integrator-2 wave 4 PASS (seq 201).
- **Residual (non-blocking):** Facebook chưa có claim `email_verified` (policy tạo tài khoản mới khi `RequireConfirmedEmail=false` — thuộc phạm vi BR-AUTH-03/[[ISSUE-AUTH-002_external-login-silent-link-prehijack]], không phải bypass 2FA); chưa có UI self-service liên kết external login; [[ISSUE-AUTH-003_forwarded-headers-rate-limit-bypass]] vẫn open riêng.

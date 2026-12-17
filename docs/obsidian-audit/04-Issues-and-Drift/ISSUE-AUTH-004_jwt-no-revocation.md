---
id: ISSUE-AUTH-004
type: issue
severity: Medium
status: fixed
fixed_at: 2026-12-17
fixed_commit: 43fd6cf
source_files:
  - TaiNgheVN.Web/Services/JwtService.cs
  - TaiNgheVN.Web/Program.cs
  - TaiNgheVN.Web/Controllers/Api/AuthApiController.cs
  - TaiNgheVN.Web/Controllers/Api/OrdersApiController.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/UsersController.cs
  - TaiNgheVN.Web/Controllers/AccountController.cs
tags:
  - audit/auth
  - audit/auth/jwt
  - security-bypass
---

# ISSUE-AUTH-004 — JWT 24h không có cơ chế thu hồi (khoá tài khoản/đổi role/đổi mật khẩu không vô hiệu token)

## Summary
`JwtService` phát token HS256 sống 1440 phút (24h) nhúng sẵn roles; `AddJwtBearer` chỉ validate chữ ký/issuer/
audience/lifetime. Không có kiểm tra `SecurityStamp`, không có denylist/`jti` store, không có refresh token.
Trong khi đó cơ chế thu hồi của Identity (`SecurityStampValidatorOptions.ValidationInterval = 30s`) và các lệnh
`UpdateSecurityStampAsync` chỉ tác động cookie MVC.

## Severity rationale
- **Medium**: token bị khoá/đổi quyền/đổi mật khẩu vẫn dùng được tới 24h. Tác động hiện bị giới hạn vì API duy nhất
  cần Bearer là `/api/orders` (chỉ đọc đơn của chính chủ token) — không có API admin dùng JWT role. Tuy nhiên role
  claim nằm trong token nên khi thêm API phân quyền sẽ thành leo thang/thu hồi thất bại; việc token sống 24h cũng
  mở rộng cửa sổ khi token bị lộ.

## Evidence (paths/symbols/lines)
- [Verified] `TaiNgheVN.Web/Services/JwtService.cs:20` — `DefaultExpireMinutes = 1440`; `:37-52` — token chứa `sub`, `email`,
  `jti`, `ClaimTypes.Role` và `expires: UtcNow.AddMinutes(ExpireMinutes)`.
- [Verified] `TaiNgheVN.Web/Program.cs:248-262` — `TokenValidationParameters` chỉ gồm signing key/alg/issuer/audience/lifetime;
  không có `OnTokenValidated` đối chiếu DB/security stamp.
- [Verified] `Program.cs:132-136` — `ValidationInterval = 30s` chỉ là `SecurityStampValidatorOptions` (cookie Identity).
- [Verified] `TaiNgheVN.Web/Areas/Admin/Controllers/UsersController.cs:211-212` (đổi role → `UpdateSecurityStampAsync`),
  `:257` (khoá tài khoản → `UpdateSecurityStampAsync`).
- [Verified] `AccountController.cs:736-739` (đổi mật khẩu → `RefreshSignInAsync`), `:813-817` (reset mật khẩu → Identity đổi stamp).
- [Verified] `OrdersApiController.cs:12,28-54` — Bearer là API duy nhất dùng JWT; `UserId()` lấy từ claim token.
- [Verified] `appsettings.json:26-31` — `ExpireMinutes: 1440`.

## Expected vs Actual
- **Expected**: token bị từ chối ngay (hoặc trong vài phút) sau khi tài khoản bị khoá, đổi role, đổi/reset mật khẩu;
  hoặc vòng đời token ngắn + refresh token có revoke.
- **Actual**: token cũ tiếp tục hợp lệ đến hết `exp` (tối đa 24h) với đúng tập role chụp tại thời điểm cấp.

## Failure scenario & impact
1. User có token bị Admin khoá (`ToggleLock`) hoặc bị hạ vai trò (`EditRole`) do sự cố.
2. Cookie session của user bị thu hồi ≤30s, nhưng token mobile vẫn gọi `/api/orders` thành công đến 24h.
3. Khi có thêm API dùng `[Authorize(Roles="Admin")]` với Bearer, Admin bị hạ quyền vẫn giữ quyền admin đến hết hạn token.
4. Token bị lộ trong log/device: không thể revoke trước hạn.

## Drift dimension
Authorization/security + cross-layer contract (Identity security stamp vs JWT stateless validation).

## Recommended fix
- Gắn `SecurityStamp` (hoặc `tokenVersion`) vào JWT claim; trong `JwtBearerEvents.OnTokenValidated` đọc user theo id và từ chối
  nếu stamp/version/lockout lệch.
- Hoặc giảm `ExpireMinutes` (vd 60) + refresh token lưu DB có revoke.
- Bổ sung test: token cấp trước khi `UpdateSecurityStampAsync` phải bị 401 ở `/api/orders`.

## Verification steps
1. Lấy token qua `POST /api/auth/token`.
2. Gọi `GET /api/orders` → 200.
3. Admin `ToggleLock` hoặc đổi role/đổi mật khẩu user.
4. Gọi lại `GET /api/orders` với token cũ → sau fix phải 401 (hiện tại vẫn 200).

## Links
- [[BR-AUTH-06_jwt-mobile-api-auth]]
- Liên quan: [[ISSUE-AUTH-007_jwt-scheme-missing-api-500]] (cùng cấu hình JWT trong Program.cs)

## Fix Verification
- **Status:** fixed (wave 8) · **fix_commit:** `43fd6cf` · **red_commit:** `5ec077c` · **baseline:** `e6d3e97` (branch `fix/auth-jwt`, worktree `fix-auth-jwt`) · **merge HEAD:** `1964904`.
- **Root cause:** JWT chỉ validate signature/issuer/audience/lifetime; không gắn SecurityStamp vào token và không kiểm tra lại user khi validate → token cũ vẫn hợp lệ sau logout/đổi mật khẩu/khóa/xóa/đổi role/2FA tới hết hạn (24h).
- **Fix tóm tắt:** `JwtService.CreateToken` nhúng claim `sst` = `user.SecurityStamp` (chỉ `AuthApiController` gọi overload 4-arg với `user.SecurityStamp`; 3-arg còn cho test/legacy → fail-closed); thêm `JwtTokenRevocation.ValidateAsync` gắn vào `JwtBearerEvents.OnTokenValidated` (`Program.cs`): yêu cầu `userId` + `sst` non-empty (legacy token thiếu `sst` bị reject 401), load user qua `UserManager.FindByIdAsync`, fail-closed nếu user null/đã xóa, `SecurityStamp` rỗng/khác (Ordinal), hoặc `LockoutEnd` tương lai; `AccountController` rotate stamp (`UpdateSecurityStampAsync` + `RefreshSignInAsync` giữ cookie hiện tại) ở Logout/EnableAuthenticator/DisableTwoFactor/ResetRecoveryCodes; `UsersController` EditRole/ToggleLock đã rotate stamp; `AuthApiController.TokenRequest` sửa `[property:]` → `[Required, EmailAddress, StringLength]` để payload malformed trả 400 thay vì 500; cookie MVC scheme không đổi.
- **Files changed (6):** `TaiNgheVN.Web/Services/JwtService.cs`, `TaiNgheVN.Web/Services/JwtTokenRevocation.cs` (mới), `TaiNgheVN.Web/Program.cs`, `TaiNgheVN.Web/Controllers/Api/AuthApiController.cs`, `TaiNgheVN.Web/Controllers/AccountController.cs`, `TaiNgheVN.Tests/AuditFix_ISSUE-AUTH-004_Tests.cs` (mới).
- **Commands + raw result:**
  - Red `5ec077c` (chỉ thêm test file) — red rerun độc lập seq 439 (export `5ec077c`) → **7 failed / 2 passed** (SecurityStampRotation, PasswordChange, LockedAccount, DeletedAccount, LegacyTokenWithoutSst, Logout, ResetRecoveryCodes; Enable/Disable 2FA đã rotate sẵn pass); HEAD → 10/10 pass.
  - Targeted `AuditFix_ISSUE_AUTH_004` (worktree, real host process E2E + controller SQLite/Migrate) → Total 10, Passed 10, Failed 0, Skipped 0.
  - Pre-integration full `dotnet test TaiNgheVN.sln` (worktree) → Passed 576, Failed 0, Skipped 0, Total 576; `has-pending-model-changes` EXIT 0; không migration/model change.
  - Integrator wave 8 (seq 443, HEAD `1964904`): build succeeded 0 errors (1 pre-existing CS8602 warning `Edit.cshtml:147`), `Passed: 620, Failed: 0, Skipped: 0, Total: 620` (+54 từ wave 7D); 17 migrations coherent (không đổi); `has-pending-model-changes` EXIT 0; Web DB 11 applied + 6 pending deploy migrations.
- **Gate confirmations:** prover-med-c PASS (seq 426) · critic-8 PASS (seq 439) · integrator-4 wave 8 PASS (seq 443) · coordinator duyệt (seq 444).
- **Residual (non-blocking):** revocation là per-user global qua SecurityStamp (logout invalidates mọi session/device, không có per-token jti denylist; token lifetime vẫn 24h); mỗi request Bearer thêm 1 UserManager/DB lookup (correctness tradeoff); Admin EditRole/ToggleLock và email-token ResetPassword verify bằng code inspection + generic stamp-rotation E2E (không dedicated controller E2E); overload 3-arg `JwtService.CreateToken` còn cho test/legacy nhưng token tạo ra luôn fail Bearer (fail-closed); deploy change làm mọi JWT cũ thiếu `sst` invalid (user phải login lại — release note); `ValidateAsync` không try/catch quanh UserManager/DB lookup (infra exception → 500/deny, không bypass); lockout tạm hết hạn có thể dùng lại token nếu stamp không rotate (auto failed-login lockout), ToggleLock rotate stamp vĩnh viễn; E2E fixture spawn child `dotnet` + bind loopback port (nặng hơn unit test, timeout 45s/15s, phụ thuộc repo `bin/Debug`).

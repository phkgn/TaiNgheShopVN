---
id: ISSUE-AUTH-004
type: issue
severity: Medium
status: open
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

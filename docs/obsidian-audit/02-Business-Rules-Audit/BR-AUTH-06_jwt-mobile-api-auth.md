---
id: BR-AUTH-06
type: business-rule
severity: Medium
status: audited
source_files:
  - TaiNgheVN.Web/Controllers/Api/AuthApiController.cs
  - TaiNgheVN.Web/Controllers/Api/OrdersApiController.cs
  - TaiNgheVN.Web/Services/JwtService.cs
  - TaiNgheVN.Web/Program.cs
  - TaiNgheVN.Web/appsettings.json
tags:
  - audit/auth
  - audit/auth/jwt
---

# BR-AUTH-06 — JWT cho Mobile API (`/api/auth/token`, `/api/orders`)

## Rule statement
JWT chỉ được cấp khi `Jwt:Key` ≥ 32 ký tự (thiếu → 503, không ký bằng key yếu); token ký HMAC-SHA256, validate
issuer/audience/lifetime/signature; tài khoản bật 2FA không được cấp token; API đọc đơn chỉ trả đơn của chủ token;
cookie MVC và Bearer API tách biệt; token phải bị thu hồi khi khoá/đổi quyền/đổi mật khẩu.

## Source of truth
- `AuthApiController.cs:23-47` (cấp token), `JwtService.cs:20-52` (claims, hạn 1440 phút), `Program.cs:237-267` (cấu hình `AddJwtBearer`).
- `OrdersApiController.cs:10-68` (Bearer-only, lọc `UserId`).

## Cross-layer matrix [UI | FE | API | BE | DB]
| Layer | Evidence | Verdict |
| :--- | :--- | :--- |
| UI | Không có UI mobile trong repo | [Verified] N/A |
| FE | `wwwroot/js/*` không gọi `/api/auth/token` | [Verified] |
| API | `AuthApiController.cs:28-47` `[EnableRateLimiting("auth")]`, `CheckPasswordSignInAsync(lockoutOnFailure:true)`, từ chối 2FA (`:38-39`), trả `token/expiresInMinutes/user`; `OrdersApiController.cs:12,23-24,28-54` | [Verified] ổn phần cấp/đọc |
| BE | `JwtService.cs:37-52` claims `sub/email/jti` + `ClaimTypes.Role`; `Program.cs:250-261` `ValidateIssuerSigningKey`, `ValidAlgorithms=HmacSha256`, issuer/audience/lifetime, `ClockSkew 2m`; dev fallback key `:240-244`; thiếu key → không đăng ký scheme (`:245-267`) | [Verified] không validate `SecurityStamp`/DB → [[ISSUE-AUTH-004_jwt-no-revocation]], thiếu scheme khiến `/api/orders` 500 → [[ISSUE-AUTH-007_jwt-scheme-missing-api-500]] |
| DB | `SecurityStampValidatorOptions.ValidationInterval=30s` chỉ áp dụng cookie (`Program.cs:133-136`); JWT không đối chiếu DB | [Verified] |

## Consistency verdict
**Tạm ổn phần phát hành/validation, thiếu vòng thu hồi.** Token không thể bị thu hồi trước khi hết hạn 24h
(`JwtService.cs:20`, `appsettings.json:29`), kể cả sau khi Admin khoá tài khoản/đổi role (`UsersController.cs:211-212,257`).
Hiện chỉ `/api/orders` (đọc dữ liệu của chính mình) dùng JWT nên tác động bị giới hạn, nhưng sẽ lan rộng nếu thêm API admin.

## Gaps / edge cases
- [Verified] Tài khoản bật 2FA không thể dùng API (401 `requiresTwoFactor`) — fail-closed nhưng là khoảng trống chức năng,
  không có luồng 2FA/refresh token.
- [Verified] `UserId()` fallback cả `NameIdentifier` và `"sub"` (`OrdersApiController.cs:23-24`) nên không phụ thuộc
  `MapInboundClaims`; claim role ghi bằng URI `ClaimTypes.Role` nên `IsInRole` nhất quán (test `SecurityAuditTests.cs:150-190`).
- [Verified] Thiếu `Jwt:Key` ở Production (không có trong `appsettings*.json`, không có trong `Dockerfile`/`docker-compose.yml`)
  → `/api/auth/token` 503 đúng, nhưng `/api/orders` ném lỗi scheme chưa đăng ký → 500.
- [Unverified/Assumed] Không có refresh token/rotate key; nếu `Jwt:Key` đổi, mọi token cũ invalid ngay (đúng).

## Linked issues
- [[ISSUE-AUTH-004_jwt-no-revocation]]
- [[ISSUE-AUTH-007_jwt-scheme-missing-api-500]]

## Evidence
- `AuthApiController.cs:23-47`, `JwtService.cs:20-52`, `Program.cs:237-267`, `OrdersApiController.cs:10-68`, `appsettings.json:26-31`, `SecurityAuditTests.cs:150-190`, `SwarmHardeningTests.cs:344-385`.

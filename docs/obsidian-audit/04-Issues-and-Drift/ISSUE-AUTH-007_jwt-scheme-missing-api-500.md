---
id: ISSUE-AUTH-007
type: issue
severity: Low
status: open
source_files:
  - TaiNgheVN.Web/Program.cs
  - TaiNgheVN.Web/Controllers/Api/OrdersApiController.cs
  - TaiNgheVN.Web/Controllers/Api/AuthApiController.cs
  - TaiNgheVN.Web/appsettings.json
  - Dockerfile
  - docker-compose.yml
tags:
  - audit/auth
  - audit/auth/jwt
  - contract-drift
---

# ISSUE-AUTH-007 — Thiếu `Jwt:Key` (Production/Docker) → `/api/auth/token` trả 503 nhưng `/api/orders` ném 500 do scheme `Bearer` chưa đăng ký

## Summary
`AddJwtBearer("Bearer", ...)` chỉ được đăng ký khi `Jwt:Key` tồn tại và dài ≥ 32 ký tự (`Program.cs:245-263`).
Khi thiếu key (mặc định ở `appsettings.json`; `Dockerfile`/`docker-compose.yml` không set `Jwt__Key`),
`AuthApiController.Token` chủ động trả 503 (`AuthApiController.cs:32-33`), nhưng `OrdersApiController` gắn
`[Authorize(AuthenticationSchemes = "Bearer")]` (`OrdersApiController.cs:12`) vẫn endpoint được map → mọi request
`/api/orders*` ném `InvalidOperationException` (không có authentication handler cho scheme 'Bearer') → 500 JSON chung.

## Severity rationale
- **Low**: fail-closed (không rò dữ liệu, không bypass auth) nhưng là contract drift giữa 2 endpoint cùng API:
  token endpoint báo lỗi cấu hình có chủ đích, endpoint còn lại lỗi 500 khó chẩn đoán. Ảnh hưởng vận hành/mobile client
  khi deploy thiếu biến môi trường (trạng thái mặc định của docker-compose).

## Evidence (paths/symbols/lines)
- [Verified] `Program.cs:239-244` — fallback dev key chỉ khi `IsDevelopment()`.
- [Verified] `Program.cs:245-263` — `AddAuthentication().AddJwtBearer("Bearer", ...)` nằm trong `if (!string.IsNullOrEmpty(jwtKey) && jwtKey.Length >= 32)`.
- [Verified] `Program.cs:264-267` — nhánh else chỉ in cảnh báo console, không đăng ký scheme/không fail-fast.
- [Verified] `AuthApiController.cs:32-33` — `if (!_jwt.IsEnabled) return StatusCode(503, ...)`.
- [Verified] `OrdersApiController.cs:12` — `[Authorize(AuthenticationSchemes = "Bearer")]` (class-level, mọi action).
- [Verified] `appsettings.json:26-31` — không có `Jwt:Key`; `Dockerfile` và `docker-compose.yml` không set `Jwt__Key`.
- [Unverified/Assumed] Hành vi ném lỗi khi scheme không tồn tại thuộc `AuthorizationMiddleware`/`PolicyEvaluator`
  của ASP.NET Core 8 (không có integration test trong repo).

## Expected vs Actual
- **Expected**: khi JWT chưa cấu hình, `/api/orders` cũng trả 503/401 nhất quán (hoặc app fail-fast lúc khởi động),
  không lộ 500 khó hiểu cho client.
- **Actual**: `/api/auth/token` → 503 rõ ràng; `/api/orders`, `/api/orders/{id}` → 500 "Đã xảy ra lỗi hệ thống".

## Failure scenario & impact
1. Deploy bằng `docker-compose.yml` mặc định (không `Jwt__Key`).
2. Mobile gọi `/api/orders` với Bearer (hoặc không) → 500 mọi request; monitoring báo lỗi hệ thống giả, khó phân biệt
   với lỗi DB; client không biết cần cấu hình lại.
3. Nếu chỉ bật `/api/auth/token` được kiểm tra mà bỏ qua `/api/orders`, lỗi tồn tại âm thầm tới Production.

## Drift dimension
Cross-layer/config contract drift (endpoint token vs endpoint orders dùng chung JWT config) + error handling.

## Recommended fix
- Luôn đăng ký scheme `"Bearer"` (và trả 401/503 giàu thông tin qua `JwtBearerEvents.OnAuthenticationFailed`/middleware)
  khi thiếu key; hoặc bỏ `[Authorize(AuthenticationSchemes="Bearer")]` khỏi endpoint khi `JwtService.IsEnabled == false`
  (trả 503 có message cấu hình).
- Cân nhắc fail-fast lúc startup ở Production nếu `Jwt:Key` thiếu/ngắn.
- Cập nhật `Dockerfile`/`docker-compose.yml` (hoặc tài liệu env) nếu API mobile là tính năng bắt buộc.

## Verification steps
1. Chạy app Production không set `Jwt__Key`.
2. `POST /api/auth/token` → 503 (đúng).
3. `GET /api/orders` → hiện tại 500; sau fix phải 503/401 có JSON `{success:false,message}` rõ ràng.
4. Chạy lại với `Jwt__Key` ≥32 → token cấp được và `/api/orders` 200.
5. `dotnet test TaiNgheVN.Tests/TaiNgheVN.Tests.csproj`.

## Links
- [[BR-AUTH-06_jwt-mobile-api-auth]]
- [[BR-AUTH-10_identity-seeding-role-model]]
- Liên quan: [[ISSUE-AUTH-004_jwt-no-revocation]]

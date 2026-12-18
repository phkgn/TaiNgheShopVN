---
id: ISSUE-AUTH-007
type: issue
severity: Low
status: fixed
fixed_at: 2026-12-18
fixed_commit: 4887d44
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

## Fix Verification
- **Status:** fixed (batch wave 15-16) · **fix_commit:** `4887d44` · **red_commit:** `de1a686` · **baseline:** `1c0f4e2` (branch `fix/jwt-503`) · **integrator HEAD:** `92e854a`.
- **Root cause:** khi `Jwt:Key` thiếu/quá ngắn, `Program.cs` không đăng ký scheme `Bearer` nhưng các API `[Authorize(AuthenticationSchemes="Bearer")]` vẫn tham chiếu → `/api/orders`, `/api/orders/{id}`, `/api/auth/token` ném 500 thay vì lỗi cấu hình rõ ràng, không fail-closed nhất quán.
- **Fix tóm tắt:** thêm `DisabledJwtBearerAuthenticationHandler` (mới): scheme `Bearer` fail-closed, mọi request trả 503 JSON `{success=false, message=JwtService.NotConfiguredMessage}` (không xác thực thành công); `Program.cs` nhánh thiếu/short key đăng ký `AddScheme<AuthenticationSchemeOptions, DisabledJwtBearerAuthenticationHandler>("Bearer")` thay vì bỏ trống; nhánh key hợp lệ giữ nguyên `AddJwtBearer` (issuer/audience/algorithm/lifetime/ClockSkew + `OnTokenValidated` revocation AUTH-004); `AuthApiController` 503 body dùng `JwtService.NotConfiguredMessage`; `JwtService` thêm const message; cập nhật appsettings/Dockerfile/docker-compose/README (comment/placeholder, không commit secret); giữ Identity cookie scheme.
- **Files changed (9):** `TaiNgheVN.Web/Services/DisabledJwtBearerAuthenticationHandler.cs` (mới), `TaiNgheVN.Web/Program.cs`, `TaiNgheVN.Web/Controllers/Api/AuthApiController.cs`, `TaiNgheVN.Web/Services/JwtService.cs`, `TaiNgheVN.Web/appsettings.json`, `Dockerfile`, `docker-compose.yml`, `README.md`, `TaiNgheVN.Tests/AuditFix_ISSUE_AUTH_007_Tests.cs` (mới).
- **Commands + raw result:**
  - Red `de1a686` (chỉ thêm test file) — red rerun độc lập seq 716 → **2 failed / 1 passed** (MissingKey/ShortKey test fail với 500/no-scheme; ConfiguredKey pass baseline); HEAD → 3/3 pass.
  - Targeted `AuditFix_ISSUE_AUTH_007` (worktree, real host process Production) → Total 3, Passed 3, Failed 0, Skipped 0; related 99/99 pass; branch full `dotnet test TaiNgheVN.sln` → Passed 950, Failed 0, Skipped 0, Total 950; `has-pending-model-changes` EXIT 0.
  - Integrator batch wave 15-16 (seq 723, HEAD `92e854a`): build 0 errors (1 pre-existing CS8602 warning `Edit.cshtml:147`), `Passed: 1003, Failed: 0, Skipped: 0, Total: 1003` (+80); 22 migrations coherent; `has-pending-model-changes` EXIT 0; Web DB 11 applied + 11 pending deploy migrations.
- **Gate confirmations:** prover-rma7 PASS (seq 707) · critic-8 PASS (seq 716) · integrator-4 batch wave 15-16 PASS (seq 723) · coordinator duyệt (seq 724).
- **Residual (non-blocking):** hander fail-closed trả 503 cho mọi request Bearer kể cả missing/invalid token khi key chưa cấu hình (thay đổi contract từ 500 → 503 JSON; client cần handle 503); `AuthApiController.Token` vẫn có rate-limit `auth`; các endpoint khác dùng `[Authorize]` cookie (không dùng Bearer) không bị ảnh hưởng; test E2E spawn host process (nặng hơn unit test); key configured tests giữ nguyên; config secret vẫn phải set env ở production (README/Dockerfile hướng dẫn, không commit key); `JwtService.NotConfiguredMessage` text constant — không lộ thông tin nhạy cảm.

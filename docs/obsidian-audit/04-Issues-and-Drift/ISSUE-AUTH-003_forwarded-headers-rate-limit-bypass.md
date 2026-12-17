---
id: ISSUE-AUTH-003
type: issue
severity: High
status: fixed
fixed_at: 2026-12-17
fixed_commit: fe224cf
source_files:
  - TaiNgheVN.Web/Program.cs
  - docker-compose.yml
  - TaiNgheVN.Web/Controllers/Api/AuthApiController.cs
  - TaiNgheVN.Web/Controllers/AccountController.cs
  - TaiNgheVN.Web/Controllers/CheckoutController.cs
tags:
  - audit/auth
  - audit/auth/rate-limit
  - security-bypass
---

# ISSUE-AUTH-003 — Spoof `X-Forwarded-For` để vô hiệu hóa toàn bộ rate limiting

## Summary
`ForwardedHeadersOptions` được cấu hình với `KnownProxies.Clear()` và `KnownNetworks.Clear()`
(`Program.cs:50-56`), khiến middleware `UseForwardedHeaders()` chấp nhận `X-Forwarded-For` từ bất kỳ peer nào.
Rate limiter dùng `HttpContext.Connection.RemoteIpAddress` làm partition key (`Program.cs:74-75`), nên client
tự thay header mỗi request sẽ đổi partition → vượt mọi quota `auth` (10/phút), `checkout` (15/phút), global (200/phút).
`docker-compose.yml` expose Kestrel trực tiếp (`5037:8080`, không reverse proxy) nên header này là dữ liệu client.

## Severity rationale
- **High**: nullifies brute-force/spam/abuse controls trên login, register, forgot/reset password, token API,
  checkout/place-order. Identity lockout vẫn chặn 5 lần/5 phút cho một tài khoản cụ thể (giảm nhẹ brute-force
  đơn tài khoản), nhưng password spraying đa tài khoản, spam đăng ký/email, spam đơn/quét mã giảm giá trở lại.
  Mức độ phụ thuộc topology triển khai (nếu có proxy luôn ghi đè XFF thì giảm) [Unverified/Assumed với hạ tầng ngoài].

## Evidence (paths/symbols/lines)
- [Verified] `TaiNgheVN.Web/Program.cs:51-56` — `ForwardedHeaders = XForwardedFor | XForwardedProto; KnownNetworks.Clear(); KnownProxies.Clear();`.
- [Verified] `Program.cs:387` — `app.UseForwardedHeaders()` chạy trước `app.UseRateLimiter()` (`:501`).
- [Verified] `Program.cs:74-75` — `ClientIp(http) => http.Connection.RemoteIpAddress?.ToString() ?? "unknown"`.
- [Verified] `Program.cs:77-108` — global limiter, `"auth"`, `"checkout"` đều partition theo `ClientIp(http)`.
- [Verified] `docker-compose.yml:5-6` — `ports: "5037:8080"` ánh xạ thẳng Kestrel; không có nginx/traefik/caddy.
- [Verified] `Dockerfile` — `ASPNETCORE_URLS=http://+:8080`, không có proxy.
- [Verified] Policy áp dụng: `AccountController.cs:69,118,251,752,789`; `AuthApiController.cs:29`;
  `CheckoutController.cs:343,690,1024,1234`.
- [Unverified/Assumed] Middleware ForwardedHeaders chỉ bỏ qua kiểm tra proxy khi cả `KnownProxies` và `KnownNetworks`
  rỗng (hành vi chuẩn ASP.NET Core); chưa chạy PoC runtime trong repo này.

## Expected vs Actual
- **Expected**: `ClientIp` chỉ tin `X-Forwarded-For` từ reverse proxy đã biết (`KnownProxies`/`KnownNetworks`),
  client trực tiếp không thể đổi partition key.
- **Actual**: bất kỳ client nào cũng đặt `X-Forwarded-For: <ip>` để nhận partition mới → không bao giờ bị 429.

## Failure scenario & impact
1. Kẻ tấn công gửi `POST /Account/Login` với header `X-Forwarded-For` ngẫu nhiên mỗi request.
2. `RemoteIpAddress` thành IP giả → limiter `auth` đếm 1 request/partition → không bao giờ chạm 10/phút.
3. Kết hợp danh sách email/password (password spraying) hoặc spam `/api/auth/token`, `/Checkout/PlaceOrder`,
   `/Account/Register`, `/Account/ForgotPassword`.
4. Ngoài ra log/IP-based auditing bị nhiễu [Verified log không lưu IP nguồn ở mức app].

## Drift dimension
Architecture/config SSOT drift (proxy trust config vs deployment topology) + edge/security control bypass.

## Recommended fix
- Cấu hình `KnownProxies`/`KnownNetworks` đúng proxy thực tế (hoặc `ForwardedHeaders` chỉ khi thực sự sau proxy).
- Với docker-compose trực tiếp: bỏ `UseForwardedHeaders` (hoặc chỉ cho phép `KnownProxies` loopback/RFC1918 proxy).
- Nếu cần chịu được proxy đổi, dùng biến môi trường danh sách proxy và fail-fast nếu vừa clear vừa tin header.
- Bổ sung rate limit cho `HomeController.Subscribe` và `ProductsController.AddReview` (hiện không có policy nào).

## Verification steps
1. Chạy local: 11 request `POST /Account/Login` với `X-Forwarded-For: 1.2.3.<n>` khác nhau → hiện tại **không** có 429;
   sau fix phải có 429 khi cùng client thật.
2. 11 request cùng IP không header → phải 429.
3. Kiểm tra `/health` và request static không bị ảnh hưởng.

## Links
- [[BR-AUTH-08_rate-limiting-forwarded-headers]]
- Liên quan: [[BR-AUTH-01_role-authorization-stealth-admin]] (cùng pipeline Program.cs)
- Alias resolved: [[ISSUE-CART-009_rate-limit-ip-spoof-via-trusted-xff]]

## Fix Verification
- **Status:** fixed (wave 5, sau reject → rework) · **fix_commit:** `fe224cf` (rework; prior `f268529`) · **red_commit:** `be95de7` + follow-up red `9f4b3f1` · **baseline:** `0304a7b` (branch `fix/auth-xff`).
- **Files changed:** `TaiNgheVN.Web/Services/ClientIpSecurity.cs` (mới: opt-in `ForwardedHeaders:Enabled` default false; fail-closed validate `KnownProxies`/`KnownNetworks` canonical CIDR + `ForwardLimit` 1..10; luôn đăng ký `ForwardedHeadersOptions` với `ForwardedHeaders.None` + clear lists khi disabled để vô hiệu hóa ambient `ASPNETCORE_FORWARDEDHEADERS_ENABLED=true`; partition key chỉ dùng `Connection.RemoteIpAddress` đã normalize IPv4-mapped), `TaiNgheVN.Web/Program.cs` (chỉ `UseForwardedHeaders()` khi enabled, trước `UseRateLimiter()`; limiter dùng `ClientIpSecurity.ResolveClientIp`), `TaiNgheVN.Web/appsettings.json`, `TaiNgheVN.Web/appsettings.Production.json`, `docker-compose.yml`, `Dockerfile`, `README.md` (mặc định `ForwardedHeaders:Enabled=false`, hướng dẫn proxy opt-in + CIDR canonical), `TaiNgheVN.Tests/AuditFix_ISSUE-AUTH-003_Tests.cs` (mới, 26 case: real Kestrel E2E Production + parser/config/startup fail-closed).
- **Reject → rework (critic-4 seq 215):** (1) `ASPNETCORE_FORWARDEDHEADERS_ENABLED=true` ambient vẫn bật middleware framework tin mọi peer dù config disabled → bypass rate limit tái hiện được (15/15 request không 429); (2) `TryParseNetwork` kiểm tra sai bit (host-bit mask) nên từ chối CIDR canonical như `172.16.0.0/12`, `10.1.2.128/25`, `192.168.4.0/22` nhưng lại chấp nhận `0.0.0.0/0`. Cả hai đã sửa ở `fe224cf` + follow-up red `9f4b3f1` (E2E test ambient env; CIDR host-bit mask + reject `/0`; ForwardLimit cap 1..10; E2E KnownNetworks range).
- **Commands + raw result:**
  - Targeted `AuditFix_ISSUE_AUTH_003` → Total 26, Passed 26, Failed 0, Skipped 0.
  - Follow-up red rerun (export `9f4b3f1`) → Total 26, Passed 18, **Failed 8** (6 test gốc pass; 8 case mới fail đúng lỗ hổng reject).
  - Pre-integration full `dotnet test TaiNgheVN.sln` (worktree) → Failed 0, Passed 417, Skipped 0, Total 417.
  - Integrator wave 5 (seq 221, HEAD `c2ffb75`): build succeeded 0 errors (1 pre-existing CS8602 warning `Edit.cshtml:147`), `Passed: 420, Failed: 0, Skipped: 0, Total: 420`; `has-pending-model-changes` EXIT 0 ("No changes have been made to the model since the last migration."); same 12 migrations coherent, fresh DB migrate 2 lần ổn định.
- **Gate confirmations:** prover-xff PASS (seq 213, recheck seq 217) · critic-4 PASS (seq 219, sau reject seq 215) · integrator-2 wave 5 PASS (seq 221).
- **Alias resolved:** [[ISSUE-CART-009_rate-limit-ip-spoof-via-trusted-xff]].
- **Residual (non-blocking):** `AuditLogger.cs` vẫn dùng raw `Connection.RemoteIpAddress` (không có bypass spoof nhưng thiếu normalize IPv4-mapped/SSOT); chưa thêm rate limit cho `HomeController.Subscribe` / `ProductsController.AddReview` (ngoài root chính); limiter vẫn in-memory per instance; `ForwardedHeaders:Enabled=true` kết hợp ambient env chưa E2E test (explicit options đăng ký sau nên thắng); startup test dùng `GetFreeTcpPort` (rủi ro flake nhỏ).

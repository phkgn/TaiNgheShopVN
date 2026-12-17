---
id: ISSUE-AUTH-003
type: issue
severity: High
status: open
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

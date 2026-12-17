---
id: BR-AUTH-08
type: business-rule
severity: High
status: audited
source_files:
  - TaiNgheVN.Web/Program.cs
  - TaiNgheVN.Web/Controllers/AccountController.cs
  - TaiNgheVN.Web/Controllers/Api/AuthApiController.cs
  - TaiNgheVN.Web/Controllers/CheckoutController.cs
  - docker-compose.yml
tags:
  - audit/auth
  - audit/auth/rate-limit
---

# BR-AUTH-08 — Rate limiting & xác định client IP sau reverse proxy

## Rule statement
Các endpoint nhạy cảm (login/register/quên mật khẩu/token, checkout, đặt hàng) phải bị giới hạn tần suất
theo client thật; partition key phải không giả mạo được; toàn cục 200 req/phút/IP; chính sách `auth` 10/phút,
`checkout` 15/phút. Khi bật `RateLimiting:Enabled=true` (mặc định, Production true) các policy phải có hiệu lực.

## Source of truth
- `Program.cs:62-109`: `GlobalLimiter` fixed window 200/phút (`:77-86`), `auth` 10/phút (`:88-97`), `checkout` 15/phút (`:99-108`).
- `Program.cs:74-75`: `ClientIp(http) => http.Connection.RemoteIpAddress`.
- `Program.cs:50-56`: `ForwardedHeadersOptions` bật `XForwardedFor|XForwardedProto` và **clear** `KnownNetworks`/`KnownProxies`.
- `Program.cs:387` `UseForwardedHeaders()`, `:501` `UseRateLimiter()`.

## Cross-layer matrix [UI | FE | API | BE | DB]
| Layer | Evidence | Verdict |
| :--- | :--- | :--- |
| UI | Không liên quan | N/A |
| FE | Không liên quan | N/A |
| API | `AuthApiController.cs:29` `[EnableRateLimiting("auth")]`; `CheckoutController.cs:343,690,1024,1234` `checkout`; `AccountController.cs:69,118,251,752,789` `auth` | [Verified] phủ các endpoint đúng |
| BE | `LoginWith2fa` POST (`AccountController.cs:679`) không gắn rate limit (bù bằng lockout 5 lần/5 phút `Program.cs:126-127`); `HomeController.cs:75-108` Subscribe không rate limit; `ProductsController.cs:133` AddReview không rate limit | [Verified] chấp nhận được (rủi ro spam thấp), nhưng nên bổ sung Subscribe |
| DB | Không lưu bộ đếm; limiter in-memory per-instance (scale nhiều instance → quota nhân lên) | [Verified] |

## Consistency verdict
**Không ổn do key giả mạo được.** Logic limiter đúng, nhưng `ClientIp` lấy từ `RemoteIpAddress` sau khi
`ForwardedHeaders` chấp nhận `X-Forwarded-For` từ **mọi** peer (vì `KnownProxies`/`KnownNetworks` bị clear).
Kết hợp `docker-compose.yml:5-6` expose Kestrel trực tiếp (`5037:8080`, không reverse proxy) → client tự đặt
`X-Forwarded-For` để đổi partition key mỗi request → vô hiệu hóa toàn bộ rate limit. Xem
[[ISSUE-AUTH-003_forwarded-headers-rate-limit-bypass]].

## Gaps / edge cases
- [Verified] Limiter in-memory: nhiều instance/web farm sẽ có quota riêng (không phải bypass đơn node).
- [Verified] `RateLimiting:Enabled` có thể tắt bằng config (`Program.cs:63,79,90,101`) — Production đặt `true`
  (`appsettings.Production.json:12-14`).
- [Verified] Global limiter dùng chung 200/phút/IP cho cả người dùng sau NAT; có thể gây 429 oan (không phải lỗ hổng).
- [Unverified/Assumed] Nếu triển khai sau nginx có append `X-Forwarded-For` chuẩn, middleware lấy entry phải nhất
  (IP thật do proxy thêm) nên giảm tác động; nhưng repo không có cấu hình proxy nào kiểm chứng.

## Linked issues
- [[ISSUE-AUTH-003_forwarded-headers-rate-limit-bypass]]

## Evidence
- `Program.cs:50-56,62-109,387,501`, `docker-compose.yml:1-28`, `appsettings.Production.json:12-14`, `AccountController.cs:69,118,251,679,752,789`, `AuthApiController.cs:29`.

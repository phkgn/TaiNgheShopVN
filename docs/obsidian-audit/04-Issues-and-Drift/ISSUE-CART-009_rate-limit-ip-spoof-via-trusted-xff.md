---
id: ISSUE-CART-009
type: issue
severity: Medium
status: fixed
fixed_at: 2026-12-17
fixed_commit: fe224cf
source_files:
  - TaiNgheVN.Web/Program.cs
  - TaiNgheVN.Web/Controllers/CheckoutController.cs
  - TaiNgheVN.Web/Controllers/AccountController.cs
tags:
  - audit/cart
  - audit/issue
  - dimension/security
  - dimension/edge-cases
  - dimension/architecture
---

# ISSUE-CART-009 — `ForwardedHeaders` tin mọi proxy (`KnownNetworks/KnownProxies` bị clear) → spoof `X-Forwarded-For` để né rate limit `checkout`/`auth`

> **Resolved by [[ISSUE-AUTH-003_forwarded-headers-rate-limit-bypass]]** (fix commit `fe224cf`, wave 5; xem "Fix Verification" ở canonical issue). Alias file giữ lại để tra cứu dedupe.

## Summary
`Program.cs:51-56` cấu hình `ForwardedHeadersOptions` với `XForwardedFor | XForwardedProto` và **clear sạch** `KnownNetworks` + `KnownProxies`. Với ASP.NET Core, khi cả hai danh sách rỗng, middleware coi mọi peer là proxy tin cậy và ghi đè `HttpContext.Connection.RemoteIpAddress` bằng giá trị `X-Forwarded-For` do client gửi. Rate limiter dùng `ClientIp(http) = http.Connection.RemoteIpAddress` (`Program.cs:74-75`) cho global 200/phút, `auth` 10/phút và `checkout` 15/phút (`:77-108`); `UseForwardedHeaders()` chạy trước `UseRateLimiter()` (`:387` vs `:501`). Do đó bất kỳ client trực tiếp nào cũng có thể đổi `X-Forwarded-For` mỗi request để nhận bucket rate limit mới → né giới hạn checkout/login/register; đồng thời làm sai IP trong log/rate-limit partition.

## Severity rationale
Medium: không trực tiếp chiếm tài khoản hay sửa dữ liệu, nhưng vô hiệu hoá lớp chống brute-force/spam/abuse được thiết kế cho login (10/phút) và checkout (15/phút); kết hợp các lỗ hổng khác (double-submit/race, coupon dò) làm tăng khả năng khai thác. Mức độ phụ thuộc triển khai (nếu luôn có reverse proxy ghi đè XFF thì giảm, nhưng code hiện không giới hạn proxy nào). Chồng lấn phạm vi AUTH (ghi nhận, không tách trùng).

## Evidence (`[Verified]`)
- `Program.cs:51-56`:
  - `options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;`
  - `options.KnownNetworks.Clear(); options.KnownProxies.Clear();`
- `Program.cs:387` — `app.UseForwardedHeaders();` chạy trước `app.UseRateLimiter()` (`:501`).
- `Program.cs:74-75` — `ClientIp` đọc `http.Connection.RemoteIpAddress`.
- `Program.cs:77-108` — global 200/phút/IP; `auth`: 10/phút; `checkout`: 15/phút, partition key theo `ClientIp`.
- `AccountController.cs:69,118,251` — `[EnableRateLimiting("auth")]` trên Login/ExternalLogin/Register.
- `CheckoutController.cs:343,690,1024,1234` — `[EnableRateLimiting("checkout")]` trên PlaceOrder/PayWithMoMo/PlaceOrderJson/ConfirmBankTransferNotice.
- Không có middleware/whitelist nào khác giới hạn nguồn XFF (grep `ForwardedHeaders` chỉ thấy Program.cs:51-56).

## Expected vs Actual
- **Expected**: Chỉ tin `X-Forwarded-For` từ proxy nội bộ đã biết (cấu hình `KnownProxies`/`KnownNetworks` hoặc đọc danh sách từ config), client trực tiếp không thể giả IP; rate limit partition ổn định theo IP thật.
- **Actual**: Mọi IP được tin là proxy; client gửi header `X-Forwarded-For: <random>` sẽ được middleware gán làm `RemoteIpAddress`, mỗi giá trị tạo một bucket rate limiter riêng.

## Failure scenario & impact
1. Kẻ tấn công gửi 10 request login sai → bucket `auth` của IP thật đầy → bị 429.
2. Gửi tiếp request login/register/PlaceOrder với header `X-Forwarded-For: 10.0.0.<n>` thay đổi mỗi lần → `RemoteIpAddress` đổi → bucket mới → không bao giờ bị 429 (lockout tài khoản vẫn còn, nhưng rate-limit theo IP bị vô hiệu; có thể spray nhiều tài khoản/email hoặc spam PlaceOrder).
3. Tương tự né `checkout` 15/phút để spam đặt/ hủy hoặc thử coupon, và làm log/audit ghi IP giả.

## Drift dimension
- Security bypass: tin dữ liệu client kiểm soát (`X-Forwarded-For`).
- Architecture/deployment contract: cấu hình proxy trust không khớp với mô hình triển khai (reverse proxy cụ thể).
- Edge cases/abuse: rate limit partition dựa IP có thể bị xoay.

## Recommended fix
- Không clear `KnownProxies`/`KnownNetworks` một cách vô điều kiện: cấu hình danh sách proxy/network tin cậy qua `appsettings` (hoặc `ASPNETCORE_FORWARDEDHEADERS_ENABLED` + `KnownProxies`), mặc định chỉ loopback; hoặc dùng `ForwardedHeadersOptions.ForwardLimit` + xác thực proxy.
- Nếu chạy sau Nginx/Cloudflare, dùng `UseForwardedHeaders` chỉ cho IP của proxy đó (hoặc `UseHttpOverrides` tùy hạ tầng); tuyệt đối không tin XFF từ client trực tiếp.
- Cân nhắc rate limit thêm theo tài khoản/email cho `auth` để không phụ thuộc hoàn toàn IP.
- Verification: test gửi 16 request checkout với XFF random → sau fix vẫn phải nhận 429 ở request thứ 16 (tính theo IP kết nối thật).

## Verification steps
1. Chạy app không qua proxy; gửi 16 POST `/Checkout/PlaceOrder` (hoặc endpoint nhẹ có `EnableRateLimiting("checkout")`) kèm `X-Forwarded-For: 203.0.113.<n>` đổi mỗi request.
2. Hiện tại: không có 429 (mỗi bucket mới); sau fix: request thứ 16 (theo IP TCP) trả 429 JSON.
3. Gửi 11 request `/Account/Login` tương tự XFF random → hiện tại không 429; sau fix phải 429.
4. Kiểm tra log IP không còn giá trị XFF giả.

## Links
- [[BR-CART-08_checkout-request-validation-and-abuse-guards]]
- [[01-System-Design-Map]]
- [[00-Audit-Dashboard]]
- Resolved by: [[ISSUE-AUTH-003_forwarded-headers-rate-limit-bypass]] (fix `fe224cf`, prover-xff seq 217 · critic-4 seq 219 · integrator wave 5 seq 221)

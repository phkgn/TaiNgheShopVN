---
id: BR-AUTH-09
type: business-rule
severity: Medium
status: audited
source_files:
  - TaiNgheVN.Web/Program.cs
  - TaiNgheVN.Core/Security/HtmlSanitizer.cs
  - TaiNgheVN.Web/Views/Products/Details.cshtml
  - TaiNgheVN.Web/wwwroot/js/chat.js
  - TaiNgheVN.Web/Views/Shared/_Layout.cshtml
tags:
  - audit/auth
  - audit/auth/headers
---

# BR-AUTH-09 — Security headers, CSP, chống lộ stack trace & XSS output encoding

## Rule statement
Mọi response phải có header bảo vệ (nosniff, frame deny, referrer policy, permissions policy, CSP);
lỗi không rò stack trace/đường dẫn; dữ liệu người dùng render phải được encode/sanitize; route nội bộ
(email dump, sent-emails) không được truy cập công khai; CSP phải là lớp phòng thủ XSS thực chất.

## Source of truth
- `Program.cs:420-456` CSP + headers middleware; `:347-375` exception handler JSON/HTML; `:377-380` HSTS;
  `:389-407` chặn `/sent-emails`; `:458-489` static files cache; `:491-498` status code pages.
- `Program.cs:20` tắt header `Server`.

## Cross-layer matrix [UI | FE | API | BE | DB]
| Layer | Evidence | Verdict |
| :--- | :--- | :--- |
| UI | `Products/Details.cshtml:12,363-365` mô tả sản phẩm qua `HtmlSanitizer.Sanitize` rồi `Html.Raw`; `review.Comment` render encode `@review.Comment` (`:492-494`); các view khác dùng `@...` Razor encode; `TempData` cũng encode | [Verified] không tìm thấy XSS sink đã xác minh |
| FE | `chat.js` dùng `textContent` (`render`), không `innerHTML` cho message; `site.js:323` escape `escapeHtml(query)`; các chỗ `innerHTML` còn lại là markup tĩnh/server-rendered partial | [Verified] ổn |
| API | Lỗi JSON trả `{success:false,message,traceId}` không có exception detail (`Program.cs:349-371`) | [Verified] ổn |
| BE | `HtmlSanitizer.cs:47-238` allowlist tag/attr, chặn `on*`, scheme `javascript:/data:/vbscript:`, drop `script/style/iframe/svg/...`; test `SecurityAuditTests.cs:107-128` | [Verified] ổn |
| DB | Không liên quan | N/A |

## Consistency verdict
**Tạm ổn phần XSS/headers phòng thủ nhiều lớp, yếu ở CSP.** CSP (`Program.cs:438-445`) chứa
`script-src 'self' 'unsafe-inline' ...` và `style-src 'self' 'unsafe-inline' ...` → bất kỳ XSS inline nào
(hoặc inline script hợp lệ bị lạm dụng qua DOM clobbering) sẽ thực thi; `img-src 'self' data: https:` mở mọi HTTPS.
Xem [[ISSUE-AUTH-006_csp-unsafe-inline]]. Không có XSS đã xác minh nào khác trong phạm vi AUTH.

## Gaps / edge cases
- [Verified] Middleware header đặt header trước `await next()` (`Program.cs:449-455`) nên vẫn có header trên response
  lỗi/static; nhánh JSON exception (`:349-371`) chạy trước middleware header nhưng header đã được set khi pipeline
  chạy qua middleware — [Unverified/Assumed] cần kiểm chứng runtime nếu exception xảy ra trước middleware header.
- [Verified] CSP `connect-src` cho phép `ws: wss:` (SignalR) và `form-action` mở các origin MoMo/Google/Facebook
  (`Program.cs:422-437`) — cần thiết cho OAuth/MoMo, nhưng rộng.
- [Verified] Không có cache header `no-store` cho trang tài khoản/checkout; `ResponseCaching` bật toàn cục
  (`Program.cs:209,409`) chỉ cache GET không có `[ResponseCache]`/cookie? — [Unverified/Assumed] cần kiểm chứng
  `UseResponseCaching` không cache response có cookie auth (mặc định middleware không cache khi request có
  `Authorization`/cookie? thực tế response caching chỉ cache khi có `[ResponseCache]` attribute hoặc profile) → thấp.

## Linked issues
- [[ISSUE-AUTH-006_csp-unsafe-inline]]

## Evidence
- `Program.cs:20,347-456,458-498`, `HtmlSanitizer.cs`, `Products/Details.cshtml:12,363-365,492-494`, `chat.js:10-27`, `SecurityAuditTests.cs:107-133`.

---
id: ISSUE-AUTH-006
type: issue
severity: Low
status: open
source_files:
  - TaiNgheVN.Web/Program.cs
  - TaiNgheVN.Web/Views/Shared/_Layout.cshtml
  - TaiNgheVN.Web/Areas/Admin/Views/Dashboard/Index.cshtml
tags:
  - audit/auth
  - audit/auth/headers
  - hardening
---

# ISSUE-AUTH-006 — CSP cho phép `'unsafe-inline'` cho script/style → lớp phòng thủ XSS không có hiệu lực

## Summary
CSP header (`Program.cs:438-445`) đặt `script-src 'self' 'unsafe-inline' https://cdn.jsdelivr.net https://cdnjs.cloudflare.com`
và `style-src 'self' 'unsafe-inline' ...`. Vì `'unsafe-inline'` cho script, mọi inline script/handler (kể cả nội dung
chèn qua XSS vào thẻ script/inline event handler) đều được trình duyệt thực thi; CSP không còn là lớp giảm thiểu XSS.
Các view hiện dựa nhiều vào inline script/event handler nên CSP đang bị nới để chạy được.

## Severity rationale
- **Low**: không có XSS sink đã xác minh trong phạm vi AUTH (Razor encode mặc định; product description qua
  `HtmlSanitizer`; chat dùng `textContent`; JSON nhúng dùng `JsonSerializer` escape HTML). Đây là lỗ hổng
  defense-in-depth: bất kỳ XSS mới nào (view/JS thêm sau) sẽ thực thi ngay thay vì bị CSP chặn. Không tính Critical/High
  khi chưa có sink khai thác được.

## Evidence (paths/symbols/lines)
- [Verified] `TaiNgheVN.Web/Program.cs:438-445` — `"script-src 'self' 'unsafe-inline' https://cdn.jsdelivr.net https://cdnjs.cloudflare.com; "`,
  `"style-src 'self' 'unsafe-inline' ..."`, `img-src 'self' data: https:` (mở mọi HTTPS).
- [Verified] `Program.cs:447-456` — header được set trên mọi response (tốt), nhưng giá trị CSP yếu.
- [Verified] `Views/Shared/_Layout.cshtml:58,313` — inline `<script>` block; `Areas/Admin/Views/Dashboard/Index.cshtml:327-329`
  dùng `@Html.Raw(JsonSerializer.Serialize(...))` trong script; nhiều view dùng `onclick`/`onsubmit` inline.
- [Verified] Sink đã kiểm tra không khai thác được: `Products/Details.cshtml:12,363-365` (HtmlSanitizer allowlist),
  `:492-494` (`@review.Comment` encode), `wwwroot/js/chat.js` (`textContent`), `site.js:323` (escapeHtml).
- [Unverified/Assumed] Không có kiểm thử CSP runtime (header thực tế trên browser) trong repo.

## Expected vs Actual
- **Expected**: `script-src` không chứa `'unsafe-inline'`; inline script hợp lệ dùng nonce/hash; `style-src` hạn chế
  hoặc dùng nonce; `img-src` chỉ domain ảnh cần thiết.
- **Actual**: `'unsafe-inline'` cho cả script và style; CDN script không có SRI (`cdnjs.cloudflare.com/.../signalr.min.js`).

## Failure scenario & impact
1. Một view/JS mới render dữ liệu người dùng vào `innerHTML` hoặc URL `javascript:` (XSS).
2. CSP hiện tại không chặn inline script/event handler → payload thực thi, đánh cắp cookie/AJAX token, thực hiện hành động
   thay người dùng (đặc biệt nguy hiểm với tài khoản Admin/Manager).
3. Thêm nữa, nếu CDN bị xâm nhập, script từ `cdnjs`/`jsdelivr` chạy không cần SRI.

## Drift dimension
Architecture/hardening + cross-layer (CSP policy vs thực tế inline code trong views).

## Recommended fix
- Chuyển toàn bộ inline script trong Razor sang file JS tĩnh (hoặc gắn `nonce` theo request cho các script khởi tạo dữ liệu).
- Thay `onclick`/`onsubmit` bằng `addEventListener`/data-attribute.
- CSP mới: bỏ `'unsafe-inline'` ở `script-src` (nonce hoặc hash), dùng `style-src` nonce/self, chặn `img-src` dải `https:` quá rộng,
  bật `object-src 'none'`; thêm SRI cho script CDN hoặc self-host.
- Thêm bước kiểm tra header CSP trong `ProductionHardeningTests`/`SecurityAuditTests` (assert không chứa `unsafe-inline`).

## Verification steps
1. Build + chạy app, kiểm tra `curl -I /` có CSP không chứa `'unsafe-inline'`.
2. Mở các trang chính (Home, Products/Details, Checkout, Admin Dashboard, Chat widget) xác nhận không lỗi CSP console.
3. Thử chèn `<script>alert(1)</script>`/`<img src=x onerror=alert(1)>` vào mô tả sản phẩm và tên/comment review → không thực thi.
4. `dotnet test`.

## Links
- [[BR-AUTH-09_security-headers-csp-xss]]
- Liên quan: [[BR-AUTH-03_external-oauth-account-linking]] (form-action/OAuth origins trong CSP)

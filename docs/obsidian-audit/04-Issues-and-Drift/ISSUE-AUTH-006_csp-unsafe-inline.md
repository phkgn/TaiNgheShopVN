---
id: ISSUE-AUTH-006
type: issue
severity: Low
status: fixed
fixed_at: 2026-12-18
fixed_commit: 54b2b6b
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

## Fix Verification
- **Status:** fixed (batch wave 17) · **fix_commit:** `54b2b6b` (rework; prior `13167e6`) · **red_commit:** `d051618` + rework `b3e4f26` · **baseline:** `92e854a` (branch `fix/csp-nonce`) · **integrator HEAD:** `33939b9`.
- **Root cause:** CSP cho phép `script-src 'unsafe-inline'`/`style-src 'unsafe-inline'` (và inline handlers/styles, CDN script) → XSS mitigation yếu; thay thế bằng nonce per request và externalize inline script/style/handler.
- **Fix tóm tắt:** thêm `CspPolicy` (Web/Services): nonce 128-bit base64url mới mỗi request + `BuildHeader`; middleware `Program.cs` phát header CSP không còn `unsafe-inline`, script/style/connect/img/font/frame… siết đúng nguồn; `_ViewImports` root/Admin import `Services`, `_Layout`/`_AdminLayout` gắn `nonce` cho inline script, self-host SignalR; Dashboard self-host Chart.js + nonce; BankGateway nonce style/script + `data-bank-result` listeners; toàn bộ Razor inline script/style có `nonce`; inline `on*` handlers thay bằng `data-confirm`/`data-auto-submit`/`data-fill-email`/`data-bank-result` + delegated listeners (`site.js`, `_AdminLayout`, Products Details/Edit/Create, Login, Inventory CreatePO); inline style attr thay CSS class (`components/storefront/admin.css`); self-host `chart.umd.min.js` (Chart.js 4.4.7) + SignalR; `img-src 'self' data: https://img.vietqr.io` exact origin (cho QR VietQR); giữ form-action/OAuth origins.
- **Files changed (54):** `TaiNgheVN.Web/Services/CspPolicy.cs` (mới), `Program.cs`, `_ViewImports.cshtml` (root + Admin), `_Layout.cshtml`, `_AdminLayout.cshtml`, `Dashboard/Index.cshtml`, `BankGateway`, các view/JS/CSS liên quan (Products/Details, Edit, Create, Login, Inventory/CreatePO, site.js, storefront.css, admin.css), `chart.umd.min.js` + signalr self-host, `TaiNgheVN.Tests/AuditFix_ISSUE_AUTH_006_Tests.cs` + `CspPolicyTests` (mới).
- **Reject → rework (đã đóng):** prover-med-a REJECT seq 746: CSP `img-src 'self' data:` chặn ảnh VietQR `https://img.vietqr.io/...` trên trang BankTransfer pending → QR hỏng ở Production. Rework red `b3e4f26` / fix `54b2b6b`: thêm hằng `VietQrImageOrigin="https://img.vietqr.io"` vào `img-src` (exact origin, không wildcard, không bare https:), test `CspPolicyTests` derive origin từ `VietQrOptions.BuildQrImageUrl` thật + assert header chứa đúng origin, không chứa `*`/bare scheme; prover-med-a final PASS seq 756; critic-7 PASS seq 761.
- **Commands + raw result:**
  - Red `d051618` (chỉ thêm test file) — red proof: baseline CSP `unsafe-inline`/inline handler; HEAD rework → targeted 12/12 pass.
  - Targeted `AuditFix_ISSUE_AUTH_006` (worktree) → Total 12, Passed 12, Failed 0, Skipped 0; related 282/282 pass; branch full `dotnet test TaiNgheVN.sln` → Passed 1015, Failed 0, Skipped 0, Total 1015.
  - Integrator batch wave 17 (seq 770, HEAD `33939b9`): build 0 errors (1 pre-existing CS8602 warning `Edit.cshtml:147`), `Passed: 1065, Failed: 0, Skipped: 0, Total: 1065` (+62); 22 migrations coherent; `has-pending-model-changes` EXIT 0; Web DB 11 applied + 11 pending deploy migrations.
- **Gate confirmations:** prover-med-a PASS recheck (seq 756; sau reject seq 746 → rework `54b2b6b`) · critic-7 PASS (seq 761) · integrator-4 batch wave 17 PASS (seq 770) · coordinator duyệt (seq 771).
- **Residual (non-blocking):** CSP `img-src` phụ thuộc exact origin `https://img.vietqr.io` (nếu VietQR đổi domain/self-host phải cập nhật `CspPolicy.VietQrImageOrigin`); nonce trong Razor inline script — script load sau khi DOM (delegated listeners) cần QA browser thật (test CSP header + source/self-host file, không Playwright); self-host Chart.js/SignalR tăng repo size (~206KB chart); CSS class thay inline style có thể thay đổi nhẹ giao diện; `unsafe-eval` vẫn không có (Chart.js/SignalR không cần); form-action/OAuth origins giữ theo BR-AUTH-03; report-only chưa dùng (enforce trực tiếp).

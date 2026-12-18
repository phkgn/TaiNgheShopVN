---
id: ISSUE-MSG-006
type: issue
severity: Medium
status: fixed
fixed_at: 2026-12-18
fixed_commit: 0b4a675
source_files:
  - TaiNgheVN.Web/Controllers/HomeController.cs
  - TaiNgheVN.Web/Views/Shared/_Layout.cshtml
  - TaiNgheVN.Web/Views/Home/Index.cshtml
  - TaiNgheVN.Web/wwwroot/css/storefront.css
  - PROJECT_CONTEXT.md
tags:
  - audit/msg
  - audit/issue
  - dimension/cross-layer-contract
  - dimension/ui-be-drift
---

# ISSUE-MSG-006 — Endpoint `/Home/Subscribe` mồ côi: không có form UI, TempData `NewsletterSuccess`/`NewsletterError` không được render

## Summary
`HomeController.Subscribe` (`POST /Home/Subscribe`) được khai báo trong `PROJECT_CONTEXT.md` và CSS `.newsletter-band` tồn tại trong `storefront.css`, nhưng toàn bộ `Views/**` + JS không có form/button nào gọi endpoint này. Ngoài ra controller ghi `TempData["NewsletterSuccess"]` / `TempData["NewsletterError"]`, trong khi `_Layout.cshtml` chỉ render `TempData["Info"|"Success"|"Error"]` → ngay cả khi gọi trực tiếp, người dùng không bao giờ thấy phản hồi thành công/lỗi.

## Severity rationale
**Medium** — tính năng newsletter public coi như không tồn tại trên storefront dù backend + CSS + tài liệu route đầy đủ; admin vẫn thấy dữ liệu seed trong `/Admin/Subscribers` nên dễ tưởng tính năng hoạt động. Không ảnh hưởng bảo mật/thanh toán.

## Evidence
- `TaiNgheVN.Web/Controllers/HomeController.cs:75-108` — `[HttpPost, ValidateAntiForgeryToken] Subscribe(string? email)`: set `TempData["NewsletterError"]` (dòng 84), `TempData["NewsletterSuccess"]` (91, 99, 105), `RedirectToAction(nameof(Index))` [Verified].
- `TaiNgheVN.Web/Views/Shared/_Layout.cshtml:166-177` — chỉ có `TempData["Info"]`, `TempData["Success"]`, `TempData["Error"]`; không có `NewsletterSuccess`/`NewsletterError` [Verified].
- Grep toàn repo cho `Subscribe`/`Newsletter`: chỉ match `HomeController.cs`, `PROJECT_CONTEXT.md:126,704,772`, CSS `storefront.css:1722-1804`, `admin` views, `DemoDataSeeder`; **không có `.cshtml`/`.js` nào có form hoặc `asp-action="Subscribe"`** (chỉ mock `wwwroot/design-mocks/g-liquid-glass-aurora.html:633` có `newsletterForm` demo) [Verified].
- `TaiNgheVN.Web/wwwroot/css/storefront.css:1722-1804` định nghĩa `.newsletter-band`, `.newsletter-band form` nhưng không được dùng trong bất kỳ view nào [Verified].
- `TaiNgheVN.Web/Views/Home/Index.cshtml` không có section newsletter/form email (đã đọc toàn bộ 562 dòng) [Verified].

## Expected vs Actual
- **Expected:** storefront có form đăng ký nhận tin (trong footer/trang chủ) gửi POST `/Home/Subscribe` kèm anti-forgery token, hiển thị thông báo thành công/đã đăng ký/email không hợp lệ tương ứng; hoặc nếu bỏ tính năng thì xóa endpoint + CSS + tài liệu.
- **Actual:** không có entry point UI; endpoint chỉ gọi được bằng tay/script; phản hồi luôn bị mất do key TempData không được layout đọc.

## Failure scenario & impact
1. Khách truy cập trang chủ/footer muốn đăng ký nhận tin → không có ô nhập/form nào.
2. Nếu ai đó tự POST (hoặc sau này thêm form nhưng quên TempData key): redirect về `/` không có thông báo success/error nào.
3. Admin `/Admin/Subscribers` vẫn có 18 email seed → tưởng luồng public hoạt động; thực tế không thu được subscriber mới từ storefront.

## Drift dimension
Cross-layer contract drift (UI thiếu so với BE route; TempData keys không khớp Layout) + dead code/unused CSS.

## Recommended fix
- Thêm partial/footer form `method="post" asp-controller="Home" asp-action="Subscribe"` + `@Html.AntiForgeryToken()`, input email + nút; render phản hồi qua `TempData["Success"]`/`TempData["Error"]` (đổi key trong controller cho thống nhất) hoặc bổ sung render `NewsletterSuccess`/`NewsletterError` trong layout/Home.
- Cân nhắc thêm `EnableRateLimiting` riêng cho Subscribe và double opt-in/unsubscribe nếu là newsletter thực thụ.
- Nếu tính năng không còn dùng: xóa controller action + CSS + cập nhật `PROJECT_CONTEXT.md:704` để tránh tài liệu sai.

## Verification steps
1. Render trang chủ (desktop + mobile) → thấy form newsletter, nhập email hợp lệ → 302 về `/` kèm thông báo "Đăng ký nhận tin thành công".
2. Nhập email trùng (khác hoa/thường) → thông báo "Email này đã đăng ký nhận tin!", không tạo bản ghi mới; kiểm tra DB unique email.
3. Nhập email sai → thông báo "Email không hợp lệ."; POST thiếu anti-forgery token → 400.

## Links
- Source rule: [[BR-MSG-05_newsletter-subscribers]]
- Related: [[ISSUE-MSG-010_subscriber-email-length-limit-drift]], [[ISSUE-MSG-015_subscribers-admin-list-truncated-500]]
- Vault: [[01-System-Design-Map]] · [[00-Audit-Dashboard]]

## Fix Verification
- **Status:** fixed (wave 9) · **fix_commit:** `0b4a675` · **red_commit:** `19dd91f` · **baseline:** `1964904` (branch `fix/newsletter`, worktree `fix-newsletter`) · **merge HEAD:** `e81a3ea`.
- **Root cause:** `/Home/Subscribe` không có form UI trên storefront; controller set `TempData["NewsletterSuccess"]`/`TempData["NewsletterError"]` không được `_Layout` render (`NewsletterSuccess/Error` orphan) → user không thấy feedback; duplicate check so sánh case-sensitive `s.Email == email` bỏ lỡ legacy row mixed-case.
- **Fix tóm tắt:** thêm section `#newsletter` trong `Home/Index.cshtml` với form `asp-controller="Home" asp-action="Subscribe" method="post" asp-antiforgery="false"` + `@Html.AntiForgeryToken()` tường minh, input email labeled (`id=newsletterEmail`, `name=email`, `type=email`, `autocomplete=email`, `inputmode=email`, `maxlength=254`, `required`, `aria-describedby=newsletterHint`), button submit + hint; `_Layout.cshtml` render `TempData Info/Success` với `role=status aria-live=polite`, `Error` với `role=alert`; controller chuyển toàn bộ feedback sang key chuẩn `TempData["Success"]`/`TempData["Error"]` (không còn `NewsletterSuccess/Error`), giữ normalize `Trim().ToLowerInvariant()`, reject rỗng/>254/invalid `MailAddress`/display-name/comma, dedupe case-insensitive `s.Email.ToLower() == normalized` (nhận legacy mixed-case), insert normalized (`IsActive=true`), catch `DbUpdateException` unique-index race → success "đã đăng ký" + `ChangeTracker.Clear()`, PRG redirect Index; error text cố định "Email không hợp lệ." không echo địa chỉ; thêm CSS hint + `min-width:0`; cập nhật `PROJECT_CONTEXT.md`; giữ `[HttpPost, ValidateAntiForgeryToken]`.
- **Files changed (6):** `TaiNgheVN.Web/Controllers/HomeController.cs`, `TaiNgheVN.Web/Views/Home/Index.cshtml`, `TaiNgheVN.Web/Views/Shared/_Layout.cshtml`, `TaiNgheVN.Web/wwwroot/css/storefront.css`, `PROJECT_CONTEXT.md`, `TaiNgheVN.Tests/AuditFix_ISSUE_MSG-006_Tests.cs` (mới).
- **Commands + raw result:**
  - Red `19dd91f` (chỉ thêm test file) — targeted `AuditFix_ISSUE_MSG_006` → Total 14, **Failed 13**, Passed 1 (1 pass = POST/antiforgery guard; fail: form view, layout role/TempData, CSS, invalid-email standard Error ×7 theory rows, valid Success, duplicate khác case, legacy mixed-case duplicate); red rerun độc lập seq 467 → 13 failed / 1 passed.
  - Targeted `AuditFix_ISSUE_MSG_006` (worktree, real HomeController + SQLite `MigrateAsync` + MemoryCache) → Total 14, Passed 14, Failed 0, Skipped 0.
  - Pre-integration full `dotnet test TaiNgheVN.sln` (worktree) → Passed 634, Failed 0, Skipped 0, Total 634; không migration/model change.
  - Integrator wave 9 (seq 482, HEAD `e81a3ea`): build succeeded 0 errors (1 pre-existing CS8602 warning `Edit.cshtml:147`), `Passed: 673, Failed: 0, Skipped: 0, Total: 673` (+53 từ wave 8); 18 migrations coherent; `has-pending-model-changes` EXIT 0; fresh DB migrate 2 lần ổn định; Web DB 11 applied + 7 pending deploy migrations.
- **Gate confirmations:** prover-med-a PASS (seq 459) · critic-8 PASS (seq 467) · integrator-4 wave 9 PASS (seq 482) · coordinator duyệt (seq 483).
- **Residual (non-blocking):** server nhận email tới 254 ký tự + form `maxlength=254` nhưng `Subscriber` entity/DB khai `StringLength(200)`/`HasMaxLength(200)` (SQLite không enforce nên 201-254 vẫn lưu; provider khác có thể throw và bị catch thành "already registered") — [[ISSUE-MSG-010_subscriber-email-length-limit-drift]] vẫn open; `Subscribe` chưa có rate-limit riêng (chỉ global 200 req/min/IP; spam token hợp lệ vẫn thêm tới quota global); SQLite `lower()` chỉ fold ASCII → legacy non-ASCII uppercase có thể không match pre-check (DB unique index case-sensitive, có thể thêm row trùng case non-ASCII; path insert vẫn lowercase); duplicate response tiết lộ email đã subscribe (enumeration, pre-existing); view/layout/CSS test là source-text + build Razor, không browser render; `catch(DbUpdateException)` map mọi lỗi insert thành "already registered" (pre-existing).

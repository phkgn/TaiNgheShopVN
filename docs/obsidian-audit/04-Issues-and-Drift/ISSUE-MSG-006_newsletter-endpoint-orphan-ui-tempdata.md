---
id: ISSUE-MSG-006
type: issue
severity: Medium
status: open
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

---
id: BR-MSG-04
type: business-rule
severity: High
status: audited
source_files:
  - TaiNgheVN.Core/Interfaces/IEmailSender.cs
  - TaiNgheVN.Infrastructure/Services/SmtpEmailSender.cs
  - TaiNgheVN.Infrastructure/Services/SmtpEmailOptions.cs
  - TaiNgheVN.Infrastructure/Services/LocalFileEmailSender.cs
  - TaiNgheVN.Web/Program.cs
  - TaiNgheVN.Web/Controllers/AccountController.cs
  - TaiNgheVN.Web/Controllers/CheckoutController.cs
  - TaiNgheVN.Web/appsettings.json
  - TaiNgheVN.Web/appsettings.Production.json
  - Dockerfile
tags:
  - audit/msg
  - audit/business-rule
  - domain/email
---

# BR-MSG-04 — Gửi email giao dịch (SMTP / fallback file)

## Rule statement
- Email giao dịch: xác thực tài khoản (ConfirmEmail), đặt lại mật khẩu (ForgotPassword), xác nhận đơn hàng (Checkout) đi qua `IEmailSender.SendEmailAsync`.
- Có cấu hình `Email:Smtp` (Username/Password) → gửi thật qua SMTP (TLS, timeout 5–60s, From = `FromEmail` hoặc `Username`).
- Chưa cấu hình → **fallback dev-only** sang `LocalFileEmailSender` lưu HTML vào `wwwroot/sent-emails/` (README: "ở dev khi chưa có credentials"); HTTP truy cập thư mục này bị chặn 404.
- Email phải HTML-encode dữ liệu người dùng; link dùng `Site:BaseUrl` khi có; lỗi gửi email ở checkout không được làm hỏng đơn đã tạo.

## Source of truth
`TaiNgheVN.Infrastructure/Services/SmtpEmailSender.cs`, `SmtpEmailOptions.cs`, `LocalFileEmailSender.cs`, `TaiNgheVN.Web/Program.cs:201-205,389-407`, callers `AccountController.cs:278-292,759-770`, `CheckoutController.cs:846-880`.

## Cross-layer matrix
| Layer | Evidence | Ghi chú |
|---|---|---|
| UI | Không có UI cấu hình SMTP (qua appsettings/user-secrets/env); thông báo thành công sau Register/ForgotPassword dựa vào `TempData` (`AccountController.cs:290,772`). Trang ConfirmEmail/ResetPassword hiển thị kết quả token (`Views/Account/ConfirmEmail.cshtml`). | [Verified] |
| FE | Không có. | [Verified] |
| API/BE | `Program.cs:202-205` bind `Email:Smtp`, `IEmailSender → SmtpEmailSender` scoped, `LocalFileEmailSender` scoped. `AccountController.cs:282-288` build confirm link + encode + gửi (không try/catch); `:761-769` reset link gửi (không try/catch). `CheckoutController.cs:846-879` encode HTML + `try/catch` log warning, bỏ qua nếu `recipientEmail` trống. `BuildAbsoluteActionUrl` (`AccountController.cs:861-868`) ưu tiên `Site:BaseUrl`. | [Verified] |
| DB | Không lưu outbox/history email; không có retry. | [Verified] |
| Config/Secrets | `appsettings.json:32-43` `Email:Smtp` Username/Password rỗng, có note dùng user-secrets/env; `appsettings.Production.json` không override Email; `Dockerfile:27-30` không set `Email__Smtp__*`. Không có secret thật hardcode trong repo [Verified]. | [Verified] |

## Consistency verdict
**Chưa ổn [Verified]:**
1. **Fallback không giới hạn môi trường:** `SmtpEmailSender.cs:36-41` chỉ kiểm tra `!_options.IsConfigured` (không kiểm tra `IWebHostEnvironment.IsDevelopment()`), nên Production thiếu credentials vẫn ghi email (gồm token reset/confirm + PII) ra `wwwroot/sent-emails/` và không gửi thật → [[ISSUE-MSG-003_production-local-email-fallback-token-pii]] (High).
2. **Xử lý lỗi không nhất quán:** Checkout có try/catch; Register/ForgotPassword không có → SMTP lỗi ném exception ra ngoài → HTTP 500 sau khi user đã tạo/token đã sinh → [[ISSUE-MSG-002_account-email-send-unhandled-exception]] (High).
3. **Blocking request:** gửi SMTP đồng bộ trên request thread (timeout tối đa 60s — `SmtpEmailSender.cs:60`) trước khi redirect/khởi tạo MoMo ở checkout (`CheckoutController.cs:531-539`) → tăng latency, dễ timeout khi SMTP chậm (nằm trong phạm vi fix của ISSUE-MSG-002/003).
4. **HTML encoding:** [Verified] an toàn — `AccountController.cs:283-284,764-765` dùng `WebUtility.HtmlEncode` cho tên và URL; `CheckoutController.cs:851-871` encode tên SP, variant, người nhận, địa chỉ, SĐT.

## Gaps/edge cases
- `SmtpEmailOptions.IsConfigured` không validate `FromEmail`/`Username` là email hợp lệ hay `Port <= 65535`; nếu `Username` không phải email hợp lệ, `new MailAddress(EffectiveFromEmail)` ném `FormatException` trong lúc gửi.
- Fallback file dùng `DateTime.Now` cho tên file (trùng trong cùng ms có thể ghi đè) và không cleanup/retention file cũ.
- `LocalFileEmailSender` lưu raw `htmlBody`; an toàn hiện tại vì caller encode, nhưng là hợp đồng ngầm (future caller dễ quên).
- `ConfirmEmail`/`ResetPassword` token sống trong file HTML nếu fallback bật; `.gitignore`/`.dockerignore` loại `wwwroot/sent-emails/` [Verified].
- Link khi thiếu `Site:BaseUrl` dùng `Request.Host` (host header) — Production có `Site:BaseUrl` (`appsettings.Production.json:3-5`), dev thì không [Verified]; rủi ro thấp ở dev.
- `SmtpEmailSenderTests.cs:12-55` chỉ test fallback khi unconfigured + normalize password; không test exception path (caller).

## Linked issues
- [[ISSUE-MSG-002_account-email-send-unhandled-exception]]
- [[ISSUE-MSG-003_production-local-email-fallback-token-pii]]

## Evidence
- `TaiNgheVN.Infrastructure/Services/SmtpEmailSender.cs:31-65` [Verified]
- `TaiNgheVN.Infrastructure/Services/SmtpEmailOptions.cs:20-35` [Verified]
- `TaiNgheVN.Infrastructure/Services/LocalFileEmailSender.cs:16-53` [Verified]
- `TaiNgheVN.Web/Controllers/AccountController.cs:278-292,759-770,861-868` [Verified]
- `TaiNgheVN.Web/Controllers/CheckoutController.cs:846-880` [Verified]
- `TaiNgheVN.Web/Program.cs:201-205,389-407` [Verified]
- `README.md:47,81-83`, `Dockerfile:27-30` [Verified]

Links: [[BR-MSG-05_newsletter-subscribers]] · [[01-System-Design-Map]] · [[00-Audit-Dashboard]]

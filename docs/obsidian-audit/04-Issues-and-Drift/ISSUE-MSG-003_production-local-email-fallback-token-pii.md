---
id: ISSUE-MSG-003
type: issue
severity: High
status: fixed
fixed_at: 2026-12-17
fixed_commit: d29f912
source_files:
  - TaiNgheVN.Infrastructure/Services/SmtpEmailSender.cs
  - TaiNgheVN.Infrastructure/Services/SmtpEmailOptions.cs
  - TaiNgheVN.Infrastructure/Services/LocalFileEmailSender.cs
  - TaiNgheVN.Web/Program.cs
  - TaiNgheVN.Web/appsettings.json
  - TaiNgheVN.Web/appsettings.Production.json
  - Dockerfile
  - README.md
tags:
  - audit/msg
  - audit/issue
  - dimension/security
  - dimension/data-integrity
---

# ISSUE-MSG-003 — Fallback `LocalFileEmailSender` bật cả ở Production: ghi token reset/confirm + PII vào `wwwroot/sent-emails/`, không gửi mail thật

## Summary
`SmtpEmailSender` tự động fallback sang `LocalFileEmailSender` mỗi khi `Email:Smtp` chưa đủ Username/Password — **không kiểm tra môi trường**. Comment trong code và README nói fallback dành cho dev/test, nhưng Production (mặc định repo: `appsettings.Production.json` không override Email, `Dockerfile` không set `Email__Smtp__*`) sẽ rơi vào fallback: email xác thực, reset mật khẩu (chứa token + link), xác nhận đơn hàng (PII) được ghi thành file HTML trong `wwwroot/sent-emails/` thay vì gửi. Khi `Identity:RequireConfirmedEmail=true` ở Production, user mới không thể xác thực → không đăng nhập được.

## Severity rationale
**High** — (a) mất chức năng nghiêm trọng ở Production mặc định: không nhận được email xác thực/reset → khóa đăng ký/khôi phục mật khẩu; (b) ghi token bí mật + PII xuống web-root, chỉ được bảo vệ bởi middleware path-filter trong app (nếu triển khai phía trước có reverse proxy serve static `wwwroot` trực tiếp hoặc bypass middleware thì token lộ). Không Critical vì trong cấu hình repo hiện tại middleware chặn HTTP [Verified] và cần thiếu env credentials để kích hoạt.

## Evidence
- `TaiNgheVN.Infrastructure/Services/SmtpEmailSender.cs:12-13` comment "Nếu chưa cấu hình ... tự động fallback sang LocalFileEmailSender để môi trường dev/test không bị lỗi" nhưng `:36-41` chỉ check `!_options.IsConfigured` — không check `IWebHostEnvironment.IsDevelopment()` [Verified].
- `TaiNgheVN.Infrastructure/Services/SmtpEmailOptions.cs:20-24` `IsConfigured` chỉ dựa Host/Port/Username/Password [Verified].
- `TaiNgheVN.Infrastructure/Services/LocalFileEmailSender.cs:16-18` `_outputDir = Path.Combine(env.WebRootPath, "sent-emails")`; `:48-51` ghi nguyên `htmlBody` + `To:` (email người nhận) ra file, không cleanup/retention; `:46` dùng `DateTime.Now` [Verified].
- `TaiNgheVN.Web/Controllers/AccountController.cs:282-288,763-769` nội dung email chứa confirm/reset URL kèm token [Verified].
- `TaiNgheVN.Web/Program.cs:204-205` DI luôn đăng ký `LocalFileEmailSender` + `IEmailSender → SmtpEmailSender` không phụ thuộc env [Verified].
- `TaiNgheVN.Web/Program.cs:389-407` middleware trả 404 cho mọi path chứa segment `sent-emails` (đã chuẩn hóa `%xx`, `\`, dấu `.`/space cuối) — giảm rủi ro lộ HTTP trong app [Verified].
- `TaiNgheVN.Web/appsettings.json:32-43` Username/Password rỗng; `appsettings.Production.json:1-21` không override Email, có `Identity:RequireConfirmedEmail=true` [Verified].
- `Dockerfile:27-30` chỉ set `ASPNETCORE_URLS`, `DatabaseProvider`, `ConnectionStrings`, `DataProtection__KeysPath` — không set `Email__Smtp__*` [Verified].
- `README.md:47,81-83` mô tả fallback "ở dev", nhưng hành vi code áp dụng mọi môi trường [Verified].
- `.gitignore:23`, `.dockerignore:9` loại trừ `wwwroot/sent-emails/` [Verified].

## Expected vs Actual
- **Expected:** fallback file chỉ ở Development/Testing; ở Production thiếu cấu hình SMTP phải fail-fast khi khởi động hoặc log error rõ + không ghi token ra web-root; email giao dịch phải được gửi thật hoặc đưa vào outbox có kiểm soát.
- **Actual:** Production thiếu credentials âm thầm chuyển sang ghi file HTML vào `wwwroot/sent-emails/`, log chỉ mức Information (`SmtpEmailSender.cs:38`), không có cảnh báo cấu hình; token/PII nằm trên disk web-root; email không bao giờ được gửi.

## Failure scenario & impact
1. Deploy image theo `Dockerfile` + `appsettings.Production.json` (không set `Email__Smtp__*`).
2. Khách đăng ký → user tạo với `EmailConfirmed=false`, confirm link + token được ghi file `wwwroot/sent-emails/2026..._Xác thực email....html`; không email nào đến hộp thư.
3. Khách không thể đăng nhập (RequireConfirmedEmail=true); quên mật khẩu cũng chỉ ghi file.
4. Token reset mật khẩu (thời hạn mặc định của Identity) tồn tại trên filesystem web-root; nếu static file được serve ngoài pipeline (nginx/Apache/volume mount) hoặc ai đó có quyền đọc container/webroot → chiếm tài khoản. PII (email, tên, đơn hàng) tích lũy không giới hạn.

## Drift dimension
Security/PII + cross-layer/env contract drift (README/comment nói dev-only, code hành xử mọi env) + edge cases (production misconfiguration).

## Recommended fix
- Inject `IWebHostEnvironment` vào `SmtpEmailSender` (hoặc cấu hình `Email:AllowFileFallback`): chỉ fallback khi `IsDevelopment()` hoặc flag bật tường minh; ở môi trường khác throw/`InvalidOperationException` hoặc log Critical khi `!IsConfigured`.
- Cân nhắc fail-fast lúc startup (validate options khi `!IsDevelopment()` và `RequireConfirmedEmail=true` mà SMTP chưa cấu hình).
- Nếu vẫn giữ fallback dev: ghi ra thư mục ngoài `wwwroot` (ví dụ `Path.GetTempPath()`/App_Data) hoặc xóa file cũ; bổ sung retention; không log full recipient/token.
- Cập nhật README/comment khớp hành vi sau khi sửa.

## Verification steps
1. Chạy app với `ASPNETCORE_ENVIRONMENT=Production` và `Email:Smtp` rỗng → khởi động fail-fast hoặc Register/ForgotPassword không tạo file trong `wwwroot/sent-emails/` và log lỗi rõ.
2. Với `ASPNETCORE_ENVIRONMENT=Development` → fallback hoạt động như cũ, file không truy cập được qua HTTP (`GET /sent-emails/...` → 404).
3. Có test bao phủ: `SmtpEmailSender` ở env Production + unconfigured không ghi file (hoặc throws).

## Links
- Source rule: [[BR-MSG-04_email-delivery-and-fallback]]
- Related: [[ISSUE-MSG-002_account-email-send-unhandled-exception]]
- Vault: [[01-System-Design-Map]] · [[00-Audit-Dashboard]]

## Fix Verification
- **Status:** fixed (wave 3) · **fix commit:** `d29f912` · **red commit:** `9b9edca`
- **Files changed (summary):** `TaiNgheVN.Infrastructure/Services/LocalFileEmailSender.cs`, `SmtpEmailSender.cs` (fallback chỉ dành cho dev/test, không ghi token/PII ra web-root ở Production), `TaiNgheVN.Web/Program.cs`, `appsettings.json`, `appsettings.Production.json`, `Dockerfile`, `README.md`, `TaiNgheVN.Tests/AuditFix_ISSUE-MSG-003_Tests.cs` (mới).
- **Commands + raw result:**
  - Targeted `AuditFix_ISSUE_MSG_003_Tests` → Total 8, Passed 8, Failed 0, Skipped 0.
  - Pre-integration full → Passed 332, Failed 0.
  - Integrator wave 3 (seq 176, HEAD `4f6b570`): build succeeded 0 errors (1 warning CS8602 có sẵn), `Passed: 369, Failed: 0, Skipped: 0, Total: 369`; same 12 migrations coherent; pending model diff chỉ còn 18 seed UpdateData ops có sẵn.
- **Gate confirmations:** prover-email PASS (seq 163) · critic-2 PASS (seq 166) · integrator-test wave 3 PASS (seq 176).
- **Aliases resolved:** none.

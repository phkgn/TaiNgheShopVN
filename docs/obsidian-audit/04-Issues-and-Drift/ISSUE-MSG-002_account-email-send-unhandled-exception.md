---
id: ISSUE-MSG-002
type: issue
severity: High
status: fixed
fixed_at: 2026-12-17
fixed_commit: dea6b0d
source_files:
  - TaiNgheVN.Web/Controllers/AccountController.cs
  - TaiNgheVN.Web/Controllers/CheckoutController.cs
  - TaiNgheVN.Infrastructure/Services/SmtpEmailSender.cs
  - TaiNgheVN.Tests/ProductionHardeningTests.cs
  - TaiNgheVN.Tests/SmtpEmailSenderTests.cs
tags:
  - audit/msg
  - audit/issue
  - dimension/edge-cases
  - dimension/cross-layer-contract
---

# ISSUE-MSG-002 — `SendEmailAsync` không bọc try/catch ở Register/ForgotPassword → HTTP 500 sau khi đã tạo user/token

## Summary
`AccountController.Register` (khi `RequireConfirmedEmail=true`) và `ForgotPassword` gọi `await _emailSender.SendEmailAsync(...)` không có `try/catch`. Nếu SMTP ném lỗi (sai credentials, timeout, mất mạng, `MailAddress` không hợp lệ), exception thoát ra global exception handler → 500. Với Register, user + role đã được tạo trước đó nhưng chưa đăng nhập/không nhận được mail; retry báo "Email này đã được sử dụng." Với ForgotPassword, người dùng không nhận được mail và thấy 500 thay vì trang xác nhận.

## Severity rationale
**High** — phá luồng đăng ký/đặt lại mật khẩu khi SMTP down/sai cấu hình; hậu quả Register để lại tài khoản "mồ côi" (không xác thực được email → không đăng nhập được khi `RequireConfirmedEmail=true` ở Production), không có cơ chế retry/gửi lại. Không Critical vì cần điều kiện lỗi SMTP và không rò rỉ dữ liệu.

## Evidence
- `TaiNgheVN.Web/Controllers/AccountController.cs:278-291` — sau `CreateAsync` + `AddToRoleAsync`, gọi `_emailSender.SendEmailAsync(...)` (dòng 285) không try/catch; `TempData["Success"]` và redirect nằm sau lời gọi [Verified].
- `TaiNgheVN.Web/Controllers/AccountController.cs:757-772` — `ForgotPassword` sinh token, build URL, gọi `SendEmailAsync(...)` (dòng 766) không try/catch; chỉ redirect confirmation sau đó [Verified].
- Đối chiếu: `TaiNgheVN.Web/Controllers/CheckoutController.cs:846-879` bọc `try/catch` + log warning cho `SendOrderConfirmationEmailAsync` [Verified].
- `TaiNgheVN.Infrastructure/Services/SmtpEmailSender.cs:43-64` — lỗi kết nối/auth/timeout (tối đa 60s, dòng 60), `new MailAddress(...)` có thể ném `FormatException`; đều bubble ra caller [Verified].
- Tests: `TaiNgheVN.Tests/ProductionHardeningTests.cs:279-314` dùng `CapturingEmailSender` (không ném lỗi); `SmtpEmailSenderTests.cs:12-55` chỉ test fallback khi unconfigured → không có test cho đường lỗi SMTP [Verified].

## Expected vs Actual
- **Expected:** lỗi gửi email ở luồng đăng ký/quên mật khẩu phải được bắt + log, không làm hỏng phản hồi HTTP; Register vẫn xử lý được (ví dụ hiển thị thông báo "chưa gửi được email, thử gửi lại" hoặc ghi outbox để retry); ForgotPassword vẫn trả trang confirmation chống enumeration.
- **Actual:** exception chưa bắt → 500 (`Program.cs:349-375` JSON/HTML error) sau khi đã ghi DB (user/token); Register không rollback user/role; người dùng không có đường gửi lại xác thực.

## Failure scenario & impact
1. Production cấu hình SMTP nhưng App Password hết hạn (hoặc Gmail chặn, timeout 15s).
2. Khách đăng ký: `CreateAsync` thành công, `AddToRoleAsync` xong, `SendEmailAsync` ném lỗi → 500.
3. Khách thử lại: `DuplicateEmail/DuplicateUserName` → "Email này đã được sử dụng." Tài khoản tồn tại với `EmailConfirmed=false`, `RequireConfirmedEmail=true` → không thể đăng nhập, không có màn hình gửi lại xác thực.
4. Tương tự với ForgotPassword: 500 thay vì confirmation; không có reset link.
5. Ngay cả khi SMTP hoạt động chậm, request đăng ký/quên mật khẩu bị block tới 60s (timeout clamp `SmtpEmailSender.cs:60`).

## Drift dimension
Edge cases/data integrity (non-atomic side effects + lỗi dependency) + cross-layer contract (`IEmailSender` không quy định rõ caller phải xử lý lỗi hay sender phải swallow).

## Recommended fix
- Bọc `SendEmailAsync` tại `Register` và `ForgotPassword` bằng `try/catch (Exception ex)` + `_logger.LogWarning/LogError`; với Register: nếu gửi confirm mail thất bại vẫn tạo user nhưng hiển thị thông báo rõ ràng và bổ sung cơ chế "gửi lại email xác thực" (hoặc gửi bất đồng bộ/outbox để retry).
- Cân nhắc chuyển gửi email ra background queue/outbox để không block request thread; hoặc giảm timeout và dùng `CancellationToken`.
- Thống nhất contract trong `IEmailSender` (ví dụ trả `Task<bool>` hoặc document rằng caller phải bắt exception) và thêm test cho nhánh email ném lỗi ở Register/ForgotPassword.

## Verification steps
1. Viết unit test với `IEmailSender` stub ném `InvalidOperationException`; gọi `Register` (RequireConfirmedEmail=true) → không ném exception, trả Redirect/View hợp lệ, user vẫn tồn tại và thông báo phù hợp.
2. Tương tự với `ForgotPassword`: trả `RedirectToAction("ForgotPasswordConfirmation")`, không 500, có log warning.
3. Kiểm tra ForgotPassword với email không tồn tại vẫn cùng kết quả (không enumeration).

## Links
- Source rule: [[BR-MSG-04_email-delivery-and-fallback]]
- Related: [[ISSUE-MSG-003_production-local-email-fallback-token-pii]]
- Vault: [[01-System-Design-Map]] · [[00-Audit-Dashboard]]

## Fix Verification
- **Status:** fixed (wave 1) · **fix commit:** `dea6b0d` · **red commit:** `74fe124` · **branch:** `fix/account-email`
- **Files changed (summary):** `TaiNgheVN.Web/Controllers/AccountController.cs` (bọc gửi mail qua `TrySendEmailAsync`, log an toàn không lộ email/token, thêm luồng gửi lại xác thực), `PasswordViewModels.cs`, `Views/Account/Login.cshtml`, `Views/Account/ResendEmailConfirmation.cshtml` (mới), `TaiNgheVN.Tests/AuditFix_ISSUE-MSG-002_Tests.cs` (mới), `TaiNgheVN.Tests/ProductionHardeningTests.cs` (cập nhật constructor).
- **Commands + raw result:**
  - `dotnet test TaiNgheVN.Tests/TaiNgheVN.Tests.csproj --filter "FullyQualifiedName~AuditFix_ISSUE_MSG_002_Tests" --no-restore --logger "console;verbosity=normal"` → Total 6, Passed 6, Failed 0, Skipped 0.
  - `dotnet test TaiNgheVN.sln --no-restore` (pre-integration) → Failed 0, Passed 233, Skipped 0, Total 233.
  - Integrator wave 1 (seq 117, HEAD `6254b84`): build 0 warn / 0 err, `Failed: 0, Passed: 263, Skipped: 0, Total: 263`.
- **Gate confirmations:** prover-email PASS (seq 99) · critic-1 PASS (seq 102) · integrator-test wave 1 PASS (seq 117).
- **Aliases resolved:** none.

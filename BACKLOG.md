# BACKLOG — Việc cần credentials/tài khoản ngoài (làm sau)

> Các mục dưới đây KHÔNG code vội vì cần bạn tạo tài khoản/key bên thứ ba.
> Khi nào có key, báo tôi để triển khai (ước lượng effort kèm theo).

## 1. Thanh toán thật — VNPay / MoMo / ZaloPay
- **Bạn cần làm:** đăng ký merchant sandbox:
  - VNPay: `sandbox.vnpayment.vn` → lấy `TmnCode` + `HashSecret`.
  - MoMo: `developers.momo.vn` → lấy `PartnerCode` + `AccessKey` + `SecretKey`.
- **Tôi sẽ làm (~1–2 buổi):** implement `IPaymentGateway` thật cho từng cổng, trang kết quả, webhook cập nhật trạng thái đơn tự động, log giao dịch.
- Config dự kiến trong `appsettings.json`: `Payment:Vnpay:{TmnCode,HashSecret,ReturnUrl}`, `Payment:Momo:{...}`.

## 2. Đăng nhập Google (OAuth)
- **Bạn cần làm:** theo hướng dẫn đã gửi — tạo OAuth Client ID tại `console.cloud.google.com`, redirect URI `http://localhost:5037/signin-google`, dán `ClientId`/`ClientSecret` vào `appsettings.json` mục `Authentication:Google`.
- **Tôi sẽ làm (~0.5 buổi):** package `Microsoft.AspNetCore.Authentication.Google`, `AccountController.ExternalLogin/Callback`, tự tạo user + merge giỏ. Chưa có key thì nút Google tự ẩn, app không vỡ.

## 3. Email thật (SMTP) + Quên mật khẩu
- **Bạn cần làm:** tạo App Password Gmail (Tài khoản Google → Bảo mật → App passwords) hoặc tài khoản SendGrid/Mailgun.
- **Tôi sẽ làm (~0.5 buổi):** thay `LocalFileEmailSender` bằng SMTP thật, thêm flow Quên mật khẩu/Reset (Identity token), mail xác nhận đơn.

## 4. Vận chuyển GHN/GHTK
- **Bạn cần làm:** đăng ký tài khoản shop GHN/GHTK lấy API token.
- **Tôi sẽ làm (~1 buổi):** tính phí ship theo tỉnh/thành, tạo vận đơn + mã tracking, webhook cập nhật `Shipped/Delivered`.

## 5. Login Facebook / Zalo (tùy chọn, sau Google)
- Tương tự mục 2, cần App ID/Secret từ Meta Developers.

---
*2FA bằng app Authenticator KHÔNG cần key ngoài — đã triển khai luôn trong đợt này.*

# BACKLOG — Trạng thái tích hợp ngoài & Hướng phát triển Production

## Đã hoàn thành
- [x] **2FA Authenticator (TOTP)** + recovery codes.
- [x] **MoMo Sandbox v2** (Create Payment + QR + MoMo Query Transaction API + IPN/Return callback).
- [x] **VietQR chuyển khoản ngân hàng thật (`img.vietqr.io`)** + thông báo khách đã chuyển khoản qua SignalR.
- [x] **Gmail SMTP thật (`SmtpEmailSender`)** cho Quên mật khẩu, Xác thực email, Xác nhận đơn hàng (có fallback `LocalFileEmailSender`).
- [x] **Đăng nhập Google OAuth & Facebook OAuth** (tự tạo user, liên kết tài khoản, gộp giỏ hàng, tự ẩn nút khi thiếu key).
- [x] **API Địa giới hành chính Việt Nam (63 tỉnh/thành)** + tính phí ship theo quận/tỉnh từ kho `31 Trịnh Đình Thảo, Q. Tân Phú` lưu vào `Order.ShippingFee`.
- [x] **Membership 3 hạng có trần giảm & freeship theo hạng** + **Coupon có trần giảm tối đa (`MaxDiscountAmount`)**.

---

## Hướng mở rộng khi lên Production thật (chưa cần cho bản đồ án/MVP)
1. **Webhook đối soát ngân hàng tự động (SePay / Casso):** Tự động nhận biến động số dư MBBank và chuyển trạng thái đơn VietQR sang `Confirmed` không cần Admin duyệt tay.
2. **MoMo Production / VNPay Merchant thật:** Cần giấy phép kinh doanh để đăng ký merchant production.
3. **Vận chuyển GHN / GHTK API thật:** Tạo vận đơn tự động, lấy mã tracking và đồng bộ trạng thái `Shipped/Delivered` qua webhook.
4. **Chuyển Database từ SQLite sang PostgreSQL / SQL Server:** Khi cần chịu tải ghi đồng thời cao trên môi trường production.

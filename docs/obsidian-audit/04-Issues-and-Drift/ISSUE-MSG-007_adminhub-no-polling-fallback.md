---
id: ISSUE-MSG-007
type: issue
severity: Medium
status: open
source_files:
  - TaiNgheVN.Web/Areas/Admin/Views/Shared/_AdminLayout.cshtml
  - TaiNgheVN.Web/Hubs/AdminHub.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/OrdersController.cs
tags:
  - audit/msg
  - audit/issue
  - dimension/state-sync
  - dimension/edge-cases
---

# ISSUE-MSG-007 — Chuông thông báo Admin chỉ cập nhật qua SignalR, không có polling fallback

## Summary
`_AdminLayout.cshtml` chỉ gọi `refreshNotifications()` một lần khi DOMContentLoaded và khi nhận sự kiện `NewOrder`/`NotificationsRead` từ `/hubs/admin`. Nếu SignalR không kết nối được (`typeof signalR === 'undefined'`, CDN bị chặn, hub trả 404/401, mạng nội bộ chặn WebSocket, retry thất bại), chuông thông báo đơn mới **không bao giờ tự cập nhật** cho đến khi admin F5. Khác với chat có polling 5–6s dự phòng (`wwwroot/js/chat.js:80-91`, `Areas/Admin/Views/Chat/Index.cshtml:153-162`).

## Severity rationale
**Medium** — admin có thể bỏ lỡ đơn mới cho tới khi reload; không mất dữ liệu (đơn vẫn trong `/Admin/Orders`), nhưng làm chậm xử lý đơn. Không Critical vì fallback là kênh realtime, API `GetUnreadNotifications` vẫn hoạt động khi gọi tay.

## Evidence
- `TaiNgheVN.Web/Areas/Admin/Views/Shared/_AdminLayout.cshtml:232-233` — `if (typeof signalR === 'undefined') return;` → không có kênh thay thế [Verified].
- `:288-297` — chỉ bind `connection.on('NewOrder', ... refreshNotifications())`, `connection.on('NotificationsRead', refreshNotifications)`; `refreshNotifications()` gọi một lần ở dòng 294; `connection.start()` catch chỉ hẹn retry 5s, không gọi refresh định kỳ [Verified].
- `wwwroot/js/chat.js:79-91` và `Areas/Admin/Views/Chat/Index.cshtml:152-162` — chat có polling dự phòng (chứng minh pattern đã được áp dụng ở nơi khác) [Verified].
- `TaiNgheVN.Web/Areas/Admin/Controllers/OrdersController.cs:188-217` — `GetUnreadNotifications` sẵn sàng trả JSON danh sách đơn chưa đọc (15 mới nhất), cache-control no-store [Verified].
- `TaiNgheVN.Web/Hubs/AdminHub.cs:10-17` — hub yêu cầu role Admin/Manager; `SecurityGuards.cs:35-42` trả 404 cho non-staff [Verified].

## Expected vs Actual
- **Expected:** chuông thông báo luôn đồng bộ trong vòng vài giây kể cả khi SignalR unavailable (polling định kỳ `GetUnreadNotifications` khi disconnected hoặc luôn định kỳ như chat).
- **Actual:** khi SignalR rớt/CDN lỗi, badge/dropdown giữ nguyên trạng thái cũ (có thể 0) vô thời hạn.

## Failure scenario & impact
1. Admin mở `/Admin/Dashboard`; mạng công ty chặn CDN `cdnjs.cloudflare.com` → `signalR` undefined → layout `return` sớm; hoặc hub connection lỗi.
2. Khách đặt đơn mới → `CheckoutController.NotifyAdminNewOrderAsync` gửi `NewOrder` vào group `"Admins"` (không có ai nhận).
3. Admin không thấy toast, badge vẫn 0 dù `Orders.IsReadByAdmin=false`; chỉ phát hiện khi mở `/Admin/Orders` hoặc F5.
4. Timeout xử lý đơn mới tăng.

## Drift dimension
State sync/realtime reliability + edge cases (external CDN dependency, hub unavailable).

## Recommended fix
- Thêm polling fallback: khi `!conn || conn.state !== Connected` (hoặc khi `signalR` undefined) gọi `refreshNotifications()` mỗi 10–15s; có thể dùng `document.visibilitychange` để refresh khi tab active lại.
- Không `return` sớm trước khi đăng ký polling; đảm bảo `refreshNotifications` xử lý lỗi fetch (hiện không có `.catch`, lỗi mạng có thể bỏ qua im lặng).
- Cân nhắc trả tổng unread thực tế thay vì giới hạn 15 phần tử.

## Verification steps
1. Chặn `/hubs/admin` (hoặc set `signalR` undefined) và mở trang admin → chờ 10–15s → `GetUnreadNotifications` được gọi định kỳ, badge cập nhật.
2. Tạo đơn mới từ tài khoản khách khi SignalR fails → badge tăng không cần F5.
3. Với SignalR hoạt động → vẫn nhận toast ngay và polling không gây spam request quá mức.

## Links
- Source rule: [[BR-MSG-03_admin-realtime-notifications]]
- Related: [[ISSUE-MSG-008_admin-chat-markread-signalr-only]]
- Vault: [[01-System-Design-Map]] · [[00-Audit-Dashboard]]

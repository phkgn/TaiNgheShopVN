---
id: BR-MSG-03
type: business-rule
severity: Medium
status: audited
source_files:
  - TaiNgheVN.Web/Hubs/AdminHub.cs
  - TaiNgheVN.Web/Areas/Admin/Views/Shared/_AdminLayout.cshtml
  - TaiNgheVN.Web/Areas/Admin/Controllers/OrdersController.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/DashboardController.cs
  - TaiNgheVN.Web/Controllers/CheckoutController.cs
  - TaiNgheVN.Web/Services/SecurityGuards.cs
  - TaiNgheVN.Web/Program.cs
tags:
  - audit/msg
  - audit/business-rule
  - domain/realtime-admin
---

# BR-MSG-03 — Thông báo realtime cho Admin/Manager (`AdminHub`)

## Rule statement
- Chỉ user role `Admin`/`Manager` được kết nối `/hubs/admin`; mọi kết nối hợp lệ vào group `"Admins"`.
- Đơn mới (tạo từ Checkout, hoặc khách báo đã chuyển khoản VietQR) phát sự kiện `NewOrder` tới group `"Admins"` để hiển thị toast + refresh chuông thông báo.
- Chuông thông báo hiển thị các đơn `Status == Pending && !IsReadByAdmin` (tối đa 15, mới nhất trước); đánh dấu đã đọc đồng bộ các terminal admin qua sự kiện `NotificationsRead`.

## Source of truth
`TaiNgheVN.Web/Hubs/AdminHub.cs:10-23`, `TaiNgheVN.Web/Areas/Admin/Controllers/OrdersController.cs:188-249`, payload `NewOrder` tại `CheckoutController.cs:823-844,1263-1279`, `_AdminLayout.cshtml:232-298`.

## Cross-layer matrix
| Layer | Evidence | Ghi chú |
|---|---|---|
| UI | `_AdminLayout.cshtml:137-146` bell + dropdown `notifBadge`/`notifDropdown`; `:263-267` escape `customerName`/`totalFormatted` bằng `escapeHtml`; `:288-292` toast `NewOrder` dùng `showToast` (textContent). Không có XSS [Verified]. | [Verified] |
| FE | `_AdminLayout.cshtml:232-298`: build connection `/hubs/admin`, `refreshNotifications()` gọi `/Admin/Orders/GetUnreadNotifications`, `markAsRead` POST kèm `RequestVerificationToken`, retry start 5s. Không có polling/invoke khi SignalR rớt. | [Verified] |
| API (SignalR) | `AdminHub.cs:10` `[Authorize(Roles="Admin,Manager")]`; `:13-17` add group `"Admins"`; `Program.cs:535` map `/hubs/admin`; `SecurityGuards.cs:35-42` trả 404 cho non-staff. | [Verified] |
| BE (MVC) | `OrdersController.cs:188-217` lọc `!IsReadByAdmin && Status==Pending`, `Take(15)`; `:219-232` `MarkAsRead` set bất kỳ order id nào (không kiểm tra status) rồi broadcast `NotificationsRead`; `:234-249` `MarkAllAsRead` chỉ pending. `CheckoutController.cs:531,838` gửi `NewOrder` sau khi tạo đơn; `:1265` gửi khi khách báo CK VietQR. | [Verified] |
| DB | `Order.IsReadByAdmin` (bool dùng chung 1 cờ cho tất cả admin); không có bảng notification riêng. | [Verified] |

## Consistency verdict
**Phần authorization & XSS ổn [Verified]**; payload khớp giữa producer (`CheckoutController.NotifyAdminNewOrderAsync`) và consumer (`_AdminLayout.connection.on('NewOrder')`, `GetUnreadNotifications`) về field `orderId/customerName/totalFormatted`.
**Chưa ổn về độ tin cậy realtime:** khi SignalR không kết nối được, bell không tự refresh cho tới khi reload → [[ISSUE-MSG-007_adminhub-no-polling-fallback]].
**SSOT:** chuỗi group `"Admins"` lặp lại ở 5 nơi → [[ISSUE-MSG-014_signalr-group-names-hardcoded]].

## Gaps/edge cases
- `MarkAsRead(id)` không kiểm tra order tồn tại/status; order không pending vẫn bị set `IsReadByAdmin=true` (không ảnh hưởng chuông vì chuông lọc Pending, nhưng ghi đè dữ liệu không cần thiết).
- Cờ `IsReadByAdmin` dùng chung: 1 admin đánh dấu đã đọc thì tất cả terminal admin mất thông báo (comment `:228` "Sync read state across all admin terminals" → có vẻ là chủ ý; ghi nhận là [Unverified/Assumed] business intent).
- `DashboardController.TestNotification` (`POST /Admin/Dashboard/TestNotification`, `DashboardController.cs:242-261`) là endpoint test gửi `NewOrder` giả (`orderId=0`) vẫn tồn tại ở mọi môi trường; có anti-forgery + role Admin/Manager nên rủi ro thấp.
- `GetUnreadNotifications` giới hạn 15 bản ghi nhưng không phân trang; nếu >15 đơn pending chưa đọc, bell chỉ hiển thị 15 mới nhất và badge = 15 (không phải tổng).

## Linked issues
- [[ISSUE-MSG-007_adminhub-no-polling-fallback]]
- [[ISSUE-MSG-014_signalr-group-names-hardcoded]]

## Evidence
- `TaiNgheVN.Web/Hubs/AdminHub.cs:10-23` [Verified]
- `TaiNgheVN.Web/Areas/Admin/Views/Shared/_AdminLayout.cshtml:28,137-146,232-298` [Verified]
- `TaiNgheVN.Web/Areas/Admin/Controllers/OrdersController.cs:188-249` [Verified]
- `TaiNgheVN.Web/Controllers/CheckoutController.cs:531,823-844,1263-1279` [Verified]
- `TaiNgheVN.Web/Areas/Admin/Controllers/DashboardController.cs:242-261` [Verified]
- `TaiNgheVN.Web/Services/SecurityGuards.cs:24-43` [Verified]
- `TaiNgheVN.Tests/SecurityAuditTests.cs:30-69` [Verified]

Links: [[BR-MSG-02_chat-unread-read-state]] · [[01-System-Design-Map]] · [[00-Audit-Dashboard]]

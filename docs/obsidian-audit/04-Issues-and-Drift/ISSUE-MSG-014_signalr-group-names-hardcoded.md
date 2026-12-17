---
id: ISSUE-MSG-014
type: issue
severity: Low
status: open
source_files:
  - TaiNgheVN.Web/Hubs/AdminHub.cs
  - TaiNgheVN.Web/Hubs/ChatHub.cs
  - TaiNgheVN.Web/Controllers/CheckoutController.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/OrdersController.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/DashboardController.cs
tags:
  - audit/msg
  - audit/issue
  - dimension/architecture-ssot
---

# ISSUE-MSG-014 — Tên SignalR group hardcode chuỗi literal rải rác nhiều lớp (`"Admins"`, `"Staff"`, `"room:"`)

## Summary
Tên group và tiền tố room SignalR được viết lại dạng chuỗi literal ở nhiều file/lớp (Hub, Controllers). Không có hằng số/constant dùng chung hay class định nghĩa contract group; chỉ cần một chỗ gõ sai/đổi tên là notification/realtime rơi im lặng không có compile-time error.

## Severity rationale
**Low** — hiện tại các literal khớp nhau (đã đối chiếu, không có lỗi runtime đang xảy ra); là rủi ro bảo trì/SSOT, không phải defect chức năng hiện thời.

## Evidence
- `TaiNgheVN.Web/Hubs/AdminHub.cs:15,21` — add/remove group `"Admins"` [Verified].
- `TaiNgheVN.Web/Controllers/CheckoutController.cs:838,1265` — `Clients.Group("Admins").SendAsync("NewOrder", ...)` [Verified].
- `TaiNgheVN.Web/Areas/Admin/Controllers/OrdersController.cs:229,246` — `Clients.Group("Admins").SendAsync("NotificationsRead")` [Verified].
- `TaiNgheVN.Web/Areas/Admin/Controllers/DashboardController.cs:249` — `Clients.Group("Admins").SendAsync("NewOrder", ...)` [Verified].
- `TaiNgheVN.Web/Hubs/ChatHub.cs:36,38,76,77,89,98,112` — literal `"room:" + ...`, `"Staff"`, event `"ReceiveMessage"`, `"ChatNotify"`, `"ChatRead"`; client tương ứng hardcode chuỗi sự kiện ở `wwwroot/js/chat.js:48,74` và `Areas/Admin/Views/Chat/Index.cshtml:109-129,142` [Verified].
- Không có class constants chung cho hub contracts trong `TaiNgheVN.Web/Hubs/` (chỉ 2 file hub) [Verified].

## Expected vs Actual
- **Expected:** hằng số/contract dùng chung (ví dụ `SignalRContracts.AdminGroup`, `StaffGroup`, `RoomGroup(userId)`, event names) tham chiếu bởi cả hub, controller và (tài liệu hóa) client.
- **Actual:** literal lặp lại ở 5 file server + 2 file client; đổi tên/typo không bị compiler phát hiện, có thể làm mất thông báo realtime mà không có lỗi/log rõ ràng.

## Failure scenario & impact
1. Dev đổi group trong `AdminHub` thành `"Admin"` nhưng quên `CheckoutController` vẫn gửi `"Admins"` → đơn mới không còn toast realtime cho admin; không exception, khó phát hiện vì fallback kém (xem ISSUE-MSG-007).
2. Tương tự với event name `NewOrder`/`NotificationsRead`/`ChatRead` giữa server và JS.
3. Chi phí bảo trì tăng, dễ phát sinh bug im lặng khi thêm loại thông báo mới.

## Drift dimension
Architecture/SSOT (magic strings trải nhiều lớp, thiếu contract trung tâm).

## Recommended fix
- Tạo static class constants (ví dụ `TaiNgheVN.Web/Hubs/SignalRContract.cs`) chứa group names, event names, helper `RoomGroup(string userId)`, dùng thống nhất ở 2 hub + 3 controller.
- Có thể bổ sung integration test nhỏ assert tên trong constants được dùng (hoặc ít nhất snapshot contract gửi cho client).

## Verification steps
1. Refactor dùng constants → `dotnet build` sạch, các test `SecurityAuditTests`/`SmtpEmailSenderTests` vẫn pass.
2. Gửi thử đơn mới và chat → toast/ReceiveMessage vẫn hoạt động (group/event không đổi giá trị chuỗi).
3. Grep không còn literal `"Admins"`/`"Staff"` ngoài file constants.

## Links
- Source rule: [[BR-MSG-03_admin-realtime-notifications]], [[BR-MSG-01_chat-room-ownership-and-xss]]
- Related: [[ISSUE-MSG-007_adminhub-no-polling-fallback]]
- Vault: [[01-System-Design-Map]] · [[00-Audit-Dashboard]]

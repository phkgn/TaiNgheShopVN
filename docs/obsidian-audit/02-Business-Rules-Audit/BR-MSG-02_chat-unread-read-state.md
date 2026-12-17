---
id: BR-MSG-02
type: business-rule
severity: High
status: audited
source_files:
  - TaiNgheVN.Web/Hubs/ChatHub.cs
  - TaiNgheVN.Web/Controllers/ChatController.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/ChatController.cs
  - TaiNgheVN.Web/Areas/Admin/Views/Chat/Index.cshtml
  - TaiNgheVN.Web/wwwroot/js/chat.js
  - TaiNgheVN.Core/Entities/ChatMessage.cs
  - TaiNgheVN.Infrastructure/Data/AppDbContext.cs
tags:
  - audit/msg
  - audit/business-rule
  - domain/chat
---

# BR-MSG-02 — Trạng thái đã đọc & đếm tin chưa đọc

## Rule statement
Mỗi `ChatMessage` có một cờ `IsRead` hướng theo người gửi:
- Tin khách (`IsFromAdmin = false`): `IsRead = true` khi **staff** đã đọc; admin đếm unread = `!IsRead && !IsFromAdmin` (theo từng phòng/global).
- Tin admin (`IsFromAdmin = true`): `IsRead = true` khi **khách** đã đọc; UI khách cần phản ánh tin admin chưa đọc (badge) kể cả khi tải lại trang.
- `MarkRead` chỉ được cập nhật phòng hợp lệ của người gọi; broadcast đọc phải phản ánh đúng phía có unread thay đổi.

## Source of truth
`TaiNgheVN.Web/Hubs/ChatHub.cs:101-113` (`MarkRead`), `TaiNgheVN.Web/Areas/Admin/Controllers/ChatController.cs:17-31,59-64`, `TaiNgheVN.Web/wwwroot/js/chat.js:26-31,38-42,48-55,59-63,80-91`.

## Cross-layer matrix
| Layer | Evidence | Ghi chú |
|---|---|---|
| UI | Admin: badge `js-room-unread` render từ `ViewBag.Rooms[].Unread` (`Areas/Admin/Views/Chat/Index.cshtml:25`) và chứa ở `:89-103`. Khách: badge `#chatFabBadge` tồn tại (`_ChatWidget.cshtml:12`) nhưng không có dữ liệu server ban đầu. | [Verified] |
| FE | `chat.js:31` gọi `MarkRead` khi mở panel/nhận tin; `:48-55` chỉ tăng `unread` khi có `ReceiveMessage` realtime lúc panel đóng; `:38-42` history load không tính unread; admin `Index.cshtml:107-113` join+MarkRead, `:127-129` `ChatRead` → `setRoomUnread(roomId, 0)`. | [Verified] |
| API (SignalR) | `ChatHub.cs:101-112`: admin update `!IsFromAdmin`, khách update `IsFromAdmin`; **luôn** `Clients.Group("Staff").SendAsync("ChatRead", new { roomId })` bất kể ai gọi và có update hay không. | [Verified] |
| BE (MVC) | `Admin/ChatController.cs:25` `Unread = g.Count(m => !m.IsRead && !m.IsFromAdmin)`; `:60-63` `UnreadCount()` đếm global `!IsRead && !IsFromAdmin` (không có caller trong Views/JS). `Controllers/ChatController.cs:32-40` JSON history không có trường `isRead`. | [Verified] |
| DB | `ChatMessage.cs:18` `bool IsRead`; `AppDbContext.cs:318-325` không có index cho `IsRead`/`IsFromAdmin` (chỉ index `RoomId`). | [Verified] |

## Consistency verdict
**Chưa ổn — state sync lệch giữa 2 phía [Verified]:**
1. Customer `MarkRead` phát `ChatRead` tới Staff → admin UI xóa badge chưa đọc dù tin khách vẫn chưa đọc → [[ISSUE-MSG-001_chat-read-broadcast-clears-admin-unread]] (High).
2. Widget khách không khởi tạo unread từ DB → tin admin trả lời lúc offline không hiện badge → [[ISSUE-MSG-004_customer-chat-unread-not-initialized]] (Medium).
3. Admin page chỉ `MarkRead` qua SignalR; polling fallback không mark read → [[ISSUE-MSG-008_admin-chat-markread-signalr-only]] (Medium).

## Gaps/edge cases
- Cùng một cờ `IsRead` dùng cho 2 chiều nhưng được tách bằng `IsFromAdmin`; về logic ổn nếu mọi client tôn trọng hướng, nhưng `ChatRead` không mang hướng/actor nên client admin không thể phân biệt → gốc rễ bug 001.
- Broadcast `ChatRead` xảy ra cả khi `ExecuteUpdateAsync` update 0 dòng (khách mở phòng rỗng) → vẫn xóa badge.
- `MarkRead` không cập nhật UI khách qua group (khách không hiển thị trạng thái "đã xem" cho tin mình gửi — chấp nhận được).
- `UnreadCount` toàn cục không lọc theo quyền phòng — hiện không có caller, nhưng nếu dùng cho badge sẽ đếm tất cả phòng.

## Linked issues
- [[ISSUE-MSG-001_chat-read-broadcast-clears-admin-unread]]
- [[ISSUE-MSG-004_customer-chat-unread-not-initialized]]
- [[ISSUE-MSG-008_admin-chat-markread-signalr-only]]

## Evidence
- `TaiNgheVN.Web/Hubs/ChatHub.cs:101-113` [Verified]
- `TaiNgheVN.Web/Areas/Admin/Views/Chat/Index.cshtml:25,88-103,107-113,123-129` [Verified]
- `TaiNgheVN.Web/wwwroot/js/chat.js:26-31,38-42,48-63,80-91` [Verified]
- `TaiNgheVN.Web/Areas/Admin/Controllers/ChatController.cs:17-31,59-64` [Verified]
- `TaiNgheVN.Web/Controllers/ChatController.cs:22-41` [Verified]
- `TaiNgheVN.Infrastructure/Migrations/20261027084435_AddRmaAndChat.cs:14-31,109-112` [Verified]

Links: [[BR-MSG-01_chat-room-ownership-and-xss]] · [[01-System-Design-Map]] · [[00-Audit-Dashboard]]

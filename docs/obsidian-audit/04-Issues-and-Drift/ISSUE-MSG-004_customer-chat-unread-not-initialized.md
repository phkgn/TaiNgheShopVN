---
id: ISSUE-MSG-004
type: issue
severity: Medium
status: open
source_files:
  - TaiNgheVN.Web/Controllers/ChatController.cs
  - TaiNgheVN.Web/wwwroot/js/chat.js
  - TaiNgheVN.Web/Views/Shared/_ChatWidget.cshtml
  - TaiNgheVN.Web/Hubs/ChatHub.cs
tags:
  - audit/msg
  - audit/issue
  - dimension/cross-layer-contract
  - dimension/business-logic
---

# ISSUE-MSG-004 — Badge chưa đọc của khách không khởi tạo từ lịch sử DB (chỉ đếm tin realtime)

## Summary
Widget khách chỉ tăng biến `unread` khi nhận `ReceiveMessage` realtime lúc panel đóng. Khi tải trang, `chat.js` gọi `/Chat/History` và render toàn bộ tin nhưng **không** đếm tin admin chưa đọc; response `History` cũng không trả `isRead`. Vì vậy tin admin trả lời lúc khách offline/đóng trình duyệt không bao giờ hiện badge khi khách quay lại; badge cũng reset về 0 mỗi lần reload.

## Severity rationale
**Medium** — khách bỏ lỡ phản hồi hỗ trợ (ảnh hưởng trải nghiệm/đơn hàng), nhưng tin nhắn vẫn còn trong lịch sử khi khách mở panel; không mất dữ liệu, không lỗi bảo mật.

## Evidence
- `TaiNgheVN.Web/Controllers/ChatController.cs:28-40` — query `ChatMessages` 200 mới nhất phòng user, JSON chỉ trả `Id, SenderName, IsFromAdmin, isMine, Message, time`; **không có `isRead`/`unreadCount`** [Verified].
- `TaiNgheVN.Web/wwwroot/js/chat.js:38-42` — `fetchHistory().then(items => items.forEach(m => render(m); lastId=...))`; không kiểm tra `m.isFromAdmin`/`isRead` để tăng `unread` hay `setBadge()` [Verified].
- `TaiNgheVN.Web/wwwroot/js/chat.js:48-55` — chỉ `ReceiveMessage` realtime (khi `m.isFromAdmin`) mới `unread++; setBadge();` [Verified].
- `TaiNgheVN.Web/wwwroot/js/chat.js:80-91` — polling fallback 6s chỉ chạy khi `!conn || conn.state !== Connected`; khi SignalR bình thường (connected) không có polling; và kể cả nhánh polling cũng chỉ tính tin mới `id > lastId` kể từ khi trang mở [Verified].
- `TaiNgheVN.Web/Hubs/ChatHub.cs:108-111` — `MarkRead` phía khách set `IsRead=true` cho tin `IsFromAdmin` trong DB, nhưng client không đọc lại trạng thái này khi load [Verified].

## Expected vs Actual
- **Expected:** khi khách đăng nhập/tải trang, badge phản ánh số tin admin chưa đọc (từ DB `!IsRead && IsFromAdmin`) và giảm/cập nhật khi khách mở panel; reload giữ đúng trạng thái chưa đọc.
- **Actual:** badge luôn bắt đầu ở trạng thái ẩn (`d-none`, unread=0) và chỉ tăng khi có tin realtime đến trong lúc trang đang mở.

## Failure scenario & impact
1. Khách đóng tab sau khi gửi câu hỏi.
2. Admin trả lời 2 tin → lưu DB `IsFromAdmin=true, IsRead=false`, không ai nhận realtime.
3. Khách mở lại website → `History` trả 2 tin admin nhưng `unread` vẫn 0, badge ẩn → khách không biết shop đã trả lời, không mở chat, bỏ lỡ hỗ trợ.

## Drift dimension
Cross-layer contract/validation drift (History JSON thiếu trạng thái đọc) + business logic consistency (unread rule chỉ áp dụng realtime, không áp dụng trạng thái lịch sử).

## Recommended fix
- Trả thêm `isRead`/`isFromAdmin` cho từng message hoặc thêm endpoint/field `unreadCount = COUNT(IsFromAdmin && !IsRead)` trong `ChatController.History`.
- Trong `chat.js`, khởi tạo `unread` từ các item `m.isFromAdmin && !m.isRead` (hoặc `unreadCount`) trước khi render; gọi `setBadge()`; khi mở panel gọi `MarkRead` và reset.
- Đảm bảo `MarkRead` phía khách chỉ chạy khi thực sự có tin chưa đọc (kết hợp fix ISSUE-MSG-001).

## Verification steps
1. Seed 2 tin admin `IsRead=false` cho user; login user, tải trang chủ → badge hiển thị "2".
2. Mở panel chat → gọi `MarkRead` → badge ẩn, DB các tin admin chuyển `IsRead=true`; reload trang → badge không hiện lại.
3. Không có tin admin chưa đọc → badge ẩn.

## Links
- Source rule: [[BR-MSG-02_chat-unread-read-state]]
- Related: [[ISSUE-MSG-001_chat-read-broadcast-clears-admin-unread]], [[ISSUE-MSG-008_admin-chat-markread-signalr-only]]
- Vault: [[01-System-Design-Map]] · [[00-Audit-Dashboard]]

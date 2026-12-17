---
id: ISSUE-MSG-008
type: issue
severity: Medium
status: open
source_files:
  - TaiNgheVN.Web/Areas/Admin/Views/Chat/Index.cshtml
  - TaiNgheVN.Web/Areas/Admin/Controllers/ChatController.cs
  - TaiNgheVN.Web/Hubs/ChatHub.cs
tags:
  - audit/msg
  - audit/issue
  - dimension/state-sync
  - dimension/edge-cases
---

# ISSUE-MSG-008 — Trang Admin Chat chỉ `MarkRead`/gửi tin qua SignalR; polling fallback không đánh dấu đã đọc

## Summary
Trong `/Admin/Chat`, việc `JoinRoom` + `MarkRead` và gửi tin đều phụ thuộc `conn` SignalR. Khi CDN SignalR không tải (`typeof signalR === 'undefined'` → `conn = null`) hoặc kết nối rớt, polling 5s vẫn tải tin mới qua `/Admin/Chat/Messages`, nhưng **không gọi `MarkRead`** → badge unread phòng không bao giờ được xóa trong DB; nút Gửi báo "Mất kết nối chat" và không gửi được (không có HTTP send fallback).

## Severity rationale
**Medium** — unread phòng bị kẹt (badge danh sách vẫn >0 dù admin đã xem hết, hoặc ngược lại khi reload server trả đúng nhưng UI polling không cập nhật badge), và ở chế độ fallback admin không thể trả lời khách dù vẫn đọc được tin. Không mất dữ liệu.

## Evidence
- `TaiNgheVN.Web/Areas/Admin/Views/Chat/Index.cshtml:105-113` — `joinRoom()` trả `Promise.resolve()` nếu `!conn`; chỉ invoke `JoinRoom` + `MarkRead` khi có `conn` [Verified].
- `:114-132` — chỉ build connection khi `typeof signalR !== 'undefined'`; `:127-129` chỉ clear badge qua sự kiện `ChatRead` [Verified].
- `:152-162` — polling fallback chỉ `fetch('/Admin/Chat/Messages...')` + `addMsg(m)`; **không** gọi `MarkRead` hay `setRoomUnread(room,0)` [Verified].
- `:134-145` — `send()` nếu `!conn` chỉ hiện toast lỗi, không có cách gửi thay thế [Verified].
- Server: `Areas/Admin/Controllers/ChatController.cs` không có endpoint POST send; chỉ có `Index`, `Messages`, `UnreadCount` [Verified].

## Expected vs Actual
- **Expected:** khi admin mở phòng và xem tin (kể cả qua polling), server ghi nhận đã đọc (`IsRead=true` cho tin khách) và badge được cập nhật; có thể trả lời qua HTTP fallback hoặc thông báo rõ không khả dụng.
- **Actual:** không có SignalR → phòng vẫn còn unread trong DB (badge server trả lại >0 khi reload); admin đọc tin nhưng hệ thống không biết; gửi tin bất khả thi.

## Failure scenario & impact
1. Mạng chặn `cdnjs.cloudflare.com` hoặc lỗi CSP → `signalR` undefined.
2. Admin mở `/Admin/Chat?room=X`: polling hiển thị tin mới mỗi 5s nhưng không gọi `MarkRead`; badge phòng X vẫn hiển thị số chưa đọc; đóng trang/reload → `ViewBag.Rooms` vẫn báo unread cũ.
3. Admin bấm Gửi → toast "Mất kết nối chat, thử lại sau." Không thể trả lời khách dù chỉ đọc được.

## Drift dimension
State sync (unread read-state không đồng bộ giữa polling và DB) + edge cases/error handling (degraded mode thiếu chức năng cốt lõi).

## Recommended fix
- Trong polling fallback, sau khi admin mở phòng/nhận tin mới, gọi HTTP endpoint (ví dụ `POST /Admin/Chat/MarkRead` có anti-forgery) để cập nhật `IsRead=true` và trả về unread count; cập nhật badge.
- Bổ sung HTTP fallback gửi tin (POST `/Admin/Chat/Send` có anti-forgery + validate) hoặc ít nhất hiển thị rõ chế độ chỉ đọc và cơ chế retry kết nối.
- Khi SignalR reconnected vẫn đảm bảo `joinRoom()` như hiện tại.

## Verification steps
1. Chặn CDN SignalR, mở `/Admin/Chat?room=X` có tin khách chưa đọc → chờ polling; xác nhận DB `IsRead` chuyển true cho tin khách (hoặc badge reload = 0).
2. Trong cùng điều kiện, gửi tin admin qua UI → tin được lưu và khách nhận qua polling/History (nếu có fallback), hoặc UI hiển thị chế độ không gửi được rõ ràng.
3. Với SignalR bình thường → hành vi cũ không đổi.

## Links
- Source rule: [[BR-MSG-02_chat-unread-read-state]]
- Related: [[ISSUE-MSG-001_chat-read-broadcast-clears-admin-unread]], [[ISSUE-MSG-007_adminhub-no-polling-fallback]]
- Vault: [[01-System-Design-Map]] · [[00-Audit-Dashboard]]

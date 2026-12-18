---
id: ISSUE-MSG-008
type: issue
severity: Medium
status: fixed
fixed_at: 2026-12-18
fixed_commit: 2aeaaaa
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

## Fix Verification
- **Status:** fixed (wave 10) · **fix_commit:** `2aeaaaa` · **red_commit:** `f248dc9` · **baseline:** `e81a3ea` (branch `fix/chat-markread`, worktree `fix-chat-markread`) · **merge HEAD:** `6725c96`.
- **Root cause:** Admin chat chỉ mark-read qua SignalR `ChatHub.MarkRead`; khi SignalR chưa connect/không khả dụng, mở room chỉ xóa badge local còn DB `IsRead` vẫn false → badge quay lại sau reload/poll; admin send cũng không có HTTP fallback khi disconnected.
- **Fix tóm tắt:** thêm `ChatMessaging` (mới) SSOT: `MaxMessageLength=2000`, `StaffGroup="Staff"`, `RoomGroup=room:{id}`, `TryNormalizeMessage` (trim, 1..2000, cùng error string), `MarkCustomerMessagesReadAsync` (chỉ update `!IsFromAdmin` trong room, trả `(updated, remaining unread)`), `BuildPayload`; `ChatHub` refactor dùng helper/constants (giữ MSG-005 validation/`HubException`, payload, groups, customer cross-room Forbidden; `MarkRead` giờ trả `{roomId, unread, byStaff}`, broadcast `ChatRead` tới `Staff` chỉ khi `updated>0`); thêm Admin HTTP fallback `[HttpPost, ValidateAntiForgeryToken] MarkRead(room)` + `Send(room,message)` trong `Areas/Admin/Controllers/ChatController` (`[Authorize(Roles="Admin,Manager")]`, IsStaff gate → Forbid; empty room → BadRequest; Send validate message, persist admin `ChatMessage` `IsFromAdmin=true`, broadcast `ReceiveMessage`+`ChatNotify`, trả persisted payload; MarkRead broadcast `ChatRead` chỉ khi updated>0); DI thêm `IHubContext<ChatHub>`; Admin `Chat/Index.cshtml`: `csrfToken()` từ `#adminCsrf`, `markReadHttp` POST header `RequestVerificationToken`+`X-Requested-With` + `r.ok` check, `markRoomRead` dùng hub khi connected fallback HTTP khi reject/không connect, chạy page-load + polling + `ReceiveMessage`; `send()` fallback HTTP `/Admin/Chat/Send` khi disconnected (urlencoded), connected giữ `conn.invoke SendMessage`, `addMsg` dedupe id; giữ `esc()` XSS-safe + MSG-001/004/005.
- **Files changed (5):** `TaiNgheVN.Web/Areas/Admin/Controllers/ChatController.cs`, `TaiNgheVN.Web/Areas/Admin/Views/Chat/Index.cshtml`, `TaiNgheVN.Web/Hubs/ChatHub.cs`, `TaiNgheVN.Web/Services/ChatMessaging.cs` (mới), `TaiNgheVN.Tests/AuditFix_ISSUE_MSG-008_Tests.cs` (mới).
- **Commands + raw result:**
  - Red `f248dc9` (chỉ thêm test file) — red rerun độc lập seq 511 → 8/8 red tests fail trên baseline (chưa có action HTTP MarkRead/Send/ChatMessaging/view fallback); HEAD → 9/9 pass.
  - Targeted `AuditFix_ISSUE_MSG_008` (worktree, real SQLite `MigrateAsync` + real controller/hub) → Total 9, Passed 9, Failed 0, Skipped 0; MSG regression filter → 54/54 pass; `node --check` Admin Chat inline script EXIT 0.
  - Pre-integration full `dotnet test TaiNgheVN.sln` (worktree) → Passed 682, Failed 0, Skipped 0, Total 682; không migration/model change.
  - Integrator wave 10 (seq 521, HEAD `6725c96`): build succeeded 0 errors (1 pre-existing CS8602 warning `Edit.cshtml:147`), `Passed: 736, Failed: 0, Skipped: 0, Total: 736` (+63 từ wave 9); 19 migrations coherent; `has-pending-model-changes` EXIT 0; fresh DB migrate 2 lần ổn định; Web DB 11 applied + 8 pending deploy migrations.
- **Gate confirmations:** prover-med-a PASS (seq 507) · critic-8 PASS (seq 511) · integrator-4 wave 10 PASS (seq 521) · coordinator duyệt (seq 522).
- **Residual (non-blocking):** JS verify static + `node --check`, không browser E2E; HTTP `Send` fallback chỉ khi hub absent/disconnected (nếu connected invoke reject chỉ toast giữ input, retry tay — MSG-005); HTTP mark-read fail bị nuốt, retry bởi poll sau; `MarkCustomerMessagesReadAsync` trả updated/count bằng 2 statement (concurrent window nhỏ trên số unread, như baseline); HTTP MarkRead/Send nhận mọi `roomId` non-empty cho staff (như hub, không escalation mới); other-room unread badge/notify vẫn phụ thuộc SignalR `ChatNotify/ChatRead` hoặc reload nếu SignalR mất hoàn toàn; `addMsg` dedupe `id<=lastId` có thể bỏ qua message id thấp đến out-of-order (hiếm, reload phục hồi); page-load `markRoomRead` fire-and-forget lỗi bị nuốt (badge giữ server-rendered tới poll/join sau); HTTP fallback antiforgery header dựa `#adminCsrf` trong `_AdminLayout`; `ChatHub.MarkRead` đổi return type `Task` → `Task<object>` (JS bỏ qua result, C# caller không dùng result vẫn OK).

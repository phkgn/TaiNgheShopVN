---
id: ISSUE-MSG-004
type: issue
severity: Medium
status: fixed
fixed_at: 2026-12-17
fixed_commit: b2c28ec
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

## Fix Verification
- **Status:** fixed (wave 7D) · **fix_commit:** `b2c28ec` · **red_commit:** `b532f45` · **baseline:** `422ea41` (branch `fix/msg-chat-init`, worktree `fix-msg-chat-init`) · **merge HEAD:** `e6d3e97`.
- **Root cause:** `ChatController.History` chỉ trả bare array message, không có `IsRead`/`unreadCount`; `chat.js` fetch history chỉ render item mà không khởi tạo unread/`setBadge` → badge bắt đầu 0/ẩn và chỉ tăng khi có `ReceiveMessage` realtime; `markRead()` bị drop nếu gọi trước khi SignalR connect; polling fallback giả định response array.
- **Fix tóm tắt:** `History` trả `{ unreadCount, messages[] }` với `unreadCount = COUNT(RoomId==user.Id && IsFromAdmin && !IsRead)` (tính ngoài cửa sổ `Take(200)`, authoritative), mỗi message có `IsRead`; giữ `[Authorize]`, ownership `RoomId==user.Id`, ordering ascending sau Reverse, `isMine`; `chat.js` xử lý cả object mới và legacy array, khởi tạo unread/`setBadge` từ `unreadCount` (fallback đếm `isFromAdmin && !isRead`), polling fallback dùng cùng `historyMessages`, `pendingRead` retry `markRead` khi `conn.start()`/`onreconnected`, toggle open reset unread/`markRead`, `ReceiveMessage` giữ nguyên; giữ semantics [[ISSUE-MSG-001_chat-read-broadcast-clears-admin-unread]] (ChatHub không đổi, customer `MarkRead` chỉ mark admin messages trong room mình, không broadcast `ChatRead`), XSS `textContent`.
- **Files changed (3):** `TaiNgheVN.Web/Controllers/ChatController.cs`, `TaiNgheVN.Web/wwwroot/js/chat.js`, `TaiNgheVN.Tests/AuditFix_ISSUE-MSG-004_Tests.cs` (mới).
- **Commands + raw result:**
  - Red `b532f45` (chỉ thêm test file) — targeted `AuditFix_ISSUE_MSG_004` → Total 5, **Failed 4**, Passed 1 (History JSON là Array không phải Object/thiếu `unreadCount`/`isRead`; `chat.js` thiếu `unreadCount`/`historyUnread`/`pendingRead`; 1 test Unauthorized pass baseline); red rerun độc lập seq 386 → 4 failed / 1 passed.
  - Targeted (worktree) → Total 5, Passed 5, Failed 0, Skipped 0; `node --check chat.js` EXIT 0.
  - Pre-integration full `dotnet test TaiNgheVN.sln` (worktree) → Passed 537, Failed 0, Skipped 0, Total 537; `has-pending-model-changes` EXIT 0; không migration/model change.
  - Integrator wave 7D (seq 400, HEAD `e6d3e97`): build succeeded 0 errors (1 pre-existing CS8602 warning `Edit.cshtml:147`), `Passed: 566, Failed: 0, Skipped: 0, Total: 566` (+34 từ wave 7C); 17 migrations coherent; `has-pending-model-changes` EXIT 0; fresh DB migrate 2 lần ổn định; Web DB 11 applied + 6 pending deploy migrations.
- **Gate confirmations:** prover-med-a PASS (seq 379) · critic-8 PASS (seq 386) · integrator-4 wave 7D PASS (seq 400) · coordinator duyệt (seq 401).
- **Residual (non-blocking):** JS test là static substring/block check + `node --check`, không chạy DOM/runtime; nếu SignalR không khả dụng hoàn toàn, polling vẫn fetch message nhưng không có HTTP `MarkRead` endpoint → mở panel ẩn badge local còn DB `IsRead` vẫn false (badge quay lại sau reload; gap customer-side polling persistence rộng hơn, ngoài MSG-004; MSG-008 track admin-side SignalR-only read); gap fetch-then-connect: admin message lưu giữa lúc query unreadCount và SignalR connect không được đếm ban đầu (pre-existing, không do fix); polling 6s có thể overlap initial fetch (pre-existing, low likelihood); History response shape đổi array → object (chỉ consumer `chat.js` đã update; JS vẫn handle cả hai); `unreadCount` hiển thị cap "9+" client-side; không đổi pagination 200-window.

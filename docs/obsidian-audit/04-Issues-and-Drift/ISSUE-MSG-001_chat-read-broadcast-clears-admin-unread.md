---
id: ISSUE-MSG-001
type: issue
severity: High
status: fixed
fixed_at: 2026-12-17
fixed_commit: 5455913
source_files:
  - TaiNgheVN.Web/Hubs/ChatHub.cs
  - TaiNgheVN.Web/Areas/Admin/Views/Chat/Index.cshtml
  - TaiNgheVN.Web/wwwroot/js/chat.js
  - TaiNgheVN.Web/Areas/Admin/Controllers/ChatController.cs
tags:
  - audit/msg
  - audit/issue
  - dimension/state-sync
  - dimension/business-logic
---

# ISSUE-MSG-001 — `ChatRead` broadcast từ phía khách xóa badge chưa đọc của Admin

## Summary
`ChatHub.MarkRead` phát sự kiện `ChatRead { roomId }` tới group `"Staff"` cho **mọi** lần gọi `MarkRead`, kể cả khi khách mở widget (khách đánh dấu tin admin đã đọc). Trang admin nhận `ChatRead` và set unread của phòng về `0` mà không phân biệt ai đọc. Kết quả: admin mất badge "chưa đọc" cho phòng vẫn còn tin khách chưa xử lý.

## Severity rationale
**High** — làm mất dấu tin khách chưa trả lời trên toàn bộ terminal admin (mất đơn/tư vấn), lỗi lặp lại mỗi khi khách mở khung chat; không cần thao tác đặc biệt. Không phải Critical vì dữ liệu tin nhắn không mất, chỉ trạng thái unread/UI bị sai (có thể khôi phục bằng query DB hoặc reload phòng).

## Evidence
- `TaiNgheVN.Web/Hubs/ChatHub.cs:101-113` — `MarkRead`: nhánh khách update `IsFromAdmin == true`, nhánh admin update `!IsFromAdmin`; sau đó **vô điều kiện** `await Clients.Group("Staff").SendAsync("ChatRead", new { roomId });` (dòng 112) [Verified].
- `TaiNgheVN.Web/wwwroot/js/chat.js:31,53,62` — widget khách gọi `conn.invoke('MarkRead', '')` khi mở panel và khi nhận tin admin lúc panel đang mở → mỗi lần như vậy phát `ChatRead` [Verified].
- `TaiNgheVN.Web/Areas/Admin/Views/Chat/Index.cshtml:127-129` — `conn.on('ChatRead', function (d) { if (d && d.roomId) setRoomUnread(d.roomId, 0); });` [Verified].
- `TaiNgheVN.Web/Areas/Admin/Controllers/ChatController.cs:25` — unread thật tính `g.Count(m => !m.IsRead && !m.IsFromAdmin)` [Verified].

## Expected vs Actual
- **Expected:** badge chưa đọc phòng của admin chỉ giảm khi **admin** đọc tin khách (hoặc khi server trả về unread count mới đúng).
- **Actual:** khách mở chat → `MarkRead` chỉ set `IsRead` cho tin admin, không đụng tin khách chưa đọc, nhưng `ChatRead` vẫn broadcast → mọi admin terminal set badge phòng đó = 0; DB vẫn còn `!IsRead && !IsFromAdmin`.

## Failure scenario & impact
1. Khách gửi 2 tin mới (admin chưa đọc → unread=2).
2. Khách mở widget chat (hoặc đã mở sẵn và nhận tin admin) → `MarkRead('')` chạy → broadcast `ChatRead { roomId }`.
3. Tất cả admin đang mở `/Admin/Chat` set badge phòng khách = 0 (dù trong phòng vẫn còn 2 tin khách chưa đọc).
4. Nhân viên bỏ sót hội thoại; khách chờ không được trả lời. Khi admin vào phòng, phòng vẫn có tin chưa đọc trong DB nhưng danh sách phòng báo 0 cho tới khi reload trang admin.

## Drift dimension
State sync (SignalR event contract) + business logic consistency (unread semantics hai phía dùng chung 1 sự kiện).

## Recommended fix
- Chỉ broadcast `ChatRead` khi **admin/staff** gọi `MarkRead` (và chỉ khi `ExecuteUpdateAsync` trả về > 0), hoặc payload gửi kèm `byStaff = isAdmin` + `unread` count thực tế; admin JS chỉ clear badge khi `byStaff === true` hoặc dùng giá trị `unread` server tính.
- Tốt hơn: sau `MarkRead` của admin, tính lại unread của phòng và gửi `{ roomId, unread }` cho Staff; khách không phát `ChatRead` cho Staff.
- Không broadcast khi update 0 dòng.

## Verification steps
1. Mở 2 phiên admin + 1 phiên khách; khách gửi 2 tin; kiểm tra badge phòng = 2.
2. Khách mở widget chat → gọi `MarkRead('')`; xác nhận badge admin **không** bị xóa; DB `ChatMessages` vẫn còn `IsRead=0, IsFromAdmin=0` cho 2 tin.
3. Admin mở phòng → `MarkRead(room)` cập nhật đúng tin khách thành `IsRead=1`, badge = 0 và các terminal admin khác đồng bộ = 0.
4. Kiểm tra log SignalR không còn `ChatRead` phát sinh từ hành động khách.

## Links
- Source rule: [[BR-MSG-02_chat-unread-read-state]], [[BR-MSG-01_chat-room-ownership-and-xss]]
- Related: [[ISSUE-MSG-004_customer-chat-unread-not-initialized]], [[ISSUE-MSG-008_admin-chat-markread-signalr-only]]
- Vault: [[01-System-Design-Map]] · [[00-Audit-Dashboard]]

## Fix Verification
- **Status:** fixed (wave 1) · **fix commit:** `5455913` · **red commit:** `733147e` · **branch:** `fix/chat-read`
- **Files changed (summary):** `TaiNgheVN.Web/Hubs/ChatHub.cs` (scope `MarkRead` broadcast: chỉ staff + `updated > 0`, payload `{ roomId, unread, byStaff }`), `TaiNgheVN.Web/Areas/Admin/Views/Chat/Index.cshtml` (chỉ apply `byStaff === true` với unread server), `TaiNgheVN.Tests/AuditFix_ISSUE-MSG-001_Tests.cs` (mới).
- **Commands + raw result:**
  - `dotnet test TaiNgheVN.Tests/TaiNgheVN.Tests.csproj --filter "FullyQualifiedName~AuditFix_ISSUE_MSG_001_Tests" --no-restore --logger "console;verbosity=normal"` → Passed 6, Failed 0, Skipped 0, Total 6.
  - `dotnet test TaiNgheVN.sln --no-restore` (pre-integration) → Failed 0, Passed 233, Skipped 0, Total 233.
  - Integrator wave 1 (seq 117, HEAD `6254b84`): build 0 warn / 0 err, `Failed: 0, Passed: 263, Skipped: 0, Total: 263`.
- **Gate confirmations:** prover-chat PASS (seq 89) · critic-1 PASS (seq 92) · integrator-test wave 1 PASS (seq 117).
- **Aliases resolved:** none.

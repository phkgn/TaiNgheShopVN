---
id: ISSUE-MSG-005
type: issue
severity: Medium
status: fixed
fixed_at: 2026-12-17
fixed_commit: 901a855
source_files:
  - TaiNgheVN.Web/wwwroot/js/chat.js
  - TaiNgheVN.Web/Areas/Admin/Views/Chat/Index.cshtml
  - TaiNgheVN.Web/Hubs/ChatHub.cs
tags:
  - audit/msg
  - audit/issue
  - dimension/edge-cases
  - dimension/data-integrity
---

# ISSUE-MSG-005 — Gửi chat thất bại/bị server bỏ qua nhưng UI vẫn hiển thị như đã gửi (mất tin âm thầm)

## Summary
Hai đầu client đều không phản ánh lỗi gửi:
1. Khách: `send()` render tin nhắn + xóa input **trước** khi gọi `SendMessage`, rồi `.catch(function () {})` nuốt mọi lỗi → tin hiển thị "vừa xong" nhưng không được lưu nếu invoke lỗi.
2. Server: `ChatHub.SendMessage` trả về bình thường (không `HubException`) khi message rỗng hoặc > 2000 ký tự; admin `send()` xóa input trong `.then()` nên tin bị drop mà nhân viên vẫn thấy input trống, tưởng gửi thành công.

## Severity rationale
**Medium** — mất tin nhắn hỗ trợ/không có bằng chứng gửi; lỗi chỉ xảy ra khi SignalR rớt/đổi trạng thái hoặc input vượt/không hợp lệ qua client ngoài UI; UI hiện tại chặn `maxlength=2000` và ô rỗng nên happy-path ổn. Không có mất dữ liệu đã lưu.

## Evidence
- `TaiNgheVN.Web/wwwroot/js/chat.js:66-76` — `render({message:v, time:'vừa xong', isMine:true}); scroll(); input.value='';` rồi `conn.invoke('SendMessage','',v).catch(function () {});`; nhánh không connected chỉ `showToast` (không báo lỗi khi invoke thất bại) [Verified].
- `TaiNgheVN.Web/Areas/Admin/Views/Chat/Index.cshtml:134-145` — `conn.invoke('SendMessage', room, v).then(function(){ inp.value=''; }).catch(showToast)` — khi server return sớm (message rỗng/>2000) promise resolve → input bị xóa [Verified].
- `TaiNgheVN.Web/Hubs/ChatHub.cs:46-47` — `message = (message ?? "").Trim(); if (message.Length == 0 || message.Length > 2000) return;` — không ném `HubException`, không trả trạng thái [Verified].
- `TaiNgheVN.Web/Areas/Admin/Views/Chat/Index.cshtml:53-54` và `Views/Shared/_ChatWidget.cshtml:27` — `maxlength="2000"` (UI bình thường chặn >2000) [Verified].

## Expected vs Actual
- **Expected:** chỉ render/clear input sau khi server xác nhận lưu (hoặc rollback UI + báo lỗi khi invoke fail); server từ chối message không hợp lệ bằng lỗi rõ ràng (hoặc client hiểu trạng thái reject).
- **Actual:** khách thấy tin như đã gửi dù server không lưu; admin xóa input khi message bị drop; không có retry.

## Failure scenario & impact
1. Khách đang nhập chat, mạng chập chờn / SignalR chuyển `Reconnecting` đúng lúc bấm Gửi → `conn.state !== Connected` → chỉ hiện toast chung, tin vừa render vẫn nằm trên panel "vừa xong"; khách tưởng đã gửi, đóng tab → shop không bao giờ nhận.
2. Hoặc invoke chạy nhưng server/DB lỗi (HubException) → `.catch` rỗng, UI vẫn hiển thị tin đã gửi.
3. Admin gọi `SendMessage` với message toàn khoảng trắng/không hợp lệ (client khác hoặc paste ký tự đặc biệt vượt giới hạn nếu bỏ maxlength) → server return, admin input bị xóa, tin không lưu.

## Drift dimension
Edge cases/error handling + data integrity (optimistic UI không reconcile với persistence) + cross-layer contract (hub method không trả lỗi cho input không hợp lệ).

## Recommended fix
- Khách: giữ trạng thái "pending" cho tin optimistic; gửi xong mới đánh dấu sent; `.catch` → hiển thị lỗi/rollback, cho phép gửi lại; không nuốt lỗi im lặng.
- Server: ném `HubException("Tin nhắn không hợp lệ...")` cho message rỗng/>2000 (hoặc trả kết quả `{ok, error}`), và validate lại ở client.
- Admin: chỉ clear input sau khi server xác nhận ID message; hiển thị lỗi rõ ràng.

## Verification steps
1. Giả lập disconnect/mất mạng khi bấm Gửi phía khách → UI báo lỗi, không hiển thị như đã gửi thành công; kiểm tra DB không có tin.
2. Gọi hub `SendMessage` với chuỗi 2001 ký tự → nhận `HubException`/lỗi rõ ràng; admin input không bị xóa.
3. Gửi bình thường → tin xuất hiện đúng 1 lần ở cả 2 phía và DB có bản ghi.

## Links
- Source rule: [[BR-MSG-06_chat-message-validation-persistence]], [[BR-MSG-01_chat-room-ownership-and-xss]]
- Related: [[ISSUE-MSG-004_customer-chat-unread-not-initialized]]
- Vault: [[01-System-Design-Map]] · [[00-Audit-Dashboard]]

## Fix Verification
- **Status:** fixed (wave 8) · **fix_commit:** `901a855` · **red_commit:** `c0652d3` · **baseline:** `e6d3e97` (branch `fix/msg-chat-send`, worktree `fix-msg-chat-send`; worktree parent docs commit `fbb218d`) · **merge HEAD:** `1964904`.
- **Root cause:** (1) `ChatHub.SendMessage` trả `Task` void, âm thầm `return` khi message rỗng/>2000 → SignalR invoke resolve dù bị drop; (2) customer `chat.js` render bubble optimistic + xóa input trước khi invoke và catch rỗng nuốt rejection; (3) admin chat xóa input với mọi invoke resolve dù không có server-confirmed id, thiếu validate length/connected/re-enable/error.
- **Fix tóm tắt:** hub `SendMessage` trả `Task<object>` payload đã persist (`id/roomId/senderName/isFromAdmin/message/time`), trim message, rỗng/>2000 → `HubException` rõ ràng (đúng 2000 accepted), reject không ghi DB/không broadcast; giữ `[Authorize]`/ownership/Forbidden, `MarkRead`/MSG-001; customer `chat.js` guard re-entry, validate >2000 toast giữ input, check `isConnected()` trước optimistic bubble (`Đang gửi…` + `chat-msg--pending`, `textContent`), reconcile `res.id`/`time`/`lastId`, reject hoặc thiếu `id` → xóa bubble + restore input (nếu user chưa gõ mới) + re-enable + toast, không catch rỗng; giữ MSG-004 history/unread/pendingRead/polling + XSS `textContent`; admin `Chat/Index.cshtml` guard re-entry, validate >2000 + `CONNECTED_STATE`, disable button, chỉ xóa input sau khi có `res.id`, reject/non-id → toast + re-enable + giữ input; giữ esc()+innerHTML XSS-safe.
- **Files changed (3):** `TaiNgheVN.Web/Hubs/ChatHub.cs`, `TaiNgheVN.Web/wwwroot/js/chat.js`, `TaiNgheVN.Web/Areas/Admin/Views/Chat/Index.cshtml` (+ test `TaiNgheVN.Tests/AuditFix_ISSUE-MSG-005_Tests.cs` mới ở red commit).
- **Commands + raw result:**
  - Red `c0652d3` (chỉ thêm test file) — targeted `AuditFix_ISSUE_MSG_005` → Total 8, **Failed 7**, Passed 1 (không `HubException` khi rỗng/dài, không confirmed payload, JS nuốt catch/không pending-rollback, admin xóa input không cần id/không validate 2000).
  - Targeted `AuditFix_ISSUE_MSG_005` (worktree, real SQLite `MigrateAsync` + real ChatHub + recording hub clients/groups) → Total 8, Passed 8, Failed 0, Skipped 0; `node --check chat.js` EXIT 0.
  - Pre-integration full `dotnet test TaiNgheVN.sln` (worktree) → Passed 574, Failed 0, Skipped 0, Total 574; `has-pending-model-changes` EXIT 0; không migration/model change.
  - Integrator wave 8 (seq 443, HEAD `1964904`): build succeeded 0 errors (1 pre-existing CS8602 warning `Edit.cshtml:147`), `Passed: 620, Failed: 0, Skipped: 0, Total: 620` (+54 từ wave 7D); 17 migrations coherent; `has-pending-model-changes` EXIT 0; Web DB 11 applied + 6 pending deploy migrations.
- **Gate confirmations:** prover-med-a PASS (seq 430) · critic-7 PASS (seq 437) · integrator-4 wave 8 PASS (seq 443) · coordinator duyệt (seq 444).
- **Residual (non-blocking):** JS/admin view flow chỉ verify source-text contract + manual read, không chạy browser/SignalR E2E (`chat-msg--pending` chưa có CSS, cosmetic); nếu `Clients.Group.SendAsync` throw SAU `SaveChanges` trong hub, client hiện failure và có thể gửi lại dù DB đã có row (broadcast-after-persist edge, cần reconnect timing; idempotency token ngoài scope); message cụ thể của `HubException` (rỗng/quá dài) không hiển thị verbatim ở toast client (toast generic; client-side check cho >2000 toast riêng); staff vẫn gửi được tới `RoomId` không tồn tại (pre-existing MSG-011); bubble optimistic không có nút retry (input restore để resend tay theo issue); whitespace-only client send là no-op (giữ input, không false success); hub validate message trước room ownership nên customer gửi rỗng tới room khác nhận validation error thay vì Forbidden (không lộ data/không persist).

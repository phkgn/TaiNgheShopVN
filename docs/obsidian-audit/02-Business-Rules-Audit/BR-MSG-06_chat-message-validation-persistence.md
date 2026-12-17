---
id: BR-MSG-06
type: business-rule
severity: Medium
status: audited
source_files:
  - TaiNgheVN.Web/Hubs/ChatHub.cs
  - TaiNgheVN.Web/Controllers/ChatController.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/ChatController.cs
  - TaiNgheVN.Web/wwwroot/js/chat.js
  - TaiNgheVN.Web/Areas/Admin/Views/Chat/Index.cshtml
  - TaiNgheVN.Core/Entities/ChatMessage.cs
  - TaiNgheVN.Infrastructure/Data/AppDbContext.cs
  - TaiNgheVN.Infrastructure/Migrations/20261027084435_AddRmaAndChat.cs
  - TaiNgheVN.Web/Data/DemoDataSeeder.cs
  - TaiNgheVN.Core/Utils/DateTimeExtensions.cs
tags:
  - audit/msg
  - audit/business-rule
  - domain/chat
---

# BR-MSG-06 — Kiểm tra hợp lệ, lưu trữ & hiển thị tin nhắn chat

## Rule statement
- Tin nhắn phải được trim; rỗng hoặc > 2000 ký tự bị từ chối; hợp lệ thì lưu `ChatMessages` với `RoomId`, `SenderId`, `SenderName` snapshot, `IsFromAdmin`, `Message`, `SentAt=UtcNow`, `IsRead=false`.
- Thời gian hiển thị: DB lưu UTC, hiển thị qua `ToLocalFromUtc().ToString("HH:mm dd/MM")` (server TZ = Asia/Ho_Chi_Minh theo `Dockerfile:16-19`).
- Lịch sử: khách lấy 200 tin mới nhất của phòng mình rồi đảo tăng dần; admin lấy 200 tin mới nhất khi mở phòng + endpoint `Messages?afterId=` cho polling.
- Tin gửi thành công phải được phản hồi/echo nhất quán giữa các client và không âm thầm mất.

## Source of truth
`TaiNgheVN.Web/Hubs/ChatHub.cs:43-78`, `ChatController.cs:22-41`, `Areas/Admin/Controllers/ChatController.cs:17-57`, `wwwroot/js/chat.js`, `Areas/Admin/Views/Chat/Index.cshtml`.

## Cross-layer matrix
| Layer | Evidence | Ghi chú |
|---|---|---|
| UI | Input `maxlength="2000"` ở cả `_ChatWidget.cshtml:27` và `Areas/Admin/Views/Chat/Index.cshtml:54`. | [Verified] |
| FE | Khách: optimistic render ngay khi bấm Gửi rồi `invoke('SendMessage','',v).catch(function(){})` (`chat.js:66-76`); chỉ render `ReceiveMessage` khi `isFromAdmin` (`chat.js:48-55`). Admin: chỉ render khi server echo `ReceiveMessage` (`Index.cshtml:116-121`), `send()` clear input trong `.then` (`:134-145`). | [Verified] |
| API (SignalR) | `ChatHub.cs:46-47`: trim, `Length == 0 || > 2000` → `return` (không ném lỗi); `:55-65`: `FindAsync(senderId)` lấy FullName (fallback Identity name/"Khách"), thêm entity + `SaveChangesAsync`; `:67-77` payload `{id, roomId, senderName, isFromAdmin, message, time}` gửi group room + Staff `ChatNotify`. | [Verified] |
| BE (MVC) | Khách `ChatController.cs:28-40` lấy 200 mới nhất (`OrderByDescending(Id).Take(200)` rồi `Reverse()`), field `isMine = m.SenderId == user.Id && !m.IsFromAdmin`, `time` format local. Admin `ChatController.cs:19-31` danh sách phòng `Take(50)`, `:35-39` 200 mới nhất, `:44-57` `Messages(room, afterId)` `Take(200)` tăng dần. | [Verified] |
| DB | `ChatMessage.cs:4-20`; `AppDbContext.cs:318-325` `RoomId` required max 100, `SenderName` max 100, `Message` required max 2000, index `RoomId`; migration `20261027084435_AddRmaAndChat.cs:14-31` không FK tới `AspNetUsers`; SQLite không ép `maxLength`. | [Verified] |

## Consistency verdict
**Một phần ổn [Verified]:** độ dài 2000 nhất quán UI ↔ hub; timestamp UTC→local nhất quán giữa hub/History/Admin; XSS escape nhất quán.
**Chưa ổn:**
- Fail gửi tin bị nuốt (optimistic khách + clear input admin) và server drop im lặng khi rỗng/>2000 → [[ISSUE-MSG-005_chat-send-silent-failure-and-drop]] (Medium).
- Lịch sử bị giới hạn cứng, không phân trang/không truy cập tin cũ hơn → [[ISSUE-MSG-009_chat-history-caps-unpaginated]] (Medium).
- Không có FK / không validate `RoomId` phía staff → [[ISSUE-MSG-011_chatmessage-no-fk-roomid-unbounded]] (Low).
- Seed chat Development không idempotent → [[ISSUE-MSG-012_demo-chat-seed-not-idempotent]] (Low).

## Gaps/edge cases
- `SendMessage` trả về bình thường khi message rỗng/>2000: client không biết tin bị bỏ; admin UI clear input vì promise resolve.
- Không rate limit riêng cho `SendMessage` SignalR (chỉ global HTTP 200/phút/IP không áp dụng chặt cho hub messages); khách có thể spam lưu DB.
- Không có giới hạn lưu trữ/xóa tin cũ; không có audit log/retention.
- Khách gửi từ tab/thiết bị thứ 2 không thấy tin của chính mình ở tab kia vì `ReceiveMessage` chỉ render `isFromAdmin` (`chat.js:48-55`) và polling tắt khi SignalR connected.
- `History` trả `isMine` dựa `SenderId == user.Id && !IsFromAdmin` — đúng với seed/dữ liệu hiện tại [Verified].

## Linked issues
- [[ISSUE-MSG-005_chat-send-silent-failure-and-drop]]
- [[ISSUE-MSG-009_chat-history-caps-unpaginated]]
- [[ISSUE-MSG-011_chatmessage-no-fk-roomid-unbounded]]
- [[ISSUE-MSG-012_demo-chat-seed-not-idempotent]]

## Evidence
- `TaiNgheVN.Web/Hubs/ChatHub.cs:43-78` [Verified]
- `TaiNgheVN.Web/Controllers/ChatController.cs:22-41` [Verified]
- `TaiNgheVN.Web/Areas/Admin/Controllers/ChatController.cs:17-57` [Verified]
- `TaiNgheVN.Web/wwwroot/js/chat.js:38-58,66-91` [Verified]
- `TaiNgheVN.Web/Areas/Admin/Views/Chat/Index.cshtml:43-57,107-162` [Verified]
- `TaiNgheVN.Core/Entities/ChatMessage.cs:4-20`; `TaiNgheVN.Core/Utils/DateTimeExtensions.cs:7-21` [Verified]

Links: [[BR-MSG-01_chat-room-ownership-and-xss]] · [[BR-MSG-02_chat-unread-read-state]] · [[01-System-Design-Map]] · [[00-Audit-Dashboard]]

---
id: BR-MSG-01
type: business-rule
severity: High
status: audited
source_files:
  - TaiNgheVN.Web/Hubs/ChatHub.cs
  - TaiNgheVN.Web/Controllers/ChatController.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/ChatController.cs
  - TaiNgheVN.Web/Views/Shared/_ChatWidget.cshtml
  - TaiNgheVN.Web/wwwroot/js/chat.js
  - TaiNgheVN.Web/Areas/Admin/Views/Chat/Index.cshtml
  - TaiNgheVN.Web/Services/SecurityGuards.cs
  - TaiNgheVN.Web/Program.cs
  - TaiNgheVN.Core/Entities/ChatMessage.cs
tags:
  - audit/msg
  - audit/business-rule
  - domain/chat
---

# BR-MSG-01 — Quyền sở hữu phòng chat & escape nội dung (XSS)

## Rule statement
Chat hỗ trợ là hội thoại 1:1 khách ↔ Admin/Manager. `RoomId = UserId` của khách.
- Khách chỉ được đọc/gửi/join/mark-read phòng của chính mình (`room == own userId`).
- Chỉ role `Admin` hoặc `Manager` được coi là staff, được đọc mọi phòng và gửi vào bất kỳ phòng nào.
- Mọi nội dung tin nhắn (`Message`, `SenderName`) khi hiển thị ở cả widget khách và trang admin phải được escape (không render HTML thô).

## Source of truth
`TaiNgheVN.Web/Hubs/ChatHub.cs` (`IsStaff`, `GetRequiredUserId`, `OnConnectedAsync`, `SendMessage`, `JoinRoom`, `LeaveRoom`, `MarkRead`), `TaiNgheVN.Web/Controllers/ChatController.cs` (`History`), `TaiNgheVN.Web/Areas/Admin/Controllers/ChatController.cs`, `TaiNgheVN.Core/Entities/ChatMessage.cs`.

## Cross-layer matrix
| Layer | Evidence | Ghi chú |
|---|---|---|
| UI | `Views/Shared/_ChatWidget.cshtml:8` chỉ render widget cho user đã đăng nhập và **không** thuộc Admin/Manager; `:6` ẩn ở Cart/Checkout; `Areas/Admin/Views/Chat/Index.cshtml:44-49` render `@m.Message`, `@m.SenderName` (Razor auto-encode). | [Verified] |
| FE | `wwwroot/js/chat.js:18` dùng `textContent` cho message (không `innerHTML`); `js/chat.js:47` kết nối `/hubs/chat`; `Areas/Admin/Views/Chat/Index.cshtml:78-86` `addMsg` dùng `esc()` trước khi ghép `innerHTML`. | [Verified] |
| API (SignalR) | `ChatHub.cs:11` `[Authorize]`; `:49-53` khách gửi khác room → `HubException Forbidden`; `:87-88` `JoinRoom` chặn khách join room khác; `:97` `LeaveRoom` và `:107` `MarkRead` bỏ qua im lặng nếu khách dùng room khác; `:36-38` OnConnected tự add group `room:{uid}` và `Staff` (nếu staff). | [Verified] |
| BE (MVC) | `Controllers/ChatController.cs:11` `[Authorize]`, `:25-30` lấy `user.Id` từ `UserManager.GetUserAsync(User)` rồi lọc `RoomId == user.Id` (không nhận roomId từ client). `Areas/Admin/Controllers/ChatController.cs:9-10` `[Area("Admin")] [Authorize(Roles="Admin,Manager")]`. | [Verified] |
| DB | `Core/Entities/ChatMessage.cs:8-12` `RoomId`/`SenderId` lưu string, không FK; `Infrastructure/Data/AppDbContext.cs:318-325` cấu hình index `RoomId`, max length 100/100/2000. | [Verified] |

## Consistency verdict
**Khá ổn trong phạm vi authorization & XSS [Verified]:**
- Không tìm thấy IDOR trên chat: khách không thể đọc/send/join/mark-read phòng người khác qua `ChatController.History` hay `ChatHub` (đã kiểm tra tất cả entry point).
- Escape XSS nhất quán ở 3 bề mặt render (Razor admin server-side, JS admin `esc()`, JS khách `textContent`).
- Staff group `"Staff"` chỉ được add khi `IsStaff` đúng; `/hubs/admin` được `SecurityGuards.ShouldStealthHideAs404` ẩn 404 với non-staff (`Services/SecurityGuards.cs:35-42`, test `SecurityAuditTests.cs:30-69`).

## Gaps/edge cases
- `ChatController.History` không trả trạng thái đã đọc → xem [[ISSUE-MSG-004_customer-chat-unread-not-initialized]].
- `ChatHub.SendMessage` phía staff không kiểm tra `roomId` thuộc user tồn tại, không giới hạn độ dài `RoomId` (DB SQLite không ép max length) → [[ISSUE-MSG-011_chatmessage-no-fk-roomid-unbounded]].
- `JoinRoom`/`MarkRead` không ghi log/audit; junk room do staff tạo vẫn hiện trong danh sách admin.
- Role staff lấy từ cookie claims (SecurityStamp check 30s — `Program.cs:132-136`), chấp nhận được.

## Linked issues
- [[ISSUE-MSG-004_customer-chat-unread-not-initialized]]
- [[ISSUE-MSG-005_chat-send-silent-failure-and-drop]]
- [[ISSUE-MSG-011_chatmessage-no-fk-roomid-unbounded]]
- [[ISSUE-MSG-012_demo-chat-seed-not-idempotent]]
- [[ISSUE-MSG-014_signalr-group-names-hardcoded]]

## Evidence
- `TaiNgheVN.Web/Hubs/ChatHub.cs:11,18,28-40,43-78,81-99,101-113` [Verified]
- `TaiNgheVN.Web/Controllers/ChatController.cs:11,22-41` [Verified]
- `TaiNgheVN.Web/Areas/Admin/Controllers/ChatController.cs:9-10,43-57` [Verified]
- `TaiNgheVN.Web/wwwroot/js/chat.js:13-25,44-58` [Verified]
- `TaiNgheVN.Web/Areas/Admin/Views/Chat/Index.cshtml:44-50,72-86` [Verified]
- `TaiNgheVN.Web/Program.cs:535-536` map hub [Verified]

Links: [[BR-MSG-06_chat-message-validation-persistence]] · [[01-System-Design-Map]] · [[00-Audit-Dashboard]]

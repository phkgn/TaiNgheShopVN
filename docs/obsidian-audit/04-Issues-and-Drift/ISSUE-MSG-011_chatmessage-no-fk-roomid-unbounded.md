---
id: ISSUE-MSG-011
type: issue
severity: Low
status: fixed
fixed_at: 2026-12-18
fixed_commit: 3607178
source_files:
  - TaiNgheVN.Core/Entities/ChatMessage.cs
  - TaiNgheVN.Infrastructure/Data/AppDbContext.cs
  - TaiNgheVN.Infrastructure/Migrations/20261027084435_AddRmaAndChat.cs
  - TaiNgheVN.Web/Hubs/ChatHub.cs
tags:
  - audit/msg
  - audit/issue
  - dimension/data-integrity
  - dimension/authorization-security
---

# ISSUE-MSG-011 — `ChatMessages` không có FK tới user và `RoomId` không được validate/giới hạn khi staff gửi

## Summary
`ChatMessages.RoomId`/`SenderId` lưu string tự do, không có khóa ngoại tới `AspNetUsers`; khi user bị xóa, phòng/tin mồ côi vẫn tồn tại và hiện trong `/Admin/Chat`. Ngoài ra `ChatHub.SendMessage` (nhánh staff) không kiểm tra `roomId` có thuộc user tồn tại hay không và không kiểm tra độ dài `RoomId` (khai báo tối đa 100 nhưng SQLite không ép), nên có thể tạo phòng rác/nhầm room.

## Severity rationale
**Low** — chỉ staff (Admin/Manager) gửi được vào room tùy ý nên không phải lỗ hổng leo thang quyền; dữ liệu mồ côi gây rối danh sách hội thoại, không làm sai lệch nghiệp vụ/thanh toán. Rủi ro tăng nếu sau này có chức năng xóa user hoặc chuyển DB ép length.

## Evidence
- `TaiNgheVN.Core/Entities/ChatMessage.cs:6-18` — `RoomId`, `SenderId` là `string`, không navigation/FK [Verified].
- `TaiNgheVN.Infrastructure/Data/AppDbContext.cs:318-325` — cấu hình `ChatMessage`: chỉ `HasKey`, `HasIndex(RoomId)`, `IsRequired().HasMaxLength(100/100/2000)`, không `HasOne(...)` tới `AppUser` [Verified].
- `TaiNgheVN.Infrastructure/Migrations/20261027084435_AddRmaAndChat.cs:14-31` — bảng `ChatMessages` chỉ có PK `Id`, không FK; dòng 109-112 chỉ index `RoomId` [Verified].
- `TaiNgheVN.Web/Hubs/ChatHub.cs:49-65` — với staff: `roomId = roomId.Trim()`, không kiểm tra `roomId` tồn tại trong `AspNetUsers`, không kiểm tra độ dài ≤100 trước khi tạo `ChatMessage` và `SaveChangesAsync` [Verified].
- `TaiNgheVN.Web/Areas/Admin/Controllers/ChatController.cs:19-31` — danh sách phòng lấy trực tiếp từ `ChatMessages.GroupBy(RoomId)`, phòng mồ côi vẫn hiển thị [Verified].
- Khách bị chặn bởi `ChatHub.cs:52-53` (`roomId == senderId`) nên không tạo được room lạ [Verified].

## Expected vs Actual
- **Expected:** `RoomId`/`SenderId` tham chiếu user (FK hoặc ít nhất kiểm tra tồn tại + giới hạn 100 ký tự); khi user xóa có chính sách xóa/archive tin; staff chỉ gửi được vào phòng của user tồn tại.
- **Actual:** string tự do, không FK, không validate độ dài/tồn tại; gửi roomId tùy ý tạo phòng mới; user bị xóa để lại dữ liệu mồ côi.

## Failure scenario & impact
1. Staff gọi `SendMessage("abc...", "hi")` với roomId dài >100/ký tự lạ (client SignalR tùy chỉnh) → tạo phòng mới không có user, hiển thị "Khách" trong danh sách admin; nếu chuyển DB sang engine ép varchar(100) sẽ lỗi runtime.
2. Admin xóa một tài khoản khách (nếu có) → tin/room vẫn còn, admin chat vẫn hiển thị phòng không thể nhận trả lời; không rò dữ liệu nhạy cảm ngoài nội dung chat đã lưu.

## Drift dimension
Data integrity (referential integrity + DB contract max length không được enforce) + SSOT nhẹ (không có ràng buộc ở cả DB lẫn hub).

## Recommended fix
- Thêm FK `RoomId`/`SenderId` → `AspNetUsers.Id` (cân nhắc `OnDelete` Cascade/SetNull hoặc giữ snapshot `SenderName` và ẩn/xóa tin khi user bị xóa) kèm migration cho SQLite (rebuild table nếu cần).
- Trong `ChatHub.SendMessage` nhánh staff: kiểm tra `_db.Users.AnyAsync(u => u.Id == roomId)` (hoặc chỉ cho gửi vào room đã tồn tại) và validate `roomId.Length <= 100`; ném `HubException` nếu không hợp lệ.
- Tương tự validate `JoinRoom(roomId)` độ dài.

## Verification steps
1. Gọi hub `SendMessage` với `roomId` không tồn tại/độ dài 150 → nhận `HubException`, không có row mới trong `ChatMessages`.
2. Gửi vào room hợp lệ → lưu bình thường; kiểm tra FK/index sau migration.
3. Kiểm tra hành vi khi xóa user có chat (theo chính sách chọn).

## Links
- Source rule: [[BR-MSG-01_chat-room-ownership-and-xss]], [[BR-MSG-06_chat-message-validation-persistence]]
- Related: [[ISSUE-MSG-005_chat-send-silent-failure-and-drop]]
- Vault: [[01-System-Design-Map]] · [[00-Audit-Dashboard]]

## Fix Verification
- **Status:** fixed (batch wave 18) · **fix_commit:** `3607178` · **red_commit:** `753eef2` · **baseline:** `33939b9` (branch `fix/chat-fk-room`, base `e81cc12` merge clean) · **integrator HEAD:** `d9229ad`.
- **Root cause:** `ChatMessages` không có FK cho `RoomId`/`SenderId` (chat với user không tồn tại vẫn ghi được) và `RoomId` không giới hạn độ dài → dữ liệu mồ côi/room string tùy ý, không cascade khi xóa user.
- **Fix tóm tắt:** `AppDbContext.ChatMessages` thêm quan hệ FK `RoomId`/`SenderId` → `AspNetUsers` `OnDelete Cascade` + index `SenderId` + `IsRequired`; migration `20261218121817_AddChatMessageUserForeignKeys`: cleanup xóa row `length(RoomId)>100` hoặc thiếu user RoomId/SenderId trước, sau đó thêm index + 2 FK (`Down` drop); `ChatMessaging` thêm `MaxRoomIdLength=100`, `TryNormalizeRoomId`, `UserExistsAsync`; `ChatHub.Send/Join` + Admin `ChatController.Send` validate room tồn tại/≤100 trước persist/broadcast; `DemoDataSeeder.EnsureChatAsync` FK-valid; fixture MSG-001/004/009/012 chỉ cập nhật seed user hợp lệ (không weaken assertion).
- **Files changed (13):** `AppDbContext.cs`, migration `20261218121817_AddChatMessageUserForeignKeys.cs` + `.Designer.cs` (mới), `AppDbContextModelSnapshot.cs`, `ChatHub.cs`, Admin `ChatController.cs`, `ChatMessaging.cs`, `DemoDataSeeder.cs`, fixture updates các test MSG-001/004/009/012, `TaiNgheVN.Tests/AuditFix_ISSUE_MSG-011_Tests.cs` (mới).
- **Commands + raw result:**
  - Red `753eef2` (chỉ thêm test file) — red rerun độc lập seq 782 → **8 failed / 2 passed** (2 pass = customer own-room join/send preserved); HEAD → 10/10 pass.
  - Targeted `AuditFix_ISSUE_MSG_011` (worktree) → Total 10, Passed 10, Failed 0, Skipped 0; related MSG-001/004/009/012 → 20/20 pass; branch full `dotnet test TaiNgheVN.sln` → Passed 1063, Failed 0, Skipped 0, Total 1063; `has-pending-model-changes` EXIT 0.
  - Integrator batch wave 18 (seq 791, HEAD `d9229ad`): build 0 errors (1 pre-existing CS8602 warning `Edit.cshtml:147`), **1120/1120 passed** (run #1 có 4 transient SQLite "no such table" khi parallel MigrateAsync — targeted 4/4 + clean rerun 1120/1120); 23 migrations coherent incl `20261218121817_AddChatMessageUserForeignKeys`; `has-pending-model-changes` EXIT 0; fresh DB migrate 23/23, no-op, down tới `20261218103223`, re-up; Web DB 11 applied + 12 pending deploy migrations.
- **Gate confirmations:** prover-med-b PASS (seq 777) · critic-8 PASS (seq 782) · integrator-4 batch wave 18 PASS (seq 791) · coordinator duyệt (seq 792).
- **Residual (non-blocking):** cascade delete policy: xóa customer xóa toàn bộ message trong room đó (gồm reply admin); xóa admin xóa message admin gửi ở mọi room nhưng giữ message customer (SenderName snapshot) — policy cần biết khi xóa account; migration cleanup xóa vĩnh viễn row orphan/overlong (không backup trong migration); `ChatMessaging.UserExistsAsync` thêm query mỗi send/join; fixture test cũ đổi seed user (hợp lệ, không weaken); branch base sớm hơn mainline nhưng merge sạch (critic verify); `RoomId` vẫn TEXT 100.

---
id: ISSUE-MSG-012
type: issue
severity: Low
status: open
source_files:
  - TaiNgheVN.Web/Data/DemoDataSeeder.cs
  - TaiNgheVN.Web/Program.cs
  - TaiNgheVN.Core/Entities/ChatMessage.cs
tags:
  - audit/msg
  - audit/issue
  - dimension/data-integrity
  - dimension/edge-cases
---

# ISSUE-MSG-012 — Seed chat demo không idempotent: điều kiện dừng `existingRooms >= 5` không bao giờ đạt, mỗi lần restart Development nhân đôi lịch sử chat

## Summary
`DemoDataSeeder.EnsureChatAsync` thoát sớm khi `existingRooms >= 5`, nhưng dữ liệu seed chỉ tạo tối đa **4** phòng (`users.Take(4)`). Vì vậy mỗi lần app khởi động ở Development (Program gọi `DemoDataSeeder.SeedAsync` mỗi startup), hàm lại thêm 4 bộ hội thoại mẫu lần nữa vào cùng các `RoomId`, nhân bản tin nhắn, làm sai unread badge/lịch sử chat demo.

## Severity rationale
**Low** — chỉ xảy ra ở Development (được bảo vệ bởi `if (env.IsDevelopment())`), không ảnh hưởng Production; tuy nhiên làm bẩn dữ liệu demo, gây nhiễu khi test/audit hành vi chat và unread.

## Evidence
- `TaiNgheVN.Web/Data/DemoDataSeeder.cs:799-802` — `var existingRooms = await db.ChatMessages.Select(c => c.RoomId).Distinct().CountAsync(); if (existingRooms >= 5) return;` [Verified].
- `:807` — `var roomUsers = users.Take(4).ToList();` và `:810-842` — `scripts` chỉ có 4 bộ; `:844` vòng lặp `room < roomUsers.Count && room < scripts.Length` → tạo tối đa 4 distinct `RoomId` [Verified].
- `:848-861` — mỗi lần chạy thêm toàn bộ `ChatMessage` mới cho cùng `user.Id` (RoomId), không check tin đã tồn tại [Verified].
- `:863-870` — sau khi thêm, query `last` (từ DB trước SaveChanges) và set `IsRead=false`; lần chạy sau query này trúng tin cũ, không đổi kết quả nhân bản [Verified].
- `TaiNgheVN.Web/Program.cs:653-657` — `if (env.IsDevelopment()) { await SeedSampleAdminLogsAsync(db); await DemoDataSeeder.SeedAsync(serviceProvider); }` chạy mỗi lần khởi động [Verified].

## Expected vs Actual
- **Expected:** seed chat idempotent: chỉ thêm script nếu phòng/user chưa có tin mẫu (hoặc guard theo số phòng thực tế seed được, kiểm tra message đã tồn tại).
- **Actual:** lần đầu tạo 4 phòng, 18 tin; lần restart thứ 2 → thêm 18 tin nữa cho cùng 4 phòng (36 tin); mỗi restart +18 tin, unread/timestamps lộn xộn.

## Failure scenario & impact
1. Dev chạy `dotnet run` lần 1 → DB có 4 phòng, 18 tin mẫu.
2. Restart app (mỗi lần đổi code/`dotnet watch`) → `existingRooms = 4 < 5` → thêm tiếp 18 tin trùng nội dung, mỗi tin `SentAt` cách nhau vài phút; after N restarts hội thoại có N bản sao.
3. Test/QA/admin demo thấy unread badge và lịch sử chat sai; `History` Take(200) có thể chỉ còn tin lặp; che khuất lỗi nghiệp vụ thật khi audit.

## Drift dimension
Data integrity/idempotency (seed guard sai điều kiện) + edge cases.

## Recommended fix
- Đổi guard thành kiểm tra theo từng user/room: nếu `db.ChatMessages.AnyAsync(c => c.RoomId == user.Id)` thì bỏ qua room đó; hoặc `existingRooms >= roomUsers.Count` / đếm theo seed marker.
- Thêm test seed chạy 2 lần liên tiếp và assert số lượng `ChatMessages` không đổi.

## Verification steps
1. Xóa DB dev (hoặc dùng DB test), chạy `DemoDataSeeder.SeedAsync` lần 1 → đếm `ChatMessages` (kỳ vọng 18).
2. Chạy `SeedAsync` lần 2 → số `ChatMessages` giữ nguyên; không có tin trùng.
3. Khởi động app 2 lần ở Development → hội thoại demo không bị nhân bản.

## Links
- Source rule: [[BR-MSG-01_chat-room-ownership-and-xss]], [[BR-MSG-06_chat-message-validation-persistence]]
- Related: [[ISSUE-MSG-009_chat-history-caps-unpaginated]]
- Vault: [[01-System-Design-Map]] · [[00-Audit-Dashboard]]

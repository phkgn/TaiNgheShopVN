---
id: ISSUE-MSG-009
type: issue
severity: Medium
status: fixed
fixed_at: 2026-12-18
fixed_commit: 58fe72b
source_files:
  - TaiNgheVN.Web/Areas/Admin/Controllers/ChatController.cs
  - TaiNgheVN.Web/Areas/Admin/Views/Chat/Index.cshtml
  - TaiNgheVN.Web/Controllers/ChatController.cs
  - TaiNgheVN.Web/wwwroot/js/chat.js
tags:
  - audit/msg
  - audit/issue
  - dimension/edge-cases
  - dimension/data-integrity
---

# ISSUE-MSG-009 — Danh sách hội thoại & lịch sử chat bị giới hạn cứng, không phân trang (mất khả năng truy cập phòng/tin cũ)

## Summary
- Admin room list chỉ lấy 50 phòng mới nhất (`GroupBy...OrderByDescending(LastAt).Take(50)`), không có search/trang → phòng thứ 51 trở đi không thể mở từ UI.
- Admin `Messages(room, afterId)` lấy tối đa 200 tin sau `afterId`, không có cursor lùi; khi mở phòng chỉ render 200 tin mới nhất → tin cũ hơn bị ẩn vĩnh viễn khỏi UI.
- Khách `History` lấy 200 tin mới nhất, `chat.js` không có phân trang/cuộn tải thêm → lịch sử cũ hơn 200 tin không xem được.

## Severity rationale
**Medium** — trong vận hành thực tế (>50 khách nhắn hoặc hội thoại dài >200 tin) admin mất quyền truy cập hội thoại/tin cũ từ giao diện, không có cảnh báo; dữ liệu vẫn trong DB nên có thể truy vấn tay. Không Critical vì không mất dữ liệu gốc.

## Evidence
- `TaiNgheVN.Web/Areas/Admin/Controllers/ChatController.cs:19-31` — `rooms = await _db.ChatMessages.GroupBy(m => m.RoomId)...OrderByDescending(x => x.LastAt).Take(50).ToListAsync()` [Verified].
- `:35-39` — khi có `room`: `OrderByDescending(m => m.Id).Take(200)` rồi `Reverse()` [Verified].
- `:43-57` — `Messages(string room, int afterId = 0)` chỉ hỗ trợ tiến (`m.Id > afterId`), `Take(200)`, không có `beforeId`/`offset` [Verified].
- `TaiNgheVN.Web/Areas/Admin/Views/Chat/Index.cshtml:19-33` — room list render từ `ViewBag.Rooms` duy nhất (không có ô tìm kiếm/phân trang); `:152-162` polling chỉ dùng `Messages` với `afterId=lastId` [Verified].
- `TaiNgheVN.Web/Controllers/ChatController.cs:28-31` — `Where(RoomId==user.Id).OrderByDescending(Id).Take(200)` rồi `Reverse()`; `wwwroot/js/chat.js:38-42,83-89` render toàn bộ items trả về, không có load-more [Verified].

## Expected vs Actual
- **Expected:** admin có thể tìm/tra cứu mọi phòng và xem toàn bộ lịch sử (phân trang/cursor); khách xem được lịch sử cũ khi cuộn lên; hoặc có chính sách lưu trữ/xóa rõ ràng được thông báo.
- **Actual:** giới hạn ẩn, không có UI phân trang/tìm kiếm; phòng/tin cũ biến mất khỏi giao diện khi vượt ngưỡng, không có chỉ báo "còn tin cũ hơn".

## Failure scenario & impact
1. Cửa hàng có >50 khách nhắn trong thời gian gần → khách thứ 51 nhắn tiếp, phòng đẩy khỏi top 50; admin không thấy trong danh sách, không biết khách đang chờ (trừ khi có unread badge — nhưng phòng không được render nên cũng không thấy badge).
2. Hội thoại dài: admin mở phòng chỉ thấy 200 tin cuối; không thể xem lại cam kết/địa chỉ khách đã gửi trước đó.
3. Khách quay lại sau nhiều tháng: history chỉ còn 200 tin gần nhất, phần đầu hội thoại bị cắt im lặng.

## Drift dimension
Edge cases/data access + business logic consistency (không có rule retention/pagination rõ ràng; API `Messages` chỉ hỗ trợ một chiều).

## Recommended fix
- Thêm phân trang/cursor (`beforeId`) cho History/Admin `Messages` và nút "Tải tin cũ hơn" ở UI; thêm tìm kiếm phòng theo tên/SĐT/UserId và phân trang danh sách phòng (hoặc lọc `hasUnread`).
- Hiển thị tổng số phòng/unread toàn hệ thống để admin biết còn phòng ngoài trang.
- Nếu muốn giới hạn, ghi rõ chính sách (ví dụ archive sau N tháng) thay vì cắt im lặng.

## Verification steps
1. Seed 60+ room có tin nhắn → kiểm tra admin thấy/tìm được phòng ngoài top 50 (sau fix).
2. Seed 250 tin trong 1 phòng → khách và admin tải được tin thứ 1–50 qua load-more/cursor.
3. Kiểm tra endpoint mới validate quyền: khách chỉ lấy được tin phòng mình (không IDOR).

## Links
- Source rule: [[BR-MSG-06_chat-message-validation-persistence]]
- Related: [[ISSUE-MSG-001_chat-read-broadcast-clears-admin-unread]]
- Vault: [[01-System-Design-Map]] · [[00-Audit-Dashboard]]

## Fix Verification
- **Status:** fixed (wave 11) · **fix_commit:** `58fe72b` · **red_commit:** `bf9b579` · **baseline:** `6725c96` (branch `fix/chat-history`, worktree `fix-chat-history`) · **merge HEAD:** `ed42cee`.
- **Root cause:** `/Chat/History` trả raw array `Take(200)` không cursor/`hasMore`; Admin `Messages` raw array; Admin room list `Take(50)` không search/paging; admin thread `Take(200)` không load thêm → lịch sử chat bị cắt im lặng, không xem được tin cũ/room ngoài top 50.
- **Fix tóm tắt:** `ChatMessaging` thêm `MaxMessagePageSize=200`, `DefaultMessagePageSize=200`, `DefaultRoomPageSize=50`, `TryNormalizeMessagePageLimit` (null→200, `<1`→BadRequest, `>200` clamp); customer `/Chat/History(beforeId,limit)` trả object `{unreadCount, limit, hasMore, oldestId, newestId, messages}` ascending, `beforeId` exclusive, `unreadCount` vẫn toàn room (MSG-004), room luôn theo user (không IDOR); Admin `Messages(room,afterId,beforeId,limit)` trả object metadata + messages ascending (`afterId>0` forward polling bounded, ngược lại latest/backward page, cap 200); Admin `Index` page room 50/page, `OrderByDescending(LastAt).ThenByDescending(RoomId)`, search theo room/sender/customer name/email/phone/roomId, `totalRooms`/`totalUnread`/`totalPages`/`hasMoreRooms`; view Admin thêm search/pager/room links/thread load-more (`MessagesHasMore/MessagesOldestId`); `_ChatWidget` + `chat.js` thêm load-older `beforeId`/`limit=50` prepend giữ scroll + `textContent` (XSS); Admin `Index.cshtml` load-older `beforeId`/prepend anchor + polling unwrap object/array fallback + `esc()`; giữ MSG-001/004/005/008.
- **Files changed (8):** `TaiNgheVN.Web/Services/ChatMessaging.cs`, `TaiNgheVN.Web/Controllers/ChatController.cs`, `TaiNgheVN.Web/Areas/Admin/Controllers/ChatController.cs`, `TaiNgheVN.Web/Areas/Admin/Views/Chat/Index.cshtml`, `TaiNgheVN.Web/Views/Shared/_ChatWidget.cshtml`, `TaiNgheVN.Web/wwwroot/js/chat.js`, `TaiNgheVN.Tests/AuditFix_ISSUE_MSG-009_Tests.cs` (mới).
- **Commands + raw result:**
  - Red `bf9b579` (chỉ thêm test file) — red rerun độc lập seq 546 → **6/6 targeted tests fail** trên baseline (History/Messages raw array, không `beforeId`/`hasMore`, admin `Take(50)` không search/page); HEAD → 6/6 pass.
  - Targeted `AuditFix_ISSUE_MSG_009` (worktree, real SQLite `MigrateAsync`) → Total 6, Passed 6, Failed 0, Skipped 0; MSG regression (+ DB-011 guard) → 74/74 (prover) / 70/70 (worker filter).
  - Pre-integration full `dotnet test TaiNgheVN.sln` (worktree) → Passed 742, Failed 0, Skipped 0, Total 742; `has-pending-model-changes` EXIT 0; không migration/model change.
  - Integrator wave 11 (seq 553, HEAD `ed42cee`): build succeeded 0 errors (1 pre-existing CS8602 warning `Edit.cshtml:147`), `Passed: 772, Failed: 0, Skipped: 0, Total: 772` (+36 từ wave 10); 19 migrations coherent; `has-pending-model-changes` EXIT 0; Web DB 11 applied + 8 pending deploy migrations.
- **Gate confirmations:** prover-med-b PASS (seq 542) · critic-8 PASS (seq 546) · integrator-4 wave 11 PASS (seq 553) · coordinator duyệt (seq 554).
- **Residual (non-blocking):** customer polling fallback gọi `/Chat/History` không `afterId` (newest 200) → nếu >200 tin đến khi SignalR disconnect có thể bỏ sót giữa (lastId nhảy newest; reload + load-more phục hồi; pre-existing pattern); admin search chỉ match room/sender/identity không match message body, SQLite `lower()` không fold dấu hoa non-ASCII; summary "Chưa đọc toàn hệ thống"/room order badge server-rendered, JS chỉ update room visible trên page hiện tại không update global unread tới reload, room ngoài page/search không nhận live badge; load-more 50/click không prefetch/infinite scroll; scroll preserve bằng `scrollHeight` delta có thể lệch nhẹ nếu realtime message đến khi load-older; mỗi page cap 200 explicit metadata (walk lịch sử lớn cần lặp cursor); Admin view/JS pagination/load-older test controller + source-contract, không browser E2E; external caller `/Admin/Chat/Messages` mong raw array phải update (in-repo consumers/tests đã migrate); fix commit sửa 14 dòng test (cursor off-by-one do `Id < beforeId` exclusive + tên biến local) — correction hợp lệ, không weaken, red tree vẫn 6/6 fail.

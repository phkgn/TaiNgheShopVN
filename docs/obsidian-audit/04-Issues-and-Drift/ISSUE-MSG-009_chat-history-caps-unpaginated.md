---
id: ISSUE-MSG-009
type: issue
severity: Medium
status: open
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

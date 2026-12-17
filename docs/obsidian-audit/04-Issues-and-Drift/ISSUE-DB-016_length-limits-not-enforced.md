---
id: ISSUE-DB-016
type: issue
severity: Low
status: open
source_files:
  - TaiNgheVN.Infrastructure/Data/AppDbContext.cs
  - TaiNgheVN.Web/Controllers/ReturnsController.cs
  - TaiNgheVN.Web/Views/Returns/Create.cshtml
  - TaiNgheVN.Web/Controllers/ProductsController.cs
  - TaiNgheVN.Web/Hubs/ChatHub.cs
tags:
  - audit/db
  - db/validation
  - db/length
---

# ISSUE-DB-016 — Giới hạn độ dài chỉ nằm ở metadata EF/SQLite không cưỡng chế; nhiều write path không validate max length

## Summary
`HasMaxLength`/`[StringLength]` trên entity không được SQLite cưỡng chế (TEXT không giới hạn). Một số write path không kiểm tra max độ dài: `ReturnRequest.Reason` (>500), `Review.Comment` (>1000), `ChatMessage.RoomId/SenderName` (>100). Dữ liệu vượt chuẩn bị lưu âm thầm, gây lỗi khi đọc/ghi provider khác hoặc vi phạm contract hiển thị.

## Severity rationale
Low: hiện dữ liệu live còn ngắn, không crash SQLite; rủi ro dữ liệu bẩn, lỗi khi đổi provider hoặc UI vỡ; dễ sửa bằng validation server.

## Evidence
- `AppDbContext.cs:310` `ReturnRequest.Reason` `IsRequired().HasMaxLength(500)`; `:168` `Review.Comment` `HasMaxLength(1000)`; `:322-324` `ChatMessage.RoomId` 100, `SenderName` 100, `Message` 2000 — [Verified].
- `Controllers/ReturnsController.cs:71-75`: chỉ check `string.IsNullOrWhiteSpace(reason) || reason.Trim().Length < 10`; không check >500 — [Verified].
- `Views/Returns/Create.cshtml`: `<textarea name="reason" ... minlength="10" required>` không `maxlength` — [Verified].
- `ProductsController.cs:134-166` `AddReview`: validate rating 1–5 (`:149-153`) và duplicate/purchased, nhưng `comment` không check length trước khi tạo `Review` (`:155-165`) — [Verified].
- `ChatHub.cs:49-70` `SendMessage`: check `message.Length > 2000` nhưng không check `roomId.Length`/`senderName`; `RoomId` lấy từ tham số client (staff có thể gửi room dài) — [Verified].
- Live DB hiện tại: `MAX(length(Reason))` ReturnRequests = 45, `MAX(length(Comment))` Reviews = 62, Chat message = 75 → chưa có dữ liệu vượt — [Verified].
- `Program.cs:26-30` chặn provider khác SQLite, nên rủi ro chuyển provider là tương lai [Unverified/Assumed].

## Expected vs Actual
- Expected: mọi field có max length trong model/snapshot được validate tại controller/hub (ModelState hoặc check tường minh) trả lỗi 400/validation message.
- Actual: chuỗi dài hơn max được lưu vào SQLite; `Product.TechSpecsJson`/`ReturnRequest.Reason` không giới hạn hiệu lực.

## Failure scenario & impact
Khách gửi ReturnRequest với reason 10.000 ký tự (hoặc script gửi) → lưu thành công vì SQLite không chặn; Admin/Returns/Details hiển thị vỡ layout; báo cáo/CSV phình; nếu sau này chuyển SQL Server/Postgres, `INSERT` có thể fail hoặc cần truncate migration. Review comment tương tự.

## Drift dimension
Cross-layer contract/validation drift (UI/Model metadata vs BE vs SQLite).

## Recommended fix
- Thêm validation server: `reason.Trim().Length > 500` → lỗi; review `comment?.Trim().Length > 1000` → lỗi; `ChatHub` check `roomId.Length <= 100` và cắt/validate senderName.
- Thêm `maxlength` ở textarea/UI để đồng bộ FE.
- Có thể thêm CHECK constraint `length(Reason) <= 500` trong migration SQLite nếu muốn DB cưỡng chế (đổi schema cần cân nhắc).

## Verification steps
1. POST Return Create với reason 501 ký tự → bị chặn, không tạo ReturnRequest.
2. POST AddReview comment 1001 ký tự → bị chặn (hiện tạo thành công).
3. Gọi hub SendMessage với roomId 101 ký tự → bị từ chối/không lưu.

## Links
- Source rule: [[BR-DB-10_app-vs-db-constraint-enforcement]]
- Liên quan: [[BR-DB-05_money-enum-json-persistence]]

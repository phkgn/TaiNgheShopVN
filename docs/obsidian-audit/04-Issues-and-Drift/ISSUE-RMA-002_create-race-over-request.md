---
id: ISSUE-RMA-002
type: issue
severity: High
status: open
source_files:
  - TaiNgheVN.Web/Controllers/ReturnsController.cs
  - TaiNgheVN.Infrastructure/Data/AppDbContext.cs
  - TaiNgheVN.Infrastructure/Migrations/20261027084435_AddRmaAndChat.cs
  - TaiNgheVN.Web/Controllers/CheckoutController.cs
tags:
  - audit/rma
  - issue
  - race-condition
  - data-integrity
---

# ISSUE-RMA-002 — Create check-then-insert race cho phép tạo request chồng số lượng vượt đã mua

## Summary
`POST /Returns/Create` đọc các request trước (`prior`) rồi INSERT request mới mà không có transaction/isolation hay idempotency key, cũng không có unique constraint ở DB. Hai request đồng thời (double-submit, 2 tab, script) cùng đọc `prior = 0` và đều được chấp nhận với số lượng đầy đủ → tổng SL yêu cầu vượt số đã mua. Đây là trigger cho [[ISSUE-RMA-001_approve-double-refund-no-atomic-guard]].

## Severity rationale
- **High**: bước sau (Approve) không kiểm tra lũy kế nên race này trực tiếp dẫn tới hoàn tiền + nhập kho nhiều lần; khách chỉ cần bấm submit 2 lần hoặc gửi 2 request song song.

## Evidence
- `TaiNgheVN.Web/Controllers/ReturnsController.cs:78-84` — query `prior` các ReturnRequest `Status != Rejected` và cộng dồn `priorQty` từ `ItemsJson`.
- `TaiNgheVN.Web/Controllers/ReturnsController.cs:86-108` — clamp theo `priorQty` đọc ở trên rồi `_db.ReturnRequests.Add(...)` + một `SaveChangesAsync()`; không `BeginTransactionAsync`, không khóa, không re-check sau khi ghi.
- `TaiNgheVN.Web/Controllers/ReturnsController.cs:59` — POST chỉ có `[ValidateAntiForgeryToken]`, không chống double-submit/idempotency (đối chiếu: Checkout có `idempotencyKey`, `CheckoutController.cs:344,356-363`).
- `TaiNgheVN.Infrastructure/Data/AppDbContext.cs:305-315` — cấu hình `ReturnRequest` chỉ có index thường `OrderId`, `UserId`; không unique/constraint nào biểu diễn tổng SL theo item.
- `TaiNgheVN.Infrastructure/Migrations/20261027084435_AddRmaAndChat.cs:33-65,114-122` — schema SQLite: `ItemsJson TEXT` tự do, `IX_ReturnRequests_OrderId`/`IX_ReturnRequests_UserId` non-unique.
- `TaiNgheVN.Core/Entities/ReturnRequest.cs:22-23` — items lưu JSON `[{OrderItemId, Quantity}]`, DB không thể enforce tổng SL.

## Expected vs Actual
- **Expected**: tại mọi thời điểm, tổng SL các request chưa bị Rejected cho mỗi `OrderItemId` ≤ `OrderItem.Quantity`; submit lặp không tạo request trùng.
- **Actual**: kiểm tra và ghi tách rời (TOCTOU). Hai POST đồng thời đều thấy `priorQty = 0` → tạo 2 request `Pending` mỗi request full SL.

## Failure scenario & impact
- Khách mở 2 tab / double click "Gửi yêu cầu" (hoặc script gửi 2 POST đồng thời) cho đơn Delivered trong 7 ngày, chọn 1 item SL 2.
- Cả 2 request đều được insert với `Quantity = 2` (clamp không thấy prior).
- Admin duyệt lần lượt cả 2 → refund 4 món, restock +4, trừ điểm 2 lần (xem ISSUE-RMA-001).
- **Impact**: thất thoát tài chính và tồn kho; dữ liệu RMA không còn phản ánh số đã mua.

## Drift dimension
- Edge cases/data integrity (race, duplicate request); business logic consistency.

## Recommended fix
1. Thực hiện read-prior + insert trong transaction có khóa ghi (SQLite `BEGIN IMMEDIATE` hoặc transaction serializable; với provider khác dùng `SELECT ... FOR UPDATE`/rowversion trên Order) và re-validate tổng SL ngay trước khi commit.
2. Thêm idempotency token (hidden field/session key như Checkout `idempotencyKey`) để chặn double-submit tạo request trùng.
3. Chuẩn hóa dữ liệu: tách bảng `ReturnRequestItem(ReturnRequestId, OrderItemId, Quantity)` có FK + unique/index để query/cap tổng SL bằng SQL thay vì parse `ItemsJson`.
4. Trả lỗi rõ ràng khi SL yêu cầu vượt phần còn lại thay vì clamp im lặng (liên quan [[ISSUE-RMA-008_form-prior-qty-silent-clamp]]).

## Verification steps
- Test 2 POST `Create` song song (Task.WhenAll với 2 DbContext/HTTP client) cho cùng order/item SL 2 → assert chỉ 1 request được tạo hoặc tổng SL ≤ 2.
- Kiểm tra DB sau test: `SUM(quantity)` các request `Status != Rejected` theo item ≤ `OrderItems.Quantity`.
- Test double-submit cùng idempotency key → không tạo bản ghi thứ 2.

## Links
- Source flow: [[FLOW-RMA-01_return-request-creation]]
- Related: [[ISSUE-RMA-001_approve-double-refund-no-atomic-guard]], [[ISSUE-RMA-008_form-prior-qty-silent-clamp]]

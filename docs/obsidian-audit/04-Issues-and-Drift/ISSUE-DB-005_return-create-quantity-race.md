---
id: ISSUE-DB-005
type: issue
severity: Medium
status: fixed
fixed_at: 2026-12-17
fixed_commit: cf6d35f
source_files:
  - TaiNgheVN.Web/Controllers/ReturnsController.cs
  - TaiNgheVN.Infrastructure/Data/AppDbContext.cs
tags:
  - audit/db
  - db/race
  - db/rma
---

# ISSUE-DB-005 — Race tạo ReturnRequest có thể vượt số lượng đã mua

> **Resolved by [[ISSUE-RMA-002_create-race-over-request]]** (fix commit `cf6d35f`, wave 6; xem "Fix Verification" ở canonical issue). Alias file giữ lại để tra cứu dedupe.

## Summary
`ReturnsController.Create` tính số lượng còn được trả bằng cách đọc các ReturnRequest trước đó (trừ Rejected), sau đó insert request mới, không transaction/isolation hay unique constraint theo `(OrderId, OrderItemId/Status)`. Hai POST đồng thời đều thấy `priorQty = 0` và cùng được tạo với đủ số lượng.

## Severity rationale
Medium: cần 2 request đồng thời (double-submit/tab) để kích hoạt; hậu quả kết hợp với Approve ([[ISSUE-DB-004_return-approve-not-idempotent]]) có thể hoàn kho/tiền vượt số đã mua; chưa thấy live data bị như vậy.

## Evidence
- `TaiNgheVN.Web/Controllers/ReturnsController.cs:78-84` query prior requests `Status != Rejected`; `:86-98` tính `q = Math.Min(q, oi.Quantity - already)`; `:100-108` `Add` + `SaveChangesAsync` — [Verified].
- Không có `BeginTransactionAsync`, không unique index trên `ReturnRequests` ngoài PK; chỉ index `OrderId`, `UserId` (`AppDbContext.cs:305-315`; live DB `IX_ReturnRequests_OrderId`, `IX_ReturnRequests_UserId`) — [Verified].
- UI gửi form `qty[orderItemId]` (`Views/Returns/Create.cshtml` form submit) — không có idempotency key — [Verified].

## Expected vs Actual
- Expected: tổng quantity của mọi request không bị Rejected cho mỗi OrderItem ≤ OrderItem.Quantity, kể cả khi gửi đồng thời.
- Actual: mỗi request đọc snapshot prior riêng rồi insert; tổng có thể gấp 2 lần.

## Failure scenario & impact
Khách double-click "Gửi yêu cầu" (hoặc mở 2 tab) cho đơn Delivered, item qty 1. Cả hai request đọc `prior=0`, cùng lưu `ItemsJson` qty 1. Admin thấy 2 yêu cầu Pending riêng biệt; nếu duyệt cả hai (hoặc duyệt kế tiếp sau khi request đầu Approve) → hoàn kho 2, refund 2 lần cho 1 sản phẩm; `prior` ở lần tạo không còn tác dụng. Nếu chỉ duyệt 1 thì request còn lại vẫn hợp lệ về hiển thị và có thể bị duyệt sau.

## Drift dimension
Edge cases/data integrity (race, transaction).

## Recommended fix
- Bọc create trong transaction với `BEGIN IMMEDIATE`/serializable, hoặc khóa theo Order (`SELECT ... FOR UPDATE` tương đương SQLite transaction) và re-check tổng sau khi lock.
- Thêm ràng buộc/guard ở Approve: tổng approved+completed quantity ≤ ordered; hoặc gộp quantity vào 1 bảng `ReturnRequestItem` có unique/constraint và check tổng trong cùng transaction.
- Có thể thêm cột idempotency key (form token) để chặn double-submit.

## Verification steps
1. Test 2 POST Create đồng thời (2 DbContext/SQLite) cùng order qty=1 → chỉ 1 request tạo được hoặc tổng quantity ≤1.
2. Test gửi tuần tự request 2 sau khi request 1 Pending → bị chặn như hiện tại.
3. Sau khi Approve request 1, thử tạo request 2 cho phần còn lại → chỉ còn `oi.Quantity - approved`.

## Links
- Source rule: [[BR-DB-04_transactional-atomicity-multi-write]]
- Liên quan: [[ISSUE-DB-004_return-approve-not-idempotent]]
- Resolved by: [[ISSUE-RMA-002_create-race-over-request]] (fix `cf6d35f`, prover-rma2 seq 241 · critic-6 seq 244 · integrator wave 6 seq 246)

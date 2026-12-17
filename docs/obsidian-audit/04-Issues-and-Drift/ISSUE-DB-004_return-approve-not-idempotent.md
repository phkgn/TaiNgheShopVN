---
id: ISSUE-DB-004
type: issue
severity: High
status: fixed
fixed_at: 2026-12-17
fixed_commit: c0e1378
source_files:
  - TaiNgheVN.Web/Areas/Admin/Controllers/ReturnsController.cs
  - TaiNgheVN.Web/Services/StockService.cs
  - TaiNgheVN.Infrastructure/Data/AppDbContext.cs
tags:
  - audit/db
  - db/race
  - db/transactions
  - db/rma
---

# ISSUE-DB-004 — Duyệt RMA không idempotent: double hoàn kho/hoàn tiền/thu điểm khi 2 admin duyệt đồng thời

> **Resolved by [[ISSUE-RMA-001_approve-double-refund-no-atomic-guard]]** (fix commit `c0e1378`, wave 1; xem "Fix Verification" ở canonical issue). Alias file giữ lại để tra cứu dedupe.

## Summary
`Admin/ReturnsController.Approve` kiểm tra `Status == Pending` trước khi mở transaction, sau đó gán `Approved` và SaveChanges mà không có conditional UPDATE hay concurrency token trên `ReturnRequest`. Hai request duyệt đồng thời (double-click hoặc 2 admin) đều thấy Pending và đều thực thi hoàn kho/hoàn tiền/thu điểm.

## Severity rationale
High: ghi trùng tồn kho, tính trùng refund (sổ tài chính) và trừ trùng điểm trong khi `ItemsJson` quantity vẫn hợp lệ từng request; không có unique/guard DB chặn.

## Evidence
- `Areas/Admin/Controllers/ReturnsController.cs:59-101`: load `r`; `:64` `if (r is null || r.Status != ReturnStatus.Pending) return`; `:69` `BeginTransactionAsync`; `:72-81` loop hoàn kho + tính refund; `:82-86` gán `RefundAmount/Status=Approved`; `:89-96` trừ điểm buyer; `:99` SaveChanges; `:100` commit — [Verified].
- Không có `ExecuteUpdateAsync(...Where(Status==Pending))`; `ReturnRequest` không có concurrency token (`AppDbContext.cs:305-315`) — [Verified].
- `ParseLines` deserialize list không dedupe `OrderItemId` (`ReturnsController.cs:51-57`); loop chỉ cap từng dòng theo `oi.Quantity` (`:72-81`) → 2 dòng trùng cùng `OrderItemId` có thể hoàn 2× trong 1 request — [Verified].
- `StockService.ReturnItemsAsync` cộng thẳng `v.Stock += qty` và `p.Stock = sum(...)` (`StockService.cs:193-220`) — [Verified].
- So sánh: Admin Orders dùng conditional `ExecuteUpdate` với `o.Status == oldStatus` (`Areas/Admin/Controllers/OrdersController.cs:118-126`) — [Verified].

## Expected vs Actual
- Expected: chỉ một request chuyển được Pending→Approved; request thứ hai nhận lỗi/idempotent không thay đổi kho/tiền/điểm; 1 `OrderItemId` tối đa 1 dòng.
- Actual: cả hai request có thể qua check, mỗi request hoàn kho + tính refund + trừ điểm.

## Failure scenario & impact
1) Hai admin (hoặc 1 admin double-click) gửi POST Approve cùng lúc; cả hai đọc `r.Status = Pending` trước khi bên nào commit. 2) Request A commit: kho +qty, refund ghi X, điểm −revoke. 3) Request B commit (deferred transaction bắt đầu sau A, dữ liệu tracked vẫn Pending): kho +qty lần nữa, `RefundAmount` cùng X nhưng StockLog có thêm 2 dòng, điểm trừ lần nữa (nếu revoke>0). Hậu quả: tồn kho ảo, chi phí hoàn tiền ghi nhận kép/khó đối soát, điểm khách bị trừ oan, `StockLog` nhân đôi tham chiếu `Return#{id}`.

## Drift dimension
Edge cases/data integrity (race, transaction, idempotency).

## Recommended fix
- Trong transaction: `UPDATE ReturnRequests SET Status=Approved, ... WHERE Id=@id AND Status='Pending'` (ExecuteUpdate) và nếu affected == 0 thì rollback/return; hoặc thêm `RowVersion`/concurrency token cho ReturnRequest.
- Validate `ItemsJson`: gom nhóm theo `OrderItemId`, tổng quantity ≤ `oi.Quantity` và ≤ số chưa yêu cầu/đã trả trước đó; hoàn kho/refund theo tổng đã validate.
- Ghi audit trong cùng transaction hoặc outbox để không mất log khi lỗi sau commit.

## Verification steps
1. Test 2 `Approve` đồng thời (2 DbContext/SQLite) trên cùng ReturnRequest Pending → chỉ 1 thành công; tổng `StockLog` đúng 1 lần, `MembershipPoints` trừ 1 lần.
2. Test ItemsJson có 2 dòng cùng `OrderItemId` qty = oi.Quantity → bị reject/cap tổng.
3. Query DB sau khi duyệt: `SELECT RefundAmount, Status FROM ReturnRequests WHERE Id=...` và đối chiếu StockLog.

## Links
- Source rule: [[BR-DB-04_transactional-atomicity-multi-write]]
- Liên quan: [[ISSUE-DB-005_return-create-quantity-race]]
- Resolved by: [[ISSUE-RMA-001_approve-double-refund-no-atomic-guard]] (fix `c0e1378`, prover-rma seq 110 · critic-1 seq 113 · integrator wave 1 seq 117)

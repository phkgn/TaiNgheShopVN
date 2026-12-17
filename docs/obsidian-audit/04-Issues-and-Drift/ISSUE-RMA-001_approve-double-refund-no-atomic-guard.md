---
id: ISSUE-RMA-001
type: issue
severity: High
status: fixed
fixed_at: 2026-12-17
fixed_commit: c0e1378
source_files:
  - TaiNgheVN.Web/Areas/Admin/Controllers/ReturnsController.cs
  - TaiNgheVN.Web/Services/StockService.cs
  - TaiNgheVN.Core/Entities/ReturnRequest.cs
  - TaiNgheVN.Core/Pricing/OrderMath.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/OrdersController.cs
  - TaiNgheVN.Infrastructure/Data/AppDbContext.cs
tags:
  - audit/rma
  - issue
  - data-integrity
  - race-condition
---

# ISSUE-RMA-001 — Approve thiếu cap lũy kế & atomic guard → double refund / restock / clawback

## Summary
`Approve` chỉ cap số lượng hoàn theo `oi.Quantity` của từng request và kiểm tra `r.Status == Pending` bằng read-check thường, không trừ SL đã được duyệt ở các ReturnRequest khác của cùng `OrderItem`, cũng không dùng conditional update. Nếu tồn tại 2 request chồng SL (xem [[ISSUE-RMA-002_create-race-over-request]]) hoặc 2 admin approve đồng thời, hệ thống có thể hoàn tiền, nhập kho và thu hồi điểm 2 lần cho cùng một lượng hàng.

## Severity rationale
- **High**: mất tiền thật (refund tăng gấp đôi) + tăng tồn kho ảo + thu hồi điểm sai; không có bước đối soát nào chặn lại. Không đặt Critical vì trên SQLite race đồng thời thường bị chặn bởi single-writer lock, nhưng kịch bản 2 request chồng SL được duyệt tuần tự thì **không cần** race ở bước duyệt. [Verified code; khả năng race on SQLite: Unverified/Assumed]

## Evidence
- `TaiNgheVN.Web/Areas/Admin/Controllers/ReturnsController.cs:61-64` — load request + `if (r is null || r.Status != ReturnStatus.Pending) return RedirectToAction(nameof(Index));` (read-check, không lock/atomic).
- `TaiNgheVN.Web/Areas/Admin/Controllers/ReturnsController.cs:72-81` — `qty = Math.Min(l.Quantity, oi.Quantity)`; không truy vấn tổng SL các request `Approved/Completed` khác cùng `OrderId`/`OrderItemId`; `RefundAmount` cộng dồn theo từng request.
- `TaiNgheVN.Web/Areas/Admin/Controllers/ReturnsController.cs:82-99` — set `Approved`, trừ điểm dựa trên `order.PointsEarned` đầy đủ, `SaveChanges` không có `WHERE Status='Pending'`.
- `TaiNgheVN.Web/Services/StockService.cs:193-220` — `ReturnItemsAsync` luôn `v.Stock += qty` / `p.Stock += qty`, không idempotency theo `ReferenceId = Return#{r.Id}`.
- `TaiNgheVN.Core/Entities/ReturnRequest.cs:12-37` và `TaiNgheVN.Infrastructure/Data/AppDbContext.cs:305-315` — không có concurrency token (`RowVersion`/`IsConcurrencyToken`).
- Đối chiếu pattern đúng đã có trong repo: `TaiNgheVN.Web/Areas/Admin/Controllers/OrdersController.cs:112-129` dùng transaction + `ExecuteUpdateAsync WHERE o.Status == oldStatus` và rollback nếu `updated == 0`. [Verified]
- `TaiNgheVN.Core/Pricing/OrderMath.cs:108-114` — `RevokePoints` tính lại trên `order.PointsEarned` mỗi lần approve, không trừ điểm đã revoke trước đó.

## Expected vs Actual
- **Expected**: tổng SL trả của mỗi `OrderItem` trên toàn bộ request không bị Rejected ≤ `OrderItem.Quantity`; mỗi request được chuyển trạng thái đúng 1 lần; refund/restock/clawback chỉ thực thi nếu transition atomically thắng.
- **Actual**: mỗi request được cap độc lập theo `oi.Quantity`; transition không atomic; 2 request chồng SL cùng `Pending` đều được Approve thành công → refund/restock/revoke cộng dồn vượt thực tế.

## Failure scenario & impact
1. Hai POST Create đồng thời tạo 2 request `#1`, `#2` cho cùng item SL 2/2 ([[ISSUE-RMA-002_create-race-over-request]]).
2. Admin duyệt `#1` → hoàn tiền 2 món + kho +2 + trừ điểm.
3. Admin duyệt `#2` (vẫn `Pending`, không có check lũy kế) → hoàn tiền 2 món lần nữa + kho +2 nữa + trừ điểm lần nữa.
- **Impact**: thất thoát tài chính, sai tồn kho/StockLog, sai điểm thành viên; báo cáo không phát hiện vì Order không đổi ([[ISSUE-RMA-007_return-not-synced-order-reports]]).

## Drift dimension
- Edge cases/data integrity (race, partial data, cumulative invariant); business logic consistency.

## Recommended fix
1. Trong transaction của `Approve`, dùng conditional update: `UPDATE ReturnRequests SET Status='Approved'... WHERE Id=@id AND Status='Pending'` (hoặc `ExecuteUpdateAsync` như `OrdersController`) và bỏ nếu affected = 0; chỉ sau đó mới restock/refund.
2. Tính `alreadyApprovedQty[OrderItemId]` từ các request `Approved/Completed` (trừ request hiện tại) và clamp `qty ≤ oi.Quantity − already`; reject request nếu vượt thay vì âm thầm cắt.
3. Cap tổng refund lũy kế theo đơn `≤ OrderMath.GoodsPaidTotal(order)`; tính điểm revoke trên phần điểm còn lại của đơn (hoặc lưu `PointsRevoked` lũy kế).
4. Thêm idempotency check cho `StockLog` theo `ReferenceId = Return#{id}` (không cộng kho nếu đã có log CancelReturn cho reference đó).
5. Thêm concurrency guard (unique/index hoặc rowversion) cho `ReturnRequests`.

## Verification steps
- Viết integration test tạo 2 ReturnRequest chồng SL (hoặc seed trực tiếp DB) → gọi Approve lần lượt; assert tổng refund ≤ GoodsPaidTotal, tổng SL restock ≤ OrderItem.Quantity, tổng điểm revoke ≤ PointsEarned.
- Gọi Approve 2 lần đồng thời trên cùng request (parallel HTTP/task) → assert chỉ 1 lần stock/refund áp dụng.
- Kiểm tra `StockLogs` không có 2 log `CancelReturn` cùng `ReferenceId` cho cùng variant.

## Links
- Source flow: [[FLOW-RMA-02_admin-return-processing]]
- Related: [[ISSUE-RMA-002_create-race-over-request]], [[ISSUE-RMA-006_points-clawback-silent-cap]], [[ISSUE-RMA-007_return-not-synced-order-reports]]

## Fix Verification
- **Status:** fixed (wave 1) · **fix commit:** `c0e1378` · **red commit:** `ba716e7` · **branch:** `fix/rma-approve`
- **Files changed (summary):** `TaiNgheVN.Web/Areas/Admin/Controllers/ReturnsController.cs` (transaction + conditional `ExecuteUpdate WHERE Status` cho Approve/Reject/Complete, cap lũy kế qty/refund/points, `PointsRevoked` snapshot), `TaiNgheVN.Web/Services/StockService.cs` (idempotent `ReturnItemsAsync` theo `ReferenceId`), `TaiNgheVN.Core/Entities/ReturnRequest.cs`, `TaiNgheVN.Infrastructure/Data/AppDbContext.cs`, migration `20261217112148_AddReturnRequestPointsRevoked` (+ Designer, snapshot), `TaiNgheVN.Tests/AuditFix_ISSUE-RMA-001_Tests.cs` (mới).
- **Commands + raw result:**
  - `dotnet test TaiNgheVN.Tests/TaiNgheVN.Tests.csproj --filter "FullyQualifiedName~AuditFix_RMA001_Tests" --logger "console;verbosity=normal"` → Total 7, Passed 7, Failed 0, Skipped 0.
  - `dotnet test TaiNgheVN.sln --logger "console;verbosity=minimal"` (pre-integration) → Failed 0, Passed 234, Skipped 0, Total 234.
  - Integrator wave 1 (seq 117, HEAD `6254b84`): build 0 warn / 0 err, `Failed: 0, Passed: 263, Skipped: 0, Total: 263`; 12 migrations trong DB mới (gồm `20261217112148_AddReturnRequestPointsRevoked`) coherent, pending model diff chỉ là seed drift có sẵn.
- **Gate confirmations:** prover-rma PASS (seq 110) · critic-1 PASS (seq 113) · integrator-test wave 1 PASS (seq 117).
- **Aliases resolved:** [[ISSUE-DB-004_return-approve-not-idempotent]].

---
id: ISSUE-RMA-007
type: issue
severity: Medium
status: fixed
fixed_at: 2026-12-18
fixed_commit: 87ca121
source_files:
  - TaiNgheVN.Web/Areas/Admin/Controllers/ReturnsController.cs
  - TaiNgheVN.Core/Entities/Order.cs
  - TaiNgheVN.Core/Entities/ReturnRequest.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/DashboardController.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/ReportsController.cs
  - TaiNgheVN.Web/Controllers/AccountController.cs
tags:
  - audit/rma
  - issue
  - state-sync
  - business-logic
---

# ISSUE-RMA-007 — Return/refund không đồng bộ trạng thái/log Order; doanh thu Dashboard/Reports vẫn tính đủ đơn đã hoàn tiền

## Summary
Approve/Complete chỉ cập nhật `ReturnRequest` (và stock/points); không thay đổi `Order.Status`, không ghi `OrderLog`, không lưu snapshot refund trên Order hay điều chỉnh doanh thu. `OrderStatus` không có trạng thái Returned/Refunded. Vì vậy đơn đã hoàn tiền vẫn là `Delivered` với `DiscountedTotal` đầy đủ trong Dashboard/Reports/Profile `TotalSpent`, và timeline đơn không có dấu vết đổi trả.

## Severity rationale
- **Medium**: sai lệch số liệu doanh thu/báo cáo và trạng thái đơn (SSOT), gây quyết định kinh doanh sai và không thể đối soát công nợ/hoàn tiền từ phía đơn hàng. Không gây mất tiền trực tiếp từng giao dịch nên không High.

## Evidence
- `TaiNgheVN.Web/Areas/Admin/Controllers/ReturnsController.cs:59-111` (Approve) và `:130-141` (Complete) — chỉ mutate `ReturnRequest`, `StockLog`, `AppUser.MembershipPoints`, `AuditLog`; không chạm `Order`/`OrderLogs`.
- `TaiNgheVN.Core/Entities/Order.cs:67-75` — enum `OrderStatus` chỉ có Pending/Confirmed/Processing/Shipped/Delivered/Cancelled, không có trạng thái returned/refunded.
- `TaiNgheVN.Core/Entities/ReturnRequest.cs:3-9` — `ReturnStatus` tách biệt; liên kết duy nhất là `OrderId` FK (`AppDbContext.cs:313`), không có cờ trên Order.
- `TaiNgheVN.Web/Areas/Admin/Controllers/DashboardController.cs:31-37,50-55` — `CompletedStatuses` gồm Delivered; `totalRevenue = validOrders.Sum(o => o.DiscountedTotal)` không trừ refunds.
- `TaiNgheVN.Web/Areas/Admin/Controllers/ReportsController.cs:23,31-33` — `ValidRevenue` gồm Delivered; revenue = `Sum(o => o.DiscountedTotal)`.
- `TaiNgheVN.Web/Controllers/AccountController.cs:369` — `TotalSpent = orders.Where(o => o.Status != Cancelled).Sum(o => o.DiscountedTotal)` không trừ đơn đã hoàn.
- `TaiNgheVN.Core/Entities/OrderLog.cs:26-34` — log chỉ có OldStatus/NewStatus/Note; không có log cho sự kiện RMA.

## Expected vs Actual
- **Expected**: khi refund hoàn tất, có ít nhất một nguồn sự thật phản ánh phần đã hoàn (OrderLog event, snapshot `RefundedAmount`/trạng thái, hoặc query trừ refunds) để báo cáo, đơn hàng và lịch sử khách nhất quán.
- **Actual**: Order giữ nguyên Delivered/giá trị gốc; báo cáo doanh thu, Top Best Sellers, `TotalSpent` của khách đều tính phần đã hoàn; trang OrderDetails không hiển thị đơn đã có return/refund (chỉ link tạo mới).

## Failure scenario & impact
- Khách mua đơn 10.000.000₫, nhận hàng, được hoàn 10.000.000₫ (Approved/Completed).
- Dashboard/Reports vẫn cộng 10.000.000₫ doanh thu; best seller vẫn tính SL đã trả; `TotalSpent` của khách vẫn đủ → có thể giữ hạng membership dù đã hoàn.
- **Impact**: báo cáo tài chính sai; admin không thấy đơn đã refund khi xem Order Details; khách thấy đơn "Đã giao" không có dấu hiệu đã hoàn tiền (trừ trang Returns riêng).

## Drift dimension
- Architecture/SSOT/state sync; business logic consistency.

## Recommended fix
1. Thêm ghi nhận trên Order (ví dụ `RefundedAmount`, `HasReturn`/`ReturnStatus` summary) hoặc ít nhất tạo `OrderLog` event "Return approved/completed" với Note chứa `ReturnRequestId` + refund, để timeline và đối soát có dấu vết.
2. Cập nhật các truy vấn doanh thu (Dashboard/Reports/TotalSpent) trừ `RefundAmount` các ReturnRequest `Approved/Completed` (hoặc dùng trường snapshot trên Order); phối hợp với nhóm admin-reports cho công thức thống nhất.
3. Hiển thị trạng thái đổi trả trên trang Order Details (customer + admin) và chặn/ẩn nút tạo yêu cầu mới khi đã hoàn tất toàn bộ.
4. Bổ sung test doanh thu có đơn refund để khóa hành vi.

## Verification steps
- Tạo đơn Delivered 10.000.000₫ → Approve return full → assert Dashboard/Reports revenue giảm đúng 10.000.000₫ (hoặc hiển thị net revenue theo thiết kế) và `TotalSpent` khách giảm tương ứng.
- Mở Admin Order Details của đơn đã refund → phải thấy dấu vết RMA (log/refund info).

## Links
- Source flow: [[FLOW-RMA-02_admin-return-processing]]
- Related: [[ISSUE-RMA-001_approve-double-refund-no-atomic-guard]], [[ISSUE-RMA-006_points-clawback-silent-cap]], [[ISSUE-RMA-011_demo-seeder-refund-invariant-drift]]

## Fix Verification
- **Status:** fixed (wave 10) · **fix_commit:** `87ca121` (rework; prior fix `b64fd13`) · **red_commit:** `879baa8` · **baseline:** `e81a3ea` (branch `fix/rma-sync`, worktree `fix-rma-sync`) · **merge HEAD:** `6725c96`.
- **Root cause:** Approve return chỉ cập nhật `ReturnRequest.RefundAmount`/restock/points, không ghi `Order.RefundedAmount`, `OrderItem.ReturnedQuantity`, không đồng bộ `PaymentStatus → Refunded`, OrderLog hay báo cáo doanh thu; `Complete` không atomic; Dashboard/Reports/Account/API vẫn dùng gross `Total`/`UnitPrice*Qty` → doanh thu và trạng thái đơn lệch thực tế hoàn tiền, khách có thể tiếp tục tạo return cho hàng đã trả hết.
- **Fix tóm tắt:** thêm `Order.RefundedAmount`, `OrderItem.ReturnedQuantity` (+ migration `20261218075209_AddOrderRefundState` backfill cumulative Approved/Completed refund cap `GoodsPaidTotal`, `ReturnedQuantity` từ `ItemsJson`, flip `PaymentStatus Paid→Refunded` chỉ khi fully refunded) + snapshot; `OrderMath.NetRevenue` dùng chung; Approve (transaction Serializable) cập nhật Order/OrderItem/OrderLog trong cùng tx, cap refund/qty, RMA-001/002/004/006 preserved; `Complete` atomic Approved→Completed + OrderLog; `ReturnEligibility` chặn đơn đã return/refund hết; Dashboard quick stats/series + `ReportsController`/Excel/PDF dùng net revenue + best sellers net returned qty; Admin Orders Index/Details/PrintInvoice, customer MyOrders/OrderDetails/Profile (TotalSpent net), `OrdersApiController` thêm field additive (`refundedAmount`, `netRevenue`, `returnedQuantity`); `DemoDataSeeder` cập nhật; view `Account/OrderDetails.cshtml` thêm refund alert (sibling block sau cancel if/else).
- **Files changed (~23):** `Order.cs`, `OrderItem.cs`, `ReturnEligibility.cs`, `OrderMath.cs`, `AppDbContext.cs`, migration `20261218075209_AddOrderRefundState.cs` + `.Designer.cs`, `AppDbContextModelSnapshot.cs`, Admin `ReturnsController.cs`/`DashboardController.cs`/`ReportsController.cs`/`OrdersController.cs` + Orders views, `AccountController.cs`, `OrdersApiController.cs`, `DemoDataSeeder.cs`, views `Account/OrderDetails.cshtml`/`MyOrders.cshtml`/`Profile.cshtml`, `TaiNgheVN.Tests/AuditFix_ISSUE-RMA-007_Tests.cs` (mới).
- **Reject → rework (đã đóng):** prover-rma7 REJECT seq 515 nêu blocking finding: view `Account/OrderDetails.cshtml` chèn refund alert giữa `@if (Cancelled)` và `else` → `else` bind sang `RefundedAmount`, làm đơn refunded mất timeline và đơn cancelled hiện cả alert + timeline. Rework `87ca121` (2 file: view + test) đưa refund alert thành sibling block sau `else`, giữ nguyên `if (Cancelled) { alert } else { timeline }`, thêm regression assertion cấu trúc; prover recheck PASS seq 517; critic-7 PASS seq 519.
- **Commands + raw result:**
  - Red `879baa8` (chỉ thêm test file) — targeted `AuditFix_ISSUE_RMA_007` → Failed 7, Passed 0, Total 7 trên baseline.
  - Targeted (worktree, real SQLite `MigrateAsync`) → Total 7, Passed 7, Failed 0, Skipped 0; related filter (RMA/ORDER/PAYMENT/ADMIN/DB/Dashboard/Report) → 226/226 pass.
  - Migration: `has-pending-model-changes` EXIT 0; fresh temp DB migrate 1 EXIT 0 (19 migrations incl `20261218075209_AddOrderRefundState`), migrate 2 "already up to date"; `Down` về `AddOrderIdempotencyKey` rồi `Up` EXIT 0; backfill probe khớp expected (O1 9M Refunded, O2 8M Paid, O3 5M Unpaid, O4 0 Paid, O5 5M Refunded; items 3/1/1/0/2).
  - Pre-integration full `dotnet test TaiNgheVN.sln` (worktree) → Passed 680, Failed 0, Skipped 0, Total 680.
  - Integrator wave 10 (seq 521, HEAD `6725c96`): build succeeded 0 errors (1 pre-existing CS8602 warning `Edit.cshtml:147`), `Passed: 736, Failed: 0, Skipped: 0, Total: 736` (+63 từ wave 9); 19 migrations coherent; `has-pending-model-changes` EXIT 0; fresh temp DB migrate 2 lần ổn định; Web DB 11 applied + 8 pending deploy migrations.
- **Gate confirmations:** prover-rma7 PASS recheck (seq 517; sau reject seq 515 → rework `87ca121`) · critic-7 PASS (seq 519) · integrator-4 wave 10 PASS (seq 521) · coordinator duyệt (seq 522).
- **Residual (non-blocking):** rounding edge đa dòng (per-line `Math.Round` cộng lại < `GoodsPaidTotal` → `ReturnedQuantity==Quantity` nhưng `RefundedAmount < GoodsPaidTotal`, `IsFullyRefunded` false, `PaymentStatus` vẫn Paid, net revenue còn remainder nhỏ; cố ý không đổi semantics `ReturnRefundCalculator` RMA-004); `Complete` audit sau commit + catch rollback tx đã commit (pattern RMA-010 pre-existing); test không render Razor/verify API serialization/migration backfill/concurrent Approve-Complete (backfill/API được prover verify độc lập); view/API chỉ source/model assertions; deploy cần apply 8 pending migrations cho Web DB.

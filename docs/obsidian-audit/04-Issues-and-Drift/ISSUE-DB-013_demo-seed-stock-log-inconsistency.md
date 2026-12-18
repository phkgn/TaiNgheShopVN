---
id: ISSUE-DB-013
type: issue
severity: Medium
status: fixed
fixed_at: 2026-12-18
fixed_commit: f67c9ba
source_files:
  - TaiNgheVN.Web/Data/DemoDataSeeder.cs
  - TaiNgheVN.Web/Program.cs
tags:
  - audit/db
  - db/seed
  - db/demo
---

# ISSUE-DB-013 — Demo seed tạo đơn/RMA không kèm StockLog/trừ kho/hoàn kho, dữ liệu demo không nhất quán nghiệp vụ

## Summary
`DemoDataSeeder.EnsureOrdersAsync` (Development) tạo 100 đơn + OrderItems trực tiếp vào DB, không gọi `StockService`, không trừ tồn kho, không tạo `StockLog`. `EnsureReturnsAsync` seed các ReturnRequest `Approved`/`Completed` với `RefundAmount = item.UnitPrice` nhưng không hoàn kho, không trừ điểm, không StockLog. Vì vậy DB demo có đơn/RMA không khớp kho và log vận hành.

## Severity rationale
Medium: chỉ chạy Development (`Program.cs:652-657`), nhưng DB dev/demo được dùng để test, chụp màn hình, report và có thể là nguồn seed cho môi trường demo; số liệu tồn kho/RMA sai và không thể dùng để verify logic kho.

## Evidence
- `Program.cs:644-657`: `SeedExtendedCatalogAsync`, `SeedRealProductImagesAsync`, `SeedProductImagesAsync`, `SeedSampleAdminLogsAsync`, `DemoDataSeeder.SeedAsync` (điều kiện `env.IsDevelopment()` `:652-657`) — [Verified].
- `DemoDataSeeder.cs:261-391` `EnsureOrdersAsync`: tạo 100 `Order` + `OrderItem` (`:295-380`), `db.Orders.AddRange(orders); SaveChangesAsync()` (`:382-383`); chỉ cộng `coupon.TimesUsed` in-memory (`:385-390`); không có `StockService`, không tạo `StockLog` — [Verified].
- `DemoDataSeeder.cs:456-507` `EnsureReturnsAsync`: seed statuses gồm `Approved/Completed`, `RefundAmount = item.UnitPrice` (`:497`); không gọi `ReturnItemsAsync`, không trừ `MembershipPoints`, không tạo StockLog — [Verified].
- `EnsureOrdersAsync` không set `MembershipDiscountAmount/CouponDiscountAmount/ShippingFee` (mặc định 0) dù `order.Total/DiscountedTotal` có giảm giá (`:358-370`) — [Verified trên code; live DB cột này = 0 cho toàn bộ Orders legacy].
- Live `TaiNgheVN.Web/TaiNgheVN.db`: 100 đơn demo ban đầu không có StockLog tương ứng (StockLogs chỉ 58 dòng, phần lớn từ đơn thật/seed sample; không có log cho đơn demo cũ) — [Verified theo mẫu].

## Expected vs Actual
- Expected: dữ liệu demo nhất quán với invariant: đơn bán trừ kho và có StockLog `Sale` reference `Order#id`; RMA Approved/Completed hoàn kho + clawback điểm + refund theo giá thực đã trả; snapshot cột mới có giá trị.
- Actual: tồn kho demo không đổi so với đơn bán; RMA demo không ảnh hưởng kho/điểm; refund = giá gốc không theo tỷ lệ giảm giá của đơn.

## Failure scenario & impact
Dev/test dashboard: doanh thu/đơn hàng hiển thị 100 đơn ảo nhưng tồn kho và StockLog không khớp, RMA đã duyệt xong nhưng kho chưa nhập lại → tester/QA kết luận sai về luồng kho/đổi trả; nếu copy DB demo cho môi trường demo khách thấy số liệu kho không nhất quán.

## Drift dimension
Business logic consistency + Edge cases/data integrity (seed data).

## Recommended fix
- Trong `EnsureOrdersAsync`: gọi `StockService.DeductForSaleAsync` (trong transaction) hoặc ít nhất tạo StockLog + trừ tồn kho tương ứng; set đầy đủ snapshot `MembershipDiscountAmount/CouponDiscountAmount/ShippingFee` bằng `OrderMath`.
- Trong `EnsureReturnsAsync`: dùng `OrderMath.RefundAmount(item.UnitPrice, qty, order.Total, GoodsPaidTotal(order))`; với status Approved/Completed tạo StockLog/restock/clawback tương ứng hoặc chỉ seed Pending/Rejected để tránh giả lập dang dở.
- Tách seed demo khỏi seed sản phẩm; ghi rõ trong README rằng DB demo chỉ để UI.

## Verification steps
1. Xóa DB dev, chạy app, query: mọi Order demo có ít nhất 1 StockLog `ReferenceId = 'Order#'||Id` (trừ nếu chủ đích không) và `SUM(OrderItems.Quantity)` khớp `ChangeQty`.
2. Query ReturnRequests Approved/Completed demo: tổng số đã hoàn kho khớp StockLog, points khớp.
3. So sánh `Order.Total - DiscountedTotal` với `MembershipDiscountAmount + CouponDiscountAmount + ShippingFee` cho đơn demo mới.

## Links
- Source rule: [[BR-DB-08_demo-seed-coherence]]
- Liên quan: [[ISSUE-DB-018_coupon-timesused-counter-drift]], [[ISSUE-DB-001_nondeterministic-seed-migration-churn]]

## Fix Verification
- **Status:** fixed (batch wave 15-16) · **fix_commit:** `f67c9ba` (rework; prior `92c2b62`) · **red_commit:** `523f4e5` + rework `6575b93` · **baseline:** `04abf31` (branch `fix/demo-seed-coherence`) · **integrator HEAD:** `92e854a`.
- **Root cause:** `DemoDataSeeder` seed đơn/return/kho không nhất quán: đơn demo không trừ kho qua `StockService`/không ghi `StockLog`/Sale log, snapshot giá/giảm giá lệch; return Approved/Completed refund gộp sai, không trừ điểm/restock/`StockLog`/`OrderLog` timeline tương ứng → dữ liệu demo mâu thuẫn invariant và báo cáo/tồn kho, che bug thật khi test.
- **Fix tóm tắt:** viết lại `EnsureOrders`/`EnsureReturns`/`EnsureStockLogs` trong `DemoDataSeeder`: đơn demo tạo trong transaction, trừ kho qua `StockService` (có `StockLog`/Sale), snapshot pricing/giảm giá khớp `OrderMath`/checkout; return Approved/Completed tính refund tỷ lệ theo `OrderMath`/`ReturnRefundCalculator`, trừ điểm/restock qua `StockService` + `StockLog` idempotent, cập nhật `Order.RefundedAmount`/`OrderItem.ReturnedQuantity`/`PaymentStatus`, thêm `OrderLog` timeline đúng format `ReturnsController.Approve` ('Đổi trả #{id} đã duyệt: hoàn {refund:N0}₫ ...' truncated 500, cùng transaction, rollback on catch); giữ idempotency + `EnsureChatAsync` MSG-012 không đổi.
- **Files changed (2):** `TaiNgheVN.Web/Data/DemoDataSeeder.cs`, `TaiNgheVN.Tests/AuditFix_ISSUE_DB-013_Tests.cs` (mới).
- **Reject → rework (đã đóng):** prover-med-a REJECT seq 687: fix commit đầu xóa mất assertion red đang fail (return timeline OrderLog) và thiếu `OrderLog` timeline cho return refunded → rework red `6575b93`/fix `f67c9ba` khôi phục + tăng cường assertion (1 timeline log/refund, Old/NewStatus, PerformedBy, UserId, Timestamp, note prefix/≤500; Pending/Rejected không có) và thêm OrderLog sync trong seeder (như `ReturnsController.Approve`); test filter `deliveredLog` (`NewStatus==Delivered && OldStatus!=Delivered`) hợp lệ để bỏ qua log return cùng status. Prover-med-a final PASS seq 698; critic-7 PASS seq 704.
- **Commands + raw result:**
  - Red `523f4e5` (chỉ thêm test file); rework red `6575b93` khôi phục assertion timeline; targeted `SeedAsync_Demo` (worktree, real SQLite `MigrateAsync`) → Total 2, Passed 2, Failed 0, Skipped 0.
  - Related 153/153 pass; branch full `dotnet test TaiNgheVN.sln` → Passed 925, Failed 0, Skipped 0, Total 925; `has-pending-model-changes` EXIT 0.
  - Integrator batch wave 15-16 (seq 723, HEAD `92e854a`): build 0 errors (1 pre-existing CS8602 warning `Edit.cshtml:147`), `Passed: 1003, Failed: 0, Skipped: 0, Total: 1003` (+80); 22 migrations coherent; `has-pending-model-changes` EXIT 0; Web DB 11 applied + 11 pending deploy migrations.
- **Gate confirmations:** prover-med-a PASS recheck (seq 698; sau reject seq 687 → rework `f67c9ba`) · critic-7 PASS (seq 704) · integrator-4 batch wave 15-16 PASS (seq 723) · coordinator duyệt (seq 724).
- **Alias resolved:** [[ISSUE-RMA-011_demo-seeder-refund-invariant-drift]], [[ISSUE-PRICING-004_demo-seed-order-pricing-drift]], [[ISSUE-MSG-012_demo-chat-seed-not-idempotent]] (cùng fix `f67c9ba`; MSG-012 nâng từ partial audited → fixed).
- **Residual (non-blocking):** seeder chỉ chạy khi seed demo (không phải migration cho DB cũ đã có dữ liệu lệch — migration trước không sửa dữ liệu seed cũ); return seed chỉ tạo cho kịch bản demo cố định (không phủ mọi trạng thái); `OrderLog` seeder dùng `adminName` truncate 100; `EnsureChatAsync` giữ partial note cũ; test 2 fact lớn (seed toàn bộ DB) — coverage chi tiết qua assertions/raw SQL; idempotency seed rerun 0 row mới.

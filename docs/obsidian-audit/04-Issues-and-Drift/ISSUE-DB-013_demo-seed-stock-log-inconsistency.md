---
id: ISSUE-DB-013
type: issue
severity: Medium
status: open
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

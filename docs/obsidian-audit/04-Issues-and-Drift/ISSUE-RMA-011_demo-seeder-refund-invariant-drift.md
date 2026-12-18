---
id: ISSUE-RMA-011
type: issue
severity: Low
status: fixed
fixed_at: 2026-12-18
fixed_commit: f67c9ba
source_files:
  - TaiNgheVN.Web/Data/DemoDataSeeder.cs
  - TaiNgheVN.Core/Pricing/OrderMath.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/ReturnsController.cs
  - TaiNgheVN.Web/Services/StockService.cs
tags:
  - audit/rma
  - issue
  - seed-data
  - data-integrity
---

# ISSUE-RMA-011 — Demo seeder tạo ReturnRequest sai invariant: RefundAmount gộp, không restock/StockLog, không theo cửa sổ 7 ngày

## Summary
`DemoDataSeeder.EnsureReturnsAsync` seed các ReturnRequest trạng thái `Approved/Completed` với `RefundAmount = item.UnitPrice` (giá gộp, bỏ qua phân bổ giảm giá/loại ship của `OrderMath.RefundAmount`), không thực hiện hoàn kho/ghi `StockLog` như luồng Approve thật, và chọn đơn Delivered bất kỳ không kiểm tra cửa sổ 7 ngày hay trạng thái log Delivered. Dữ liệu demo do đó mâu thuẫn với business rule RMA và có thể che giấu lỗi khi test tay.

## Severity rationale
- **Low**: chỉ ảnh hưởng dữ liệu demo/test tay, không chạy trong luồng khách thật; nhưng làm sai lệch đối soát khi quan sát UI/admin và có thể khiến QA kết luận sai công thức refund/stock.

## Evidence
- `TaiNgheVN.Web/Data/DemoDataSeeder.cs:491-503` — tạo `ReturnRequest` với `RefundAmount = status is Approved or Completed ? item.UnitPrice : 0` (dòng 497) → giá gộp.
- `TaiNgheVN.Core/Pricing/OrderMath.cs:95-102` & `TaiNgheVN.Web/Areas/Admin/Controllers/ReturnsController.cs:66,79` — công thức thật `RefundAmount(unitPrice, qty, order.Total, GoodsPaidTotal)` (tỷ lệ giá đã trả sau giảm, không gồm ship).
- `TaiNgheVN.Web/Data/DemoDataSeeder.cs:489-503` — không gọi `StockService.ReturnItemsAsync`/không thêm `StockLog` cho các request `Approved/Completed` dù luồng thật luôn restock + log (`StockService.cs:193-220`).
- `TaiNgheVN.Web/Data/DemoDataSeeder.cs:460-467,485-486` — chọn `OrderStatus.Delivered` bất kỳ, không kiểm tra `OrderLog` Delivered/7 ngày; `RequestedAt = order.OrderDate + rng.Next(3,7)` có thể vượt cửa sổ eligibility hiện hành.
- `TaiNgheVN.Web/Areas/Admin/Views/Returns/Details.cshtml:97-109` — UI hiển thị `RefundAmount` seed gộp như "Đã hoàn", lệch với preview theo công thức (liên quan [[ISSUE-RMA-004_admin-refund-preview-gross-drift]]).

## Expected vs Actual
- **Expected**: seed data tuân thủ invariant RMA: `RefundAmount` tính bằng `OrderMath.RefundAmount`, request chỉ trên đơn Delivered trong cửa sổ hợp lệ, và với `Approved/Completed` thì stock/StockLog phản ánh nhập kho (hoặc đánh dấu rõ là dữ liệu minh họa không đối soát).
- **Actual**: refund gộp, thiếu StockLog/restock, thời điểm yêu cầu không kiểm tra eligibility.

## Failure scenario & impact
- Chạy app demo: admin mở Return #đã duyệt thấy "Đã hoàn 690.000₫" trong khi công thức thực tế (đơn có giảm giá) là 69.000₫; kho không tăng tương ứng.
- QA/soak test dùng dữ liệu seed để kiểm tra báo cáo/StockLog → kết luận sai, bỏ sót lỗi refund/stock thật.
- **Impact**: sai lệch demo/audit, che giấu drift thật.

## Drift dimension
- Edge cases/data integrity (seed invariant); business logic consistency.

## Recommended fix
- Trong seeder: dùng `OrderMath.RefundAmount(item.UnitPrice, qty, order.Total, OrderMath.GoodsPaidTotal(order))`; chỉ chọn đơn có thời điểm Delivered trong 7 ngày (hoặc ghi rõ là historical); với status Approved/Completed, gọi `StockService.ReturnItemsAsync` (hoặc tạo StockLog tương ứng) để kho/log nhất quán.
- Hoặc đơn giản hóa: seed return ở trạng thái `Pending`/`Rejected` để tránh phải mô phỏng side-effect hoàn kho/điểm/refund.

## Verification steps
- Sau khi chạy seeder, với mọi ReturnRequest `Approved/Completed`: `RefundAmount == OrderMath.RefundAmount(...)` (trừ khi chủ đích khác) và có `StockLog` `Type=CancelReturn` với `ReferenceId = Return#{id}` khớp SL.
- Kiểm tra mọi return seed có `RequestedAt` nằm trong 7 ngày kể từ Delivered log của đơn.

## Links
- Source flow: [[FLOW-RMA-02_admin-return-processing]]
- Related: [[ISSUE-RMA-004_admin-refund-preview-gross-drift]], [[ISSUE-RMA-007_return-not-synced-order-reports]]
- Resolved by: [[ISSUE-DB-013_demo-seed-stock-log-inconsistency]]

> **Resolved by [[ISSUE-DB-013_demo-seed-stock-log-inconsistency]]** — cùng fix `f67c9ba` (batch wave 15-16): `DemoDataSeeder.EnsureReturnsAsync` tính refund tỷ lệ theo `OrderMath`/`ReturnRefundCalculator` (loại ship, phân bổ giảm giá), trừ điểm/restock qua `StockService` + `StockLog` idempotent, cập nhật `Order.RefundedAmount`/`OrderItem.ReturnedQuantity`/`PaymentStatus` + `OrderLog` timeline; xem `## Fix Verification` trong canonical.

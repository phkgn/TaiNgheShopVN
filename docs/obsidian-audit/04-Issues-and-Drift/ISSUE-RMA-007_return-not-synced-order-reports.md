---
id: ISSUE-RMA-007
type: issue
severity: Medium
status: open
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

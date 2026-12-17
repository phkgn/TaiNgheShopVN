---
id: BR-ADMIN-01
type: business-rule
severity: Medium
status: audited
source_files:
  - TaiNgheVN.Web/Areas/Admin/Controllers/DashboardController.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/ReportsController.cs
  - TaiNgheVN.Web/Services/ReportExporter.cs
  - TaiNgheVN.Web/Areas/Admin/Views/Dashboard/Index.cshtml
  - TaiNgheVN.Web/Areas/Admin/Views/Reports/Index.cshtml
  - TaiNgheVN.Web/Services/StockService.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/OrdersController.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/ReturnsController.cs
  - TaiNgheVN.Core/Utils/DateTimeExtensions.cs
  - TaiNgheVN.Web/Controllers/HomeController.cs
  - Dockerfile
tags:
  - audit/admin
  - audit/business-rule
  - area/reporting
---

# BR-ADMIN-01 — Định nghĩa doanh thu & phạm vi đơn trong báo cáo admin

## Rule statement
Doanh thu admin (`Dashboard`, `Reports`, export Excel/PDF, CSV đơn) phải dùng một định nghĩa thống nhất:
- Chỉ tính đơn thuộc trạng thái có doanh thu: `Confirmed`, `Processing`, `Shipped`, `Delivered` (loại `Pending`, `Cancelled`).
- Giá trị doanh thu lấy từ snapshot `Order.DiscountedTotal`.
- Khoảng ngày lọc theo ngày địa phương (VN, UTC+7) trên `Order.OrderDate` lưu UTC; hiển thị ngày đơn theo cùng múi giờ.
- Các con số "đơn hôm nay / tổng đơn / doanh thu bán chạy" phải nhất quán với cùng tập đơn và cùng định nghĩa doanh thu.

## Source of truth
- `TaiNgheVN.Web/Areas/Admin/Controllers/DashboardController.cs` — `CompletedStatuses` (L31–37), `Index` (L39–139), `RevenueData` (L146–173), `BuildRevenueSeries` (L183–240).
- `TaiNgheVN.Web/Areas/Admin/Controllers/ReportsController.cs` — `ValidRevenue` (L23), `BuildAsync` (L25–52), `NormalizeRange` (L54–61).
- `TaiNgheVN.Core/Utils/DateTimeExtensions.cs` — `AsUtc`/`ToLocalFromUtc` (L10–23).
- `Dockerfile` (L17–18) đặt `/etc/localtime` = `Asia/Ho_Chi_Minh` cho container production.

## Cross-layer matrix
| Layer | Evidence | Hành vi |
|---|---|---|
| UI | `Views/Dashboard/Index.cshtml` L44, 68, 77, 82, 91; `Views/Reports/Index.cshtml` L11, 75 | Hiển thị "Tổng doanh thu", "Tổng đơn hàng", "Đơn hôm nay", "Doanh thu", "Giá trị trung bình / đơn". |
| FE | `Views/Dashboard/Index.cshtml` JS gọi `RevenueData?range=30d/90d/12m` (L~370+) | Chart dùng `points[].amount/orderCount` trả từ server; không tự tính. |
| API | Không có endpoint admin analytics trong `Controllers/Api/*` (chỉ Auth/Locations/Orders/Products) | n/a |
| BE | `DashboardController.Index` L50–52, 55–60, 76–89, 102–111; `ReportsController.BuildAsync` L31–33, 47–50 | Doanh thu Dashboard/Reports = `Sum(DiscountedTotal)` trên `CompletedStatuses`/`ValidRevenue` (nhất quán). Nhưng `TotalOrders` L56 & `TodayOrders` L57 đếm **mọi** trạng thái; `BestSellers.TotalRevenue` L85 = `UnitPrice * Quantity` (gộp, không trừ giảm giá); `Debts` L47–50 lọc `Status != Delivered && != Cancelled`; báo cáo không trừ `ReturnRequest.RefundAmount`. |
| DB | `AppDbContext.OnModelCreating` Order (L~80–100): `Status` lưu string, không có cột `PaymentStatus`/`Refunded`; `Order.DiscountedTotal` là final payable (gồm phí ship) | Không có nguồn dữ liệu hoàn tiền/thanh toán để báo cáo phân biệt. |

## Consistency verdict
- **[Verified] Nhất quán:** Dashboard (`DashboardController.cs` L50–52, 55) và Reports (`ReportsController.cs` L23, 31–33) cùng định nghĩa doanh thu = `DiscountedTotal` của đơn `Confirmed/Processing/Shipped/Delivered`. Report export Excel/PDF dùng đúng `RevenueRow` từ `BuildAsync` (`ReportExporter.cs` L68–69).
- **[Verified] Drift trong cùng Dashboard:** `TotalOrders`/`TodayOrders` đếm toàn bộ trạng thái, kể cả `Pending`/`Cancelled`, trong khi `TotalRevenue`/`TodayRevenue` loại chúng → [[ISSUE-ADMIN-001_dashboard-order-count-status-mismatch]].
- **[Verified] Drift định nghĩa doanh thu bán chạy:** `UnitPrice * Quantity` ≠ `DiscountedTotal` → [[ISSUE-ADMIN-002_best-seller-gross-revenue-vs-net]].
- **[Verified] Thiếu trừ hoàn tiền:** `ReturnsController.Approve` (L78–102) chỉ lưu `ReturnRequest.RefundAmount` và thu hồi điểm, không điều chỉnh `Order.DiscountedTotal`/trạng thái; báo cáo vẫn ghi nhận doanh thu gộp (worker rma đã ghi nhận tại `ISSUE-RMA-007`, không tạo trùng ở đây).
- **[Verified] Nợ phải thu sai tập đơn:** `ReportsController.BuildAsync` L47–50 chỉ loại `Delivered/Cancelled`, nên gồm cả đơn online đã trả (MoMo/BankTransfer đã `Confirmed`) và đơn `Pending` chưa xác nhận → [[ISSUE-ADMIN-006_debt-report-includes-prepaid-pending]].
- **[Verified] Ngày công nợ lệch múi giờ:** `DebtRow` nhận `o.OrderDate` UTC thô (L49) trong khi doanh thu group theo `ToLocalFromUtc().Date` (L32) → [[ISSUE-ADMIN-005_debt-row-date-utc-not-localized]].
- **[Verified] Lọc khoảng ngày lỗi khi chỉ truyền `to`:** `NormalizeRange` L54–61 → [[ISSUE-ADMIN-004_report-range-only-to-swap-bug]].
- **[Verified] Múi giờ phụ thuộc TZ server:** `DateTimeExtensions.ToLocalFromUtc` dùng `ToLocalTime()` (L17); `ReportsController` dùng `DateTime.SpecifyKind(from.Date, DateTimeKind.Local)` (L27–28). Docker production đặt `Asia/Ho_Chi_Minh` (`Dockerfile` L17–18) nên đúng trong container này, nhưng dev/CI/host khác TZ sẽ lệch ngày → [[ISSUE-ADMIN-007_analytics-date-boundary-server-tz]].
- **[Verified] Nạp toàn bộ đơn vào RAM:** `DashboardController.Index` L45–48 `Include(OrderItems).ThenInclude(Product).ToListAsync()` không giới hạn; `RevenueData` L151–154 nạp mọi đơn hợp lệ rồi lọc trong bộ nhớ → [[ISSUE-ADMIN-003_dashboard-unbounded-orders-load]].
- **[Verified] CSV đơn admin:** `OrdersController.ExportCsv` L274 `Take(2000)`, L279 `OrderDate.ToString("yyyy-MM-dd HH:mm")` dùng UTC thô, không lọc mặc định theo trạng thái → ghi nhận trong Gaps (OrdersController thuộc luồng đơn hàng, không tạo issue trùng).

## Gaps/edge cases
- `DiscountedTotal` gồm `ShippingFee` → "Doanh thu" thực chất là tổng thu khách (goods + ship); không có metric riêng cho doanh thu hàng hóa dù `OrderMath.GoodsPaidTotal` tồn tại (`Core/Pricing/OrderMath.cs`).
- `RevenueData` 12m (`DashboardController.cs` L193–195) chỉ lọc `LocalDate >= startMonth`, không có `<= today`; đơn có `OrderDate` tương lai trong tháng hiện tại vẫn bị cộng.
- `BestSellers` lấy tên hiện tại của `Product` (`g.First().Product?.Name` L82), không có snapshot tên trong `OrderItem`; đổi tên sản phẩm làm sai lịch sử.
- `BuildRevenueSeries` lọc trong bộ nhớ sau khi `ToListAsync`; không đẩy điều kiện ngày xuống SQL.
- `ActiveCoupons` (`DashboardController.cs` L102) lặp lại điều kiện của `Coupon.IsValid` (`Core/Entities/Coupon.cs` L35–38) bằng tay — SSOT bị nhân đôi.
- `OrdersController.ExportCsv` (L265–289): tối đa 2000 dòng không cảnh báo, cột Date UTC không có hậu tố `Z`/nhãn, `q` tìm `o.Id.ToString() == s` khớp chính xác.

## Linked issues
- [[ISSUE-ADMIN-001_dashboard-order-count-status-mismatch]]
- [[ISSUE-ADMIN-002_best-seller-gross-revenue-vs-net]]
- [[ISSUE-ADMIN-003_dashboard-unbounded-orders-load]]
- [[ISSUE-ADMIN-004_report-range-only-to-swap-bug]]
- [[ISSUE-ADMIN-005_debt-row-date-utc-not-localized]]
- [[ISSUE-ADMIN-006_debt-report-includes-prepaid-pending]]
- [[ISSUE-ADMIN-007_analytics-date-boundary-server-tz]]

## Evidence
- `DashboardController.cs` L31–37, 45–60, 76–89, 102–111, 146–156, 183–240.
- `ReportsController.cs` L23–61.
- `ReportExporter.cs` L68–70, 89, 99, 110.
- `OrdersController.cs` L274, 279.
- `ReturnsController.cs` L78–102.
- `Core/Entities/Order.cs` (OrderStatus, DiscountedTotal); `Core/Pricing/OrderMath.cs` `GoodsPaidTotal`.
- `Dockerfile` L17–18.

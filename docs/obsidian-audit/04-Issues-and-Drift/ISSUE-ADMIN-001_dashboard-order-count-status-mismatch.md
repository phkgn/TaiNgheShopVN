---
id: ISSUE-ADMIN-001
type: issue
severity: Medium
status: open
source_files:
  - TaiNgheVN.Web/Areas/Admin/Controllers/DashboardController.cs
  - TaiNgheVN.Web/Areas/Admin/Views/Dashboard/Index.cshtml
  - TaiNgheVN.Web/Areas/Admin/Models/DashboardViewModel.cs
tags:
  - audit/admin
  - audit/issue
  - drift/business-logic
  - dimension/business-logic
---

# ISSUE-ADMIN-001 — Dashboard trộn tập đơn giữa KPI số đơn và doanh thu/biểu đồ

## Summary
`DashboardController.Index` tính `TotalOrders` và `TodayOrders` trên **toàn bộ** đơn (gồm `Pending`, `Cancelled`), trong khi `TotalRevenue`/`TodayRevenue` và `RevenueChartData.OrderCount` chỉ tính đơn thuộc `CompletedStatuses` (`Confirmed/Processing/Shipped/Delivered`). Cùng một màn hình hiển thị hai định nghĩa "đơn" khác nhau: thẻ "Đơn hôm nay" vs tooltip biểu đồ doanh thu và meta "Doanh thu hôm nay".

## Severity rationale
**Medium** — sai lệch KPI vận hành hằng ngày, admin ra quyết định theo số đơn "hôm nay"/"tổng đơn" bị đội lên bởi đơn hủy/chờ; không hỏng dữ liệu, không rò quyền.

## Evidence
- `TaiNgheVN.Web/Areas/Admin/Controllers/DashboardController.cs:31-37` — `CompletedStatuses = [Confirmed, Processing, Shipped, Delivered]` [Verified].
- `:45-52` — `allOrders` nạp tất cả; `validOrders` lọc `CompletedStatuses` [Verified].
- `:55-60` — `totalRevenue = validOrders.Sum(DiscountedTotal)`; `totalOrders = allOrders.Count`; `todayOrders = allOrders.Count(local date)`; `todayRevenue = validOrders...` [Verified].
- `:73` — `BuildRevenueSeries(validOrders, ...)` → `OrderCount` chỉ đơn hợp lệ (`:183-240`) [Verified].
- `:65-70` — các đếm trạng thái cho thấy `Pending/Cancelled` tồn tại trong `allOrders` [Verified].
- `TaiNgheVN.Web/Areas/Admin/Views/Dashboard/Index.cshtml:77-84` — thẻ "Tổng đơn hàng" (`Model.TotalOrders`) / "Đơn hôm nay" (`Model.TodayOrders`); `:76-79` meta "Doanh thu: TodayRevenue"; chart tooltip dùng `orderCounts` từ `RevenueChartData` [Verified].

## Expected vs Actual
- **Expected:** cùng một định nghĩa tập đơn cho các KPI liên quan (hoặc tách nhãn rõ "tất cả đơn" vs "đơn tính doanh thu"), `TodayOrders` khớp `OrderCount` của điểm hôm nay trên biểu đồ.
- **Actual:** `TodayOrders` đếm cả `Pending`/`Cancelled`; điểm cuối `RevenueChartData` chỉ đếm đơn đã xác nhận trở lên → hai con số "hôm nay" khác nhau; `TotalOrders` phình theo đơn hủy.

## Failure scenario & impact
1. Trong ngày có 10 đơn `Pending`, 5 `Cancelled`, 3 `Confirmed`/`Delivered`.
2. Thẻ "Đơn hôm nay" hiển thị **18**; biểu đồ cùng ngày báo **3 đơn**; doanh thu hôm nay chỉ tính 3 đơn.
3. Admin đối chiếu báo cáo/thưởng theo đơn, thấy mâu thuẫn; tỷ lệ hủy đơn bị che bởi tổng đơn lớn.

## Drift dimension
Business logic consistency (metric definition) + cross-layer (Controller KPI vs chart data vs View labels).

## Recommended fix
- Chốt một helper định nghĩa cohort (ví dụ `IsRevenueStatus`), dùng chung cho `TotalOrders/TodayOrders/TodayRevenue/BuildRevenueSeries`.
- Nếu muốn giữ "tất cả đơn", đổi nhãn thành "Tất cả đơn (gồm chờ/hủy)" và trả thêm `TodayValidOrders`/`OrderCount` khớp chart; cập nhật `DashboardViewModel`.
- Thêm test cho tập có `Pending`/`Cancelled` hôm nay.

## Verification steps
1. Seed hôm nay: 2 `Pending`, 1 `Cancelled`, 2 `Confirmed`.
2. Mở `/Admin/Dashboard`: `TodayOrders` phải bằng 2 (nếu chọn cohort doanh thu) hoặc nhãn nói rõ gồm 5; tooltip biểu đồ hôm nay = 2.
3. Unit test `BuildRevenueSeries` vẫn đúng; thêm test `Index`/helper đếm khớp cohort.

## Links
- Source rule: [[BR-ADMIN-01_revenue-order-metric-definition]]
- Related: [[ISSUE-ADMIN-003_dashboard-unbounded-orders-load]], [[ISSUE-ADMIN-008_conversion-rate-wrong-cohorts]]
- Vault: [[01-System-Design-Map]] · [[00-Audit-Dashboard]]

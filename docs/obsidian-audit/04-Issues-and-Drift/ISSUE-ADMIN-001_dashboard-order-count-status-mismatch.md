---
id: ISSUE-ADMIN-001
type: issue
severity: Medium
status: fixed
fixed_at: 2026-12-17
fixed_commit: cc984b1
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

## Fix Verification
- **Status:** fixed (wave 7B) · **fix_commit:** `cc984b1` · **red_commit:** `48d9681` · **baseline:** `b3b2261` (branch `fix/admin-dash`, worktree `fix-admin-dash`) · **merge HEAD:** `a1c3bd6`.
- **Root cause:** `DashboardController.Index` tính `TotalOrders`/`TodayOrders` trên `allOrders.Count` (gồm Pending/Cancelled) trong khi `TotalRevenue`/`TodayRevenue`/`BuildRevenueSeries` chỉ tính `CompletedStatuses` (`Confirmed/Processing/Shipped/Delivered`), tạo hai định nghĩa "đơn" trên cùng màn hình.
- **Fix tóm tắt:** thêm helper `IsRevenueStatus` dùng chung; `Index` lọc `validOrders`/`todayValidOrders` một lần và derive `TotalRevenue/TotalOrders/TodayOrders/TodayRevenue/BestSellers/RevenueChartData` từ cùng cohort; `BuildRevenueSeries` tự lọc `IsRevenueStatus` để chart không lệch; `DashboardViewModel` ghi rõ semantics; view đổi nhãn card ("Tổng đơn tính doanh thu", "Đơn hợp lệ hôm nay" + meta loại Pending/Cancelled) và status breakdown ghi rõ "mọi trạng thái".
- **Files changed (5):** `TaiNgheVN.Web/Areas/Admin/Controllers/DashboardController.cs`, `TaiNgheVN.Web/Areas/Admin/Models/DashboardViewModel.cs`, `TaiNgheVN.Web/Areas/Admin/Views/Dashboard/Index.cshtml`, `TaiNgheVN.Tests/AuditFix_ISSUE-ADMIN-001_Tests.cs` (mới), `TaiNgheVN.Tests/DashboardRevenueTests.cs` (chỉ set fixture `Status=Delivered`; assertions/values giữ nguyên).
- **Commands + raw result:**
  - Red `48d9681` (chỉ thêm test file) — targeted `AuditFix_ISSUE_ADMIN_001_Tests` → Total 4, Passed 1, **Failed 3** (`Index_OrderCountKpis` expected 6 actual 9; `Index_TodayOnlyPendingAndCancelled` expected 0 actual 2; `BuildRevenueSeries_MixedStatuses` expected 1000000 actual 2700000).
  - Targeted (worktree) → `AuditFix_ISSUE_ADMIN_001_Tests` 4/4 passed; combined với `DashboardRevenueTests` → Total 9, Passed 9, Failed 0.
  - Pre-integration full `dotnet test TaiNgheVN.sln` (worktree) → Passed 462, Failed 0, Skipped 0, Total 462 (+4 từ 458).
  - Integrator wave 7B (seq 312, HEAD `a1c3bd6`): build succeeded 0 errors (1 pre-existing CS8602 warning `Edit.cshtml:147`), `Passed: 505, Failed: 0, Skipped: 0, Total: 505` (+47 từ wave 7A); 15 migrations coherent; `has-pending-model-changes` EXIT 0; fresh temp DB migrate 2 lần ổn định; Web DB 11 applied + 4 pending deploy migrations.
- **Gate confirmations:** prover-med-b PASS (seq 291) · critic-7 PASS (seq 296) · integrator-4 wave 7B PASS (seq 312) · coordinator duyệt (seq 313).
- **Residual (non-blocking):** `buyingCustomers`/`ConversionRate` vẫn đếm mọi đơn gồm Pending/Cancelled ([[ISSUE-ADMIN-008_conversion-rate-wrong-cohorts]] tách riêng, vẫn open); `RevenueData` lọc EF + `BuildRevenueSeries` lọc lại (defensive, dư nhẹ); XML comment `DashboardViewModel.TotalOrders` nói khớp tổng `RevenueChartData.OrderCount` không đúng cho đơn cũ >30 ngày (comment-only drift); nhãn view là copy thủ công, không có Razor render test; test lấy `localToday` trước khi gọi controller (rủi ro midnight boundary không đáng kể).

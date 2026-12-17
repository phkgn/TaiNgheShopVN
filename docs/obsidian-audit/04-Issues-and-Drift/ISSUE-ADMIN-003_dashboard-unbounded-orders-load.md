---
id: ISSUE-ADMIN-003
type: issue
severity: Medium
status: open
source_files:
  - TaiNgheVN.Web/Areas/Admin/Controllers/DashboardController.cs
  - TaiNgheVN.Web/Areas/Admin/Views/Dashboard/Index.cshtml
tags:
  - audit/admin
  - audit/issue
  - drift/performance
  - dimension/architecture
---

# ISSUE-ADMIN-003 — Dashboard & RevenueData nạp toàn bộ đơn hàng (+ item + product) vào bộ nhớ

## Summary
Mỗi lần mở `/Admin/Dashboard`, `Index()` nạp **tất cả** `Orders` kèm `OrderItems` và `Product` bằng `ToListAsync()` không giới hạn; `RevenueData(range)` cũng nạp **tất cả** đơn thuộc trạng thái doanh thu rồi lọc/group trong bộ nhớ. Khi dữ liệu đơn tăng, thời gian phản hồi, RAM và áp lực DB tăng tuyến tính theo toàn bộ lịch sử đơn.

## Severity rationale
**Medium** — không sai số liệu, nhưng là rủi ro vận hành trực tiếp (dashboard là trang vào thường xuyên, đổi range gọi lại API); có thể timeout/OOM khi lịch sử lớn.

## Evidence
- `TaiNgheVN.Web/Areas/Admin/Controllers/DashboardController.cs:45-48` — `_db.Orders.Include(o => o.OrderItems).ThenInclude(oi => oi.Product).ToListAsync()` không `Where`/`AsNoTracking`/`Take` [Verified].
- `:73` — `BuildRevenueSeries(validOrders, ...)` xử lý danh sách trong bộ nhớ (`:193-195`, `:216-226`) [Verified].
- `:151-154` — `RevenueData` nạp `_db.Orders.AsNoTracking().Where(status in CompletedStatuses).ToListAsync()` rồi lọc ngày ở `BuildRevenueSeries` [Verified].
- `:101-108` — thêm nhiều truy vấn `CountAsync` rời (coupons, subscribers, buyingCustomers) [Verified]; `:62` `_userManager.Users.Count()` gọi đồng bộ trong async action.
- `Views/Dashboard/Index.cshtml` JS `loadRange` gọi `RevenueData` mỗi lần đổi range (30d/90d/12m) → lặp lại toàn bộ [Verified].

## Expected vs Actual
- **Expected:** lọc ngày + tổng hợp (`Sum`, `Count`, `GroupBy`) ở SQL/EF; chỉ nạp 10 đơn gần nhất và danh sách low-stock giới hạn; biểu đồ chỉ query cửa sổ 30/90/365 ngày.
- **Actual:** nạp toàn bộ lịch sử đơn + toàn bộ dòng hàng + Product vào RAM mỗi lần render Dashboard và mỗi lần bấm đổi khoảng biểu đồ.

## Failure scenario & impact
1. Sau 1–2 năm, DB có ~50.000 đơn × 2–3 dòng hàng = 100.000–150.000 `OrderItem` + Product tracked.
2. Dashboard nạp hết mỗi request; thời gian tăng từ vài trăm ms lên nhiều giây; RAM tiến trình tăng; nhiều admin/bấm đổi range đồng thời gây tắc DB SQLite (`database is locked`).
3. `RevenueData` 30 ngày vẫn đọc toàn bộ đơn lịch sử mỗi lần đổi qua lại 3 nút range.

## Drift dimension
Architecture/performance (truy vấn không giới hạn, xử lý aggregate trong bộ nhớ) + edge cases (tăng trưởng dữ liệu).

## Recommended fix
- `Index`: query `AsNoTracking` chỉ 10 `RecentOrders` (`OrderByDescending(OrderDate).Take(10)`); tính tổng hợp doanh thu/đơn/trạng thái bằng `GroupBy`/`Sum` ở DB (lưu ý quy đổi ngày local theo TZ VN — xem [[ISSUE-ADMIN-007_analytics-date-boundary-server-tz]]).
- `RevenueData`: thêm `Where(o.OrderDate >= fromUtc)` theo range (30/90 ngày hoặc 12 tháng) trước khi nạp; chỉ select `{OrderDate, DiscountedTotal, Status}`; group trong SQL/đoạn nhỏ.
- Cân nhắc cache ngắn (30–60s) cho dashboard; test với dữ liệu lớn kiểm tra số row đọc.

## Verification steps
1. Seed 20.000+ đơn; bật EF logging hoặc đếm thời gian.
2. Mở Dashboard và gọi `GET /Admin/Dashboard/RevenueData?range=30d`: chỉ đọc đơn trong cửa sổ ngày + `Take(10)` recent; query count không tỉ lệ toàn bộ lịch sử; thời gian phản hồi ổn định.

## Links
- Source rule: [[BR-ADMIN-01_revenue-order-metric-definition]]
- Related: [[ISSUE-ADMIN-001_dashboard-order-count-status-mismatch]], [[ISSUE-ADMIN-007_analytics-date-boundary-server-tz]]
- Vault: [[01-System-Design-Map]] · [[00-Audit-Dashboard]]

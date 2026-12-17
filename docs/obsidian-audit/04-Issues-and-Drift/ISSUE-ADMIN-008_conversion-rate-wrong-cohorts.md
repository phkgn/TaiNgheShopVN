---
id: ISSUE-ADMIN-008
type: issue
severity: Medium
status: open
source_files:
  - TaiNgheVN.Web/Areas/Admin/Controllers/DashboardController.cs
  - TaiNgheVN.Web/Areas/Admin/Views/Dashboard/Index.cshtml
  - TaiNgheVN.Web/Program.cs
tags:
  - audit/admin
  - audit/issue
  - drift/business-logic
  - dimension/business-logic
---

# ISSUE-ADMIN-008 — Tỷ lệ "khách đã mua" (conversion) sai tử số và mẫu số

## Summary
Dashboard tính `BuyingCustomers = Count(Distinct UserId)` trên **mọi** đơn có `UserId` (gồm `Pending`, `Cancelled`) và `TotalCustomers = _userManager.Users.Count()` trên **toàn bộ** tài khoản Identity (gồm Admin/Manager và tài khoản bị khóa). Vì vậy "khách đã mua" bao gồm người chỉ đặt rồi hủy/chờ, còn mẫu số tính cả nhân viên nội bộ; guest mua thật không được tính ở tử số dù doanh thu của họ được tính.

## Severity rationale
**Medium** — KPI marketing/chuyển đổi hiển thị sai hệ thống, ảnh hưởng quyết định; không ghi dữ liệu, không lỗi bảo mật.

## Evidence
- `TaiNgheVN.Web/Areas/Admin/Controllers/DashboardController.cs:62` — `totalCustomers = _userManager.Users.Count()` (mọi tài khoản, kể cả role Admin/Manager) [Verified].
- `:104-108` — `buyingCustomers = await _db.Orders.Where(o => o.UserId != null).Select(o => o.UserId).Distinct().CountAsync()` — không lọc `Status`, không lọc role [Verified].
- `:109-111` — `conversion = Math.Round((double)buyingCustomers / totalCustomers * 100, 1)`; nếu `totalCustomers == 0` → 0 [Verified].
- `Program.cs:549-555, 572-598` — seed role `Admin`, `Manager`, `Customer` + tài khoản admin; `appsettings`/demo seed thêm tài khoản staff/demo [Verified].
- `Views/Dashboard/Index.cshtml:44` — hiển thị `BuyingCustomers/TotalCustomers` và `ConversionRate%` [Verified].
- `Core/Entities/Order.cs` — `UserId` nullable (guest); `AppDbContext` Order FK SetNull [Verified].

## Expected vs Actual
- **Expected:** tử số = khách (role Customer) có ít nhất một đơn thuộc cohort doanh thu hợp lệ (hoặc đơn không hủy — định nghĩa rõ); mẫu số = tổng khách hàng thực (role Customer, có thể loại bị khóa/tài khoản nội bộ); ghi chú guest nếu cần.
- **Actual:** khách chỉ có đơn `Cancelled`/`Pending` vẫn được tính "đã mua"; Admin/Manager bị tính vào mẫu số; đơn guest tạo doanh thu nhưng không có khách trong tử số.

## Failure scenario & impact
1. DB có 3 tài khoản nội bộ (Admin/Manager) + 97 khách; 10 khách chỉ có đơn bị hủy, 20 khách có đơn `Delivered`, 2 khách guest đặt thành công.
2. Dashboard báo "30/100 khách đã mua (30%)" trong khi thực tế 20/97 (~20.6%) khách đăng ký mua thành công.
3. Marketing hiểu sai tỷ lệ chuyển đổi/khách trung thành; lập kế hoạch sai.

## Drift dimension
Business logic consistency (metric cohort) + SSOT (định nghĩa đơn hợp lệ khác với doanh thu cùng controller).

## Recommended fix
- Tử số: join `Orders` với `CompletedStatuses` (dùng chung `CompletedStatuses`/helper với doanh thu) và `Distinct UserId`.
- Mẫu số: đếm user thuộc role `Customer` (hoặc loại trừ role Admin/Manager bằng truy vấn `UserRoles`); có thể loại tài khoản `LockoutEnd > UtcNow` nếu muốn "khách hoạt động".
- Hiển thị thêm "khách guest" hoặc định nghĩa % trên khách đăng ký; cập nhật tooltip/label.
- Thêm test controller/helper cho dữ liệu có Admin/Manager + đơn hủy.

## Verification steps
1. Seed 1 Admin, 1 Manager, 2 Customer; Customer A có 1 đơn `Cancelled`, Customer B có 1 đơn `Confirmed`.
2. Mở Dashboard: `BuyingCustomers = 1`, `TotalCustomers = 2`, `ConversionRate = 50%` (hoặc định nghĩa đã chốt).
3. Huỷ đơn của B → `BuyingCustomers = 0`, `ConversionRate = 0%`.

## Links
- Source rule: [[BR-ADMIN-02_customer-conversion-metric]]
- Related: [[ISSUE-ADMIN-001_dashboard-order-count-status-mismatch]]
- Vault: [[01-System-Design-Map]] · [[00-Audit-Dashboard]]

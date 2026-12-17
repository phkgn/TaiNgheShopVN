---
id: ISSUE-ADMIN-008
type: issue
severity: Medium
status: fixed
fixed_at: 2026-12-17
fixed_commit: df01be4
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

## Fix Verification
- **Status:** fixed (wave 7D) · **fix_commit:** `df01be4` · **red_commit:** `b354ff3` · **baseline:** `422ea41` (branch `fix/admin-convrate`, worktree `fix-admin-convrate`) · **merge HEAD:** `e6d3e97`.
- **Root cause:** `DashboardController.Index` tính `TotalCustomers = _userManager.Users.CountAsync()` (mọi Identity account gồm Admin/Manager + locked) và `BuyingCustomers` = distinct non-null `Order.UserId` không lọc status (tính cả Pending/Cancelled, đơn staff, không check role Customer) → conversion đo cohort khác revenue.
- **Fix tóm tắt:** thêm `LoadCustomerConversionAsync`: denominator = active `Customer` role accounts (`AspNetUserRoles`→`AspNetRoles` name `Customer`, loại user có thêm Admin/Manager, loại `LockoutEnd > UtcNow`); numerator = distinct `Orders.UserId` với `Status` thuộc `CompletedStatuses` (`Confirmed/Processing/Shipped/Delivered`, cùng cohort `IsRevenueStatus` của ADMIN-001/003) giao với active customer set; guest/staff/locked/cancelled-only bị loại khỏi conversion nhưng guest/staff orders vẫn tính vào `TotalOrders`/`TotalRevenue`; zero customers → 0 không chia 0; view đổi nhãn/tooltip ("khách đăng ký đã mua", card "Khách hàng đăng ký") + XML docs; giữ auth và các query aggregate bounded của ADMIN-003.
- **Files changed (4):** `TaiNgheVN.Web/Areas/Admin/Controllers/DashboardController.cs`, `TaiNgheVN.Web/Areas/Admin/Models/DashboardViewModel.cs`, `TaiNgheVN.Web/Areas/Admin/Views/Dashboard/Index.cshtml`, `TaiNgheVN.Tests/AuditFix_ISSUE-ADMIN-008_Tests.cs` (mới).
- **Commands + raw result:**
  - Red `b354ff3` (chỉ thêm test file) — targeted `AuditFix_ISSUE_ADMIN_008` → Total 5, **Failed 5**, Passed 0 (RED: TotalCustomers expected 3 actual 5; 5 vs 7; expected 1 actual 2; expected 0 actual 2; view thiếu "khách đăng ký").
  - Targeted (worktree) → Total 5, Passed 5, Failed 0, Skipped 0; related (`ADMIN-008 + ADMIN-001 + ADMIN-003 + ADMIN-004 + DashboardRevenueTests + DB-011 guard`) → 28/28 pass.
  - Pre-integration full `dotnet test TaiNgheVN.sln` (worktree) → Passed 537, Failed 0, Skipped 0, Total 537; `has-pending-model-changes` EXIT 0; không migration/model change; DB-011 guard pass (harness dùng `Migrate()`).
  - Integrator wave 7D (seq 400, HEAD `e6d3e97`): build succeeded 0 errors (1 pre-existing CS8602 warning `Edit.cshtml:147`), `Passed: 566, Failed: 0, Skipped: 0, Total: 566` (+34 từ wave 7C); 17 migrations coherent; `has-pending-model-changes` EXIT 0; fresh DB migrate 2 lần ổn định; Web DB 11 applied + 6 pending deploy migrations.
- **Gate confirmations:** prover-med-b PASS (seq 381) · critic-7 PASS (seq 384) · integrator-4 wave 7D PASS (seq 400) · coordinator duyệt (seq 401).
- **Residual (non-blocking):** loại locked chỉ check `LockoutEnd > UtcNow` không check flag `LockoutEnabled` (Identity chỉ set LockoutEnd khi enabled; theoretical stray LockoutEnd); load staff ids + Customer role rows + distinct buyer ids vào memory rồi intersect (O(accounts)/O(buyers), không O(orders) — có thể đẩy sang SQL join/count sau); view test chỉ assert static label/tooltip; staff-with-Customer-role và past-LockoutEnd/no-role cases được xử lý trong code nhưng chưa test riêng; "active" vẫn gồm Customer chưa confirm email (definition choice, ghi trong tooltip); conversion vẫn all-time cohort (không date-ranged, giữ semantics cũ).

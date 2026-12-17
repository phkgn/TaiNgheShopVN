---
id: ISSUE-ADMIN-003
type: issue
severity: Medium
status: fixed
fixed_at: 2026-12-17
fixed_commit: 9154f4c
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

## Fix Verification
- **Status:** fixed (wave 7C) · **fix_commit:** `9154f4c` + rework `9b18139` (test-harness only) · **red_commit:** `5a4f3ee` · **baseline:** `a1c3bd6` (branch `fix/admin-dashload`, worktree `fix-admin-dashload`) · **merge HEAD:** `422ea41`.
- **Root cause:** `DashboardController.Index`/`RevenueData` materialize toàn bộ `Orders` + `OrderItems` + `Product` (`ToListAsync`) rồi tính KPI/chart/best sellers trong bộ nhớ → load không giới hạn theo thời gian; `RevenueData` cũng thiếu date predicate/projection tối thiểu.
- **Fix tóm tắt:** chuyển sang SQL aggregate/bounded: revenue KPI/today dùng `Count`/`Sum` trên `IQueryable` đã lọc status; status breakdown `GroupBy(Status)`; chart `LoadRevenueSeriesAsync` với `Where status IN CompletedStatuses AND OrderDate >= startUtc AND < endUtcExclusive` và projection chỉ `OrderDate/DiscountedTotal/Status`; best sellers SQL join/group/sum `Take(5)`; `RecentOrders AsNoTracking + OrderByDescending(OrderDate) + Take(10) + Include`; `totalCustomers` dùng `CountAsync`; giữ semantics cohort của [[ISSUE-ADMIN-001_dashboard-order-count-status-mismatch]] và `LocalDateStartUtc` theo server-local; auth `[Authorize(Roles="Admin,Manager")]` giữ nguyên.
- **Files changed (2):** `TaiNgheVN.Web/Areas/Admin/Controllers/DashboardController.cs`, `TaiNgheVN.Tests/AuditFix_ISSUE-ADMIN-003_Tests.cs` (mới).
- **Integrator-fail → rework:** integrator lần đầu FAIL seq 353 (HEAD `1d3e88f`): `Failed: 1, Passed: 531, Total: 532` — guard DB-011 bắt `EnsureCreated()` tại dòng ~41 của test harness mới. Rework `9b18139` (test-only, 1 dòng) đổi `db.Database.EnsureCreated()` → `db.Database.Migrate()` trong helper `CreateSqliteDb`; không đổi assertion/behavior; prover-med-b recheck PASS seq 361, critic-8 recheck PASS seq 365.
- **Commands + raw result:**
  - Red `5a4f3ee` (chỉ thêm test file) — red proof bởi code inspection: baseline Index không có `GROUP BY/SUM/COUNT` và load all Orders/Items/Products không LIMIT; `RevenueData` thiếu date predicate/projection; test SQL-shape fail plausibly trên baseline.
  - Targeted `AuditFix_ISSUE_ADMIN_003 + ADMIN-001 + DashboardRevenueTests` (worktree) → Passed 11, Failed 0, Skipped 0 (2 test ADMIN-003 mới); sau rework `AuditFix_ISSUE_ADMIN_003` → 2/2 pass.
  - Pre-integration full `dotnet test TaiNgheVN.sln` (worktree) → Passed 507, Failed 0, Skipped 0, Total 507; `has-pending-model-changes` EXIT 0; không migration/model change.
  - Integrator wave 7C lần đầu FAIL seq 353 (lý do trên); sau rework integrator PASS seq 364 (HEAD `422ea41`): build succeeded 0 errors (incremental; full compile chỉ còn 1 pre-existing CS8602 warning `Edit.cshtml:147`), `Passed: 532, Failed: 0, Skipped: 0, Total: 532`; 15 migrations coherent; `has-pending-model-changes` EXIT 0; Web DB 11 applied + 4 pending deploy migrations.
- **Gate confirmations:** prover-med-b PASS (seq 331), recheck PASS (seq 361) · critic-7 PASS (seq 337), critic-8 recheck PASS (seq 365) · integrator-4 wave 7C PASS (seq 364; sau FAIL seq 353 → rework) · coordinator duyệt (seq 366).
- **Residual (non-blocking):** `BestSellers OrderByDescending(TotalQuantity)` thiếu tie-break `ProductId` → thứ hạng bằng qty có thể đổi giữa các lần/cắt top-5; timezone vẫn server-local ([[ISSUE-ADMIN-007_analytics-date-boundary-server-tz]] out of scope); `LocalDateStartUtc` xử lý DST gap +1h, ambiguous fall-back chọn standard offset (VN không DST); Index giờ nhiều query aggregate nhỏ bounded thay vì 1 load lớn (có thể gộp sau); best-seller vẫn scan `OrderItems` trong SQL cho top 5 all-time (chấp nhận theo issue, memory bounded); test cũ `git diff --check` báo blank line EOF trong file test (style).

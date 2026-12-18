---
id: ISSUE-ADMIN-007
type: issue
severity: Low
status: fixed
fixed_at: 2026-12-18
fixed_commit: 66a914c
source_files:
  - TaiNgheVN.Core/Utils/DateTimeExtensions.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/DashboardController.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/ReportsController.cs
  - Dockerfile
tags:
  - audit/admin
  - audit/issue
  - drift/architecture
  - dimension/edge-cases
---

# ISSUE-ADMIN-007 — Mốc ngày phân tích phụ thuộc múi giờ server, không cố định giờ VN

## Summary
Các phép quy đổi ngày của Dashboard/Reports dùng `DateTime.ToLocalTime()` và `DateTimeKind.Local` (`ToLocalFromUtc`, `NormalizeRange`, `SpecifyKind`). Kết quả phụ thuộc TZ của host/container. Container production trong `Dockerfile` có set `Asia/Ho_Chi_Minh` nên đúng trong ảnh Docker này, nhưng chạy trực tiếp trên dev/CI Windows hoặc deploy PaaS mặc định UTC sẽ lệch ngày (today, "30 ngày qua", khoảng `from/to`).

## Severity rationale
**Low** — trong Docker production đã cấu hình VN nên hành vi hiện đúng; rủi ro khi đổi môi trường deploy/CI hoặc chạy ngoài Dockerfile, gây lệch báo cáo theo ngày; không rò dữ liệu.

## Evidence
- `TaiNgheVN.Core/Utils/DateTimeExtensions.cs:17` — `ToLocalFromUtc` = `value.AsUtc().ToLocalTime()` → server local TZ [Verified].
- `TaiNgheVN.Web/Areas/Admin/Controllers/DashboardController.cs:41-42` — `localToday = DateTime.UtcNow.ToLocalFromUtc().Date`; `:149` tương tự cho `RevenueData` [Verified].
- `TaiNgheVN.Web/Areas/Admin/Controllers/ReportsController.cs:27-28` — `DateTime.SpecifyKind(from.Date, DateTimeKind.Local).ToUniversalTime()`; `:56` localToday; `:32` group revenue local [Verified].
- `Dockerfile:16-19` — cài `tzdata` và `cp /usr/share/zoneinfo/Asia/Ho_Chi_Minh /etc/localtime`; không set `TZ` env (dựa `/etc/localtime`) [Verified].
- `TaiNgheVN.Tests/DashboardRevenueTests.cs:64-80` — test `BuildRevenueSeries_BucketsByLocalDate_NotUtcDate` tự lấy `DateTime.UtcNow.ToLocalTime()` nên luôn pass theo TZ máy chạy, không phát hiện lệch TZ [Verified].

## Expected vs Actual
- **Expected:** nghiệp vụ VN dùng múi giờ cố định (UTC+7 / `Asia/Ho_Chi_Minh` lấy tường minh từ config), không phụ thuộc OS; test dùng clock/TZ cố định.
- **Actual:** mọi chuyển đổi dựa `TimeZoneInfo.Local` của tiến trình. Trên host UTC (mặc định nhiều cloud/Windows CI), "hôm nay" của dashboard là 00:00–24:00 UTC = 07:00 hôm nay–06:59 hôm sau giờ VN; báo cáo chọn ngày VN bị lệch nửa đêm.

## Failure scenario & impact
1. Deploy app không dùng Dockerfile (ví dụ `dotnet publish` lên server/container base UTC) → TZ tiến trình UTC.
2. Đơn đặt 2026-12-17 18:30 UTC (01:30 ngày 18/12 VN) được Dashboard tính vào "17/12"; báo cáo `from=18/12` loại đơn này khỏi doanh thu; admin thấy thiếu đơn hôm nay.
3. Ngược lại nếu host TZ khác (US) còn lệch lớn hơn; test hiện tại vẫn pass vì tự tính local.

## Drift dimension
Cross-layer/timezone determinism + architecture (business timezone không được khai báo tường minh).

## Recommended fix
- Tạo helper `VnTime` (const UTC+7 hoặc `TimeZoneInfo.FindSystemTimeZoneById("Asia/Ho_Chi_Minh")` với fallback fixed +7) dùng cho `ToLocalFromUtc`, xác định `localToday`, chuyển `from/to` local → UTC.
- Set `TZ=Asia/Ho_Chi_Minh` trong Docker/compose nếu vẫn dùng local; đồng thời không phụ thuộc vào nó.
- Sửa test dùng TZ cố định/mốc UTC rõ ràng (18:30Z → 18/12 VN) và chạy CI với `TZ=UTC`.

## Verification steps
1. Chạy test với `TZ=UTC`: đơn `2026-12-17T18:30Z` phải thuộc ngày local VN 18/12 trong `BuildRevenueSeries` và report.
2. Chạy cùng test trên máy VN: kết quả giống nhau.
3. `ReportsController` với `from=2026-12-18&to=2026-12-18` phải gồm đơn trên bất kể TZ host.

## Links
- Source rule: [[BR-ADMIN-01_revenue-order-metric-definition]], [[BR-ADMIN-03_report-export-integrity]]
- Related: [[ISSUE-ADMIN-005_debt-row-date-utc-not-localized]], [[ISSUE-ADMIN-004_report-range-only-to-swap-bug]]
- Vault: [[01-System-Design-Map]] · [[00-Audit-Dashboard]]

## Fix Verification
- **Status:** fixed (batch wave 12-14) · **fix_commit:** `66a914c` · **red_commit:** `a353b79` · **baseline:** `7b034ba` (branch `fix/admin-tz`) · **integrator HEAD:** `04abf31`.
- **Root cause:** `DashboardController`/`ReportsController`/`DateTimeExtensions` dùng `TimeZoneInfo.Local`/`DateTimeKind.Local` (TZ server) → boundary ngày hôm nay/30d/90d/12m và cửa sổ báo cáo lệch nếu server không ở VN UTC+7; `ToLocalFromUtc` không cố định store TZ; Dockerfile không pin TZ.
- **Fix tóm tắt:** `DateTimeExtensions` thêm `StoreDateStartUtc` + `ResolveStoreTimeZone` (thử `Asia/Ho_Chi_Minh` → `SE Asia Standard Time` → fallback custom UTC+7), `ToLocalFromUtc` delegate `UtcToStoreLocal`; `DashboardController` today/window boundaries dùng `StoreDateStartUtc` (bỏ `LocalDateStartUtc`/`TimeZoneInfo.Local`), `ReportsController.BuildAsync` from/to dùng `StoreDateStartUtc`, header Dashboard + PDF export time dùng `UtcToStoreLocal`, test notification time VN; `Dockerfile` `ENV TZ=Asia/Ho_Chi_Minh`; cập nhật expectations `DashboardRevenueTests`/`Phase2FixTests` sang instant VN UTC+7 tường minh (assertions mạnh hơn, không weaken).
- **Files changed (9):** `TaiNgheVN.Core/Utils/DateTimeExtensions.cs`, `TaiNgheVN.Web/Areas/Admin/Controllers/DashboardController.cs`, `ReportsController.cs`, `Views/Dashboard/Index.cshtml`, `TaiNgheVN.Web/Services/ReportExporter.cs`, `Dockerfile`, `TaiNgheVN.Tests/DashboardRevenueTests.cs`, `Phase2FixTests.cs`, `TaiNgheVN.Tests/AuditFix_ISSUE-ADMIN-007_Tests.cs` (mới).
- **Commands + raw result:**
  - Red `a353b79` (chỉ thêm test file) — red rerun độc lập seq 605 trên host VN → **2 failed / 3 passed** (fail: source scan không dùng server-local + Dockerfile pin TZ; 3 runtime pass trên host VN vì local đã UTC+7; trên host UTC sẽ fail thêm); HEAD → 5/5 pass, deterministic theo store TZ.
  - Targeted `AuditFix_ISSUE_ADMIN_007` (worktree) → Total 5, Passed 5, Failed 0, Skipped 0; branch full `dotnet test TaiNgheVN.sln` → Passed 803, Failed 0, Skipped 0, Total 803.
  - Integrator batch wave 12-14 (seq 656, HEAD `04abf31`): build 0 errors (1 pre-existing CS8602 warning `Edit.cshtml:147`), `Passed: 923, Failed: 0, Skipped: 0, Total: 923`; 21 migrations coherent; `has-pending-model-changes` EXIT 0; Web DB 11 applied + 10 pending deploy migrations.
- **Gate confirmations:** prover-med-b PASS (seq 599) · critic-8 PASS (seq 605) · integrator-4 batch wave 12-14 PASS (seq 656) · coordinator duyệt (seq 657).
- **Residual (non-blocking):** `ResolveStoreTimeZone` fallback custom UTC+7 nếu host thiếu cả 2 TZ id (deterministic); `UtcToStoreLocal`/`ToLocalFromUtc` giờ dùng fixed store TZ (thay đổi hiển thị trên host non-VN theo hướng đúng VN); Dockerfile ENV TZ chỉ ảnh hưởng container rebuild; các nơi khác còn dùng `DateTime.Now`/local (ngoài scope) có thể còn lệch; revenue grouping/boundaries giờ VN UTC+7 đồng bộ với debt date ADMIN-005; test red phụ thuộc host TZ nên 2 runtime test không fail trên host VN (source scan + Dockerfile test vẫn red) — implementation host-TZ independent by construction.

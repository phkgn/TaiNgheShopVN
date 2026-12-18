---
id: ISSUE-ADMIN-016
type: issue
severity: Low
status: fixed
fixed_at: 2026-12-18
fixed_commit: ca063d3
source_files:
  - TaiNgheVN.Web/Areas/Admin/Controllers/BannersController.cs
  - TaiNgheVN.Core/Entities/Banner.cs
  - TaiNgheVN.Web/Controllers/HomeController.cs
  - TaiNgheVN.Web/Areas/Admin/Views/Banners/Create.cshtml
  - TaiNgheVN.Web/Areas/Admin/Views/Banners/Edit.cshtml
tags:
  - audit/admin
  - audit/issue
  - drift/cross-layer-contract
  - dimension/edge-cases
---

# ISSUE-ADMIN-016 — Banner không validate `StartDate <= EndDate`; ngày date-only so với UTC lệch 7 giờ

## Summary
`Banner.StartDate`/`EndDate` là `DateTime?` không có annotation/validation; `BannersController.Create/Edit` không kiểm tra thứ tự hoặc quá khứ. Form nhập `type=date` (00:00 Unspecified) nhưng `HomeController` lọc bằng `StartDate <= DateTime.UtcNow` và `EndDate > DateTime.UtcNow`. Hậu quả: khoảng ngày đảo được chấp nhận (banner không bao giờ hiển thị); ngày bắt đầu/kết thúc hiểu như UTC midnight → trên server VN banner bắt đầu lúc 07:00 ngày StartDate và biến mất lúc 07:00 ngày EndDate (mất gần hết ngày cuối).

## Severity rationale
**Low** — chưa gây lỗi hiển thị ngay vì banner hiện chưa được render (xem ISSUE-ADMIN-015); khi sửa render sẽ gây lịch hiển thị sai; dữ liệu vẫn lưu được.

## Evidence
- `TaiNgheVN.Core/Entities/Banner.cs:25-26` — `public DateTime? StartDate/EndDate` không `[Required]`/validation [Verified].
- `TaiNgheVN.Web/Areas/Admin/Controllers/BannersController.cs:57-67` (`Create`), `:88-94` (`Edit`) — chỉ kiểm tra `ModelState.IsValid`; không so sánh `StartDate`/`EndDate`; không chuẩn hóa múi giờ [Verified].
- `Views/Banners/Create.cshtml` / `Edit.cshtml` — input `asp-for="StartDate" type="date"` / `EndDate type="date"` (chỉ ngày) [Verified].
- `HomeController.cs:51` — `(b.StartDate == null || b.StartDate <= DateTime.UtcNow) && (b.EndDate == null || b.EndDate > DateTime.UtcNow)` [Verified].
- `Dockerfile:17-18` — TZ production `Asia/Ho_Chi_Minh` (UTC+7) [Verified].

## Expected vs Actual
- **Expected:** `StartDate <= EndDate` (nếu cả hai có) được validate ở BE + hiển thị lỗi; ngày nhập được hiểu theo ngày địa phương VN: banner hiển thị từ 00:00 ngày StartDate đến hết 23:59 ngày EndDate; có thể cảnh báo nếu khoảng đã qua.
- **Actual:** chấp nhận `StartDate = 2026-12-31`, `EndDate = 2026-12-01` (đảo) → lưu thành công, Home lọc không bao giờ thỏa. Với `Start=End=31/12`: `StartDate=31/12 00:00`, `EndDate=31/12 00:00`; theo UTC trên server VN, banner chỉ thỏa khi `StartDate <= UtcNow < EndDate` không thể cùng lúc (trừ trước 07:00? thực tế `Start 31/12 00:00 <= UtcNow` chỉ đúng từ 07:00 VN 31/12, khi đó `End 31/12 00:00 > UtcNow` đã false) → banner cùng ngày **không bao giờ hiển thị**; banner nhiều ngày hiển thị từ 07:00 ngày đầu đến 07:00 ngày cuối.

## Failure scenario & impact
1. Admin tạo banner khuyến mãi "Chỉ hôm nay 31/12" với StartDate=EndDate=31/12.
2. Do so sánh UTC vs date 00:00, cửa sổ thực tế rỗng/không hiển thị; admin không hiểu vì form hợp lệ và lưu thành công.
3. Hoặc nhập nhầm EndDate trước StartDate → không có cảnh báo; banner không hiện, mất thời gian debug.

## Drift dimension
Cross-layer validation/timezone (UI date-only | BE UTC compare | DB Unspecified) + business logic lịch hiển thị.

## Recommended fix
- Thêm validation trong `BannersController` (hoặc IValidatableObject/helper): nếu cả hai có và `StartDate > EndDate` → `ModelState.AddModelError`.
- Quy ước ngày địa phương VN: hiểu `EndDate` inclusive hết ngày → so sánh với `EndDate.Date.AddDays(1)` theo VN; tương tự `StartDate` từ 00:00 VN; lưu dạng UTC instant hoặc dùng helper `VnTime` (xem ISSUE-ADMIN-007).
- Tùy chọn: cảnh báo/chặn khi `EndDate < hôm nay` mà `IsActive=true`.
- Test biên: Start=End=31/12 với giờ VN 09:00 ngày 31/12 → banner active; `Start > End` bị reject.

## Verification steps
1. POST Create với StartDate=2026-12-31, EndDate=2026-12-01 → lỗi validation, không lưu.
2. POST Create Start=End=2026-12-31, IsActive=true; mock `DateTime.UtcNow = 2026-12-31T02:00Z` (09:00 VN 31/12) → HomeController query trả banner (nếu render).
3. Mock `2026-12-31T16:59Z` (23:59 VN) → vẫn active; `17:00Z` → hết.

## Links
- Source rule: [[BR-ADMIN-08_banner-management-and-display]]
- Related: [[ISSUE-ADMIN-015_banners-never-rendered-stale-cache]], [[ISSUE-ADMIN-007_analytics-date-boundary-server-tz]]
- Vault: [[01-System-Design-Map]] · [[00-Audit-Dashboard]]

## Fixed Upgrade (canonical DB-012 resolved — batch wave 19)
- **Status:** fixed · **fixed_at:** 2026-12-18 · **fixed_commit:** `ca063d3` · resolved by [[ISSUE-DB-012_local-datetime-vs-utc-comparison]] (prior partial phase `d1be4e3` / red `61e19d7` giữ nguyên; xem `## Partial Fix Verification` phía trên).
- **Bằng chứng canonical DB-012:** red `a49b556`; prover-med-b PASS seq 801, critic-8 PASS seq 804; targeted `AuditFix_ISSUE_DB_012` 12/12, related 259/259, branch full 1132/1132; integrator batch wave 19 seq 837 HEAD `5cedb7b`: 1223/1223 passed (+103), 23 migrations coherent, has-pending EXIT 0, Web DB 11 applied + 12 pending deploy migrations. `BannersController` reused shared `StoreDateInputToStartUtc/EndUtc` từ DB-012.
- **Còn lại:** DB-012 đã cover toàn bộ cluster; alias này đóng cùng `ca063d3` (schedule VN inclusive + store TZ).

## Partial Fix Verification (alias of DB-012 — partial)
- **Status:** partial (alias; canonical cluster DB-012 vẫn open — không mark fixed).
- **Fix đã merge (batch wave 12-14):** `d1be4e3` (red `61e19d7`, branch `fix/banner-schedule`) — `DateTimeExtensions.StoreDateEndUtc` (inclusive end-of-store-day VN UTC+7, guard MaxValue) + `FormatStoreDateInput`; `BannersController.NormalizeAndValidateSchedule` cho Create/Edit: date-only `StartDate` → 00:00 VN UTC, `EndDate` → 23:59:59.9999999 VN UTC (inclusive), explicit Utc/Local giữ nguyên, `Start > End` thêm ModelState error trên EndDate, invalid range trả view + round-trip VN date, không upload/DB write/audit; `HomeController` dùng inclusive window + optional `TimeProvider`; Banners Create/Edit/Index views hiển thị VN date; giữ auth/CSRF/atomic-audit/cache/toggle.
- **Files:** `Core/Utils/DateTimeExtensions.cs`, `Areas/Admin/Controllers/BannersController.cs`, `Views/Banners/Create.cshtml`, `Edit.cshtml`, `Index.cshtml`, `Controllers/HomeController.cs`, `TaiNgheVN.Tests/AuditFix_ISSUE_ADMIN_016_Tests.cs` (mới).
- **Commands + raw result:** red `61e19d7` rerun độc lập seq 643 → 6/6 fail; targeted `AuditFix_ISSUE_ADMIN_016` → 6/6 pass; related 115/115; branch full 856/856; integrator batch seq 656 HEAD `04abf31` 923/923, 21 migrations coherent, has-pending EXIT 0.
- **Gates:** prover-med-a PASS seq 639 · critic-8 PASS seq 643 · integrator-4 batch PASS seq 656 · coordinator seq 657.
- **Còn lại (thuộc canonical DB-012 / cluster khác):** các phần khác của DB-012 chưa đóng → giữ canonical cluster open; không tính file alias này vào unique canonical fixed; residual banner schedule: cache hiển thị schedule mới trễ tối đa 5 phút TTL (trừ khi admin mutation invalidate) — [[ISSUE-ADMIN-015_banners-never-rendered-stale-cache]]; file banner delete-before-commit vẫn [[ISSUE-ADMIN-017_banner-file-deleted-before-commit]] (worker fix-banner-file-safety đang xử lý riêng); test view source-contract.

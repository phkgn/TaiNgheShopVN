---
id: ISSUE-ADMIN-011
type: issue
severity: Medium
status: fixed
fixed_at: 2026-12-18
fixed_commit: ca063d3
source_files:
  - TaiNgheVN.Core/Entities/Coupon.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/CouponsController.cs
  - TaiNgheVN.Web/Areas/Admin/Views/Coupons/Create.cshtml
  - TaiNgheVN.Web/Areas/Admin/Views/Coupons/Edit.cshtml
  - TaiNgheVN.Web/Controllers/CartController.cs
  - TaiNgheVN.Web/Controllers/CheckoutController.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/DashboardController.cs
  - Dockerfile
tags:
  - audit/admin
  - audit/issue
  - drift/timezone
  - dimension/edge-cases
---

# ISSUE-ADMIN-011 — Hạn dùng coupon nhập theo ngày nhưng so sánh UTC → hết hạn lúc 07:00 ngày ghi hạn (giờ VN)

## Summary
Admin nhập "Hạn dùng" dạng `yyyy-MM-dd` (`input type=date`), model binder tạo `DateTime` Kind=Unspecified lúc 00:00; toàn bộ logic so sánh `ExpiryDate > DateTime.UtcNow` (và `> nowUtc` trong atomic update). Trên server giờ VN (UTC+7), coupon vì vậy **hết hạn lúc 07:00 sáng ngày `ExpiryDate`** thay vì hết ngày; trước 07:00 sáng ngày đó (giờ VN) coupon lại còn hiệu lực vì UTC vẫn ngày hôm trước.

## Severity rationale
**Medium** — khách hàng bị từ chối mã đúng ngày hạn ghi trên UI; chiến dịch kết thúc sớm 17 giờ; hành vi lệch giữa "ngày hiển thị" và thời điểm thực; không hỏng dữ liệu.

## Evidence
- `TaiNgheVN.Web/Areas/Admin/Views/Coupons/Create.cshtml:30-31` — `<input asp-for="ExpiryDate" type="date">` (chỉ ngày) [Verified]; `Edit.cshtml` tương tự (`input type=date`, `asp-format yyyy-MM-dd`) [Verified].
- `TaiNgheVN.Core/Entities/Coupon.cs:35-38` — `IsValid => IsActive && (ExpiryDate is null || ExpiryDate > DateTime.UtcNow) && ...` [Verified].
- `TaiNgheVN.Web/Controllers/CartController.cs:63-66,140,266-267` — so sánh `coupon.ExpiryDate > now`/`DateTime.UtcNow` [Verified].
- `TaiNgheVN.Web/Controllers/CheckoutController.cs:228,296-301` — `coupon.ExpiryDate <= DateTime.UtcNow`; atomic update `(c.ExpiryDate == null || c.ExpiryDate > nowUtc)` [Verified].
- `TaiNgheVN.Web/Areas/Admin/Controllers/DashboardController.cs:102` — đếm active coupon lặp lại điều kiện `ExpiryDate > now` (SQL) [Verified].
- `Dockerfile:17-18` — TZ production `Asia/Ho_Chi_Minh` (UTC+7) [Verified].
- `Coupon.ExpiryDate` lưu SQLite text; `DateTimeExtensions` cho thấy DB lưu UTC, nhưng `ExpiryDate` là date-only nên Kind=Unspecified khi bind [Verified].

## Expected vs Actual
- **Expected:** "Hạn dùng 31/12/2026" = coupon dùng được hết ngày 31/12/2026 theo giờ VN (tức hết hạn 01/01/2027 00:00 VN = 31/12/2026 17:00 UTC); UI và mọi lớp kiểm tra thống nhất.
- **Actual:** `ExpiryDate = 2026-12-31 00:00:00` so với UTC:
  - Lúc 00:00–06:59 ngày 31/12 VN (UTC 30/12 17:00–23:59): `ExpiryDate(31/12 00:00) > now(30/12 ...)` → **còn hạn** (đúng ngày nhưng theo đồng hồ UTC).
  - Từ 07:00 ngày 31/12 VN (UTC 31/12 00:00): `ExpiryDate > now` false → **hết hạn** dù mới 07:00 sáng ngày 31/12.
- Trên host TZ UTC: hết hạn lúc 07:00 ngày 01/01/2027 VN (muộn hơn 1 ngày so với UI).

## Failure scenario & impact
1. Admin tạo mã `TET2027`, hạn dùng `31/12/2026`, bật active; UI danh sách hiển thị "Hạn dùng 31/12/2026".
2. Khách mua sắm lúc 09:00 ngày 31/12/2026 → nhập mã → `ApplyCouponJson` trả "Mã giảm giá đã hết hạn." (CartController:266) dù UI ghi còn hạn tới hết ngày.
3. Ngược lại khách mua lúc 02:00 sáng 31/12 (UTC 30/12 19:00) vẫn dùng được; hành vi không nhất quán trong chính ngày hạn; khiếu nại/CSKH.

## Drift dimension
Cross-layer/timezone (UI date-only | BE so sánh UTC | DB lưu Unspecified) + SSOT (cùng biểu thức lặp ở 5 nơi).

## Recommended fix
- Thống nhất ngữ nghĩa: coi `ExpiryDate` là **hết ngày theo giờ VN**; so sánh bằng `ExpiryDate.Value.Date.AddDays(1)` theo VN (hoặc lưu `ExpiryAtUtc` = cuối ngày VN quy đổi UTC).
- Gói logic vào `Coupon.IsValidAt(DateTime utcNow, TimeZoneInfo vn)`/helper dùng chung cho entity, Cart, Checkout, Dashboard query (Dashboard có thể query khoảng `ExpiryDate` đã quy đổi hoặc so sánh `> vnTodayStartUtc`).
- Validate `ExpiryDate` khi tạo/sửa (không ở quá khứ khi active).
- Test biên: `now = 2026-12-31T16:59Z` (23:59 VN 31/12) → còn hạn; `17:00Z` (00:00 VN 01/01) → hết hạn.

## Verification steps
1. Tạo coupon ExpiryDate = 31/12/2026, active.
2. Giả lập/đặt giờ hệ thống `2026-12-31T02:00Z` (09:00 VN) → Cart/Checkout phải chấp nhận mã.
3. `2026-12-31T16:59Z` (23:59 VN) → vẫn chấp nhận; `2026-12-31T17:00:01Z` (00:00 01/01 VN) → từ chối "hết hạn"; Dashboard `ActiveCoupons` giảm đúng mốc.

## Links
- Source rule: [[BR-ADMIN-05_coupon-expiry-semantics]], [[BR-ADMIN-04_coupon-admin-validation]]
- Related: [[ISSUE-ADMIN-007_analytics-date-boundary-server-tz]]
- Vault: [[01-System-Design-Map]] · [[00-Audit-Dashboard]]
- Resolved by: [[ISSUE-DB-012_local-datetime-vs-utc-comparison]]

> **Resolved by [[ISSUE-DB-012_local-datetime-vs-utc-comparison]]** — cùng fix `ca063d3` (batch wave 19): date-only coupon expiry normalize theo VN store timezone thành hết ngày VN inclusive (`StoreDateInputToEndUtc`), `Coupon.IsExpiredAt/IsValidAt/IsUsableAt` expression + Cart/Checkout/Dashboard/CouponsController/CSV dùng chung; xem `## Fix Verification` trong canonical.

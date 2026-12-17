---
id: ISSUE-ADMIN-016
type: issue
severity: Low
status: open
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

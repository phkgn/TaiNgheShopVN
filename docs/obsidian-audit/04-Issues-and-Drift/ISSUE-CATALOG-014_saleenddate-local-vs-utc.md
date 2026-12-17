---
id: ISSUE-CATALOG-014
type: issue
severity: Medium
status: open
source_files:
  - TaiNgheVN.Web/Views/Products/Edit.cshtml
  - TaiNgheVN.Web/Views/Products/Create.cshtml
  - TaiNgheVN.Web/Controllers/ProductsController.cs
  - TaiNgheVN.Core/Entities/Product.cs
  - TaiNgheVN.Infrastructure/Repositories/ProductRepository.cs
tags:
  - audit/catalog
  - timezone
  - pricing
---

# ISSUE-CATALOG-014 — `SaleEndDate` nhập local (`datetime-local`) nhưng lưu/so sánh như UTC → cửa sổ sale lệch múi giờ

## Summary
[Verified] Input Admin `SaleEndDate` dùng `<input type="datetime-local">`, giá trị bind thành `DateTime` `Kind=Unspecified` (giờ tường của trình duyệt, giả định giờ Việt Nam UTC+7). Controller gán thẳng vào entity và EF lưu vào SQLite dạng TEXT không chuyển đổi; mọi so sánh sale (`Product.IsOnSale`, `ProductRepository` predicates, `GetOnSaleAsync`, Admin filter) dùng `DateTime.UtcNow`/`DateTime.UtcNow` timestamp. Hệ quả: sale kết thúc muộn hơn 7 giờ so với giờ Admin nhập (khi server/browser ở UTC+7); hiển thị lại Edit dùng `asp-format` giờ UTC thô nên round-trip trông đúng nhưng logic lệch.

## Severity rationale
Medium: cửa sổ giảm giá sai lệch (sale còn hiệu lực ngoài dự kiến ~7h, hoặc hết sale sớm/muộn tùy múi giờ server), ảnh hưởng trực tiếp giá bán hiển thị và doanh thu chiến dịch; khó phát hiện vì Admin thấy đúng giờ mình nhập.

## Evidence
- [Verified] `TaiNgheVN.Web/Views/Products/Edit.cshtml` L112-116: `<input asp-for="SaleEndDate" asp-format="{0:yyyy-MM-ddTHH:mm}" type="datetime-local" ...>` — format trực tiếp giá trị `SaleEndDate` trong DB không convert UTC→local.
- [Verified] `TaiNgheVN.Web/Views/Products/Create.cshtml` L99-103: `<input asp-for="SaleEndDate" type="datetime-local">`; không có input chuyển múi giờ hay hidden offset.
- [Verified] `TaiNgheVN.Web/Controllers/ProductsController.cs` L347 `existing.SaleEndDate = product.SaleEndDate;` và Create (bind `product` trực tiếp qua `AddAsync` L232) — không `DateTime.SpecifyKind(..., Utc)`/`ToUniversalTime()`; không validate.
- [Verified] `TaiNgheVN.Core/Entities/Product.cs` L51-52: `IsOnSale => ... && (!SaleEndDate.HasValue || SaleEndDate > DateTime.UtcNow)`.
- [Verified] `TaiNgheVN.Infrastructure/Repositories/ProductRepository.cs` L100/L118 `var now = DateTime.UtcNow;` truyền vào predicates L26-72; Admin filter `Areas/Admin/Controllers/ProductsController.cs` L39/L42 dùng `DateTime.UtcNow`.
- [Verified] `Program.cs` L413-418 đặt culture `vi-VN` (không đổi DateTime kind); không có middleware/model binder chuyển đổi timezone cho `datetime-local` (grep toàn repo không có `TimeZoneInfo`/UTC conversion cho `SaleEndDate`) [Verified vắng mặt conversion].

## Expected vs Actual
- Expected: quy ước rõ ràng — hoặc lưu UTC và convert local↔UTC khi bind/render (`datetime-local` nhập giờ VN → trừ 7h khi lưu, cộng 7h khi hiển thị); hoặc lưu local và so sánh bằng giờ local nhất quán. Validate `SaleEndDate > now` nếu sale kết thúc trong tương lai.
- Actual: giờ nhập được lưu "như UTC" (thực chất là giờ địa phương); so sánh với UTC now → lệch bằng offset múi giờ địa phương (VN: +7h).

## Failure scenario & impact
1. Admin ở Việt Nam đặt sale kết thúc `31/12/2026 23:59` (mong đợi 23:59 giờ VN = 16:59 UTC).
2. Hệ thống lưu `2026-12-31 23:59` và so với `DateTime.UtcNow` → sale vẫn bật đến 23:59 UTC = `01/01/2027 06:59` giờ VN, tức kéo dài thêm 7 giờ ngoài khuyến mãi.
3. Ngược lại nếu server chạy UTC còn browser người dùng UTC+7, khi sửa lại product Admin thấy đúng giá trị cũ (không có chuyển đổi) nên không phát hiện; các báo cáo doanh thu sale theo ngày cũng lệch.

## Drift dimension
Edge cases/data integrity (timezone) + cross-layer UI (datetime-local) ↔ BE/DB.

## Recommended fix
- Chốt lưu UTC: tạo helper `DateTimeExtensions` chuyển local↔UTC cho múi giờ cấu hình (`Asia/Ho_Chi_Minh` hoặc `StoreOptions.TimeZone`); khi bind `SaleEndDate` từ form → `TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(value, Unspecified), tz)`; khi render Edit → convert ngược UTC→local và format `yyyy-MM-ddTHH:mm`.
- Hiển thị SaleEndDate cho khách (nếu có) cũng convert sang giờ địa phương/UTC ISO có `Z` như `ProductsController.RecentlyViewed` L608 đã làm cho JSON.
- Validate `SaleEndDate` phải > now (UTC) nếu muốn chặn sale đã hết ngay khi tạo.

## Verification steps
1. Tạo sản phẩm với SaleEndDate `2026-12-31T23:59` trên trình duyệt đặt `Asia/Ho_Chi_Minh`.
2. Kiểm tra DB (UTC): giá trị lưu phải tương ứng `2026-12-31 16:59Z` (hoặc theo timezone cấu hình), không phải 23:59.
3. Mở lại Edit: input hiển thị đúng `2026-12-31T23:59`; kiểm tra `Product.IsOnSale` tại thời điểm 17:00 UTC và 16:00 UTC cho kết quả như kỳ vọng.
4. Test: `GET /api/products`/`SearchAsync` sale window cùng thời điểm biên.

## Links
- Source rules: [[BR-CATALOG-01_display-price-sale]], [[BR-CATALOG-05_admin-product-write-validation]]
- Related: [[ISSUE-ORDER-007_order-date-utc-contract-api-csv]]
- Canonical duplicate cluster: [[ISSUE-DB-012_local-datetime-vs-utc-comparison]] (QA dedupe)
- [[00-Audit-Dashboard]]

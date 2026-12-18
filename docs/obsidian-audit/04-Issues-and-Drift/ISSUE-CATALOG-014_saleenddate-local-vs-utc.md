---
id: ISSUE-CATALOG-014
type: issue
severity: Medium
status: fixed
fixed_at: 2026-12-18
fixed_commit: ca063d3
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

## Fixed Upgrade (canonical DB-012 resolved — batch wave 19)
- **Status:** fixed · **fixed_at:** 2026-12-18 · **fixed_commit:** `ca063d3` · resolved by [[ISSUE-DB-012_local-datetime-vs-utc-comparison]] (prior partial phase `9d40a7b` / red `ae87024` giữ nguyên; xem `## Partial Fix Verification` phía trên).
- **Bằng chứng canonical DB-012:** red `a49b556`; prover-med-b PASS seq 801, critic-8 PASS seq 804; targeted `AuditFix_ISSUE_DB_012` 12/12, related 259/259, branch full 1132/1132; integrator batch wave 19 seq 837 HEAD `5cedb7b`: 1223/1223 passed (+103), 23 migrations coherent, has-pending EXIT 0, Web DB 11 applied + 12 pending deploy migrations.
- **Còn lại:** DB-012 đã cover toàn bộ cluster (coupon expiry/banner/CSV/API/seeder/review); alias này đóng cùng `ca063d3` (sub-minute ticks phần 9d40a7b + store TZ `ca063d3`).

## Partial Fix Verification (alias of DB-012 — partial)
- **Status:** partial (alias; canonical cluster [[ISSUE-DB-012_local-datetime-vs-utc-comparison]] vẫn open — không mark fixed).
- **Fix đã merge (batch wave 18):** `9d40a7b` (red `ae87024`, branch `fix/sale-end-tz`) — base đã có fix chính UTC conversion (CATALOG-001/ADMIN-007: views `FormatStoreLocalInput`, `StoreLocalToUtc`, predicates UTC); fix này chỉ xử lý residual sub-minute UTC tick loss trên minute-precision Edit/future validation: `ProductsController.NormalizeAndValidateSale` capture posted `SaleEndDate`/Kind trước `StoreLocalToUtc`; chỉ khi posted `Kind=Unspecified`, minute-aligned (`Ticks % TicksPerMinute == 0`), có `existing.SaleEndDate`, và UTC đã chuẩn hóa render cùng minute store-local với stored minute thì restore `storedSaleEnd.AsUtc()` (giữ sub-minute ticks, `saleEndDateChanged=false`); input khác phút / có giây / Kind Utc/Local / Create mới / null-clear → không restore.
- **Files:** `TaiNgheVN.Web/Controllers/ProductsController.cs`, `TaiNgheVN.Tests/AuditFix_ISSUE_CATALOG_014_Tests.cs` (mới). Không đổi view/entity/repository/migration/model/config.
- **Commands + raw result:** red `ae87024` rerun độc lập seq 787 → **2 failed / 9 passed** (Edit round-trip mất sub-minute ticks; expired sub-minute UTC end bị coi changed → future validation chặn edit không liên quan); targeted `AuditFix_ISSUE_CATALOG_014` → 11/11 pass; CATALOG/DB 224/224; branch full 1076/1076; integrator batch wave 18 seq 791 HEAD `d9229ad`: 1120/1120 passed (transient flake note), 23 migrations coherent, has-pending EXIT 0.
- **Gates:** prover-med-c PASS seq 783 · critic-8 PASS seq 787 · integrator-4 batch wave 18 PASS seq 791 · coordinator seq 792.
- **Còn lại (thuộc canonical DB-012 / cluster khác):** các phần khác của DB-012 (coupon expiry, CSV, các field thời gian khác) vẫn open → canonical cluster giữ open; file alias này không tính vào unique canonical fixed; residual: sub-minute ticks chỉ preserve cho minute-aligned input Kind Unspecified; explicit seconds/Kind Utc-Local vẫn normalize như cũ; test controller trực tiếp.

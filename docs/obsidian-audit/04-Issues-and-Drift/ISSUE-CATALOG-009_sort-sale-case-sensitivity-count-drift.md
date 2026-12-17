---
id: ISSUE-CATALOG-009
type: issue
severity: Medium
status: open
source_files:
  - TaiNgheVN.Infrastructure/Repositories/ProductRepository.cs
  - TaiNgheVN.Web/Controllers/Api/ProductsApiController.cs
  - TaiNgheVN.Web/Controllers/ProductsController.cs
  - TaiNgheVN.Web/Views/Products/Index.cshtml
tags:
  - audit/catalog
  - drift/filter-sort
  - pagination
---

# ISSUE-CATALOG-009 — `sort` "sale" phân biệt hoa/thường không nhất quán giữa `SearchAsync` và `CountAsync`/view

## Summary
[Verified] `ProductRepository.CountAsync` so sánh `sort` với `"sale"` bằng `OrdinalIgnoreCase` và áp dụng `WhereSaleApplicable`, nhưng `SearchAsync` lại dùng `switch (sort)` **case-sensitive** nên `"SALE"`/`"Sale"` rơi vào nhánh default (không lọc sale, sort `Id desc`). Trong khi đó `Products/Index.cshtml` dùng `string.Equals(..., "sale", OrdinalIgnoreCase)` → vẫn hiện tiêu đề "Ưu đãi đang giảm giá" và chip "Đang giảm giá". Kết quả: `TotalCount/TotalPages` (đếm có lọc sale) lệch với danh sách item (không lọc), cả ở storefront và API.

## Severity rationale
Medium: sai kết quả/lọc và phân trang khi client gửi `sort=SALE` (API mobile, URL người dùng gõ tay/link cũ); UI hiển thị heading sai; không gây crash/mất dữ liệu.

## Evidence
- [Verified] `TaiNgheVN.Infrastructure/Repositories/ProductRepository.cs` L103-111 `SearchAsync`: `query = sort switch { "price_asc" => ..., "sale" => WhereSaleApplicable(query, now).OrderByDescending(...), _ => query.OrderByDescending(p => p.Id) };` — `switch` pattern trên `string` là case-sensitive.
- [Verified] Cùng file L116-122 `CountAsync`: `if (string.Equals(sort, "sale", StringComparison.OrdinalIgnoreCase)) query = WhereSaleApplicable(query, ...)`.
- [Verified] `TaiNgheVN.Web/Controllers/Api/ProductsApiController.cs` L24-50 truyền thẳng `sort` vào `CountAsync` (L30) rồi `SearchAsync` (L33) và trả `total`, `totalPages`, `items`.
- [Verified] `TaiNgheVN.Web/Controllers/ProductsController.cs` L43-47 gọi `CountAsync` rồi `SearchAsync` với cùng `sort`; `Index.cshtml` L13 `isSaleTab = string.Equals(Model.Sort, "sale", StringComparison.OrdinalIgnoreCase)` và L94-99 chip sale.
- [Verified] Các giá trị sort khác (`price_asc`, `price_desc`, `name`, `newest`) chỉ được FE gửi lowercase (`Index.cshtml` L179-183, L203-208); nên lỗi biểu hiện với biến thể chữ hoa của `sale`.

## Expected vs Actual
- Expected: chuẩn hóa `sort` (chữ thường + whitelist) tại biên vào (controller hoặc repository) để `SearchAsync`, `CountAsync`, heading/chip dùng cùng một semantics; `sort=SALE` cho kết quả giống `sort=sale` hoặc bị bỏ qua nhất quán.
- Actual: `sort=sale` → lọc sale đúng; `sort=SALE` → `TotalCount` = số sản phẩm sale, nhưng `items` = tất cả sản phẩm (mặc định Id desc), heading vẫn "Đang giảm giá", số trang/total lệch số item.

## Failure scenario & impact
1. Client gọi `GET /api/products?sort=SALE&pageSize=12` → giả sử 40 sản phẩm sale trong tổng 120: `total=40, totalPages=4` nhưng `items` là 12 sản phẩm mới nhất không lọc sale → client phân trang 4 trang trên tập 120, hiển thị sản phẩm không giảm giá dưới lọc "Đang giảm giá".
2. Storefront `/Products?sort=SALE` → heading "Ưu đãi đang giảm giá", chip "Đang giảm giá", count 40, grid 12 sản phẩm bất kỳ, các trang tiếp lệch.
3. AJAX filter (`Index.cshtml` L561-575, `site.js` sort) thường gửi `sort` lowercase nên lỗi ẩn với luồng UI chuẩn; vẫn xảy ra với URL/link/tích hợp ngoài.

## Drift dimension
Cross-layer contract/validation drift (sort normalization) + business logic consistency (filter vs count vs sort) + pagination integrity.

## Recommended fix
- Chuẩn hóa `sort` ở một chỗ (ví dụ `ProductRepository.NormalizeSort(sort)` lowercase + whitelist) và dùng chung cho `SearchAsync` và `CountAsync`; nếu sort không hợp lệ → mặc định `Id desc` ở cả hai và view không coi là `isSaleTab`.
- Thêm hằng số/kiểu enum sort dùng chung Web/Infrastructure.

## Verification steps
1. Gọi `GET /api/products?sort=SALE` và `?sort=sale` → cùng `total`, `totalPages`, tập `items` (theo Id) và mọi item thỏa `isOnSale`.
2. Gọi `/Products?sort=SALE` → heading/chip chỉ hiện "Đang giảm giá" khi filter sale thực sự áp dụng cho items; `TotalCount` khớp số item qua các trang.
3. Unit test `SearchAsync("SALE")` vs `CountAsync("SALE")` cùng tập.

## Links
- Source rules: [[BR-CATALOG-03_catalog-search-filter-pagination]]
- Related: [[ISSUE-CATALOG-002_fixed-variant-sale-ignored-vs-admin-filter]]
- [[00-Audit-Dashboard]]

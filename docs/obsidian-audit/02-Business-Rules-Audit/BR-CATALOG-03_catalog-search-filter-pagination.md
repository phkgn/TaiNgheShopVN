---
id: BR-CATALOG-03
type: business-rule
severity: Medium
status: audited
source_files:
  - TaiNgheVN.Infrastructure/Repositories/ProductRepository.cs
  - TaiNgheVN.Web/Controllers/ProductsController.cs
  - TaiNgheVN.Web/Controllers/Api/ProductsApiController.cs
  - TaiNgheVN.Web/Views/Products/Index.cshtml
  - TaiNgheVN.Web/Areas/Admin/Controllers/ProductsController.cs
  - TaiNgheVN.Core/Interfaces/IProductRepository.cs
tags:
  - audit/catalog
  - discovery/search
---

# BR-CATALOG-03 — Tìm kiếm, lọc, sắp xếp, phân trang danh mục

## Rule statement
- Cùng một bộ filter (`keyword`, `category`, `minPrice`, `maxPrice`, `brand`, `sort`) phải cho cùng tập kết quả giữa trang `/Products`, `GET /api/products` và phép đếm phân trang (`CountAsync`).
- `keyword` khớp `Name` hoặc `Brand` (case-insensitive); brand lọc exact; price range lọc theo **DisplayPrice** (variant-aware, sale-aware).
- Sort hỗ trợ: `price_asc`, `price_desc`, `name`, `newest`, `sale`; mặc định theo `Id` desc.
- Storefront `pageSize` chỉ nhận 9/18/27/0 ("Tất cả"); API clamp 1..50; page được clamp về `[1, totalPages]`.

## Source of truth
`ProductRepository.cs`: `ApplyCommonFilters` L74-95, `SearchAsync` L97-114, `CountAsync` L116-122; `ProductsController.Index` L34-47; `ProductsApiController.List` L23-50; UI form `Views/Products/Index.cshtml` L105-195.

## Cross-layer matrix [UI | FE | API | BE | DB]

| Layer | Evidence | Verdict |
| :--- | :--- | :--- |
| UI | `Products/Index.cshtml` L105-185 filter form + sort options (`price_asc/price_desc/name/newest/sale`); L139-165 price ranges | Khớp |
| FE | `Index.cshtml` L322-606 AJAX submit (600ms debounce keyword, pushState, page/pageSize); sort pill sets `sort` của form | Khớp; `isSaleTab` dùng `OrdinalIgnoreCase` (L13) |
| API | `ProductsApiController.cs` L24-50; trả `total/page/totalPages/hasNext/items` | Drift với `sort` sai hoa/thường → [[ISSUE-CATALOG-009_sort-sale-case-sensitivity-count-drift]] |
| BE | `ProductRepository.cs` L26-72 predicate giá display; L103-110 sort switch **case-sensitive**; L119 `CountAsync` so sánh `"sale"` **OrdinalIgnoreCase** | **Lệch nhau** → [[ISSUE-CATALOG-009_sort-sale-case-sensitivity-count-drift]] |
| DB | `AppDbContext.cs` L56-78: index `CategoryId` (L715 snapshot); không index `Brand`, `Name`, `SalePrice`, `SaleEndDate` | Hiệu năng full scan; không gây sai kết quả |

## Consistency verdict
- Với sort chuẩn (`"sale"` lowercase): filter, count, sort khớp nhau giữa Web và API.
- Với `sort=SALE` (hoặc biến thể chữ hoa): `CountAsync` lọc sale nhưng `SearchAsync` không lọc + sort default; UI vẫn hiện tiêu đề "Ưu đãi đang giảm giá" (`isSaleTab` OrdinalIgnoreCase) → count/heading vs items lệch (xem issue 009).
- `category`, `brand`, `minPrice/maxPrice` không validate; giá trị vô hạn/không tồn tại chỉ trả rỗng (chấp nhận được).
- `pageSize` whitelist Web hợp lệ; API clamp; page clamp hai bên đều xử lý `total=0`.

## Gaps / edge cases
- Sort `"sale"` (lowercase) đúng: `WhereSaleApplicable` (L69-72) khớp `DisplayIsOnSale`; nhưng Admin filter "sale" (`Areas/Admin/Controllers/ProductsController.cs` L42) không áp dụng điều kiện variant → [[ISSUE-CATALOG-002_fixed-variant-sale-ignored-vs-admin-filter]].
- Price range inclusive hai đầu: "1–3 triệu" và "3–6 triệu" (L143-148) cùng chứa sản phẩm đúng 3.000.000₫; tương tự boundary 6tr/1tr (mức UI cosmetic [Verified]).
- `keyword` search không tìm trong `Description`/`TechSpecsJson` (trong khi semantic suggest có) — chủ đích theo placeholder UI "Tên tai nghe, hãng…"; ghi nhận là giới hạn scope.
- Sort `"sale"`: `OrderByDescending(p => p.SaleEndDate)` đẩy sale vĩnh viễn (null) xuống cuối trên SQLite [Unverified thứ tự NULL cụ thể giữa providers].
- API List không trả `variants[]`; client muốn chọn biến thể phải gọi `GET /api/products/{id}`.
- Admin search/filter (`Areas/Admin/Controllers/ProductsController.cs` L16-67) là implementation riêng, không dùng chung `ApplyCommonFilters` → SSOT filter bị chia đôi.

## Linked issues
- [[ISSUE-CATALOG-009_sort-sale-case-sensitivity-count-drift]]
- [[ISSUE-CATALOG-002_fixed-variant-sale-ignored-vs-admin-filter]]
- [[ISSUE-CATALOG-008_live-search-min-length-drift]]

## Evidence
- [[00-Audit-Dashboard]] · [[01-System-Design-Map]]

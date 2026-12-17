---
id: BR-CATALOG-01
type: business-rule
severity: High
status: audited
source_files:
  - TaiNgheVN.Core/Entities/Product.cs
  - TaiNgheVN.Core/Entities/ProductVariant.cs
  - TaiNgheVN.Infrastructure/Repositories/ProductRepository.cs
  - TaiNgheVN.Web/Controllers/ProductsController.cs
  - TaiNgheVN.Web/Controllers/CartController.cs
  - TaiNgheVN.Web/Views/Products/Details.cshtml
  - TaiNgheVN.Web/Views/Products/Edit.cshtml
  - TaiNgheVN.Web/Views/Products/Create.cshtml
  - TaiNgheVN.Web/Areas/Admin/Controllers/ProductsController.cs
  - TaiNgheVN.Web/Program.cs
  - TaiNgheVN.Infrastructure/Data/ExtendedCatalogSeed.cs
tags:
  - audit/catalog
  - pricing/display
---

# BR-CATALOG-01 — Giá hiển thị & điều kiện sale

## Rule statement
- Giá hiện tại của product không-variant: `CurrentPrice = IsOnSale ? SalePrice : Price`; `IsOnSale` yêu cầu `SalePrice < Price` và `SaleEndDate` chưa qua (hoặc null). `Price > 0` ([Range(1, long.MaxValue)]).
- Product có variant: giá hiển thị là `min(EffectiveVariantPrice)`; variant `base` theo `CurrentPrice`, `extra` = `CurrentPrice + ExtraPrice`, `fixed` dùng `Price` riêng và **không** hưởng sale sản phẩm.
- Chỉ quảng cáo sale khi sale thực sự áp dụng cho giá người mua trả (`DisplayIsOnSale`), tránh "-x%" ảo với variant fixed-only.
- Sale window so sánh bằng UTC.

## Source of truth
`TaiNgheVN.Core/Entities/Product.cs`: `CurrentPrice` L48, `IsOnSale` L51-52, `EffectiveVariantPrice` L63-68, `DisplayPrice` L89, `DisplayIsOnSale` L96, `DisplayDiscountPercentage` L99, `DisplayOriginalPrice` L102-117. Variant: `ProductVariant.EffectivePrice` L50-55. Query mirror: `ProductRepository` L26-72 (`WhereDisplayPriceAtLeast/AtMost/OrderByDisplayPrice/WhereSaleApplicable`).

## Cross-layer matrix [UI | FE | API | BE | DB]

| Layer | Evidence | Verdict |
| :--- | :--- | :--- |
| UI | `_ProductCard.cshtml` L79-82, L144-169 (min/max variant price, `DisplayOriginalPrice`); `Details.cshtml` L201-215; Admin `Products/Index.cshtml` L114-121 | Variant-aware; nhưng badge Details không cập nhật khi đổi variant → [[ISSUE-CATALOG-007_sale-badge-stale-on-variant-switch]] |
| FE | `Details.cshtml` L608-714: `/Products/Variants/{id}` trả `price`, JS chỉ cập nhật `#displayPrice` | Drift sale badge/old price → [[ISSUE-CATALOG-007_sale-badge-stale-on-variant-switch]] |
| API | `ProductsApiController.cs` L44-47, L66-68 trả `displayPrice/displayOriginalPrice/isOnSale/discountPercentage`; `ProductsController.cs` L548-555 SearchSuggest | Khớp entity |
| BE | `ProductRepository.cs` L103-110 sort `price_asc/desc`, L69-72 `WhereSaleApplicable`; `CartController.ResolvePriceAsync` L166-178 dùng `CurrentPrice`/variant price | Khớp công thức; **nhưng** không validate `SalePrice` khi ghi → [[ISSUE-CATALOG-001_sale-price-and-enddate-write-validation]]; seed fixed-variant + SalePrice → [[ISSUE-CATALOG-002_fixed-variant-sale-ignored-vs-admin-filter]] |
| DB | `AppDbContext.cs` L56-72 (không có CHECK/constraint cho `SalePrice`); seed L345, L407-413 | Không ràng buộc `0 < SalePrice < Price`; seed không có sale; nhưng `Program.cs` L1018-1022 seed fixed + SalePrice → [[ISSUE-CATALOG-002_fixed-variant-sale-ignored-vs-admin-filter]] |

## Consistency verdict
Công thức hiển thị/tính giá phía đọc (entity + LINQ predicates + API + card) **khớp nhau** cho variant `base/extra/fixed`. Tuy nhiên:
1. Ghi dữ liệu sale không được validate phía server (High).
2. Chính sách "fixed variant bỏ qua sale" bị mâu thuẫn với seed và bộ lọc Admin "Đang giảm giá" (High).
3. `SaleEndDate` không có quy ước timezone (local vs UTC) (Medium).

## Gaps / edge cases
- `SalePrice = 0` vẫn thỏa `SalePrice < Price` → giá 0; `SalePrice < 0` → giá âm chảy vào giỏ/đơn (xem [[ISSUE-CATALOG-001_sale-price-and-enddate-write-validation]]).
- `SaleEndDate` bind từ `datetime-local` (Unspecified) nhưng so với `DateTime.UtcNow` → lệch múi giờ ([[ISSUE-CATALOG-014_saleenddate-local-vs-utc]]).
- Discount % = `Math.Round((1 - Sale/Price)*100)`; UI discount helper (`Create.cshtml` L155-177) làm tròn giá sale về bội số 1k/10k rồi server tính lại % từ giá đã làm tròn → % Admin thấy có thể khác % thực (chấp nhận được về nghiệp vụ, nhưng không lưu %).
- Variant `fixed` + product sale: `IsOnSale == true` nhưng `DisplayIsOnSale == false`; các nơi chỉ kiểm tra `IsOnSale` (vd Admin filter) sẽ sai.

## Linked issues
- [[ISSUE-CATALOG-001_sale-price-and-enddate-write-validation]]
- [[ISSUE-CATALOG-002_fixed-variant-sale-ignored-vs-admin-filter]]
- [[ISSUE-CATALOG-007_sale-badge-stale-on-variant-switch]]
- [[ISSUE-CATALOG-014_saleenddate-local-vs-utc]]

## Evidence
- Tests khóa hành vi fixed-only: `TaiNgheVN.Tests/Phase2FixTests.cs` L115-126.
- Dashboard [[00-Audit-Dashboard]] · Architecture [[01-System-Design-Map]].

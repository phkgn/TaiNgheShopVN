---
id: BR-CATALOG-02
type: business-rule
severity: Medium
status: audited
source_files:
  - TaiNgheVN.Core/Entities/Product.cs
  - TaiNgheVN.Web/Services/StockService.cs
  - TaiNgheVN.Infrastructure/Repositories/ProductRepository.cs
  - TaiNgheVN.Web/Controllers/ProductsController.cs
  - TaiNgheVN.Web/Controllers/Api/ProductsApiController.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/ProductsController.cs
  - TaiNgheVN.Web/Controllers/HomeController.cs
  - TaiNgheVN.Infrastructure/Data/AppDbContext.cs
  - TaiNgheVN.Web/Views/Shared/_ProductCard.cshtml
tags:
  - audit/catalog
  - inventory/display
---

# BR-CATALOG-02 — Tồn kho & hiển thị tình trạng còn hàng

## Rule statement
- Sản phẩm có variant: tồn kho hiển thị = `TotalVariantStock` (tổng `ProductVariant.Stock`); không có variant: `Product.Stock`.
- `Product.Stock` phải là invariant dẫn xuất `= sum(Variants.Stock)` khi có variant (StockService/Admin Edit đồng bộ).
- "Còn hàng / Hết hàng" phải nhất quán giữa card, Details, QuickView, Compare, API, SearchSuggest, Admin filter.
- Ngưỡng UI: >10 "Còn hàng", 1..10 "Chỉ còn/ Sắp hết", ≤0 "Hết hàng"; Admin filter `low` dùng ≤5.

## Source of truth
`Product.cs` `TotalVariantStock` L84; đồng bộ ghi: `StockService.cs` L84, L118, L147, L181, L205, L239; Admin Edit `ProductsController.cs` L440-445; seed `Program.cs` L1025-1026.

## Cross-layer matrix [UI | FE | API | BE | DB]

| Layer | Evidence | Verdict |
| :--- | :--- | :--- |
| UI | `_ProductCard.cshtml` L14 `cardStock`; `Details.cshtml` L49 `displayStock`; `_QuickView.cshtml` L7; `Compare/Index.cshtml` L128, L222 | Variant-aware |
| FE | `Details.cshtml` L687-698 cập nhật badge theo `match.stock`; `_QuickView`/Compare không JS | Khớp |
| API | `ProductsApiController.cs` L68 trả `p.Stock` (không phải `TotalVariantStock`); `ProductsController.SearchSuggest` L558 trả `TotalVariantStock` khi có variant | **Drift** → [[ISSUE-CATALOG-003_product-stock-vs-variant-stock-invariant]] |
| BE | `ProductRepository.GetInStockAsync` L18 lọc `p.Stock > 0`; `HomeController.cs` L47 đếm theo `p.Stock > 0`; Admin filter `low/out` L43-44 dùng `p.Stock` | Phụ thuộc invariant `Product.Stock` |
| DB | `AppDbContext.cs` L345 seed Product 1 `Stock=25` vs variants L407-408 tổng 35; không có CHECK/trigger đồng bộ | **Vi phạm invariant ngay sau seed** → [[ISSUE-CATALOG-003_product-stock-vs-variant-stock-invariant]] |

## Consistency verdict
Logic hiển thị đọc variant-aware ở hầu hết Storefront; nhưng invariant `Product.Stock == sum(variants)` không được DB đảm bảo và đang bị seed vi phạm (Product 1: 25 vs 35). Các nơi đọc trực tiếp `Product.Stock` (API Details, SuggestItem, Admin filter low/out, Home category counts, `GetInStockAsync`) sẽ lệch so với card/Details/SearchSuggest cho cùng sản phẩm cho đến khi StockService/Edit chạm vào sản phẩm đó.

## Gaps / edge cases
- Seed lệch: `AppDbContext.cs` L345 (25) vs L407-408 (25+10=35); các seed khác khớp (L356/40, L367/30, L377/15, L388/50, L399/20).
- `ProductsApiController.Suggest` trả `x.Stock` = `p.Stock`; `searchSuggest` trả `TotalVariantStock` → FE merge 2 nguồn có thể thấy 2 số tồn khác nhau.
- `Cards` cho sản phẩm hết hàng: `_ProductCard` vẫn hiển thị giá và không nút mua; Details variant selector chọn default variant in-stock.
- `GetRelatedAsync` L127 lọc `p.Stock > 0` và `GetOnSaleAsync` L143 lọc `p.Stock > 0`: dựa vào invariant.
- Tồn kho không có CHECK constraint (`Stock >= 0`, `ProductVariant.Stock >= 0`) trong `AppDbContext.cs`; chỉ có validation entity khi ghi qua MVC, StockService là đường ghi chính.

## Linked issues
- [[ISSUE-CATALOG-003_product-stock-vs-variant-stock-invariant]]
- [[ISSUE-CATALOG-012_related-wishlist-card-missing-includes]]

## Evidence
- [[01-System-Design-Map]] · [[00-Audit-Dashboard]]

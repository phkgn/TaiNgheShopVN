---
id: ISSUE-CATALOG-003
type: issue
severity: Medium
status: fixed
fixed_at: 2026-12-17
fixed_commit: a7717b1
source_files:
  - TaiNgheVN.Infrastructure/Data/AppDbContext.cs
  - TaiNgheVN.Web/Controllers/Api/ProductsApiController.cs
  - TaiNgheVN.Web/Controllers/ProductsController.cs
  - TaiNgheVN.Web/Services/SemanticSuggestService.cs
  - TaiNgheVN.Web/Services/StockService.cs
  - TaiNgheVN.Infrastructure/Repositories/ProductRepository.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/ProductsController.cs
  - TaiNgheVN.Web/Controllers/HomeController.cs
tags:
  - audit/catalog
  - data-integrity
  - drift/contract
---

# ISSUE-CATALOG-003 — Invariant `Product.Stock == sum(Variant.Stock)` bị seed vi phạm; API/Suggest trả tồn kho khác card/Details

## Summary
[Verified] Seed gốc tạo Product 1 (`Sony WH-1000XM5`) `Stock = 25` trong khi 2 variant có tổng `25 + 10 = 35`. DB không có ràng buộc/trigger đồng bộ; `StockService` chỉ đồng bộ khi có mutation. Đồng thời các consumer đọc nguồn khác nhau: card/Details/SearchSuggest dùng `TotalVariantStock`, còn `GET /api/products/{id}`, `SuggestItem.Stock`, Admin filter `low/out`, `GetInStockAsync`, Home category counts dùng `Product.Stock`.

## Severity rationale
Medium: hiển thị tồn kho sai lệch giữa các màn hình/API cho cùng sản phẩm (25 vs 35), có thể khiến Admin filter "Sắp hết/Hết hàng" hoặc API mobile báo sai tồn kho cho tới khi sản phẩm bị cập nhật stock lần đầu. Chưa gây mất dữ liệu đơn hàng ngay vì checkout dùng variant.Stock, nhưng là drift dễ lan rộng.

## Evidence
- [Verified] `TaiNgheVN.Infrastructure/Data/AppDbContext.cs` L345 `Stock = 25` cho Product Id 1; L407-408 variant Id 1 `Stock=25`, Id 2 `Stock=10` → tổng 35. Các product khác khớp (L356/L367/L377/L388/L399 với L409-418).
- [Verified] `TaiNgheVN.Infrastructure/Data/AppDbContext.cs` L56-78 không có CHECK/trigger; `StockService.cs` L84/L118/L147/L181/L205/L239 đồng bộ khi ghi qua service; `ProductsController.cs` L440-445 đồng bộ khi Admin Edit có variant.
- [Verified] `TaiNgheVN.Web/Controllers/Api/ProductsApiController.cs` L63-72 (`Details`) trả `p.Stock` (L68) trong khi `displayPrice` tính từ variants; `SemanticSuggestService.cs` L56 `new SuggestItem(..., d.P.Stock, ...)`.
- [Verified] Đối chứng: `ProductsController.SearchSuggest` L558 `stock = p.Variants != null && p.Variants.Any() ? p.TotalVariantStock : p.Stock`; `_ProductCard.cshtml` L14; `Details.cshtml` L49; `_QuickView.cshtml` L7; `Compare/Index.cshtml` L128/L222.
- [Verified] Các nơi đọc `p.Stock` cho logic: `ProductRepository.GetInStockAsync` L18; `ProductRepository.GetRelatedAsync` L127; `ProductRepository.GetOnSaleAsync` L143; `Areas/Admin/Controllers/ProductsController.cs` L43-44 (`low`/`out`); `HomeController.cs` L47.
- [Verified] `Program.cs` L1025-1026 chỉ đồng bộ stock cho seed mở rộng, không sửa seed gốc Product 1.

## Expected vs Actual
- Expected: một nguồn tồn kho duy nhất, invariant được đảm bảo (seed đúng hoặc DB/trigger/service enforce); mọi API trả cùng giá trị `TotalVariantStock` khi có variant.
- Actual: Product 1: card/Details/SearchSuggest = 35, API Details/SuggestItem/Admin filter = 25. Product 1 Admin filter `low` dùng 25 (không bắt được trường hợp tổng variant ≤5 nếu Product.Stock lệch).

## Failure scenario & impact
1. Sau seed mới, `GET /api/products/1` trả `stock: 25`, trong khi `GET /Products/SearchSuggest?q=sony` trả `stock: 35` (FE live search merge 2 nguồn thấy mâu thuẫn).
2. Admin dùng filter "Hết hàng"/"Sắp hết" dựa `p.Stock` → bỏ sót/không nhất quán với cột tồn kho Admin (cột hiển thị `TotalVariantStock`, `Areas/Admin/Views/Products/Index.cshtml` L85).
3. `GetInStockAsync`/`GetOnSaleAsync`/related filter `p.Stock > 0` có thể sai nếu Product.Stock bị stale 0 trong khi variant còn hàng.

## Drift dimension
Data integrity / invariant drift + API vs UI contract drift.

## Recommended fix
- Sửa seed Product 1 `Stock = 35` (hoặc suy ra từ variants), thêm migration/data fix idempotent khi startup.
- Chuẩn hóa API/Suggest trả `variants.Any() ? TotalVariantStock : Stock` (hoặc thêm `productStock` + `totalStock` tách bạch).
- Cân nhắc bỏ hẳn đọc `Product.Stock` khi có variant: dùng helper/query chuẩn (EF predicate `p.Variants.Any() ? p.Variants.Sum(v => v.Stock) : p.Stock`) cho filter Admin/Home/repository.

## Verification steps
1. Sau startup/seed: `SELECT Id, Stock, (SELECT SUM(Stock) FROM ProductVariants WHERE ProductId=Products.Id) FROM Products WHERE EXISTS(...)` → các dòng phải bằng nhau.
2. Gọi `/api/products/1`, `/Products/SearchSuggest?q=sony`, trang Details → cùng stock.
3. Admin filter `low`/`out` trên sản phẩm variant có tổng stock ≤5/0 → khớp.

## Links
- Source rules: [[BR-CATALOG-02_stock-availability]], [[BR-CATALOG-04_semantic-suggest-live-search]], [[BR-CATALOG-06_wishlist-compare-ownership]]
- Canonical duplicate cluster: [[ISSUE-DB-002_stock-dual-source-of-truth-drift]] (QA dedupe)
- [[00-Audit-Dashboard]]

> **Resolved by [[ISSUE-DB-002_stock-dual-source-of-truth-drift]]** — cùng fix `a7717b1` (wave 7D): read paths (API/Home/Products/Catalog filters/SemanticSuggest) dùng `EffectiveStock` expression CASE/EXISTS + reconciliation migration `20261217165028_ReconcileStockSsot`; xem `## Fix Verification` trong canonical.

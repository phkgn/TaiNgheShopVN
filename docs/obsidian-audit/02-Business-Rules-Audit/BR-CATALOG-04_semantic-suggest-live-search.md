---
id: BR-CATALOG-04
type: business-rule
severity: Medium
status: audited
source_files:
  - TaiNgheVN.Web/Services/SemanticSuggestService.cs
  - TaiNgheVN.Web/Services/VietnameseText.cs
  - TaiNgheVN.Web/Controllers/SuggestController.cs
  - TaiNgheVN.Web/Controllers/Api/ProductsApiController.cs
  - TaiNgheVN.Web/Controllers/ProductsController.cs
  - TaiNgheVN.Web/wwwroot/js/site.js
tags:
  - audit/catalog
  - discovery/suggest
---

# BR-CATALOG-04 — Live search & gợi ý ngữ nghĩa (Suggest)

## Rule statement
- `/Products/SearchSuggest?q=&limit=` (SQL) và `/api/suggest?q=&limit=` (semantic TF-IDF) phục vụ live-search; limit hợp lệ 1..12 (semantic) / 1..20 (SQL, fallback 8).
- Semantic: chuẩn hóa tiếng Việt bỏ dấu, synonym expand, trọng số `Name^3 + Brand^2 + Desc + Specs`, lọc theo khoảng giá parse từ câu TV; ưu tiên hàng còn; cache 10 phút.
- Query `< 2` ký tự trả rỗng (cả 2 API).
- Response item phải đủ trường FE dùng: `name`, `priceFormatted`, `originalPriceFormatted`, `url`, `imageUrl`.

## Source of truth
`SemanticSuggestService.cs` L17-61; `VietnameseText.cs` L10-73; `SuggestController.cs` L13-30; `ProductsController.SearchSuggest` L530-563; `ProductsApiController.Suggest` L76-90; FE `site.js` L249-407.

## Cross-layer matrix [UI | FE | API | BE | DB]

| Layer | Evidence | Verdict |
| :--- | :--- | :--- |
| UI | `Views/Shared/_Layout.cshtml` live search box; dropdown hiển thị `priceFormatted` + optional `<s>originalPriceFormatted</s>` | — |
| FE | `site.js` L276/L301 trigger từ 1 ký tự; L312-313 gọi 2 API song song limit=6; L317-334 merge + render `p.name`, `p.priceFormatted`, `p.originalPriceFormatted`, `p.url`, `p.imageUrl` | Min length lệch BE → [[ISSUE-CATALOG-008_live-search-min-length-drift]]; semantic items thiếu `originalPriceFormatted` (L328-333 không gạch giá) |
| API | `SuggestController.cs` L16-27 trả `originalPriceFormatted`; `ProductsApiController.Suggest` L80-89 **không** trả `originalPriceFormatted`, trả thêm `score` | 2 endpoint suggest schema không đồng nhất (Low) |
| BE | `SemanticSuggestService.cs` L20 `<2` return rỗng; L21 cacheKey thiếu limit; L28 `Take(500)` không OrderBy; L33-37 HashSet triệt tiêu trọng số; L54 dùng `d.P.Stock` | 3 defect: [[ISSUE-CATALOG-004_semantic-suggest-cache-key-missing-limit]], [[ISSUE-CATALOG-005_semantic-suggest-token-weight-collapsed]], [[ISSUE-CATALOG-006_semantic-suggest-take500-unordered]] |
| DB | `SemanticSuggestService.cs` L28 load `Products.Include(Variants)` + toàn bộ Description/TechSpecs vào RAM (không AsNoTracking, không projection) | Không sai dữ liệu; chi phí cache-miss lớn; cache key/limit/staleness → [[ISSUE-CATALOG-016_suggest-cache-stale-after-admin-edit]] |

## Consistency verdict
Đường SQL (SearchSuggest) và semantic có contract hơi khác nhau và FE merge chấp nhận sự khác biệt. Semantic service có 3 lỗi đã xác nhận: cache key không gồm `limit` (Medium), trọng số Name^3/Brand^2 bị `HashSet` gộp mất (Medium), và tập ứng viên `Take(500)` không sắp xếp (Low). Ngoài ra không có invalidation cache khi Admin sửa/xóa sản phẩm (Low).

## Gaps / edge cases
- 1 ký tự: FE gửi request nhưng BE trả rỗng → hiển thị "Không tìm thấy" gây hiểu nhầm ([[ISSUE-CATALOG-008_live-search-min-length-drift]]).
- `SuggestItem.Stock` dùng `p.Stock`, trong khi card dùng `TotalVariantStock`; `SuggestItem.Price` = `DisplayPrice` (variant-aware) — tồn kho lệch khi seed lệch ([[ISSUE-CATALOG-003_product-stock-vs-variant-stock-invariant]]).
- Semantic trả cả sản phẩm hết hàng (chỉ giảm score ×0.3, L54), trong khi SearchSuggest trả cả hết hàng — nhất quán; không lọc `Stock > 0`.
- `ParsePriceRange` mặc định đơn vị "tr" cho số không có đơn vị (`VietnameseText.cs` L36-44): "2-5" hiểu là 2–5 triệu [Verified code; hành vi có thể chủ đích].
- Cache key semantic không phân biệt `limit`; SearchSuggest key có `limit` (L538) — đúng.
- Không rate-limit riêng cho suggest; chỉ global 200 req/min/IP (`Program.cs` L77-86); cache key theo q tùy ý (unbounded entries) [Unverified impact].
- `IMemoryCache` semantic 10 phút, SearchSuggest 2 phút; không invalidate khi ghi Admin → stale/tồn tại link sản phẩm đã xóa.

## Linked issues
- [[ISSUE-CATALOG-004_semantic-suggest-cache-key-missing-limit]]
- [[ISSUE-CATALOG-005_semantic-suggest-token-weight-collapsed]]
- [[ISSUE-CATALOG-006_semantic-suggest-take500-unordered]]
- [[ISSUE-CATALOG-008_live-search-min-length-drift]]
- [[ISSUE-CATALOG-016_suggest-cache-stale-after-admin-edit]]
- [[ISSUE-CATALOG-003_product-stock-vs-variant-stock-invariant]]

## Evidence
- [[00-Audit-Dashboard]] · [[01-System-Design-Map]]

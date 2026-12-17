---
id: ISSUE-CATALOG-004
type: issue
severity: Medium
status: open
source_files:
  - TaiNgheVN.Web/Services/SemanticSuggestService.cs
  - TaiNgheVN.Web/Controllers/SuggestController.cs
  - TaiNgheVN.Web/Controllers/Api/ProductsApiController.cs
  - TaiNgheVN.Web/wwwroot/js/site.js
tags:
  - audit/catalog
  - cache
  - drift/contract
---

# ISSUE-CATALOG-004 — Cache key semantic suggest thiếu `limit` → request đầu tiên làm nghẽn kết quả 10 phút

## Summary
[Verified] `SemanticSuggestService.SuggestAsync` dùng `cacheKey = "suggest:" + VietnameseText.Normalize(q)` (L21) nhưng cache giá trị `top = result...Take(limit)` (L58-59). Cùng một query, `limit` của request đầu tiên quyết định kích thước danh sách trả về cho mọi request sau trong 10 phút.

## Severity rationale
Medium: lỗi chức năng trực tiếp trên live search/semantic suggest (`/api/suggest`, `/api/products/suggest`), dễ tái hiện, kết quả suggestion thiếu bất thường; không gây mất dữ liệu.

## Evidence
- [Verified] `TaiNgheVN.Web/Services/SemanticSuggestService.cs` L21-22:
  `var cacheKey = "suggest:" + VietnameseText.Normalize(q);`
  `if (_cache.TryGetValue(cacheKey, out List<SuggestItem>? cached) ...) return cached;`
- [Verified] Cùng file L58-59: `var top = result.OrderByDescending(x => x.Score).Take(limit).ToList(); _cache.Set(cacheKey, top, TimeSpan.FromMinutes(10));`
- [Verified] Endpoint clamp limit khác nhau/không cố định: `SuggestController.cs` L16 và `ProductsApiController.cs` L79 `Math.Clamp(limit, 1, 12)`; FE `site.js` L313 gọi `limit=6`.
- [Verified] Đối chứng đúng: `ProductsController.SearchSuggest` L538 dùng `cacheKey = $"suggest:{keyword}:{limit}"`.
- [Verified] Cache là `IMemoryCache` singleton (`Program.cs` L210/L232), scoped service dùng chung cache.

## Expected vs Actual
- Expected: kết quả cache phục vụ đúng `limit` yêu cầu (hoặc cache toàn bộ danh sách tối đa rồi cắt `Take(limit)` sau khi đọc cache); key phải gồm `limit`.
- Actual: request đầu tiên `q=sony&limit=1` cache 1 item; mọi request `q=sony&limit=6/12` sau đó trả 1 item.

## Failure scenario & impact
1. Bot/script/client gọi `/api/suggest?q=sony&limit=1` (hoặc autocomplete nội bộ limit nhỏ) trước.
2. Trong 10 phút tiếp theo, mọi user gõ "sony" trên live search (`limit=6`) chỉ nhận 1 gợi ý semantic; phần semantic merge ở `site.js` L317-321 bị thiếu dù catalog còn nhiều kết quả khớp.
3. Cache toàn cục → ảnh hưởng mọi người dùng cho tới khi hết TTL; không có invalidation.

## Drift dimension
State sync/cache contract + API response contract.

## Recommended fix
- Đưa `limit` vào cache key: `cacheKey = $"suggest:{VietnameseText.Normalize(q)}:{limit}"`, hoặc tốt hơn: cache danh sách đầy đủ (limit tối đa 12) theo query rồi `Take(limit)` sau khi lấy cache.
- Cân nhắc dùng `CancellationToken`/`q` đã normalize trong output.

## Verification steps
1. Cache-bust (restart hoặc clear memory cache).
2. Gọi `GET /api/suggest?q=sony&limit=1` → trả ≤1 item.
3. Gọi ngay `GET /api/suggest?q=sony&limit=8` → phải trả tới 8 item (hiện tại chỉ 1).
4. Test tự động: gọi service với limit 1 rồi limit 8 cùng q, assert số lượng độc lập với lời gọi trước.

## Links
- Source rules: [[BR-CATALOG-04_semantic-suggest-live-search]]
- [[ISSUE-CATALOG-016_suggest-cache-stale-after-admin-edit]]
- [[00-Audit-Dashboard]]

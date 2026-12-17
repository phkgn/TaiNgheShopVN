---
id: ISSUE-CATALOG-004
type: issue
severity: Medium
status: fixed
fixed_at: 2026-12-17
fixed_commit: 22abfca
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

## Fix Verification
- **Status:** fixed (wave 8) · **fix_commit:** `22abfca` · **red_commit:** `f6e90f9` · **baseline:** `e6d3e97` (branch `fix/catalog-cache`, worktree `fix-catalog-cache`; worktree parent docs commit `fbb218d`) · **merge HEAD:** `1964904`.
- **Root cause:** `SemanticSuggestService` cache `result.Take(limit)` dưới key `"suggest:"+Normalize(q)` không có limit → request đầu (limit nhỏ) cắt kết quả cho mọi request sau 10 phút; key không canonical (giữ nhiều space/trailing space); prefix `"suggest:"` trùng namespace với cache `ProductsController.SearchSuggest` (`suggest:{keyword}:{limit}`); limit 0 poison cache; `ProductsApiController.Suggest` thiếu `originalPriceFormatted` so với `SuggestController`/`site.js` contract.
- **Fix tóm tắt:** cache top `MaxLimit=12` dưới key canonical `"semantic-suggest:" + VietnameseText.CanonicalKey(q)` (Normalize + collapse/trim whitespace), độc lập limit; mỗi request trả `cached.Take(limit).ToList()` (list mới, mutation-safe); early-return rỗng khi `q<2` hoặc `limit<=0`; service clamp limit về `MaxLimit=12`; `SuggestController` + `ProductsApiController` dùng chung `SemanticSuggestService.MaxLimit`; `ProductsApiController.Suggest` thêm `originalPriceFormatted` khớp contract; giữ `EffectiveStock`/`DisplayPrice`/`DisplayIsOnSale` (DB-002) và XSS/auth.
- **Files changed (5):** `TaiNgheVN.Web/Services/SemanticSuggestService.cs`, `TaiNgheVN.Web/Services/VietnameseText.cs`, `TaiNgheVN.Web/Controllers/SuggestController.cs`, `TaiNgheVN.Web/Controllers/Api/ProductsApiController.cs`, `TaiNgheVN.Tests/AuditFix_ISSUE-CATALOG-004_Tests.cs` (mới).
- **Commands + raw result:**
  - Red `f6e90f9` (chỉ thêm test file) — targeted `AuditFix_ISSUE_CATALOG_004_Tests` → Total 9, **Failed 6**, Passed 3 (limit-1→limit-8 trả 1; limit-12→limit-2 trả 12; limit-0 poison limit-99 về 0; query canonical tương đương gây extra DB read; SuggestController/ProductsApi suggest trả 1 thay vì 6 hoặc thiếu `originalPriceFormatted`); red rerun độc lập seq 441 → 6 failed / 3 passed.
  - Targeted (worktree, real temp SQLite + `MigrateAsync`) → Total 9, Passed 9, Failed 0, Skipped 0.
  - Pre-integration full `dotnet test TaiNgheVN.sln` (worktree) → Passed 575, Failed 0, Skipped 0, Total 575; `has-pending-model-changes` EXIT 0; không schema/migration change.
  - Integrator wave 8 (seq 443, HEAD `1964904`): build succeeded 0 errors (1 pre-existing CS8602 warning `Edit.cshtml:147`), `Passed: 620, Failed: 0, Skipped: 0, Total: 620` (+54 từ wave 7D); 17 migrations coherent; `has-pending-model-changes` EXIT 0; Web DB 11 applied + 6 pending deploy migrations.
- **Gate confirmations:** prover-med-b PASS (seq 432) · critic-8 PASS (seq 441) · integrator-4 wave 8 PASS (seq 443) · coordinator duyệt (seq 444).
- **Residual (non-blocking):** cache TTL 10 phút vẫn stale sau admin sửa sản phẩm/tồn kho ([[ISSUE-CATALOG-016_suggest-cache-stale-after-admin-edit]] vẫn open); min-length check trên raw `Trim(q)` trước canonical (query `<2` ký tự nhưng punctuation vẫn cache dưới key canonical ngắn — cùng tokens/price nên an toàn); score ties phụ thuộc load `Take(500)` không `OrderBy` (pre-existing); load cap 500 không `OrderBy` (pre-existing); `originalPriceFormatted` format khác `SearchSuggest` bởi space trước ₫ ("1.000 ₫" vs "1.000₫", pre-existing); `q` echo raw (intentional); cache không giới hạn size theo query distinct (pre-existing).

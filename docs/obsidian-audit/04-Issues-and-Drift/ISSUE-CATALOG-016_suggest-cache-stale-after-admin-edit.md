---
id: ISSUE-CATALOG-016
type: issue
severity: Low
status: fixed
fixed_at: 2026-12-18
fixed_commit: 04d1e15
source_files:
  - TaiNgheVN.Web/Controllers/ProductsController.cs
  - TaiNgheVN.Web/Services/SemanticSuggestService.cs
tags:
  - audit/catalog
  - state-sync/cache
---

# ISSUE-CATALOG-016 — Cache SearchSuggest/SemanticSuggest không invalidate khi Admin sửa/xóa sản phẩm → gợi ý cũ/link 404

## Summary
[Verified] `ProductsController.SearchSuggest` cache `IMemoryCache` key `suggest:{keyword}:{limit}` TTL 2 phút; `SemanticSuggestService` cache key `suggest:{normalizedQ}` TTL 10 phút. Các action ghi sản phẩm (`Create/Edit/Delete/DeleteGalleryImage`) không xóa/invalidate cache này (không có cơ chế version/key registry). Sau khi Admin đổi giá/tên, xóa sản phẩm, hoặc cập nhật tồn kho, dropdown live search vẫn trả giá/tên/stock cũ và có thể trả URL sản phẩm đã xóa → khách bấm vào nhận 404.

## Severity rationale
Low: TTL ngắn (2-10 phút) nên tự lành; không sai lệch DB, nhưng hiển thị giá/sản phẩm cũ ngay sau khi admin cập nhật (state sync), và link chết 404 tạm thời.

## Evidence
- [Verified] `TaiNgheVN.Web/Controllers/ProductsController.cs` L538-561: `cacheKey = $"suggest:{keyword}:{limit}"`; `cache?.Set(cacheKey, result, TimeSpan.FromMinutes(2))`; L539-540 đọc cache trả ngay `Json(cached)` trước khi query DB.
- [Verified] `TaiNgheVN.Web/Services/SemanticSuggestService.cs` L21-22 đọc `_cache`; L59 `_cache.Set(cacheKey, top, TimeSpan.FromMinutes(10))`; không lưu danh sách key/version.
- [Verified] `ProductsController` các action ghi L205-254 (Create), L272-462 (Edit), L499-524 (Delete), L654-665 (DeleteGalleryImage) — không gọi `IMemoryCache.Remove`/invalidate gì.
- [Verified] `Program.cs` L210/L232 đăng ký `AddMemoryCache` (singleton) dùng chung cho cả 2 service; `IMemoryCache` inject vào `ProductsController.SearchSuggest` qua `[FromServices]`.
- [Verified] Không có `CancellationChangeToken`/`MemoryCacheEntryOptions` với token thay đổi trong 2 file (grep `cache?.Set`/`_cache.Set` chỉ 2 chỗ trên).
- [Verified] `site.js` L312-336 hiển thị kết quả suggest với `p.url` điều hướng trực tiếp → sản phẩm đã xóa cho 404 ở `ProductsController.Details` L89.

## Expected vs Actual
- Expected: cache suggest được invalidate (hoặc versioned) khi catalog thay đổi (Create/Edit/Delete + đổi giá/stock); hoặc TTL rất ngắn cho dữ liệu giá; kết quả cache không chứa sản phẩm đã xóa.
- Actual: Admin sửa giá sản phẩm X từ 1.000.000 → 1.200.000 hoặc xóa X; trong tối đa 2 phút (SQL suggest) / 10 phút (semantic), live search vẫn trả giá cũ/URL X; Home/Details cũng có thể hiển thị khác.

## Failure scenario & impact
1. Admin phát hiện sai giá sản phẩm X, sửa ngay trên Admin Edit (hoặc xóa sản phẩm lỗi).
2. Khách đang gõ live search "X" nhận gợi ý từ cache (search cũ) hiển thị giá cũ; bấm vào sản phẩm đã xóa → 404.
3. Với semantic cache 10 phút, gợi ý cũ còn lâu hơn; nếu sản phẩm đổi tên, dropdown vẫn hiện tên cũ trong khi trang Details hiện tên mới.

## Drift dimension
Architecture/SSOT state sync (cache vs DB write path).

## Recommended fix
- Thêm cơ chế invalidate: inject `IMemoryCache`/`ICatalogCacheInvalidator` vào các action ghi `ProductsController` (hoặc dùng `MemoryCacheEntryOptions` gắn `CancellationChangeToken` từ một `CancellationTokenSource` toàn cục cho catalog); mỗi lần catalog đổi thì `Cancel()` token làm mọi entry suggest hết hiệu lực.
- Với semantic cache: nên key theo version catalog hoặc TTL ngắn hơn (1-2 phút) + invalidate khi Create/Edit/Delete.
- Tùy chọn: validate sản phẩm còn tồn tại trước khi trả URL hoặc để FE xử lý 404.

## Verification steps
1. Gọi `/Products/SearchSuggest?q=sony&limit=6` và `/api/suggest?q=sony&limit=6` (cache miss → warm cache).
2. Admin sửa giá/tên 1 sản phẩm "Sony" hoặc xóa nó.
3. Gọi lại 2 endpoint ngay lập tức → kết quả phải phản ánh dữ liệu mới (không có sản phẩm đã xóa/giá cũ).
4. Kiểm tra memory cache entries sau thao tác xóa không còn key cũ (debug hoặc test service).

## Links
- Source rules: [[BR-CATALOG-04_semantic-suggest-live-search]]
- Related: [[ISSUE-CATALOG-004_semantic-suggest-cache-key-missing-limit]]
- [[00-Audit-Dashboard]]

## Fix Verification
- **Status:** fixed (batch wave 17) · **fix_commit:** `04d1e15` · **red_commit:** `dfd36bf` · **baseline:** `b4399a0` (branch `fix/suggest-cache`, merge clean vào mainline được critic verify) · **integrator HEAD:** `33939b9`.
- **Root cause:** cache suggest (`suggest:{keyword}:{limit}` 2 phút và `semantic-suggest:{canonicalQ}` 10 phút) không được invalidate khi admin/sản phẩm/tồn kho thay đổi → gợi ý/badge/tồn kho stale tới 10 phút sau khi sửa sản phẩm, nhập kho, hủy đơn/RMA.
- **Fix tóm tắt:** thêm `CatalogSuggestCache` (Web/Services) SSOT version + `CancellationTokenSource` theo `IMemoryCache` (`ConditionalWeakTable`): `Capture` trước DB miss, `SetIfCurrent` chỉ ghi nếu version chưa đổi (chống stale repopulation từ in-flight miss), `Invalidate` tăng version + cancel CTS cũ (evict toàn bộ entry); `SemanticSuggestService`/`ProductsController.SearchSuggest` dùng Capture/SetIfCurrent; giữ key/TTL/scoring (CATALOG-004/005/008); gọi `Invalidate` sau commit tại `ProductsController` Create/Edit/Delete/DeleteGalleryImage, `StockService` (6 mutation success: Deduct/ReturnOnCancel/ImportFromPO/ReturnItems/Adjust relational+non-relational), post-commit hooks `InventoryController` CompletePO/Adjust, `OrdersController` UpdateStatus cancel, `ReturnsController` Approve, `AccountController` CancelOrder, `CheckoutController` CreateOrderAsync.
- **Files changed (10):** `TaiNgheVN.Web/Services/CatalogSuggestCache.cs` (mới), `SemanticSuggestService.cs`, `ProductsController.cs`, `StockService.cs`, `InventoryController.cs`, `OrdersController.cs` (Admin), `ReturnsController.cs` (Admin), `AccountController.cs`, `CheckoutController.cs`, `TaiNgheVN.Tests/AuditFix_ISSUE-CATALOG_016_Tests.cs` (mới).
- **Commands + raw result:**
  - Red `dfd36bf` (chỉ thêm test file) — red proof bởi code inspection: baseline không có invalidation → cache stale tới TTL; HEAD → 8/8 pass.
  - Targeted `AuditFix_ISSUE_CATALOG_016` (worktree) → Total 8, Passed 8, Failed 0, Skipped 0; branch full `dotnet test TaiNgheVN.sln` → Passed 980, Failed 0, Skipped 0, Total 980.
  - Integrator batch wave 17 (seq 770, HEAD `33939b9`): build 0 errors (1 pre-existing CS8602 warning `Edit.cshtml:147`), `Passed: 1065, Failed: 0, Skipped: 0, Total: 1065` (+62); 22 migrations coherent; `has-pending-model-changes` EXIT 0; Web DB 11 applied + 11 pending deploy migrations; không migration/model change.
- **Gate confirmations:** prover-med-b PASS (seq 737) · critic-8 PASS (seq 743) · integrator-4 batch wave 17 PASS (seq 770) · coordinator duyệt (seq 771).
- **Residual (non-blocking):** invalidation chỉ trong process hiện tại (multi-instance cache in-memory mỗi node vẫn có thể stale tới TTL 10 phút — pre-existing kiến trúc IMemoryCache); worker branch base `b4399a0` (trước MSG-010/PRICING-005/DB-020) nhưng merge sạch (critic verified); hook post-commit có thể miss nếu DB commit sau đó crash (invalidation không persist); `CatalogSuggestCache` dùng `ConditionalWeakTable` nên state mất khi cache instance bị GC; test 8 fact controller/service.

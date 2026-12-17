---
id: ISSUE-CATALOG-016
type: issue
severity: Low
status: open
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

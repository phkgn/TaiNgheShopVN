---
id: ISSUE-CATALOG-012
type: issue
severity: Low
status: fixed
fixed_at: 2026-12-18
fixed_commit: c1e5cc9
source_files:
  - TaiNgheVN.Infrastructure/Repositories/ProductRepository.cs
  - TaiNgheVN.Web/Controllers/WishlistController.cs
  - TaiNgheVN.Web/Views/Shared/_ProductCard.cshtml
  - TaiNgheVN.Web/Views/Products/Details.cshtml
  - TaiNgheVN.Web/Views/Wishlist/Index.cshtml
tags:
  - audit/catalog
  - drift/ui-data
  - query-shape
---

# ISSUE-CATALOG-012 — Card sản phẩm ở Wishlist/Related thiếu dữ liệu (`Reviews`, `Category`) do query không Include

## Summary
[Verified] `_ProductCard.cshtml` dùng `Model.Reviews` (rating) và `Model.Category` (nhãn danh mục/fallback spec). Hai nguồn render `_ProductCard` không nạp các navigation này: `ProductRepository.GetRelatedAsync` Include `Variants`, `Category` nhưng **không** `Reviews`; `WishlistController.Index` Include `Product.Variants` nhưng **không** `Category`, `Reviews`. Kết quả: card "Sản phẩm liên quan" ở Details mất rating dù sản phẩm có review đã duyệt; card trong Wishlist mất cả rating lẫn danh mục so với card ở `/Products`.

## Severity rationale
Low: chỉ sai lệch hiển thị (rating/category không hiện), không ảnh hưởng giá/tồn kho/giỏ hàng; dễ gây hiểu nhầm sản phẩm chưa có đánh giá.

## Evidence
- [Verified] `TaiNgheVN.Web/Views/Shared/_ProductCard.cshtml` L7 `var reviews = Model.Reviews?.Where(r => r.IsApproved).ToList();`; L130-142 hiển thị rating chỉ khi `reviewCount > 0`; L118-121 hiển thị `Model.Category.Name`; L65-68 fallback category.
- [Verified] `TaiNgheVN.Infrastructure/Repositories/ProductRepository.cs` L124-134 `GetRelatedAsync`: `.Include(p => p.Variants).Include(p => p.Category)` — thiếu `.Include(p => p.Reviews)`.
- [Verified] `TaiNgheVN.Web/Controllers/ProductsController.cs` L112 gọi `_repo.GetRelatedAsync(id, product.CategoryId)`; `Details.cshtml` L520 render `<partial name="_ProductCard" model="relatedProduct" />`.
- [Verified] `TaiNgheVN.Web/Controllers/WishlistController.cs` L26-31: `_db.WishlistItems.Where(...).Include(w => w.Product).ThenInclude(p => p.Variants).OrderByDescending(w => w.AddedDate)` — thiếu `Category`, `Reviews` (và Images không dùng trong card).
- [Verified] `TaiNgheVN.Web/Views/Wishlist/Index.cshtml` L42-47 render `_ProductCard` với `item.Product`.
- [Verified] So sánh: `ProductRepository.SearchAsync` L99 Include `Category`, `Reviews`, `Variants`; `ProductsController.Details` L83-88 Include đầy đủ cho sản phẩm chính; `ProductsController.QuickView` L569-574 Include Reviews/Category/Variants.

## Expected vs Actual
- Expected: cùng một sản phẩm, `_ProductCard` hiển thị cùng rating/số review/category ở mọi nơi (catalog, related, wishlist).
- Actual: ở `/Products` và Details chính card có rating/category; ở "Sản phẩm liên quan" mất sao/rating; ở `/Wishlist` mất sao/rating và mất nhãn category (trừ khi Category null hoặc fallback).

## Failure scenario & impact
1. Sản phẩm X có 5 review đã duyệt (avg 4.6). Trang chủ/catalog card hiện "4.6 (5)". Vào Details của sản phẩm Y cùng category: section "Sản phẩm liên quan" card X không hiện rating (Reviews rỗng mặc định) → khách thấy như chưa có đánh giá.
2. Vào `/Wishlist`: card X cũng không hiện rating; phần meta chỉ còn Brand, không có tên Category.
3. Hành vi phụ thuộc navigation property rỗng mặc định của entity (`Product.Reviews = new List<Review>()`) — không phân biệt "chưa load" vs "không có review".

## Drift dimension
Cross-layer query-shape/UI contract drift (in-memory computed card vs persisted data).

## Recommended fix
- Thêm `.Include(p => p.Reviews)` vào `GetRelatedAsync` (chỉ review đã duyệt nếu chuyển sang projection đếm).
- Thêm `.ThenInclude(p => p.Category)` và `.ThenInclude(p => p.Reviews)` vào `WishlistController.Index` (hoặc dùng projection DTO rating/category dùng chung với `SearchAsync`).
- Cân nhắc `AsSplitQuery`/projection để tránh nạp toàn bộ review (hiện `SearchAsync` cũng Include toàn bộ Reviews rồi lọc approved trong view — N+1 dữ liệu lớn).

## Verification steps
1. Tạo review đã duyệt cho sản phẩm X; xem `/Products` → card X có rating.
2. Xem Details sản phẩm cùng danh mục khác → card X trong "Sản phẩm liên quan" cũng có rating + category.
3. Thêm X vào wishlist, xem `/Wishlist` → card X có rating và category giống catalog.

## Links
- Source rules: [[BR-CATALOG-02_stock-availability]], [[BR-CATALOG-06_wishlist-compare-ownership]], [[BR-CATALOG-07_product-detail-variant-display]]
- [[00-Audit-Dashboard]]

## Fix Verification
- **Status:** fixed (batch wave 12-14) · **fix_commit:** `c1e5cc9` · **red_commit:** `715d707` · **baseline:** `4f26962` (branch `fix/wishlist-includes`) · **integrator HEAD:** `04abf31`.
- **Root cause:** `ProductRepository.GetRelatedAsync` không Include `Reviews` (approved) / `Variants`/`Category` đầy đủ và `WishlistController.Index` không Include `Category` + approved `Reviews` → `_ProductCard` ở related/wishlist mất category, rating/count review, effective stock/giá variant; `SearchAsync` Include cả review chưa duyệt (overbroad).
- **Fix tóm tắt:** `GetRelatedAsync` Include `Category` + filtered `Reviews.Where(IsApproved)` + `Variants`; `WishlistController.Index` `Include(Product).ThenInclude(Variants/Category/Reviews.Where(IsApproved))` giữ ownership `UserId == current` + `OrderByDescending(AddedDate)`; `SearchAsync` chỉ Include approved Reviews (mọi consumer chỉ dùng approved); giữ DB-002 `EffectiveStock`/`DisplayPrice`/`DisplayIsOnSale`, null Category safe.
- **Files changed (3):** `TaiNgheVN.Infrastructure/Repositories/ProductRepository.cs`, `TaiNgheVN.Web/Controllers/WishlistController.cs`, `TaiNgheVN.Tests/AuditFix_ISSUE_CATALOG_012_Tests.cs` (mới).
- **Commands + raw result:**
  - Red `715d707` (chỉ thêm test file) — red proof bởi code inspection: baseline thiếu includes/category/reviews, `EffectiveStock` variant không load → test fail plausibly; HEAD → 3/3 pass.
  - Targeted `AuditFix_ISSUE_CATALOG_012` (worktree, real SQLite `MigrateAsync`) → Total 3, Passed 3, Failed 0, Skipped 0; branch full `dotnet test TaiNgheVN.sln` → Passed 775, Failed 0, Skipped 0, Total 775.
  - Integrator batch wave 12-14 (seq 656, HEAD `04abf31`): build 0 errors (1 pre-existing CS8602 warning `Edit.cshtml:147`), `Passed: 923, Failed: 0, Skipped: 0, Total: 923`; 21 migrations coherent; `has-pending-model-changes` EXIT 0; Web DB 11 applied + 10 pending deploy migrations.
- **Gate confirmations:** prover-med-b PASS (seq 589) · critic-7 PASS (seq 593) · integrator-4 batch wave 12-14 PASS (seq 656) · coordinator duyệt (seq 657).
- **Residual (non-blocking):** `GetRelatedAsync` vẫn lấy `count*3` rồi random `Take(count)` (pre-existing); filtered Include `Reviews` chỉ approved — nếu consumer tương lai cần review chưa duyệt phải query riêng; `WishlistController.Index` vẫn load toàn bộ wishlist user không phân trang (ngoài scope); test card rating/count dựa model assertions + view source.

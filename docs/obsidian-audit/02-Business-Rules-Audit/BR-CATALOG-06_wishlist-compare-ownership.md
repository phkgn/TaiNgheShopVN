---
id: BR-CATALOG-06
type: business-rule
severity: Medium
status: audited
source_files:
  - TaiNgheVN.Web/Controllers/WishlistController.cs
  - TaiNgheVN.Web/Controllers/CompareController.cs
  - TaiNgheVN.Web/Views/Wishlist/Index.cshtml
  - TaiNgheVN.Web/Views/Compare/Index.cshtml
  - TaiNgheVN.Web/Views/Shared/_ProductCard.cshtml
  - TaiNgheVN.Infrastructure/Data/AppDbContext.cs
  - TaiNgheVN.Tests/CompareControllerTests.cs
tags:
  - audit/catalog
  - auth/ownership
---

# BR-CATALOG-06 — Wishlist & Compare: ownership, giới hạn, cookie

## Rule statement
- Wishlist chỉ dành cho user đã đăng nhập; mọi đọc/ghi lọc theo `UserId` lấy từ claims, không nhận `userId` từ request; unique `(UserId, ProductId)`; sản phẩm phải tồn tại.
- Compare dùng cookie client `CompareProducts` (JSON `int[]`), tối đa 3 sản phẩm; add/toggle/remove/clear chỉ thao tác trong cookie của chính browser; sản phẩm phải tồn tại; mọi POST cần anti-forgery.
- Trang Compare/Wishlist hiển thị card sản phẩm đầy đủ dữ liệu như catalog (giá, tồn kho, rating, category).

## Source of truth
`WishlistController.cs` L10-105; `CompareController.cs` L11-13, L21-64, L68-153, L190-214; `Wishlist/Index.cshtml`; `Compare/Index.cshtml`; `AppDbContext.cs` L147-162; `CompareControllerTests.cs`.

## Cross-layer matrix [UI | FE | API | BE | DB]

| Layer | Evidence | Verdict |
| :--- | :--- | :--- |
| UI | `Views/Shared/_ProductCard.cshtml` L85-90 (heart chỉ hiện khi đã login); `Views/Wishlist/Index.cshtml` L20-26, L42-47; `Views/Compare/Index.cshtml` L132-138, L323-330 | Khớp |
| FE | `site.js` L625-679 gọi `/Compare/ToggleJson`, `/Wishlist/ToggleJson` kèm `RequestVerificationToken`; cookie compare chỉ đọc/ghi client | Khớp |
| API | Không có API wishlist/compare | N/A |
| BE | `WishlistController` `[Authorize]` class (L10); `Index` L25-31 lọc `w.UserId == userId`; `Toggle` L38-70; `ToggleJson` L74-87; `Remove` L90-105 — tất cả lọc `UserId` | Ownership **đạt**; race toggle → [[ISSUE-CATALOG-013_wishlist-toggle-race-unique-violation]]; thiếu Include → [[ISSUE-CATALOG-012_related-wishlist-card-missing-includes]] |
| DB | `AppDbContext.cs` L151 unique `(UserId, ProductId)`; FK Cascade user/product | Bảo vệ trùng; gây 500 khi race thay vì idempotent |

## Consistency verdict
- **Authorization/ownership**: đạt. Wishlist không có IDOR (userId luôn từ `_userManager.GetUserId(User)`); Compare là cookie per-browser, không chứa dữ liệu nhạy cảm; `CookieOptions` `HttpOnly=false` phục vụ badge JS, `SameSite=Lax`, expiry 7 ngày (L204-214).
- **Capacity**: `MaxCompareItems = 3` enforce ở `Add` (L84-88) và `ToggleJson` (L131-141); cookie giả mạo có thể chứa >3 ID (không validate khi đọc `GetCompareIds` L190-202) → `Compare/Index` sẽ render quá 3 cột? Không: view lặp `Model` nên vẫn render đủ danh sách cookie; giới hạn chỉ ở chiều ghi. Ghi nhận là edge case thấp (cookie client tự sửa).
- **Dữ liệu card**: Wishlist `Include(Product).ThenInclude(Variants)` thiếu `Reviews`, `Category`; Related products thiếu `Reviews` → card mất rating/category so với catalog ([[ISSUE-CATALOG-012_related-wishlist-card-missing-includes]]).

## Gaps / edge cases
- `Wishlist/Toggle` và `ToggleJson`: check-then-insert; unique index bắt được nhưng `SaveChangesAsync` không catch → HTTP 500 khi double-click/concurrent ([[ISSUE-CATALOG-013_wishlist-toggle-race-unique-violation]]).
- `Compare/Add` và `ToggleJson` gọi `GetByIdAsync` chỉ để kiểm tra tồn tại → nạp thêm Variants+Category không cần thiết [perf].
- `CompareController.Index` L24 gọi `GetInStockAsync()` (load toàn bộ sản phẩm còn hàng + variants/category) kể cả khi đã đủ 3 sản phẩm hoặc danh sách rỗng; loop L37-41 N+1 `GetByIdAsync` cho tối đa 3 ID [perf, không sai logic].
- `Wishlist/Index` nút "Chuyển tất cả..." gửi `Cart/AddJson` không kèm `variantId`; sản phẩm có variant sẽ bị từ chối và đếm `skipped` (L19, L53-71; `CartController.ResolvePriceAsync` L176-177) — hành vi đúng như text cảnh báo, phạm vi Cart.
- Compare rỗng: `ViewBag.Empty = true`; view khi `Model.Count == 0` và `isEmpty` ổn.

## Linked issues
- [[ISSUE-CATALOG-012_related-wishlist-card-missing-includes]]
- [[ISSUE-CATALOG-013_wishlist-toggle-race-unique-violation]]
- [[ISSUE-CATALOG-003_product-stock-vs-variant-stock-invariant]]

## Evidence
- [[00-Audit-Dashboard]] · [[01-System-Design-Map]]

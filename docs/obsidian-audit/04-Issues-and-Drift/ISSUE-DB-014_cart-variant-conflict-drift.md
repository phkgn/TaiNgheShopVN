---
id: ISSUE-DB-014
type: issue
severity: Medium
status: fixed
fixed_at: 2026-12-18
fixed_commit: ab2e10c
source_files:
  - TaiNgheVN.Web/Controllers/CartController.cs
  - TaiNgheVN.Web/Services/DbCartService.cs
  - TaiNgheVN.Infrastructure/Data/AppDbContext.cs
  - TaiNgheVN.Infrastructure/Migrations/20261216154458_UpdateUserCartItemUniqueIndex.cs
  - TaiNgheVN.Tests/ProductionHardeningTests.cs
tags:
  - audit/db
  - db/contract
  - db/cart
---

# ISSUE-DB-014 — CartController vẫn xóa variant xung đột dù DB unique index và DbCartService cho phép nhiều variant/SP

## Summary
Schema `UserCartItems` có unique index `(UserCartId, ProductId, VariantId)` (migration `20261216154458`), và `DbCartService` cho phép nhiều variant của cùng Product trong một cart. Nhưng `CartController.AddJson/Add/BuyNow` vẫn gọi `RemoveConflictingVariant` xóa variant khác của cùng Product (dựa trên comment cũ nói unique `(UserId, ProductId)`), gây mất dòng giỏ hàng và mâu thuẫn hành vi UI vs BE/DB.

## Severity rationale
Medium: mất item trong giỏ (dữ liệu người dùng) khi thêm variant khác; test hiện tại pass vì test service, không test controller; không gây lỗi 500 nhưng sai kỳ vọng mua nhiều biến thể.

## Evidence
- `AppDbContext.cs:236-239`: `e.HasIndex(ci => new { ci.UserCartId, ci.ProductId, ci.VariantId }).IsUnique();` — [Verified].
- `20261216154458_UpdateUserCartItemUniqueIndex.cs:60-63, 116-120`: drop index `(UserCartId, ProductId)`, tạo unique index gồm `VariantId` — [Verified].
- `DbCartService.AddItemDb`: match `i.ProductId == productId && i.VariantId == variantId` (không xóa variant khác) — [Verified].
- `CartController.cs:115-118`: comment "The cart table has a unique (UserId, ProductId) constraint, so a product can only sit in the cart with one variant at a time" — [Verified stale].
- `CartController.cs:119-125` `RemoveConflictingVariant`; gọi tại `:195` (AddJson), `:348`, `:413`; sau đó vẫn `RemoveItem` + `AddItem` ở các nhánh đổi variant `:488-489, 507-508, 537-538, 546-547` — [Verified].
- `ProductionHardeningTests.cs:124` test `DbCartService_AllowsMultipleVariantsOfSameProductInCart` khẳng định chủ đích schema/service cho phép nhiều variant — [Verified].
- Live `TaiNgheVN.Web/TaiNgheVN.db` có index `IX_UserCartItems_UserCartId_ProductId_VariantId` unique — [Verified].

## Expected vs Actual
- Expected: thêm variant B của cùng Product đã có variant A → giỏ có cả A và B (schema/service/test đều thiết kế vậy).
- Actual: `AddJson/Add/BuyNow` gọi `RemoveConflictingVariant` xóa A khỏi giỏ trước khi thêm B; người dùng mất A không thông báo.

## Failure scenario & impact
Khách thêm "Sony WH-1000XM5 Đen" và "Sony WH-1000XM5 Bạc" (cùng product, 2 variant) vào giỏ; khi thêm B, `RemoveConflictingVariant` xóa dòng A, giỏ chỉ còn B; khách thanh toán thiếu A. Ngoài ra `UpdateCartQuantity`/`ChangeVariant` cũng dùng logic remove/add cũ, có thể tạo lại lỗi nếu 2 dòng cùng product.

## Drift dimension
Cross-layer contract/validation drift (Controller vs Service vs DB index) + Architecture/SSOT.

## Recommended fix
- Bỏ `RemoveConflictingVariant`/các nhánh "one variant per product"; đổi UI/JS chọn variant để add/update đúng cặp `(productId, variantId)`.
- Cập nhật comment và test controller cho add 2 variant; giữ unique index `(UserCartId, ProductId, VariantId)`.
- Nếu sản phẩm bắt buộc chọn variant thì validate variantId > 0, không cần xóa variant khác.

## Verification steps
1. Đăng nhập user, gọi `POST /Cart/AddJson` product 1 variant 1 rồi variant 2 → DB `UserCartItems` có 2 dòng, `GetCart()` trả 2 item.
2. Test controller trực tiếp (không chỉ service) cho Add/Update/BuyNow.
3. Kiểm tra không còn tham chiếu `RemoveConflictingVariant` (dead code).

## Links
- Source rule: [[BR-DB-10_app-vs-db-constraint-enforcement]]
- Liên quan: [[ISSUE-DB-011_tests-ensurecreated-mask-drift]]
- Resolved by: [[ISSUE-CART-004_remove-conflicting-variant-contradicts-multivariant-schema]]

> **Resolved by [[ISSUE-CART-004_remove-conflicting-variant-contradicts-multivariant-schema]]** — cùng fix `ab2e10c` (wave 9): xóa `RemoveConflictingVariant` khỏi `AddJson`/`Add`/`BuyNow`, giỏ pair-keyed `(ProductId, VariantId)` khớp unique index 3 cột; xem `## Fix Verification` trong canonical.

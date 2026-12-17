---
id: ISSUE-CART-004
type: issue
severity: Medium
status: open
source_files:
  - TaiNgheVN.Web/Controllers/CartController.cs
  - TaiNgheVN.Infrastructure/Data/AppDbContext.cs
  - TaiNgheVN.Infrastructure/Migrations/20261216154458_UpdateUserCartItemUniqueIndex.cs
  - TaiNgheVN.Tests/ProductionHardeningTests.cs
tags:
  - audit/cart
  - audit/issue
  - dimension/business-logic
  - dimension/data-integrity
  - dimension/architecture
---

# ISSUE-CART-004 — `CartController.RemoveConflictingVariant` xoá biến thể khác cùng sản phẩm, mâu thuẫn schema unique mới và test multi-variant

## Summary
DB/schema và test mới cho phép nhiều biến thể của cùng một sản phẩm nằm chung giỏ: unique index `UserCartItems` là `(UserCartId, ProductId, VariantId)` (`AppDbContext.cs:239`, migration `20261216154458`), test `ProductionHardeningTests.cs:124-148` khẳng định thêm variant 1 và variant 2 của cùng product cho ra 2 dòng. Nhưng `CartController` vẫn gọi `RemoveConflictingVariant(productId, variantId)` sau khi check tồn kho ở `AddJson` (`:195`), `Add` (`:348`), `BuyNow` (`:413`); hàm này (`:119-126`) tìm dòng cùng `ProductId` với `VariantId != variantId` và gọi `_cart.RemoveItem(productId, conflict.VariantId)` → **âm thầm xoá biến thể khác** trước khi thêm biến thể mới. Comment `:115-117` vẫn nói unique `(UserId, ProductId)` đã lỗi thời. Hệ quả: user đã đăng nhập (và cả khách) không thể giữ 2 biến thể cùng sản phẩm trong giỏ qua UI; thêm biến thể thứ hai làm mất dòng đầu không cảnh báo; nếu bằng cách nào đó có >2 dòng cùng product, chỉ dòng đầu tiên bị xoá (`FirstOrDefault`) → trạng thái nửa vời.

## Severity rationale
Medium: mất dữ liệu giỏ của khách (dòng biến thể đã chọn bị xoá im lặng khi thêm biến thể khác), mâu thuẫn trực tiếp giữa tầng controller và schema/test; không gây oversell hay mất tiền vì các biến thể vẫn hợp lệ riêng lẻ. Ảnh hưởng trải nghiệm mua hàng (đặt nhầm số lượng/màu) và làm test/schema trở thành tài liệu sai lệch.

## Evidence (`[Verified]`)
- `CartController.cs:115-126` — comment "unique (UserId, ProductId) constraint, so a product can only sit in the cart with one variant at a time" + hàm `RemoveConflictingVariant` xoá mọi dòng `ProductId == productId && VariantId != variantId` (thực tế `FirstOrDefault` nên chỉ xoá 1).
- `CartController.cs:194-196` — `RemoveConflictingVariant(productId, variantId)` ngay trước `_cart.AddItem(...)` trong `AddJson`.
- `CartController.cs:348-350` — tương tự trong `Add`; `CartController.cs:413-415` — trong `BuyNow`.
- `AppDbContext.cs:239` — `e.HasIndex(ci => new { ci.UserCartId, ci.ProductId, ci.VariantId }).IsUnique();`.
- `20261216154458_UpdateUserCartItemUniqueIndex.cs:14-16,60-64` — drop `(UserCartId, ProductId)`, create unique 3 cột.
- `ProductionHardeningTests.cs:124-148` — `DbCartService_AllowsMultipleVariantsOfSameProductInCart`: thêm variant 1, variant 2, variant 1 lần nữa → mong đợi 2 dòng quantity 2 mỗi dòng.
- `Views/Cart/Index.cshtml:65-85` — UI cho phép đổi từng biến thể (`ChangeVariant` không gọi `RemoveConflictingVariant`), ngầm định nhiều variant có thể tồn tại.

## Expected vs Actual
- **Expected**: Giỏ có thể chứa nhiều biến thể của cùng sản phẩm (theo schema + test); thêm biến thể mới chỉ thêm/cộng dòng đó, không đụng các biến thể khác.
- **Actual**: Thêm biến thể mới qua `Add/AddJson/BuyNow` xoá một biến thể khác cùng sản phẩm; API trả "Đã thêm vào giỏ hàng" không nêu việc mất dòng cũ.

## Failure scenario & impact
1. User có Sony WH-1000XM5 (Đen) quantity 1 trong giỏ.
2. User thêm Sony WH-1000XM5 (Bạc) quantity 1 qua `/Cart/AddJson` hoặc nút BuyNow.
3. `RemoveConflictingVariant` xoá dòng Đen (`CartController.cs:121-125`), sau đó thêm dòng Bạc → giỏ chỉ còn Bạc.
4. User tưởng đã có cả hai màu, thanh toán thiếu 1 sản phẩm; không có cảnh báo.
5. Nếu DB có sẵn 2 biến thể (seed/test/reorder), lần add tiếp theo chỉ xoá dòng đầu tiên, để lại các dòng khác → hành vi không nhất quán.

## Drift dimension
- Cross-layer contract: controller giả định schema cũ, DB/migration/test dùng schema mới.
- Business logic consistency: rule multi-variant bị phá ở một nhánh action.
- Architecture/SSOT: comment + helper lỗi thời chưa được cập nhật khi migration đổi index.

## Recommended fix
- Xoá `RemoveConflictingVariant` và 3 call site (`:195,348,413`); cập nhật comment `:115-118`. Việc chống trùng dòng đã do `DbCartService.AddItem` cộng dồn theo `(ProductId, VariantId)` dựa unique index 3 cột.
- Kiểm tra `ChangeVariant(Json)` vẫn ổn với multi-variant (chuyển sang variant đã có trong giỏ → `_cart.AddItem` cộng dồn; hiện đã cộng dồn qua unique key; lưu ý không xoá nhầm dòng mới).
- Bổ sung test controller-level: thêm variant A rồi variant B → `GetCart()` có cả hai dòng.

## Verification steps
1. Đăng nhập user test; POST `/Cart/AddJson?productId=1&variantId=1&quantity=1` → success.
2. POST `/Cart/AddJson?productId=1&variantId=2&quantity=1` → success.
3. GET `/Cart/MiniCartJson` → `items.length == 2` (trước fix: 1); GET `/Cart` UI hiển thị cả 2 biến thể.
4. Chạy suite `ProductionHardeningTests` (test `DbCartService_AllowsMultipleVariantsOfSameProductInCart` vẫn xanh) và thêm test qua `CartController`.

## Links
- [[BR-CART-02_cart-line-variant-quantity-stock]]
- [[BR-CART-01_cart-storage-single-source]]
- [[01-System-Design-Map]]
- [[00-Audit-Dashboard]]

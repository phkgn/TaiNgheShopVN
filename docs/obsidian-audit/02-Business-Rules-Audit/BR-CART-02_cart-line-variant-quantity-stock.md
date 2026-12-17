---
id: BR-CART-02
type: business-rule
severity: Medium
status: audited
source_files:
  - TaiNgheVN.Web/Controllers/CartController.cs
  - TaiNgheVN.Web/Controllers/CheckoutController.cs
  - TaiNgheVN.Web/Services/DbCartService.cs
  - TaiNgheVN.Web/Controllers/AccountController.cs
  - TaiNgheVN.Web/Models/CheckoutViewModel.cs
  - TaiNgheVN.Core/Models/CartItem.cs
  - TaiNgheVN.Core/Entities/Product.cs
  - TaiNgheVN.Core/Entities/ProductVariant.cs
  - TaiNgheVN.Web/Views/Cart/Index.cshtml
tags:
  - audit/cart
  - audit/cart/line-items
  - dimension/business-logic
  - dimension/cross-layer
---

# BR-CART-02 — Dòng giỏ hàng: định danh (ProductId, VariantId), bắt buộc biến thể, số lượng > 0 và ≤ tồn kho, giá tính lại từ DB

## Rule statement
- Dòng giỏ định danh bởi cặp `(ProductId, VariantId)`; `VariantId = 0` chỉ hợp lệ khi sản phẩm **không có biến thể**.
- Sản phẩm có biến thể: mọi thao tác thêm/đổi/cập nhật phải chỉ định biến thể thuộc đúng sản phẩm; không được mua theo giá/tồn kho gốc.
- `Quantity > 0`; tổng số lượng trong giỏ cho cùng dòng không vượt tồn kho (`ProductVariant.Stock` hoặc `Product.Stock`), dùng phép cộng `long`/`SafeAdd` tránh tràn `int`.
- Giá bán hiệu lực theo `PriceType` (`base` → `Product.CurrentPrice`; `extra` → `CurrentPrice + ExtraPrice`; khác → `variant.Price`); khi đặt hàng phải tính lại từ DB, không tin `UnitPrice` lưu ở session/request.
- Nhiều biến thể khác nhau của cùng sản phẩm được phép cùng tồn tại trong giỏ (theo schema unique mới).

## Source of truth
- `CartController.cs:158-179` — `ResolvePriceAsync` + rule bắt buộc biến thể (`:174-177`).
- `CartController.cs:221-235` — `CheckQuantityStockAsync` (variant thuộc product, `quantity > stock` lỗi, product có variant + variantId 0 lỗi).
- `CheckoutController.cs:186-220` — `PriceCartAsync` tính lại giá/tồn kho hợp lệ từ DB, chặn quantity ≤ 0, biến thể thiếu/sai.
- `DbCartService.cs:171-176` — `SafeAdd`; `:212-235` — tính `UnitPrice` từ DB cho user đã đăng nhập.

## Cross-layer matrix [UI | FE | API | BE | DB]
| Layer | Evidence | Verdict |
| :--- | :--- | :--- |
| UI | `Views/Cart/Index.cshtml:72-84` dropdown biến thể chỉ liệt kê variant `Stock > 0` (`CartController.cs:55-58`); nút +/- gửi `quantity`; `Details.cshtml:286-307` form BuyNow/Add | [Verified] UI ẩn biến thể hết kho; nếu variant hiện tại hết kho, dropdown không còn option đang chọn (rơi về option đầu) — chỉ là hiển thị |
| FE | `Cart/Index.cshtml:238-252`, `site.js:555-575,725-780` gọi UpdateQuantityJson/RemoveJson/ChangeVariantJson/AddJson | [Verified] không tự tính tổng |
| API | Không có API cart; `PlaceOrderJson` (`CheckoutController.cs:1025-1103`) kiểm tra lại stock/variant thủ công tương tự | [Verified] xem drift validation tại [[ISSUE-CART-010_placeorderjson-unused-duplicate-validation-drift]] |
| BE | `AddJson` (`CartController.cs:183-200`), `Add` (`:292-355`), `BuyNow` (`:359-420`) đều check `(long)existingQty + quantity > stock` trước khi ghi; `UpdateQuantityJson`/`UpdateQuantity` check `CheckQuantityStockAsync`; `ChangeVariant(Json)` check variant mới | [Verified] nhất quán phần lớn; **riêng** `RemoveConflictingVariant` (`:119-126,195,348,413`) xoá biến thể khác → [[ISSUE-CART-004_remove-conflicting-variant-contradicts-multivariant-schema]] |
| DB | `UserCartItem` không có check `Quantity > 0`, không FK tới variant (`UserCartItem.cs:6-20`); unique `(UserCartId, ProductId, VariantId)` (`AppDbContext.cs:239`); test multi-variant (`ProductionHardeningTests.cs:124-148`) | [Verified] schema cho phép multi-variant; tầng BE không nhất quán |

## Consistency verdict
**Chưa nhất quán.** Rule bắt buộc biến thể và check tồn kho được enforce tốt ở `Add/AddJson/BuyNow/UpdateQuantity/ChangeVariant` và được tính lại lúc checkout (`PriceCartAsync` + stock deduction atomic ở `CreateOrderAsync`). Sai lệch:
1. Controller xoá biến thể khác cùng sản phẩm (`RemoveConflictingVariant`) → mâu thuẫn DB/test multi-variant → [[ISSUE-CART-004_remove-conflicting-variant-contradicts-multivariant-schema]].
2. Merge session→DB không clamp theo tồn kho → [[ISSUE-CART-003_merge-ignores-stock-cap]].
3. `GetDbCart` tính giá DB còn session giữ giá lúc add → [[ISSUE-CART-005_anonymous-session-cart-stale-price-vs-checkout-reprice]].
4. `Reorder` (`AccountController.cs:542-560`) tự cap `qty = Math.Min(oi.Quantity, stock)` và bỏ dòng variant 0 với sản phẩm có variant → đúng rule; không có lỗi.

## Gaps / edge cases
- [Verified] `CheckoutController.PlaceOrder` kiểm tra tồn kho lần 2 (`:477-494`) trước khi vào transaction; `CreateOrderAsync` gọi `_stock.DeductForSaleAsync` trong transaction (`:275-288`) nên race oversell không nằm ở tầng giỏ (thuộc phạm vi STOCK).
- [Verified] `PriceCartAsync` dùng `product.Price <= 0` cho sản phẩm không variant nhưng dùng `price <= 0` tính theo variant (dựa `Product.CurrentPrice`) → nếu `CurrentPrice` 0 với variant `base/extra` sẽ bị chặn đúng.
- [Verified] `VariantId` mồ côi (variant bị xoá sau khi thêm giỏ) không được tự dọn: cart hiển thị giá gốc (`DbCartService.cs:214-222`) nhưng checkout từ chối (`CheckoutController.cs:198-199`) → user phải tự xoá dòng.
- [Unverified/Assumed] Chưa có test controller-level cho `AddJson` với quantity gây tràn `int` tổng (`existingQty + quantity` dùng `long` nên an toàn trên lý thuyết).

## Linked issues
- [[ISSUE-CART-003_merge-ignores-stock-cap]]
- [[ISSUE-CART-004_remove-conflicting-variant-contradicts-multivariant-schema]]
- [[ISSUE-CART-005_anonymous-session-cart-stale-price-vs-checkout-reprice]]
- [[ISSUE-CART-010_placeorderjson-unused-duplicate-validation-drift]]

## Evidence
- `CartController.cs:55-58,119-126,158-200,221-235,292-420,434-551`; `CheckoutController.cs:186-220,477-494`; `DbCartService.cs:171-176,212-235`; `AccountController.cs:542-560`; `AppDbContext.cs:235-248`; `ProductionHardeningTests.cs:124-148`.

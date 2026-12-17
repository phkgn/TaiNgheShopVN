---
id: ISSUE-CART-003
type: issue
severity: Low
status: open
source_files:
  - TaiNgheVN.Web/Services/DbCartService.cs
  - TaiNgheVN.Web/Controllers/CheckoutController.cs
  - TaiNgheVN.Infrastructure/Data/AppDbContext.cs
tags:
  - audit/cart
  - audit/issue
  - dimension/business-logic
  - dimension/data-integrity
  - dimension/edge-cases
---

# ISSUE-CART-003 — `MergeSessionCartIntoDb` không clamp số lượng theo tồn kho hiện tại

## Summary
`DbCartService.MergeSessionCartIntoDb` kiểm tra dòng hợp lệ (quantity > 0, product tồn tại, variant thuộc product) nhưng **không so `sessionItem.Quantity` (hoặc tổng sau cộng dồn) với `Product.Stock`/`ProductVariant.Stock`**. Nó cộng dồn bằng `SafeAdd` (chỉ chặn tràn `int.MaxValue`) rồi ghi thẳng vào `UserCartItem.Quantity`. Trong khi đó `CartController.Add/AddJson/UpdateQuantity` đều enforce `quantity ≤ stock`, nên merge là đường vòng duy nhất đưa quantity vượt tồn kho vào DB cart.

## Severity rationale
Low: checkout vẫn kiểm tra lại tồn kho (`CheckoutController.cs:477-494`) và trừ kho atomic (`:275-288`), nên không gây oversell/tiền. Tuy nhiên vi phạm invariant dòng giỏ (`BR-CART-02`), khiến user sau login thấy số lượng vượt kho và bị chặn ở checkout phải sửa tay; nếu sản phẩm hết hàng hoàn toàn, dòng vẫn nằm trong DB cart.

## Evidence (`[Verified]`)
- `DbCartService.cs:116-136` — chỉ lọc product tồn tại + variant hợp lệ; không đụng `Stock`.
- `DbCartService.cs:144-162` — `existing.Quantity = SafeAdd(existing.Quantity, sessionItem.Quantity)` / `Quantity = sessionItem.Quantity`; không so stock.
- `DbCartService.cs:171-176` — `SafeAdd` chỉ cap `int.MaxValue`.
- Đối chiếu: `CartController.cs:190-193,340-347,405-412` (check `(long)existingQty + quantity > stock`), `CartController.cs:221-235` (UpdateQuantity check stock), `AccountController.cs:550-558` (Reorder cap `Math.Min(oi.Quantity, stock)`).
- `AppDbContext.cs:224-248` — không có CHECK constraint cho `Quantity`/stock.

## Expected vs Actual
- **Expected**: Khi merge, mỗi dòng phải bị cap theo tồn kho hiện tại (variant stock hoặc product stock); dòng có stock ≤ 0 bị bỏ qua, hoặc quantity vượt stock được giới hạn về stock; tổng sau cộng dồn cũng phải ≤ stock.
- **Actual**: Quantity session (có thể đã add khi tồn kho cao hơn, hoặc stock sản phẩm giảm sau đó) được copy/cộng nguyên vào DB cart, có thể > stock hiện tại hoặc trỏ tới variant/product stock = 0.

## Failure scenario & impact
1. Khách thêm variant còn stock 5 với quantity 5 (hợp lệ).
2. Trong lúc khách đăng nhập/chưa merge, admin bán offline hoặc đơn khác trừ kho còn 2 (hoặc sản phẩm bị đổi tồn kho).
3. Sau khi fix ISSUE-CART-001, merge đẩy quantity 5 vào `UserCartItem` dù variant chỉ còn 2.
4. Cart page hiển thị 5 (không warning tồn kho); checkout báo "không đủ hàng. Tồn kho: 2", buộc user giảm tay; nếu stock = 0 user phải tự xoá dòng mới đặt tiếp được.

## Drift dimension
- Business logic consistency: invariant `quantity ≤ stock` áp ở controller Add/Update/Reorder nhưng thiếu ở merge.
- Edge cases/data integrity: stock thay đổi giữa lúc add (anonymous) và lúc login/merge.

## Recommended fix
- Trong vòng lặp `validItems` của `MergeSessionCartIntoDb`: load/lookup stock hiện tại (đã có `products` kèm `Variants`), tính `available = sessionItem.VariantId > 0 ? variant.Stock : product.Stock`; bỏ qua nếu `available <= 0`; `qty = Math.Min(sessionItem.Quantity, available)`; với dòng đã có trong DB, `existing.Quantity = Math.Min(SafeAdd(existing.Quantity, qty), available)` (hoặc `SafeAdd` rồi cap).
- Có thể dùng chung helper `ClampToStock` với `CartController`/`Reorder` để tránh lặp rule.
- Test: session quantity 5, variant stock 2 → sau merge DB quantity = 2; stock 0 → không tạo dòng.

## Verification steps
1. Seed product variant stock = 5; ẩn danh add quantity 5.
2. Giảm stock variant còn 2 trong DB.
3. Login (sau khi ISSUE-CART-001 được fix) rồi gọi `/Cart/MiniCartJson` → quantity phải ≤ 2.
4. Lặp lại với stock = 0 → dòng không được merge vào `UserCartItems`.

## Links
- [[BR-CART-03_login-cart-merge-and-session-lifecycle]]
- [[BR-CART-02_cart-line-variant-quantity-stock]]
- [[01-System-Design-Map]]
- [[00-Audit-Dashboard]]

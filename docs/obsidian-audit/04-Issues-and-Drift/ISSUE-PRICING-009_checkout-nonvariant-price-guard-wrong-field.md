---
id: ISSUE-PRICING-009
type: issue
severity: Medium
status: open
source_files:
  - TaiNgheVN.Web/Controllers/CheckoutController.cs
  - TaiNgheVN.Web/Controllers/CartController.cs
  - TaiNgheVN.Core/Entities/Product.cs
  - TaiNgheVN.Core/Pricing/OrderMath.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/ProductsController.cs
tags:
  - audit/pricing
  - audit/issue
  - dimension/business-logic
  - dimension/data-integrity
  - dimension/security
---

# ISSUE-PRICING-009 — Guard giá khi đặt hàng kiểm tra `Product.Price` nhưng ghi `Product.CurrentPrice`: sản phẩm không variant có SalePrice ≤ 0 vẫn tạo được đơn giá âm/0

## Summary
Trong `CheckoutController.PriceCartAsync`, nhánh sản phẩm **không có variant** kiểm tra `if (product.Price <= 0)` rồi lại dùng `product.CurrentPrice` để ghi `UnitPrice` và cộng subtotal (`CheckoutController.cs:212-216`). `Product.CurrentPrice = IsOnSale ? SalePrice : Price` và `IsOnSale` chỉ yêu cầu `SalePrice < Price` (`Product.cs:48-52`) — không chặn `SalePrice ≤ 0`. Do đó nếu dữ liệu `SalePrice = 0` hoặc âm (Admin Product không validate server-side, xem [[BR-CATALOG-05_admin-product-write-validation]]) thì:
- `PriceCartAsync` **pass** guard (vì `Product.Price > 0`), dùng `CurrentPrice ≤ 0`; subtotal âm/0.
- Với subtotal ≤ 0: `OrderMath` trả giảm giá 0, `GrandTotal = 0`, phí ship cộng vào `DiscountedTotal` nhưng nếu user Vàng (threshold 0 → freeship) hoặc địa chỉ hưởng freeship thì `DiscountedTotal = 0` → tạo đơn hàng **0₫** thành công, vẫn trừ kho (`DeductForSaleAsync`), ghi `OrderItem.UnitPrice` âm/0.
- `CartController.ResolvePriceAsync/Add/BuyNow` cũng không kiểm tra `CurrentPrice > 0` (khác nhánh variant có `if (price <= 0)`), nên giỏ/mini-cart hiển thị subtotal âm trước khi đặt.

## Severity rationale
- **Medium**: cần dữ liệu đầu vào xấu từ Admin (`SalePrice ≤ 0`) nên không phải khách tự kích hoạt nếu catalog sạch; nhưng khi có (lỗi nhập Admin/import/DB cũ), hậu quả tài chính lớn: đơn 0₫/giá âm vẫn trừ kho và giao hàng, `Order.Total`/`OrderItem.UnitPrice` âm làm hỏng công thức trả hàng/điểm/báo cáo; và guard hiện tại rõ ràng kiểm tra sai biến — trái comment "từ chối giá ≤ 0".

## Evidence (`[Verified]`)
- `TaiNgheVN.Web/Controllers/CheckoutController.cs:186-220` (`PriceCartAsync`):
  - Nhánh variant (`196-209`): tính `price` theo `PriceType` rồi `if (price <= 0) return (null, 0, $"Giá sản phẩm ... không hợp lệ.");` (`206`) → **đúng** kiểm tra giá hiệu lực.
  - Nhánh không variant (`210-217`):
    ```
    if (product.Price <= 0) return (null, 0, $"Giá sản phẩm \"{product.Name}\" không hợp lệ.");   // L214 — kiểm tra Price gốc
    lines.Add(new PricedLine(product, 0, null, ci.Quantity, product.CurrentPrice));                  // L215 — dùng CurrentPrice
    subtotal += product.CurrentPrice * ci.Quantity;                                                  // L216
    ```
- `TaiNgheVN.Core/Entities/Product.cs:14-15,48-52`: `[Range(1, long.MaxValue)]` trên `Price`; `IsOnSale => SalePrice.HasValue && SalePrice < Price && (!SaleEndDate.HasValue || SaleEndDate > DateTime.UtcNow)` — **không** có `SalePrice > 0`; `CurrentPrice => IsOnSale ? SalePrice!.Value : Price`.
- Không có validate `SalePrice` khi ghi: `TaiNgheVN.Web/Controllers/ProductsController.cs:202-254` (Create) và `269-462` (Edit) chỉ dựa DataAnnotations của `Product` (không có annotation nào trên `SalePrice` — `Product.cs:17-18`); comment/evidence chi tiết ở [[BR-CATALOG-05_admin-product-write-validation]] / [[BR-CATALOG-01_display-price-sale]].
- `CartController` không check `CurrentPrice > 0`: `ResolvePriceAsync` (`CartController.cs:158-179`, L178 trả `product.CurrentPrice`), `Add` (`334-338`), `BuyNow` (`399-403`).
- Hệ quả tạo đơn (`CheckoutController.cs:239-273`): `goodsTotal = OrderMath.GrandTotal(subtotal, member, coupon)`; `GrandTotal` (`OrderMath.cs:40-45`): `if (subtotal <= 0) return 0;`; `finalShippingFee = Math.Max(0, shippingFee)` (`240`); `grandTotal = goodsTotal + finalShippingFee` (`241`); `Order.Total = subtotal` (âm), `OrderItem.UnitPrice = l.UnitPrice` (âm/0). `PointsEarned = (int)(goodsTotal / 10_000)` = 0 (`253`).
- Free ship khi Vàng (`MembershipHelper.GoldFreeShippingThreshold = 0`, `MembershipLevel.cs:29,55-60`; `ShippingFeeCalculator.cs:62-68`: `threshold <= 0 || subtotal >= threshold` → `threshold <= 0` true) ⇒ `ShippingFee = 0` ⇒ `DiscountedTotal = 0`.
- `StockService.DeductForSaleAsync` vẫn trừ kho cho các line (gọi ở `CreateOrderAsync:279-288`).

## Expected vs Actual
- **Expected:** Mọi nhánh (có variant và không variant) đều kiểm tra **giá hiệu lực sẽ ghi vào đơn** `> 0` (với không variant: `var unitPrice = product.CurrentPrice; if (unitPrice <= 0) return error;`); tương tự chặn ở `CartController.ResolvePriceAsync/Add/BuyNow`; đồng thời dữ liệu `SalePrice` phải được validate `0 < SalePrice < Price` khi Admin ghi (thuộc catalog).
- **Actual:** Nhánh không variant kiểm tra `product.Price` (luôn > 0 nhờ `[Range]`) nên guard vô hiệu với `SalePrice ≤ 0`; đơn giá âm/0 vẫn được ghi và cộng subtotal; không chặn tạo đơn khi subtotal ≤ 0.

## Failure scenario & impact
1. Admin sửa sản phẩm không variant `Price = 500.000₫`, nhập nhầm `SalePrice = 0` (hoặc âm do API/import) với `SaleEndDate` tương lai/null. `IsOnSale` = true (0 < 500.000), `CurrentPrice = 0`.
2. Khách thêm vào giỏ: cart/mini-cart hiển thị 0₫/sản phẩm (CartController không check); subtotal = 0 (hoặc âm nếu SalePrice < 0).
3. Khách hạng Vàng (hoặc bất kỳ ai đạt ngưỡng nhờ các món khác? — subtotal chỉ còn từ món khác nếu có; tách riêng đơn chỉ món này): `subtotal ≤ 0` → `GrandTotal = 0`; Vàng `threshold = 0` → `ShippingFee = 0` → `DiscountedTotal = 0`; `PriceCartAsync` pass → đơn tạo thành công 0₫, `StockService` trừ kho, khách nhận hàng miễn phí.
4. Nếu khách không phải Vàng: `DiscountedTotal` = phí ship (15–35k) dù hàng giá 500k → thất thu; `Order.Total = 0/âm`, `OrderItem.UnitPrice = 0/âm` → refund/returns (`GoodsPaidTotal` max 0), báo cáo doanh thu (cộng `DiscountedTotal` = phí ship), hoá đơn in dòng tiền âm/0, `PointsEarned = 0`.
5. Nếu `SalePrice` âm: `Order.Total < 0`, `subtotal` âm; `OrderMath` guards trả 0 → cùng kịch bản 0₫ + làm hỏng aggregate (SUM âm) trên báo cáo/DB.

## Drift dimension
- **Business logic consistency** (guard kiểm tra `Price` nhưng giá bán là `CurrentPrice`).
- **Cross-layer contract/validation drift** (catalog cho phép `SalePrice ≤ 0`; checkout/giỏ không chặn giá hiệu lực ≤ 0 ở nhánh không variant; DB không CHECK).
- **Edge cases/data integrity** (subtotal ≤ 0; `Order.Total`/`UnitPrice` âm; đơn 0₫ vẫn trừ kho).

## Recommended fix
1. Trong `CheckoutController.PriceCartAsync` (`210-217`): tính `var unitPrice = product.CurrentPrice;` rồi `if (unitPrice <= 0) return (null, 0, $"Giá sản phẩm \"{product.Name}\" không hợp lệ.");` và dùng `unitPrice` cho `PricedLine` + subtotal (không kiểm tra `product.Price`).
2. Thêm guard tương tự (hoặc từ chối thêm giỏ) tại `CartController.ResolvePriceAsync` (L178), `Add` (`334-338`), `BuyNow` (`399-403`).
3. Phòng thủ nhiều lớp: validate `SalePrice` khi Admin Create/Edit (`SalePrice == null || (SalePrice > 0 && SalePrice < Price)`) — thuộc catalog; thêm CHECK/constraint DB nếu khả thi.
4. Có thể chặn `CreateOrderAsync` khi `subtotal <= 0` (trả lỗi thay vì tạo đơn 0₫ hàng) trừ khi có nghiệp vụ đơn 0₫ hợp lệ (quà tặng) — hiện `OrderMath.GrandTotal` clamp im lặng.
5. Test: sản phẩm không variant `SalePrice = 0`/`-1` → `PlaceOrder`/`PlaceOrderJson` trả lỗi giá không hợp lệ, không tạo order/không trừ kho.

## Verification steps
1. Tạo/sửa product không variant với `Price=500000`, `SalePrice=0` (DB hoặc Admin form nếu chưa chặn) → gọi `Prices/PlaceOrder` với sản phẩm trong giỏ: phản hồi lỗi "Giá sản phẩm ... không hợp lệ.", DB không có `Order` mới, tồn kho không đổi.
2. Lặp với `SalePrice=-1000` và `Product.Price=500000` → cùng kết quả bị chặn; `Cart/AddJson` cũng từ chối hoặc không thêm được.
3. Sản phẩm có variant (`PriceType=base/extra/fixed`) giá ≤ 0 → vẫn bị chặn như hiện tại (hồi quy nhánh variant).
4. Kiểm tra `Order.Total > 0`/`OrderItem.UnitPrice > 0` cho mọi đơn hợp lệ sau fix (có thể thêm assertion/test).

## Links
- Source rules: [[BR-PRICING-06_cart-state-repricing-and-server-authority]], [[BR-PRICING-01_order-totals-and-discount-stacking]]
- Related: [[BR-CATALOG-05_admin-product-write-validation]], [[BR-CATALOG-01_display-price-sale]], [[FLOW-ORDER-01_checkout-order-finalization]], [[01-System-Design-Map]], [[00-Audit-Dashboard]]

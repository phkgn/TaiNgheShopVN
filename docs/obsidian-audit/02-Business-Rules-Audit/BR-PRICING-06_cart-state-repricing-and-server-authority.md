---
id: BR-PRICING-06
type: business-rule
severity: High
status: audited
source_files:
  - TaiNgheVN.Web/Services/DbCartService.cs
  - TaiNgheVN.Web/Services/SessionCartService.cs
  - TaiNgheVN.Core/Models/CartItem.cs
  - TaiNgheVN.Web/Controllers/CartController.cs
  - TaiNgheVN.Web/Controllers/CheckoutController.cs
  - TaiNgheVN.Web/Services/VnLocationsService.cs
  - TaiNgheVN.Web/Program.cs
  - TaiNgheVN.Web/Views/Cart/Index.cshtml
  - TaiNgheVN.Web/Views/Checkout/Index.cshtml
  - TaiNgheVN.Web/Views/Shared/Components/Cart/Default.cshtml
  - TaiNgheVN.Web/wwwroot/js/site.js
tags:
  - audit/pricing
  - business-rule
  - dimension/authorization-security
  - dimension/architecture-ssot
---

# BR-PRICING-06 — Nguồn giá giỏ hàng, chống sửa giá client & tái định giá khi đặt hàng

## Rule statement
- Khách đã đăng nhập: giỏ hàng lưu trong DB (`UserCarts/UserCartItems` chỉ lưu ProductId, VariantId, Quantity, AddedDate — **không lưu giá**); `DbCartService.GetDbCart` tính lại `UnitPrice` từ DB mỗi lần đọc (`CurrentPrice` + `PriceType` variant).
- Khách ẩn danh: giỏ lưu trong Session (`ShoppingCart` JSON) có `UnitPrice` snapshot tại thời điểm thêm (chỉ dùng để xem/tạm tính, không thể checkout vì `CheckoutController` có `[Authorize]`); đăng nhập sẽ merge item sang DB (`MergeSessionCartIntoDb`) bỏ giá Session.
- Khi đặt hàng (`PlaceOrder` / `PlaceOrderJson`): server **không tin** giá/số tiền client gửi; `PriceCartAsync` đọc DB lại từng Product/Variant, chặn sản phẩm không tồn tại, sản phẩm có biến thể mà không chọn biến thể, biến thể không thuộc sản phẩm, số lượng ≤ 0 và **giá hiệu lực** ≤ 0 (nhánh variant kiểm tra đúng; nhánh không variant kiểm tra nhầm `Product.Price` thay vì `CurrentPrice` → [[ISSUE-PRICING-009_checkout-nonvariant-price-guard-wrong-field]]); sau đó tính lại giảm thành viên (từ DB user), coupon (từ DB coupon + Session code), phí ship (từ `ShippingProvince/District`) và `GrandTotal`.
- Mọi bước tăng/giảm giỏ (add/update/change variant) kiểm tra tồn kho theo variant/product trước khi ghi; coupon trong Session được revalidate lại theo tổng giỏ mỗi lần thay đổi.

## Source of truth
- `TaiNgheVN.Web/Services/DbCartService.cs`: `GetCart` L40-45, `GetDbCart` L198-236 (tính giá), `MergeSessionCartIntoDb` L96-169, `AddItemDb` L238-262.
- `TaiNgheVN.Web/Services/SessionCartService.cs:23-54,90-93`; `Core/Models/CartItem.cs:12-16`.
- `TaiNgheVN.Web/Controllers/CheckoutController.cs`: `PriceCartAsync` L186-220, `ResolveCouponAsync` L222-232, `PlaceOrder` L344-563, `PlaceOrderJson` L1025-1186.
- `Program.cs:227-228` đăng ký `ICartService → DbCartService` (scoped).
- `CartController.cs`: `ResolvePriceAsync` L158-179, `Add/AddJson/BuyNow/ChangeVariant` L183-551, `RevalidateSessionCouponAsync` L132-156.

## Cross-layer matrix [UI | FE | API | BE | DB]

| Layer | Evidence | Verdict |
| :--- | :--- | :--- |
| UI | `Views/Cart/Index.cshtml:63,103,193-207` hiển thị `item.UnitPrice/Subtotal` lấy từ `_cart.GetCart()`; mini-cart offcanvas `site.js:506-537` lấy `/Cart/MiniCartJson` | Cart page authenticated = giá live DB; mini-cart bỏ giảm thành viên → [[ISSUE-PRICING-007_cart-summary-omits-membership-discount]] |
| FE | `Checkout/Index.cshtml:280-297` gọi `/Checkout/SummaryJson` khi đổi địa chỉ; form POST không gửi giá/tổng; `Checkout/Index.cshtml:367` sinh `idempotencyKey` | Không có đường sửa giá qua client [Verified] |
| API | `PlaceOrderJson` nhận `PlaceOrderJsonDto` (`CheckoutController.cs:883-895`) chỉ gồm địa chỉ/thanh toán/addressId — không có trường giá; `OrdersApiController` chỉ đọc | [Verified] an toàn |
| BE | `PriceCartAsync:186-220` + `CreateOrderAsync:234-340` (transaction, trừ kho, tăng `TimesUsed`, ghi `OrderItem.UnitPrice` snapshot); `PlaceOrder:406-415` validate enum `PaymentMethod`; `PlaceOrderJson:1061-1069` validate độ dài + `VnPhone.IsValid` + `Enum.TryParse` | Khớp; nhưng vùng ship/địa giới không validate → [[ISSUE-PRICING-001_shipping-zone-client-controlled-not-persisted]] |
| DB | `AppDbContext.cs:235-248` `UserCartItem` không có cột giá, unique `(UserCartId, ProductId, VariantId)`; `OrderItem.UnitPrice` là snapshot giá lúc đặt; `Order` không có cột giá client gửi | Giá do BE quyết định [Verified] |

## Consistency verdict
- **Nhất quán [Verified]:** không tìm thấy đường bypass giá phía client — form/JSON không bind các trường `Subtotal/DiscountAmount/GrandTotal` vào quyết định tạo đơn (`CheckoutViewModel` có các property này nhưng `PlaceOrder` ghi đè lại toàn bộ `435-448` trước khi dùng; `CreateOrderAsync` chỉ nhận tham số server tính). `PlaceOrder` và `PlaceOrderJson` dùng chung `PriceCartAsync`, `ResolveCouponAsync`, `CreateOrderAsync` nên công thức không lệch giữa 2 đường. `PaymentMethod` được kiểm tra enum ở cả 2 nhánh. Đơn lưu `OrderItem.UnitPrice` snapshot nên đổi giá sau này không làm đổi đơn cũ.
- **Điểm lệch/khác biệt cần lưu ý:**
  1. `PriceCartAsync:214` kiểm tra `product.Price <= 0` nhưng ghi `product.CurrentPrice` ở nhánh không variant → guard vô hiệu khi `SalePrice ≤ 0` → [[ISSUE-PRICING-009_checkout-nonvariant-price-guard-wrong-field]]. `CartController.ResolvePriceAsync:178` và nhánh `Add/BuyNow` cũng không chặn `CurrentPrice <= 0`. [Verified]
  2. Guest cart dùng `UnitPrice` snapshot Session (`SessionCartService.cs:41-50`) nên nếu giá/sale đổi trong lúc khách chưa đăng nhập, giỏ hiển thị giá cũ; khi đăng nhập, `MergeSessionCartIntoDb` chỉ chuyển ProductId/VariantId/Quantity (không chuyển giá) và `GetDbCart` tính lại giá live. Đây là chủ ý (comment `DbCartService.cs:114-115`) nhưng giá hiển thị trước/sau đăng nhập có thể nhảy. [Verified]
  3. Mini-cart/`BuildCartSummary` tính tổng không có giảm thành viên và không revalidate coupon → [[ISSUE-PRICING-007_cart-summary-omits-membership-discount]].
  4. Giỏ authenticated merge khi login không clamp tổng số lượng theo tồn kho (`MergeSessionCartIntoDb:144-162` dùng `SafeAdd`); `AddJson/UpdateQuantity` có check tồn kho nhưng riêng merge thì không; `PlaceOrder` kiểm tra lại tồn kho trước tạo đơn nên không oversell, chỉ lệch hiển thị. [Verified — liên quan cart-checkout worker]

## Gaps/edge cases
- **Rủi ro trùng lặp công thức giá variant:** logic `PriceType switch { base, extra, _ }` được lặp ở 9 nơi (`Product.EffectiveVariantPrice:63-68`, `ProductVariant.EffectivePrice:50-55`, `CartController.ResolvePriceAsync:166-171`, `Add:325-330`, `BuyNow:390-395`, `ChangeVariant:479-484`, `ChangeVariantJson:536`, `DbCartService.GetDbCart:215-222`, `CheckoutController.PriceCartAsync:200-205`, `AccountController.Reorder:552-554`, `ProductsController.Variants:630-635`). Hiện tất cả khớp nhau, nhưng đổi quy tắc giá cần sửa đồng loạt.
- **`AccountController.Reorder:552-558`** định giá live DB và thêm thẳng vào giỏ DB qua `AddItem` không check tồn kho còn lại (chỉ check >0) — sẽ được `PlaceOrder`/`UpdateQuantity` kiểm tra lại; hiển thị giỏ có thể vượt tồn kho.
- **Idempotency & in-flight lock:** `PlaceOrder:496-514` và `PlaceOrderJson:1127-1143` khóa theo `userId:idempotencyKey` trong RAM (`ConcurrentDictionary`) — single-instance; đa instance không chặn chéo (thuộc order flow, xem [[FLOW-ORDER-01_checkout-order-finalization]]).
- **Không tin `ShippingWard/Detail/Address`:** `ComposeShippingAddress` chỉ ghép chuỗi khi `ShippingAddress` trống; không kiểm tra khớp với Tỉnh/Quận dùng tính phí.
- **Guest cart không checkout được:** `[Authorize]` trên `CheckoutController` (`CheckoutController.cs:26`); `MergeSessionCartIntoDb` được gọi sau đăng nhập/đăng ký/OAuth/2FA (`AccountController.cs:84,158,232,297,696,713`) để chuyển giỏ Session sang DB (bỏ giá snapshot Session) — đúng thiết kế.

## Linked issues
- [[ISSUE-PRICING-001_shipping-zone-client-controlled-not-persisted]]
- [[ISSUE-PRICING-007_cart-summary-omits-membership-discount]]
- [[ISSUE-PRICING-009_checkout-nonvariant-price-guard-wrong-field]]
- [[ISSUE-PRICING-004_demo-seed-order-pricing-drift]]

## Evidence
- `TaiNgheVN.Web/Services/DbCartService.cs:40-45,96-169,198-236,238-262`.
- `TaiNgheVN.Web/Services/SessionCartService.cs:23-54,90-99`; `Core/Models/CartItem.cs:6-19`.
- `TaiNgheVN.Web/Controllers/CheckoutController.cs:186-232,234-340,343-563,883-895,1025-1186`.
- `TaiNgheVN.Web/Controllers/CartController.cs:132-179,183-278,290-551`.
- `TaiNgheVN.Web/Program.cs:227-228`; `AppDbContext.cs:224-248`.
- `Views/Checkout/Index.cshtml:280-297,363-393`; `wwwroot/js/site.js:506-541`.

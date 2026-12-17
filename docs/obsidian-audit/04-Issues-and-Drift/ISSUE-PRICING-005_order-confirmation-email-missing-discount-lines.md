---
id: ISSUE-PRICING-005
type: issue
severity: Low
status: open
source_files:
  - TaiNgheVN.Web/Controllers/CheckoutController.cs
  - TaiNgheVN.Core/Entities/Order.cs
  - TaiNgheVN.Core/Pricing/OrderMath.cs
tags:
  - audit/pricing
  - audit/issue
  - dimension/business-logic
  - dimension/cross-layer
---

# ISSUE-PRICING-005 — Email xác nhận đơn hàng không in dòng giảm thành viên/coupon nên tổng tiền không khớp tạm tính

## Summary
`CheckoutController.SendOrderConfirmationEmailAsync` dựng HTML gồm bảng sản phẩm (đơn giá gộp `OrderItem.UnitPrice`), dòng "Tạm tính: `order.Total`", dòng "Phí vận chuyển: `order.ShippingFee`" và "Tổng thanh toán: `order.DiscountedTotal`". Email **không** có dòng giảm giá thành viên (`MembershipDiscountAmount`) và giảm coupon (`CouponDiscountAmount`) dù `DiscountedTotal` đã trừ hai khoản này. Khách nhận email thấy tổng tiền nhỏ hơn (tạm tính + ship) mà không có giải thích; đơn giảm 100k hiển thị lệch 100k.

## Severity rationale
- **Low**: không làm sai số tiền thu (email chỉ hiển thị; `DiscountedTotal` và đơn đúng), nhưng gây mơ hồ/hiểu nhầm tài chính cho khách, có thể phát sinh khiếu nại/CSKH và đối chiếu hoá đơn email vs web lệch.

## Evidence (`[Verified]`)
- `TaiNgheVN.Web/Controllers/CheckoutController.cs:846-880` (`SendOrderConfirmationEmailAsync`):
  - L852-857: bảng items dùng `oi.UnitPrice` (giá gộp, chưa trừ giảm cấp đơn) × SL.
  - L858: `var shipLine = order.ShippingFee == 0 ? "Miễn phí" : ...`.
  - L867: `<p><strong>Tạm tính:</strong> {order.Total:N0} ₫</p>`.
  - L868: `<p><strong>Phí vận chuyển:</strong> {shipLine}</p>`.
  - L869: `<p><strong>Tổng thanh toán:</strong> {order.DiscountedTotal:N0} ₫</p>`.
  - Không có dòng nào đọc `order.DiscountPercent`, `OrderMath.EffectiveMembershipDiscount(order)`, `order.CouponCode`, `OrderMath.EffectiveCouponDiscount(order)`.
- Ngữ cảnh dữ liệu: `CheckoutController.CreateOrderAsync:254-273` lưu `MembershipDiscountAmount`, `CouponCode`, `CouponDiscountAmount`, `ShippingFee`; `DiscountedTotal = goodsTotal + ship` (`239-241`). Vì vậy `order.ShippingFee + order.Total > order.DiscountedTotal` mỗi khi có giảm giá.
- So sánh view web: `Views/Checkout/Success.cshtml:233-256` in đủ Tạm tính, Giảm giá thành viên (nếu `DiscountPercent > 0`), Mã giảm giá (nếu có), Phí vận chuyển, Thành tiền; `Views/Account/OrderDetails.cshtml:197-224`, `Areas/Admin/Views/Orders/Details.cshtml:184-216`, `PrintInvoice.cshtml:121-157` cũng in đủ các dòng giảm giá. Email là bản duy nhất thiếu.
- Gọi gửi email: `PlaceOrder:532` và `PlaceOrderJson:1153` (sau khi tạo đơn, trước redirect/JSON).
- Không có test nào kiểm tra nội dung HTML email.

## Expected vs Actual
- **Expected:** Email xác nhận phản ánh đúng cấu trúc giá giống trang Success/OrderDetails: Tạm tính → Giảm giá thành viên (kèm %) → Mã giảm giá (kèm mã/%) → Phí vận chuyển → Tổng thanh toán = `DiscountedTotal`, dùng `OrderMath.EffectiveMembershipDiscount/EffectiveCouponDiscount` để tương thích đơn cũ.
- **Actual:** Email chỉ in Tạm tính, Phí vận chuyển, Tổng thanh toán; thiếu các dòng giảm giá nên tổng không thể suy ra từ các dòng trước.

## Failure scenario & impact
1. Khách hạng Bạc mua đơn subtotal 1.000.000₫ (3% = 30.000₫), phí ship 0 (freeship ≥300k), dùng coupon 10% (100.000₫) → `DiscountedTotal = 870.000₫`.
2. Email hiển thị: Tạm tính 1.000.000₫; Phí vận chuyển Miễn phí; Tổng thanh toán 870.000₫. Khách không thấy 30.000₫ giảm thành viên và 100.000₫ giảm coupon → thấy "mất" 130.000₫ không rõ lý do (hoặc tưởng shop tính sai).
3. Nếu khách mở web Success thấy đủ dòng giảm, nhưng email lưu lại làm bằng chứng đối chiếu lại thiếu → khó xử lý khiếu nại.
4. Với đơn COD, email cũng là căn cứ khách chuẩn bị tiền; số tổng đúng nhưng giải thích thiếu.

## Drift dimension
- **Cross-layer contract drift** (email presentation vs Success/OrderDetails/Invoice/Order snapshot).
- **Business logic consistency** (bỏ qua snapshot giảm giá đã lưu trên Order).

## Recommended fix
1. Trong `SendOrderConfirmationEmailAsync`, thêm các dòng:
   - `var memberDiscount = OrderMath.EffectiveMembershipDiscount(order);` nếu `order.DiscountPercent > 0 || memberDiscount > 0` → row "Giảm giá thành viên (@order.DiscountPercent%)" = `-memberDiscount`.
   - `var couponDiscount = OrderMath.EffectiveCouponDiscount(order);` nếu `!string.IsNullOrEmpty(order.CouponCode) || couponDiscount > 0` → row "Mã giảm giá @order.CouponCode (@order.CouponDiscountPercent%)" = `-couponDiscount`.
   - Đảm bảo tổng các dòng khớp `order.DiscountedTotal` (dùng `GoodsPaidTotal` nếu cần hiển thị "Tạm tính hàng sau giảm").
2. Trích helper dùng chung cho "breakdown tiền" (hiện lặp ở Success/OrderDetails/Admin Details/PrintInvoice/email) để tránh lệch tiếp.
3. Thêm test đơn vị cho HTML email với đơn có cả membership + coupon + ship, assert chứa các chuỗi giảm giá và tổng khớp.

## Verification steps
1. Đặt đơn test có membership discount + coupon + shipping fee → gửi email qua `LocalFileEmailSender` (`wwwroot/sent-emails`), mở HTML kiểm tra có 2 dòng giảm giá và tổng = `DiscountedTotal`.
2. Cộng các dòng số học trong email: Tạm tính − giảm thành viên − giảm coupon + phí ship == Tổng thanh toán.
3. Đơn legacy (snapshot = 0, có `DiscountPercent`/`CouponDiscountPercent`): email vẫn hiển thị giảm qua fallback `Effective*`.
4. Đơn không giảm: email không hiện dòng giảm (không nhiễu).

## Links
- Source rule: [[BR-PRICING-01_order-totals-and-discount-stacking]], [[BR-PRICING-05_currency-rounding-tax-and-reporting-interface]]
- Related: [[FLOW-ORDER-01_checkout-order-finalization]], [[FLOW-ORDER-03_order-views-and-api]], [[01-System-Design-Map]], [[00-Audit-Dashboard]]

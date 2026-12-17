---
id: BR-PRICING-01
type: business-rule
severity: High
status: audited
source_files:
  - TaiNgheVN.Core/Pricing/OrderMath.cs
  - TaiNgheVN.Core/Entities/Order.cs
  - TaiNgheVN.Core/Entities/MembershipLevel.cs
  - TaiNgheVN.Core/Entities/Coupon.cs
  - TaiNgheVN.Web/Controllers/CheckoutController.cs
  - TaiNgheVN.Web/Controllers/CartController.cs
  - TaiNgheVN.Web/Controllers/AccountController.cs
  - TaiNgheVN.Web/Controllers/ReturnsController.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/OrdersController.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/ReturnsController.cs
  - TaiNgheVN.Web/Areas/Admin/Views/Orders/Details.cshtml
  - TaiNgheVN.Web/Areas/Admin/Views/Orders/PrintInvoice.cshtml
  - TaiNgheVN.Web/Views/Checkout/Index.cshtml
  - TaiNgheVN.Web/Views/Checkout/Success.cshtml
  - TaiNgheVN.Web/Views/Account/OrderDetails.cshtml
  - TaiNgheVN.Web/Views/Orders/Details.cshtml
  - TaiNgheVN.Web/Controllers/Api/OrdersApiController.cs
  - TaiNgheVN.Web/Data/DemoDataSeeder.cs
tags:
  - audit/pricing
  - business-rule
  - dimension/business-logic
  - dimension/cross-layer
---

# BR-PRICING-01 — Công thức tổng đơn hàng & xếp chồng giảm giá thành viên + coupon

## Rule statement
- `Order.Total` = tạm tính tiền hàng tại thời điểm tạo đơn (giá hiệu lực `Product.CurrentPrice` / `ProductVariant.EffectivePrice` × SL, **chưa** trừ giảm giá, **chưa** gồm phí ship).
- Giảm thành viên = `floor(subtotal × pct / 100)`, trần theo hạng (Bạc 3% / tối đa 250.000₫, Vàng 5% / tối đa 500.000₫, Đồng 0%).
- Giảm coupon = `floor(subtotal × couponPct / 100)`, trần `Coupon.MaxDiscountAmount` nếu > 0.
- Hai giảm giá **xếp chồng cộng dồn trên cùng subtotal trước giảm** (không tính lũy tiến): `goodsTotal = max(0, subtotal − memberDisc − couponDisc)`.
- `Order.DiscountedTotal = goodsTotal + ShippingFee` (phí ship ≥ 0) = tổng phải thu khách.
- Mỗi đơn lưu snapshot: `DiscountPercent`, `MembershipDiscountAmount`, `CouponCode`, `CouponDiscountPercent`, `CouponDiscountAmount`, `ShippingFee`, `PointsEarned`; đơn cũ chưa có snapshot dùng fallback `EffectiveMembershipDiscount/EffectiveCouponDiscount`.

## Source of truth
- `TaiNgheVN.Core/Pricing/OrderMath.cs`: `MembershipDiscountAmount` L10-25, `CouponDiscountAmount` L27-35, `GrandTotal` L40-45, `GrandTotalWithShipping` L50-53, `GoodsPaidTotal` L58-59, `EffectiveCouponDiscount` L64-69, `EffectiveMembershipDiscount` L74-78, `RecordedMembershipDiscount` L83-89.
- `CheckoutController.cs`: `CreateOrderAsync` L239-273 (snapshot), `PlaceOrder` L428-433, `BuildCheckoutSummary` L897-924.
- `MembershipLevel.cs`: `MembershipHelper` L16-76 (pct/trần theo hạng).
- `Order.cs` L11-35 (các cột snapshot).

## Cross-layer matrix [UI | FE | API | BE | DB]

| Layer | Evidence | Verdict |
| :--- | :--- | :--- |
| UI | `Views/Checkout/Index.cshtml:195-232` hiển thị tạm tính, giảm thành viên, giảm coupon (kèm trần), phí ship, tổng; `Success.cshtml:229-258`, `Account/OrderDetails.cshtml:197-224`, `Admin/Orders/Details.cshtml:184-216`, `PrintInvoice.cshtml:121-157` đều render snapshot bằng `Effective*` (trừ `PrintInvoice` VAT xem BR-PRICING-05) | Khớp `OrderMath` [Verified] |
| FE | `Checkout/Index.cshtml:280-340` JS chỉ gọi `/Checkout/SummaryJson` để cập nhật tạm tính/ship; không tự tính công thức; nút coupon gọi `/Cart/ApplyCouponJson` (`343-361`) | Không có công thức ở JS [Verified] |
| API | `Api/OrdersApiController.cs:36-46,55-68` trả `Total`, `ShippingFee`, `DiscountedTotal`, `membershipDiscountAmount = EffectiveMembershipDiscount`, `couponDiscountAmount = EffectiveCouponDiscount` | Khớp BE [Verified] |
| BE | `CheckoutController.PlaceOrder` L428-433 và `PlaceOrderJson` L1087-1091 dùng chung `OrderMath`; `CreateOrderAsync` L239-241 ghi `Total=subtotal`, `DiscountedTotal=goodsTotal+ship`; `CartController.BuildCartSummary` L78-113 lại tính riêng (truyền membership=0) | Lệch phạm vi cart → [[ISSUE-PRICING-007_cart-summary-omits-membership-discount]] |
| DB | `AppDbContext.cs:81-101` lưu `Total`, `DiscountedTotal`, `DiscountPercent`, `MembershipDiscountAmount`, `CouponCode`, `CouponDiscountPercent`, `CouponDiscountAmount`, `ShippingFee`; không CHECK ràng buộc tổng/trần | Không enforce ở DB [Verified] |

## Consistency verdict
- **Nhất quán [Verified]:** checkout web, checkout JSON, email/success/order-detail views và REST API cùng dùng `OrderMath` + snapshot; công thức xếp chồng additive được test ở `PricingTests.cs:47-95` và `SwarmHardeningTests.cs`.
- **Lệch/Drift đã xác nhận:**
  1. Dead view `Views/Orders/Details.cshtml:8-9` tự tính `Total * pct / 100` bỏ trần + bỏ phí ship → [[ISSUE-ORDER-006_legacy-orders-controller-broken-hidden-repo-method]].
  2. Email xác nhận chỉ in Tạm tính + ship + Tổng (không in 2 dòng giảm giá) → [[ISSUE-PRICING-005_order-confirmation-email-missing-discount-lines]].
  3. `DemoDataSeeder` sinh đơn demo bỏ trần, bỏ snapshot, bỏ phí ship → [[ISSUE-PRICING-004_demo-seed-order-pricing-drift]].
  4. Làm tròn giảm giá cắt xuống (`(long)decimal`) nhưng refund làm tròn `AwayFromZero` → [[ISSUE-PRICING-008_rounding-truncation-vs-refund-awayfromzero]].
  5. Cart page/mini-cart không trừ giảm thành viên khỏi "Tổng cộng"/`finalTotal` → [[ISSUE-PRICING-007_cart-summary-omits-membership-discount]].

## Gaps/edge cases
- **Clamp 0 làm snapshot vượt thực tế:** subtotal 100.000₫, membership 5.000₫ + coupon 100% (100.000₫) → `GrandTotal` clamp 0 nhưng snapshot lưu `MembershipDiscountAmount=5.000`, `CouponDiscountAmount=100.000`; tổng giảm hiển thị 105.000 > tạm tính; `GoodsPaidTotal` = 0 nên refund = 0 và points = 0 (an toàn) nhưng báo cáo/UI "tổng giảm" thổi phồng. Không có guard chặn coupon 100% + MinOrderAmount=0.
- **Thứ tự/trần không thống nhất khi trần thấp:** cả hai giảm tính trên subtotal trước giảm (không tính trên số còn lại sau giảm) — đúng FAQ `Home/Faq.cshtml:9` ("áp dụng đồng thời"), nhưng không có trần tổng giảm ≤ subtotal ở mức từng phần.
- **Đơn legacy:** fallback `EffectiveCouponDiscount` bỏ qua trần (đúng vì cột `MaxDiscountAmount` chỉ có sau migration `20261217030400`); fallback `RecordedMembershipDiscount` dựa `order.Total − GoodsPaidTotal` có thể âm/lệch nếu dữ liệu cũ bất thường.
- **Naming:** `DiscountedTotal` bao gồm phí ship (không phải chỉ tiền hàng sau giảm) → dễ hiểu nhầm khi tích hợp; không có `Tax`/`VatAmount` trong snapshot (BR-PRICING-05).
- **Subtotal ≤ 0 clamp im lặng:** nếu giá hiệu lực ≤ 0 lọt vào (xem [[ISSUE-PRICING-009_checkout-nonvariant-price-guard-wrong-field]]), `GrandTotal` trả 0 không báo lỗi và tổng đơn chỉ còn phí ship (hoặc 0₫ nếu freeship); `Order.Total` có thể âm.
- **Báo cáo:** doanh thu Admin dùng `DiscountedTotal` (gồm ship) — định nghĩa thuộc [[BR-ADMIN-01_revenue-order-metric-definition]].

## Linked issues
- [[ISSUE-PRICING-004_demo-seed-order-pricing-drift]]
- [[ISSUE-PRICING-005_order-confirmation-email-missing-discount-lines]]
- [[ISSUE-PRICING-007_cart-summary-omits-membership-discount]]
- [[ISSUE-PRICING-008_rounding-truncation-vs-refund-awayfromzero]]
- [[ISSUE-PRICING-009_checkout-nonvariant-price-guard-wrong-field]]
- [[ISSUE-ORDER-006_legacy-orders-controller-broken-hidden-repo-method]]
- [[ISSUE-ORDER-009_print-invoice-tax-hardcoded-misleading]]

## Evidence
- `TaiNgheVN.Core/Pricing/OrderMath.cs:10-89`.
- `TaiNgheVN.Web/Controllers/CheckoutController.cs:239-273,428-433,897-948`.
- `TaiNgheVN.Web/Areas/Admin/Views/Orders/Details.cshtml:184-216`; `Views/Account/OrderDetails.cshtml:197-224`; `Views/Checkout/Success.cshtml:229-258`.
- `TaiNgheVN.Web/Controllers/CartController.cs:78-113`; `Views/Cart/Index.cshtml:6-13,193-208`.
- `TaiNgheVN.Web/Data/DemoDataSeeder.cs:358-376`.
- Tests: `TaiNgheVN.Tests/PricingTests.cs:46-95,164-178`; `VnLocationsAndShippingTests.cs:124-146`; `SwarmHardeningTests.cs:25-60`.

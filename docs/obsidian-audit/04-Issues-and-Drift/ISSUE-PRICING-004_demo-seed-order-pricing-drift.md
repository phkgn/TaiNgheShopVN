---
id: ISSUE-PRICING-004
type: issue
severity: Low
status: fixed
fixed_at: 2026-12-18
fixed_commit: f67c9ba
source_files:
  - TaiNgheVN.Web/Data/DemoDataSeeder.cs
  - TaiNgheVN.Core/Pricing/OrderMath.cs
  - TaiNgheVN.Core/Entities/Order.cs
  - TaiNgheVN.Web/Controllers/CheckoutController.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/DashboardController.cs
tags:
  - audit/pricing
  - audit/issue
  - dimension/business-logic
  - dimension/data-integrity
  - seed-data
---

# ISSUE-PRICING-004 — DemoDataSeeder sinh đơn hàng bỏ qua trần giảm giá, bỏ snapshot giảm giá, không có phí ship và vượt MaxUsage coupon

## Summary
`DemoDataSeeder.EnsureOrdersAsync` tự tính giảm thành viên/coupon bằng `subtotal * pct / 100` (không qua `OrderMath` nên **không áp trần** `250.000/500.000` và `Coupon.MaxDiscountAmount`), không ghi `Order.MembershipDiscountAmount`/`Order.CouponDiscountAmount` (để mặc định 0), luôn để `ShippingFee = 0` (không gọi `ShippingFeeCalculator` theo địa chỉ khách), chọn coupon chỉ theo `MinOrderAmount ≤ subtotal` mà **không kiểm tra `MaxUsage` còn lượt** rồi cộng dồn `TimesUsed` có thể vượt `MaxUsage`. Kết quả: dữ liệu demo lệch công thức runtime (CheckoutController), làm sai lệch Dashboard/Reports/demo UI và che giấu drift khi test tay.

## Severity rationale
- **Low**: chỉ chạy ở Development (`Program.cs:653-657`), không tác động đơn khách thật. Tuy nhiên đây là dữ liệu mặc định để demo/QA đọc báo cáo, đối soát refund/điểm và kiểm thử UI, nên có thể dẫn tới kết luận sai về công thức; dễ sửa, rủi ro thấp.

## Evidence (`[Verified]`)
- **Không dùng `OrderMath` / không trần:**
  - `TaiNgheVN.Web/Data/DemoDataSeeder.cs:358-366`:
    - `var membershipAmount = subtotal * membershipPct / 100;`
    - `var couponAmount = subtotal * couponPct / 100;`
    - `var grandTotal = Math.Max(0, subtotal - membershipAmount - couponAmount);`
  - So sánh runtime: `CheckoutController.cs:428-433` dùng `OrderMath.MembershipDiscountAmount(subtotal, level)` (trần 250k/500k), `OrderMath.CouponDiscountAmount(subtotal, pct, coupon.MaxDiscountAmount)`, `OrderMath.GrandTotalWithShipping(...)`.
- **Không ghi snapshot giảm giá:**
  - `DemoDataSeeder.cs:368-373` gán `Total`, `DiscountedTotal`, `DiscountPercent`, `CouponCode`, `CouponDiscountPercent`, `PointsEarned` — **không** gán `MembershipDiscountAmount`, `CouponDiscountAmount`, `ShippingFee`.
  - `Order.cs:20,29,32` các cột mặc định 0; `CheckoutController.cs:261,264,265` ghi đủ ba snapshot.
  - `OrderMath.EffectiveMembershipDiscount/EffectiveCouponDiscount` (`OrderMath.cs:64-78`) vì snapshot 0 sẽ fallback tính lại không trần → view/API hiển thị giảm khác với số thực sự trừ khỏi `DiscountedTotal` (membership fallback còn trừ coupon tính lại không trần theo `RecordedMembershipDiscount`).
- **Không có phí ship:** `DemoDataSeeder.cs` không hề gán `order.ShippingFee`/không gọi `ShippingFeeCalculator`; mọi đơn demo có `ShippingFee = 0` dù `Province/District` đa dạng (`DemoDataSeeder.cs:32-42`). Trong khi đơn thật: `CheckoutController.cs:432,265` ghi phí theo địa chỉ + hạng.
- **Coupon vượt MaxUsage:** `DemoDataSeeder.cs:277-279,359-361`: `coupons` lọc `IsActive && (ExpiryDate == null || ExpiryDate > DateTime.UtcNow)`, không lọc `MaxUsage`/`TimesUsed`; chọn ngẫu nhiên theo `MinOrderAmount <= subtotal`; cuối cùng `couponUse[coupon.Id]++` rồi `coupon.TimesUsed += used` (`385-389`) — có thể vượt `MaxUsage` (seed `EnsureCouponsAsync:996-1017` đặt `Used` ban đầu + `MaxUsage`).
- **PointsEarned:** `DemoDataSeeder.cs:373` `(int)(grandTotal / 10_000)` trên `grandTotal` tính bằng công thức không trần và không ship — chưa khớp `CheckoutController.cs:252-253` `(int)(goodsTotal / 10_000)` khi có trần; trường hợp thường (không chạm trần, seed coupons `MaxDiscountAmount = 0`) may khớp base hàng hóa.
- Chạy dev: `Program.cs:653-657` gọi `DemoDataSeeder.SeedAsync` mỗi lần start khi `env.IsDevelopment()`.

## Expected vs Actual
- **Expected:** Seeder dùng chính `OrderMath`/`ShippingFeeCalculator` (cùng công thức runtime): tính `membershipDiscount = OrderMath.MembershipDiscountAmount(subtotal, level)`, `couponDiscount = OrderMath.CouponDiscountAmount(subtotal, coupon?.DiscountPercent ?? 0, coupon?.MaxDiscountAmount ?? 0)`, `shippingFee = ShippingFeeCalculator.Calculate(province, district, subtotal, level).Fee`, `DiscountedTotal = OrderMath.GrandTotalWithShipping(...)`; ghi đủ snapshot `MembershipDiscountAmount`, `CouponDiscountAmount`, `ShippingFee`; chỉ chọn coupon còn lượt (`MaxUsage == 0 || TimesUsed < MaxUsage`) và không tăng quá `MaxUsage`; `PointsEarned` cùng công thức.
- **Actual:** Công thức riêng không trần, thiếu snapshot (mặc định 0), ship luôn 0, chọn coupon không check lượt còn lại → có thể `TimesUsed > MaxUsage`, và view/API đọc fallback khác số tiền đã trừ.

## Failure scenario & impact
1. Đơn demo có subtotal 12.000.000₫, user hạng Bạc (3% → 360.000₫ nhưng trần 250.000₫): seeder trừ 360.000₫, `DiscountedTotal` thấp hơn thực tế 110.000₫; `EffectiveMembershipDiscount` (fallback) trả 360.000₫ trong khi đơn thật chỉ được giảm 250.000₫ → demo UI/test tay xác nhận sai "trần".
2. Đơn demo dùng coupon có `MaxDiscountAmount=60.000` (nếu admin tạo): seeder bỏ trần → giảm vượt trần; báo cáo doanh thu demo thấp hơn.
3. Mọi đơn demo `ShippingFee = 0`; Dashboard/Reports "doanh thu" = `DiscountedTotal` (hàng sau giảm) không có phần ship → demo không phản ánh doanh thu thật (gồm ship), và đơn demo hiển thị "Miễn phí" vận chuyển cho cả địa chỉ Hà Giang.
4. Coupon `VIP20` (`MaxUsage=50`, seed `Used` + nhiều đơn demo) có thể có `TimesUsed > MaxUsage`; sau seed coupon hiển thị "đã hết lượt" nhưng các đơn demo vẫn gắn `CouponCode = VIP20` → `EffectiveCouponDiscount` vẫn tính giảm cho đơn; báo cáo/CSV coupon lệch.
5. QA dùng dữ liệu demo để kiểm chứng BR-PRICING-01/02/03 → thấy kết quả khác runtime, có thể "sửa" code đúng theo seed sai.

## Drift dimension
- **Business logic consistency** (công thức seed ≠ công thức runtime; snapshot thiếu).
- **Data integrity / seed-data** (coupon `TimesUsed` vượt `MaxUsage`, `DiscountedTotal` không tái lập được từ snapshot).
- **Cross-layer** (UI/API fallback `Effective*` hiển thị số khác phần đã trừ trong `DiscountedTotal`).

## Recommended fix
1. Trong `DemoDataSeeder.EnsureOrdersAsync` thay 4 dòng tính tay bằng:
   - `var level = user.MembershipLevel;`
   - `var membershipAmount = OrderMath.MembershipDiscountAmount(subtotal, level);`
   - `var couponPct = coupon?.DiscountPercent ?? 0; var couponAmount = OrderMath.CouponDiscountAmount(subtotal, couponPct, coupon?.MaxDiscountAmount ?? 0);`
   - `var ship = ShippingFeeCalculator.Calculate(addrProvince, addrDistrict, subtotal, level).Fee;`
   - `var goodsTotal = OrderMath.GrandTotal(subtotal, membershipAmount, couponAmount); order.DiscountedTotal = OrderMath.GrandTotalWithShipping(subtotal, membershipAmount, couponAmount, ship);`
2. Gán đủ snapshot: `order.MembershipDiscountAmount = membershipAmount; order.CouponDiscountAmount = couponAmount; order.ShippingFee = ship; order.DiscountPercent = MembershipHelper.GetDiscountPercent(level); order.PointsEarned = (int)(goodsTotal / 10_000);`.
3. Lọc coupon còn lượt khi chọn: thêm `(c.MaxUsage == 0 || c.TimesUsed + usedSoFar < c.MaxUsage)` (đếm theo lượt dự định dùng) hoặc đơn giản bỏ coupon khỏi seed; đảm bảo `TimesUsed <= MaxUsage`.
4. (Tuỳ chọn) Sinh đơn demo dùng đúng `OrderMath` + test invariant cho seed.

## Verification steps
1. Xoá DB dev, chạy app → `DemoDataSeeder.SeedAsync`.
2. Với mọi `Order` demo: `MembershipDiscountAmount == OrderMath.MembershipDiscountAmount(Total, MembershipHelper.GetLevel(user.MembershipPoints))`, `CouponDiscountAmount ≤ Coupon.MaxDiscountAmount` (nếu >0), `DiscountedTotal == OrderMath.GrandTotalWithShipping(Total, MembershipDiscountAmount, CouponDiscountAmount, ShippingFee)`.
3. Với mọi coupon: `MaxUsage == 0 || TimesUsed <= MaxUsage`.
4. Đơn demo ở Hà Giang có `ShippingFee = 35.000` (nếu subtotal dưới ngưỡng theo hạng) hoặc 0 nếu đạt freeship.
5. API `/api/orders` trả `membershipDiscountAmount/couponDiscountAmount` khớp snapshot đã lưu.

## Links
- Source rules:
  - [[BR-PRICING-01_order-totals-and-discount-stacking]]
  - [[BR-PRICING-04_membership-points-and-tier-perks]]
  - [[BR-PRICING-06_cart-state-repricing-and-server-authority]]
- Related:
  - [[BR-PRICING-02_shipping-fee-tiers-and-freeship-thresholds]]
  - [[BR-PRICING-03_coupon-validity-limits-and-usage-lifecycle]]
  - [[BR-ADMIN-01_revenue-order-metric-definition]]
  - [[01-System-Design-Map]]
  - [[00-Audit-Dashboard]]
- Resolved by: [[ISSUE-DB-013_demo-seed-stock-log-inconsistency]]

> **Resolved by [[ISSUE-DB-013_demo-seed-stock-log-inconsistency]]** — cùng fix `f67c9ba` (batch wave 15-16): `DemoDataSeeder.EnsureOrders` seed đơn demo với pricing/giảm giá/snapshot khớp `OrderMath`/checkout, trừ kho qua `StockService` + `StockLog`/Sale log trong transaction; xem `## Fix Verification` trong canonical.

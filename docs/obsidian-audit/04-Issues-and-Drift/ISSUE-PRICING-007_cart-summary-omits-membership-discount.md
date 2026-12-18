---
id: ISSUE-PRICING-007
type: issue
severity: Medium
status: fixed
fixed_at: 2026-12-18
fixed_commit: f0b8fe2
source_files:
  - TaiNgheVN.Web/Controllers/CartController.cs
  - TaiNgheVN.Web/Views/Cart/Index.cshtml
  - TaiNgheVN.Web/Views/Checkout/Index.cshtml
  - TaiNgheVN.Web/Controllers/CheckoutController.cs
  - TaiNgheVN.Core/Pricing/OrderMath.cs
  - TaiNgheVN.Web/wwwroot/js/site.js
tags:
  - audit/pricing
  - audit/issue
  - dimension/business-logic
  - dimension/cross-layer
  - dimension/architecture-ssot
---

# ISSUE-PRICING-007 — Tổng tiền cart/mini-cart bỏ hoàn toàn giảm giá thành viên; MiniCartJson còn hiển thị coupon từ Session không revalidate

## Summary
`CartController.BuildCartSummary` (nguồn của `/Cart/MiniCartJson` và payload `cart` của mọi JSON add/update/apply/remove) tính `finalTotal = OrderMath.GrandTotal(subtotal, 0, couponAmount)` — **luôn truyền `membershipDiscount = 0`** dù user đã đăng nhập. `Views/Cart/Index.cshtml:11` cũng tính `finalTotal = OrderMath.GrandTotal(total, 0, couponAmount)`. Trong khi đó `CheckoutController.Index/SummaryJson/PlaceOrder` trừ thêm giảm giá thành viên theo hạng (Bạc 3%, Vàng 5%, có trần). Mini-cart/offcanvas (`site.js:537`) lấy `finalTotalFormatted` này làm "Tổng" → khách Bạc/Vàng thấy tổng ở cart/mini-cart cao hơn tổng sẽ trả ở checkout. Ngoài ra `MiniCartJson` đọc `CouponDiscount/CouponMaxDiscount` từ Session mà không gọi `RevalidateSessionCouponAsync` (khác `CartController.Index`/`UpdateQuantityJson`/`AddJson`) nên coupon hết hạn/bị tắt/hết lượt vẫn được hiển thị giảm cho tới lần reload cart/checkout.

## Severity rationale
- **Medium**: sai lệch số tiền hiển thị ở mọi khách hạng Bạc/Vàng (không hiếm; 3–5% đơn, chênh vài chục nghìn đến hàng trăm nghìn) giữa mini-cart/cart và checkout; nguy cơ khách hiểu nhầm giá, giảm tin cậy, hoặc kết luận "bị thu thêm" khi checkout thấp hơn (thực ra cart cao hơn). Cộng thêm coupon stale hiển thị giảm ảo khi đã hết hiệu lực. Không ảnh hưởng số tiền thực thu (checkout server tính đúng) nên không High.

## Evidence (`[Verified]`)
- `TaiNgheVN.Web/Controllers/CartController.cs:78-113` (`BuildCartSummary`):
  - L81: `var subtotal = _cart.GetTotal();`
  - L82-85: đọc `CouponCode`, `CouponDiscount`, `CouponMaxDiscount` từ Session; `couponAmount = OrderMath.CouponDiscountAmount(subtotal, couponPct, couponMax);`
  - L86: `var finalTotal = OrderMath.GrandTotal(subtotal, 0, couponAmount);` ← **membershipDiscount luôn 0**.
  - L110-111 trả `finalTotal`, `finalTotalFormatted`.
- `Views/Cart/Index.cshtml:6-11`: `long total = ViewBag.Total`; `couponAmount = OrderMath.CouponDiscountAmount(total, couponDiscount, couponMaxDiscount)`; `finalTotal = OrderMath.GrandTotal(total, 0, couponAmount)`; hiển thị "Tổng cộng" = `finalTotal` (L204-207) với note "Giảm giá thành viên được áp dụng ở bước thanh toán." (L208).
- `CheckoutController.cs:897-907` (`BuildCheckoutSummary`): `var membershipAmount = OrderMath.MembershipDiscountAmount(subtotal, membershipLevel);` (L902) rồi `var grand = OrderMath.GrandTotal(subtotal, membershipAmount, couponAmount);` (L907) → khác công thức cart.
- `CheckoutController.cs:428-433` (`PlaceOrder`): `membershipDiscountAmount = OrderMath.MembershipDiscountAmount(subtotal, user.MembershipLevel); grandTotal = OrderMath.GrandTotalWithShipping(subtotal, membershipDiscountAmount, couponDiscountAmount, shipQuote.Fee)` → số phải trả cuối trừ thành viên.
- `CheckoutController.cs:95-98` (`Index`): banner + `MembershipDiscountAmount(subtotal, membershipLevel)` cũng trừ thành viên.
- `site.js:506-537` (`refreshMiniCart`): gọi `/Cart/MiniCartJson` rồi `if (totalEl) totalEl.innerText = cart.finalTotalFormatted || cart.subtotalFormatted || '0₫';` → hiển thị tổng thiếu giảm thành viên trên offcanvas header mọi trang.
- `CartController.MiniCartJson` (`72-76`) trả `BuildCartSummary()` trực tiếp, **không** gọi `RevalidateSessionCouponAsync` (hàm chỉ được gọi trong `Index:30`, `AddJson:197`, `UpdateQuantityJson:209`, `RemoveJson:242`, `Add:351`, `BuyNow:416`, `Remove:427`, `ChangeVariant:513`, `ChangeVariantJson:549`, `UpdateQuantity:560`). Vì vậy nếu coupon hết hạn/bị admin tắt/hết lượt/bị xóa khỏi DB sau khi đã áp vào Session, `MiniCartJson` vẫn dùng `CouponDiscount/CouponMaxDiscount` cũ (kể cả khi `subtotal < MinOrderAmount`).
- `CartController.Index:30` có revalidate trước khi render trang cart đầy đủ → trang cart xóa coupon kịp, nhưng mini-cart mở từ bất kỳ trang nào (offcanvas) chỉ gọi `MiniCartJson` → coupon chết vẫn hiển thị.

## Expected vs Actual
- **Expected:** Một hàm tính summary dùng chung cho cart page, mini-cart JSON và checkout summary, truyền đúng `membershipDiscount` theo hạng user hiện tại (hoặc nêu rõ cart chỉ là tạm tính chưa gồm thành viên ở mọi nơi, không gọi là "Tổng"/`finalTotal`), và mọi JSON trả coupon phải revalidate coupon theo DB + subtotal trước khi tính.
- **Actual:** `BuildCartSummary` và `Cart/Index.cshtml` hardcode `membershipDiscount = 0`; `finalTotal` được trình bày như tổng cuối (mini-cart, `finalTotal` JSON); `MiniCartJson` không revalidate coupon.

## Failure scenario & impact
1. Khách hạng Bạc (3%) có giỏ subtotal 1.000.000₫, không coupon, ship 0 (freeship ≥300k):
   - Mini-cart (offcanvas mọi trang): `finalTotal = GrandTotal(1.000.000, 0, 0) = 1.000.000₫` → hiển thị "Tổng 1.000.000₫".
   - Checkout: `membershipDiscount = 30.000₫` → tổng phải trả 970.000₫ (nếu ship 0) / 985.000₫ (nếu ship 15k).
   - Khách thấy chênh 30.000₫ giữa mini-cart và checkout, không giải thích (cart page có note nhỏ, mini-cart không).
2. Khách Vàng đơn 2.000.000₫: lệch 5% (trần 500k → 100.000₫) giữa mini-cart/cart và checkout.
3. Coupon `SALE15` áp lúc còn hiệu lực; sau đó admin tắt `IsActive` hoặc hết hạn (hoặc `MinOrderAmount` tăng do admin Edit) trong khi khách vẫn mở tab: `MiniCartJson` vẫn trả `couponAmount` giảm; khách mở offcanvas thấy tổng giảm ảo; bấm thanh toán `CheckoutController.Index:104-116` mới phát hiện và báo "Mã giảm giá không còn hiệu lực. Đã hủy mã giảm giá."
4. API consumer `/Cart/MiniCartJson` nhận `finalTotal` không khớp số checkout (`SummaryJson.grandTotal` / `PlaceOrder`) → drift contract giữa 2 endpoint cùng controller.

## Drift dimension
- **Business logic consistency** (cùng khái niệm "tổng tiền" nhưng 2 công thức khác nhau giữa CartController và CheckoutController).
- **Architecture/SSOT** (summary math lặp ở 3 nơi: `CartController.BuildCartSummary`, `Views/Cart/Index.cshtml`, `CheckoutController.BuildCheckoutSummary`; một nơi chệch).
- **Cross-layer contract** (JSON mini-cart vs checkout summary vs số thu thực tế).
- **Edge case/state sync** (`MiniCartJson` không đồng bộ lại coupon Session theo DB).

## Recommended fix
1. Tạo một helper/service dùng chung (ví dụ `CartSummaryService.Build(items, user?, coupon)` trong Core/Web service) trả `subtotal`, `membershipDiscount`, `couponDiscount`, `goodsTotal`, tùy chọn `shippingFee`, `grandTotal`; dùng chung `BuildCartSummary`, `BuildCheckoutSummary` và truyền `user` (qua `UserManager.GetUserAsync` hoặc `user.MembershipLevel`).
2. `CartController.BuildCartSummary`: lấy user hiện tại; tính `OrderMath.MembershipDiscountAmount(subtotal, user?.MembershipLevel ?? Bronze)`; nếu muốn giữ note "áp dụng ở checkout" thì đừng gọi field là `finalTotal` mà trả `goodsTotalBeforeMembership`, `membershipDiscount`, `totalAfterMembership` rõ ràng — tốt nhất hiển thị đúng số khách sẽ trả.
3. `Cart/Index.cshtml`: bỏ đoạn tự tính `OrderMath` trong view; dùng model/ViewBag summary do controller tính (SSOT), hoặc tối thiểu truyền `membershipDiscount` giống checkout.
4. `MiniCartJson` (và `BuildCartSummary`): gọi `RevalidateSessionCouponAsync(subtotal)` trước khi tính; hoặc chuyển kiểm tra coupon vào helper dùng chung.
5. Cập nhật `site.js:537` hiển thị kèm dòng/ghi chú giảm thành viên nếu có.

## Verification steps
1. Đăng nhập user hạng Bạc (2000 points), thêm hàng subtotal 1.000.000₫, không coupon → `GET /Cart/MiniCartJson` trả `finalTotal` = 970.000 + ship (theo địa chỉ) hoặc tối thiểu có `membershipDiscount = 30.000`; trang `/Cart` "Tổng cộng" khớp; `/Checkout/SummaryJson` `grandTotal` khớp công thức.
2. Lặp với user Vàng (10.000 points) đơn 12.000.000₫ → giảm thành viên đúng trần 500.000₫ (không phải 600.000₫).
3. Áp coupon hợp lệ rồi tắt coupon trong Admin DB (hoặc chờ hết hạn) → `GET /Cart/MiniCartJson` không còn trả `couponAmount`/`couponCode` (Session bị xóa); UI mini-cart không còn giảm ảo.
4. Giảm subtotal xuống dưới `MinOrderAmount` (hoặc đổi giỏ qua JSON) → `MiniCartJson` cũng xóa coupon giống trang cart.
5. So sánh số hiển thị trên mini-cart, trang cart và checkout cho cùng giỏ/user → bằng nhau.

## Links
- Source rule: [[BR-PRICING-01_order-totals-and-discount-stacking]], [[BR-PRICING-06_cart-state-repricing-and-server-authority]]
- Related: [[BR-PRICING-02_shipping-fee-tiers-and-freeship-thresholds]], [[BR-PRICING-03_coupon-validity-limits-and-usage-lifecycle]], [[BR-PRICING-04_membership-points-and-tier-perks]], [[FLOW-ORDER-01_checkout-order-finalization]], [[01-System-Design-Map]], [[00-Audit-Dashboard]]

## Fix Verification
- **Status:** fixed (batch wave 20) · **fix_commit:** `f0b8fe2` · **red_commit:** `e23f95f` · **baseline:** `27997fd` (branch `fix/cart-summary`) · **integrator HEAD:** `d371f6e`.
- **Root cause:** tổng tiền tóm tắt giỏ (Cart page/MiniCartJson/JSON/Checkout Index/SummaryJson/PlaceOrder) chỉ trừ coupon, không hiển thị/không tính giảm giá thành viên (membership level/percent/cap) và không stack đúng với coupon; coupon session stale không được revalidate/clear ở MiniCart/Summary → tổng hiển thị lệch tổng thanh toán thực tế.
- **Fix tóm tắt:** thêm `CartPricingSummary` (Core/Pricing) SSOT `Calculate`: subtotal, membership level/percent, membership discount capped (`OrderMath.MembershipDiscountAmount`: Silver 3% cap 250k, Gold 5% cap 500k), coupon discount (percent clamp/max cap), `GoodsTotal` (membership + coupon cộng dồn trên cùng subtotal, clamp), `ShippingFee`, `GrandTotal`; `CartSummaryService` (Web/Services) centralize membership lookup + Session coupon revalidation với DB (`IsActive`, `IsExpiredAt` DB-012 UTC, `Coupon.NormalizeCode`, `MaxUsage`/`TimesUsed` DB-018, `MinOrderAmount`), clear 3 session coupon keys khi invalid/sync normalized; `CartController` dùng summary cho `Index` + JSON (`BuildCartSummary`/`Async`), thêm field additive (`discountPercent/discountAmount/membership*/coupon*/goodsTotal*/shippingIncluded=false`) giữ field cũ (`finalTotal=GoodsTotal`); `CheckoutController` dùng cùng summary cho Index/SummaryJson/PlaceOrder; views Cart/Index + `_Layout` + `site.js` hiển thị breakdown/notes (membership + coupon + ship); giữ CART/DB-012/018/PRICING-004.
- **Files changed (8):** `TaiNgheVN.Core/Pricing/CartPricingSummary.cs` (mới), `TaiNgheVN.Web/Services/CartSummaryService.cs` (mới), `CartController.cs`, `CheckoutController.cs`, `Views/Cart/Index.cshtml`, `Views/Shared/_Layout.cshtml`, `wwwroot/js/site.js`, `TaiNgheVN.Tests/AuditFix_ISSUE_PRICING-007_Tests.cs` (mới).
- **Commands + raw result:**
  - Red `e23f95f` (chỉ thêm test file) — red proof bởi code inspection: baseline summary thiếu membership/stale coupon; HEAD → 12/12 pass.
  - Targeted `AuditFix_ISSUE_PRICING_007` (worktree) → Total 12, Passed 12, Failed 0, Skipped 0; related 312/312 pass; branch full `dotnet test TaiNgheVN.sln` → Passed 1187, Failed 0, Skipped 0, Total 1187; `has-pending-model-changes` EXIT 0.
  - Integrator batch wave 20 (seq 862, HEAD `d371f6e`): build 0 errors (1 pre-existing CS8602 warning `Views/Products/Edit.cshtml:148` — line shift từ 147 do thêm validation span), `Passed: 1274, Failed: 0, Skipped: 0, Total: 1274` (+51 từ batch 19); 23 migrations coherent (không đổi); `has-pending-model-changes` EXIT 0; fresh DB migrate 23/23 2 lần ổn định; Web DB 11 applied + 12 pending deploy migrations.
- **Gate confirmations:** prover-med-a PASS (seq 844) · critic-8 PASS (seq 847) · integrator-4 batch wave 20 PASS (seq 862) · coordinator duyệt (seq 863).
- **Residual (non-blocking):** JSON fields additive (`finalTotal=GoodsTotal`, `shippingIncluded=false`) — consumer cũ đọc field cũ vẫn OK; membership lookup từ claims/DB points (nếu points đổi giữa request có thể trễ); coupon revalidation clear session khi invalid (user thấy coupon bị bỏ, thông báo); `CartPricingSummary`/`CartSummaryService` math phải khớp `OrderMath` — regression tests cover; breakdown mới trên Cart/_Layout/site.js (JS test source, không browser E2E); shipping free threshold vẫn theo membership rule hiện hữu; `MiniCartJson` giờ revalidate coupon mỗi lần gọi (thêm query DB — bounded).

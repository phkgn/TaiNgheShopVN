---
id: BR-CART-07
type: business-rule
severity: High
status: audited
source_files:
  - TaiNgheVN.Web/Controllers/CheckoutController.cs
  - TaiNgheVN.Web/Controllers/CartController.cs
  - TaiNgheVN.Web/Controllers/AccountController.cs
  - TaiNgheVN.Web/Views/Checkout/Index.cshtml
  - TaiNgheVN.Web/Views/Cart/Index.cshtml
tags:
  - audit/cart
  - audit/cart/checkout-entry
  - dimension/business-logic
  - dimension/state-sync
---

# BR-CART-07 — Điều kiện vào Checkout: phải đăng nhập, giỏ không rỗng, dòng hàng/giá/tồn kho/coupon được xác thực lại

## Rule statement
- **Không có guest checkout** ở web MVC: `CheckoutController` yêu cầu `[Authorize]`; khách thêm hàng vào Session cart nhưng khi vào Checkout phải đăng nhập và giỏ khách phải được chuyển sang DB cart (xem [[BR-CART-03_login-cart-merge-and-session-lifecycle]]).
- `GET Checkout/Index` chỉ mở khi giỏ có ≥1 dòng; giỏ rỗng redirect về `/Cart` kèm thông báo.
- `POST Checkout/PlaceOrder` phải: (a) chặn giỏ rỗng, (b) tính lại giá + chặn dòng biến thể/giá không hợp lệ, (c) xác thực lại coupon trong session theo DB, (d) tính lại tồn kho trước khi tạo đơn, (e) chỉ xoá giỏ + coupon sau khi tạo đơn thành công.
- Trạng thái đơn/thanh toán sau khi tạo (Pending, trừ kho, MoMo/VietQR) thuộc luồng ORDER/PAYMENT; tại đây chỉ chốt điều kiện vào cửa và việc xoá giỏ.

## Source of truth
- `CheckoutController.cs:26` `[Authorize]`; `:85-92` guard giỏ rỗng của `Index`; `:344-354` guard giỏ rỗng + user của `PlaceOrder`.
- `CheckoutController.cs:417-452` reprice + coupon + ModelState; `:476-494` stock check; `:234-340` `CreateOrderAsync` (transaction); `:524-528` clear cart/coupon.
- `CartController.cs:26-69` Cart Index cho phép anonymous; `DbCartService.cs:42-44` rẽ nhánh session/DB theo `IsAuthenticated`.

## Cross-layer matrix [UI | FE | API | BE | DB]
| Layer | Evidence | Verdict |
| :--- | :--- | :--- |
| UI | `Views/Cart/Index.cshtml:210-212` nút "Tiến hành đặt hàng" hiện cho cả khách; `Views/Checkout/Index.cshtml` form PlaceOrder chỉ render khi đã qua `Index` | [Verified] khách bấm checkout sẽ bị cookie auth chuyển `/Account/Login?ReturnUrl=/Checkout`; sau login nếu merge lỗi giỏ rỗng → redirect `/Cart` |
| FE | `Checkout/Index.cshtml:260-393` gọi `SummaryJson`, `Cart/ApplyCouponJson`, guard double-submit; không kiểm tra đăng nhập phía client ngoài việc server redirect | [Verified] |
| API | `PlaceOrderJson` (`CheckoutController.cs:1023-1186`) cũng `[Authorize]` + `[ValidateAntiForgeryToken]`; guard cart rỗng ở `:1071-1072`; không có API checkout cho khách/JWT | [Verified] không có guest API path |
| BE | `CheckoutController.Index` không tái xác thực biến thể/tồn kho trước khi render (chỉ hiển thị); `PlaceOrder` chặn ở `PriceCartAsync`/stock loop trước transaction. `CheckoutController.PlaceOrder` kiểm tra idempotency **sau** guard giỏ rỗng (`:346-351` trước `:356-363`) | [Verified] checkout entry đúng vai trò; idempotency ordering thuộc ISSUE-ORDER-003 (không tạo trùng ở đây) |
| DB | `Order` + `OrderItem` + `OrderLog` + trừ kho nằm trong transaction `CreateOrderAsync` (`:275-331`); `UserCart` clear sau commit (`:525`) | [Verified] không có ghi DB nào xảy ra trước khi vượt đủ guard |

## Consistency verdict
**Điều kiện vào cửa phía server: đúng [Verified].** `[Authorize]`, guard giỏ rỗng, reprice từ DB, coupon revalidate, stock check, transaction, clear sau thành công đều có bằng chứng code.

**Điểm gãy nằm ở cầu nối khách → đăng nhập:** [Verified theo code] `MergeSessionCartIntoDb()` chạy khi `Http.User` còn anonymous nên giỏ khách không được chuyển; user đăng nhập xong thấy giỏ rỗng và checkout redirect `/Cart` → [[ISSUE-CART-001_login-merge-noop-http-user-anonymous]]. Đây là lý do BR-CART-07 để severity High dù bản thân Checkout chặn đúng.

Tổng tiền hiển thị trước checkout của khách có thể lệch giá DB khi `PlaceOrder` reprice ([[ISSUE-CART-005_anonymous-session-cart-stale-price-vs-checkout-reprice]]); vùng phí ship lấy từ input chưa xác thực → [[ISSUE-CART-007_location-inputs-unvalidated-shipping-fee-trust]].

## Gaps / edge cases
- [Verified] `CheckoutController.Index` tính subtotal từ `_cart.GetCart()` (đã reprice DB cho user) và lọc coupon qua `ResolveCouponAsync` (`:101-125`) → ổn.
- [Verified] `PlaceOrder` ModelState invalid sẽ return `View(nameof(Index), vm)` — action là `PlaceOrder` nhưng view `Checkout/Index`; ViewBag.Addresses được nạp lại (`:366`) để dropdown không rỗng; ổn.
- [Verified] `SaveAddress` ghi `UserAddress` (tracked) trước stock loop nhưng chỉ lưu DB khi `CreateOrderAsync` gọi `SaveChangesAsync` trong transaction; nếu stock fail (`:477-494` return View trước khi SaveChanges) address không được lưu → không rác DB.
- [Verified] Một số action khác trong Checkout (`Success`, `PaymentCallback`, `PayWithMoMo`, `ConfirmBankTransferNotice`, `PaymentStatus`) kiểm tra ownership `order.UserId != user.Id` (`:697,744,959,980,1196,1241`) → không IDOR; luồng thanh toán thuộc phạm vi PAYMENT.
- [Unverified/Assumed] Chưa chạy integration test toàn luồng khách thêm giỏ → login → checkout; xem verification trong ISSUE-CART-001.

## Linked issues
- [[ISSUE-CART-001_login-merge-noop-http-user-anonymous]]
- [[ISSUE-CART-005_anonymous-session-cart-stale-price-vs-checkout-reprice]]
- [[ISSUE-CART-007_location-inputs-unvalidated-shipping-fee-trust]]
- [[ISSUE-CART-010_placeorderjson-unused-duplicate-validation-drift]]
- [[BR-CART-03_login-cart-merge-and-session-lifecycle]]

## Evidence
- `CheckoutController.cs:26,85-92,101-125,186-220,234-354,417-528,1023-1186`; `CartController.cs:26-69,210`; `DbCartService.cs:31-44,96-169`; `Views/Checkout/Index.cshtml:260-393`; `AccountController.cs:78-89`.

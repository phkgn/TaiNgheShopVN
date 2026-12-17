---
id: ISSUE-CART-011
type: issue
severity: Low
status: open
source_files:
  - TaiNgheVN.Web/Controllers/Api/LocationsApiController.cs
  - TaiNgheVN.Core/Pricing/ShippingFeeCalculator.cs
  - TaiNgheVN.Core/Entities/MembershipLevel.cs
  - TaiNgheVN.Web/Controllers/CheckoutController.cs
tags:
  - audit/cart
  - audit/issue
  - dimension/business-logic
  - dimension/cross-layer
  - dimension/architecture
---

# ISSUE-CART-011 — API `GET /api/locations/shipping-fee` hard-code hạng Bronze (không nhận membership) và trả `freeShippingThreshold` cố định 500k, lệch quote thật của Checkout

## Summary
`LocationsApiController.ShippingFee(province, district, subtotal)` gọi `ShippingFeeCalculator.Calculate(province, district, Math.Max(0, subtotal))` — overload dùng `membershipLevel = MembershipLevel.Bronze` mặc định — và trả `freeShippingThreshold = ShippingFeeCalculator.FreeShippingThreshold` (const = Bronze 500.000₫). Trong khi đó Checkout/Cart API nội bộ dùng hạng thành viên thật của user (`CheckoutController.cs:168,432,935,1091`; `CartController.cs:33-43`) với ngưỡng Bronze 500k / Silver 300k / Gold 0 (`MembershipLevel.cs:27-29,55-60`). Endpoint public này hiện **không có caller FE** (grep chỉ thấy test) nên không gây lỗi hiển thị ngay, nhưng là contract API công bố sai cho mọi user Silver/Gold và là logic shipping thứ hai song song với Checkout.

## Severity rationale
Low: chưa có consumer runtime (FE dùng `/Checkout/SummaryJson`), nên ảnh hưởng hiện tại là contract/API sai và nợ kỹ thuật; nếu client/mobile/JS sau này dùng sẽ báo phí ship cao hơn thực tế cho Silver/Gold (vd subtotal 350k: API báo phí 30–35k trong khi Silver được free-ship) hoặc ngưỡng sai. Không gây mất tiền trực tiếp (đặt hàng vẫn tính phí ở server Checkout theo hạng đúng).

## Evidence (`[Verified]`)
- `LocationsApiController.cs:44-59` — `ShippingFee([FromQuery] string? province, string? district, long subtotal)`; dòng 48 `ShippingFeeCalculator.Calculate(province, district, Math.Max(0, subtotal))`; dòng 57 `freeShippingThreshold = ShippingFeeCalculator.FreeShippingThreshold`.
- `ShippingFeeCalculator.cs:56-57` — overload `Calculate(string? province, long subtotal, MembershipLevel membershipLevel)`; `:59-69` overload nhận `membershipLevel = MembershipLevel.Bronze` default; `:16` `FreeShippingThreshold = MembershipHelper.BronzeFreeShippingThreshold` (500k).
- `MembershipLevel.cs:27-29` — Bronze 500k, Silver 300k, Gold 0; `:55-60` `GetFreeShippingThreshold`.
- `CheckoutController.cs:166-172,428-433` — `Index`/`PlaceOrder` dùng `user.MembershipLevel`; `:932-935` `SummaryJson` dùng `membershipLevel` của user; `:1091` `PlaceOrderJson`.
- `CartController.cs:32-43` — Cart page lấy ngưỡng theo level từ `MembershipPoints` (DB).
- Không có caller FE: grep `shipping-fee` toàn repo chỉ thấy `LocationsApiController.cs:45` và test `VnLocationsAndShippingTests.cs:107` (test gọi trực tiếp không kiểm tra membership).
- Endpoint public (không `[Authorize]`), cache global rate limit.

## Expected vs Actual
- **Expected**: Một nguồn tính quote ship duy nhất; nếu API công khai phục vụ khách/user thì phải nhận thông tin hạng (hoặc subtotal theo ngữ cảnh user đã đăng nhập) và trả `freeShippingThreshold` tương ứng; không hard-code Bronze; nếu không phục vụ ai thì bỏ endpoint để tránh contract sai.
- **Actual**: API luôn tính theo Bronze và trả ngưỡng 500k; user Silver subtotal 350k nhận quote có phí + ngưỡng 500k từ API, trong khi Checkout thực tế free-ship (ngưỡng 300k). Gold subtotal 50k cũng bị API báo phí thay vì 0.

## Failure scenario & impact
1. Client/mobile tương lai gọi `GET /api/locations/shipping-fee?province=Tỉnh Hà Giang&subtotal=350000` cho user Silver (2.000 điểm).
2. API trả `fee = 35000` (vì 350k < 500k Bronze) và `freeShippingThreshold = 500000`; UI hiển thị "phí ship 35.000₫, mua thêm 150k để free ship".
3. Khi bấm đặt hàng, `CheckoutController` tính theo Silver → `fee = 0`; UI trước đó sai (hoặc ngược lại nếu client tự cộng phí trước khi gửi server → lệch đơn hàng dự kiến).
4. Người đọc API docs hiểu sai rule free-ship; logic shipping bị nhân bản ở 2 nơi dễ drift tiếp.

## Drift dimension
- Business logic consistency: rule free-ship theo hạng áp ở Checkout/Cart nhưng bị bỏ qua ở API.
- Cross-layer contract: response API không phản ánh user context; `freeShippingThreshold` là hằng Bronze.
- Architecture/SSOT: 2 đường tính quote (`LocationsApiController` vs `CheckoutController.SummaryJson`) không dùng chung service.

## Recommended fix
- Nếu endpoint cần tồn tại: thêm tham số/option rõ ràng (vd `membershipLevel` enum validate) hoặc `[Authorize]` và lấy `user.MembershipLevel`; trả quote + threshold theo đúng hạng; dùng cùng helper/service với `CheckoutController`/`CartController`.
- Nếu không có consumer: xoá `shipping-fee` endpoint (hoặc đánh dấu internal/test-only) và giữ `Checkout/SummaryJson` là nguồn quote duy nhất; bổ sung test so khớp quote API vs Checkout cho từng hạng.

## Verification steps
1. Seed user Silver (MembershipPoints ≥ 2000), subtotal 350.000₫, province Hà Giang.
2. Gọi `GET /api/locations/shipping-fee?province=Tỉnh Hà Giang&subtotal=350000` → hiện tại `fee=35000, freeShippingThreshold=500000`; sau fix (nếu có membership) phải `fee=0, freeShippingThreshold=300000`.
3. So sánh với `GET /Checkout/SummaryJson?province=Tỉnh Hà Giang` khi đã đăng nhập user Silver (cùng subtotal) → hai kết quả phải khớp.
4. Nếu xoá endpoint: request trả 404, không còn test/tham chiếu treo.

## Links
- [[BR-CART-06_vn-locations-data-and-shipping-zone]]
- [[01-System-Design-Map]]
- [[00-Audit-Dashboard]]

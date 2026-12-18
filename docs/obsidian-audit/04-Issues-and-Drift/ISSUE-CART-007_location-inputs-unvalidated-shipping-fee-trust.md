---
id: ISSUE-CART-007
type: issue
severity: Medium
status: fixed
fixed_at: 2026-12-18
fixed_commit: a85387a
source_files:
  - TaiNgheVN.Web/Controllers/CheckoutController.cs
  - TaiNgheVN.Web/Controllers/AddressesController.cs
  - TaiNgheVN.Web/Models/CheckoutViewModel.cs
  - TaiNgheVN.Web/Services/VnLocationsService.cs
  - TaiNgheVN.Core/Pricing/ShippingFeeCalculator.cs
  - TaiNgheVN.Web/Controllers/Api/LocationsApiController.cs
tags:
  - audit/cart
  - audit/issue
  - dimension/cross-layer
  - dimension/security
  - dimension/business-logic
---

# ISSUE-CART-007 — Tỉnh/Quận/Ward từ client không được xác thực theo dataset; vùng phí vận chuyển tin chuỗi tự do → lách phí ship

## Summary
Dataset `vn-locations` chỉ được dùng ở FE picker (client-side) và `AddressesController` chỉ canonicalize `Province` (`AddressesController.cs:47,82`); **không nơi nào ở BE kiểm tra District thuộc Province, Ward thuộc District, hay giá trị có tồn tại trong dataset**. `CheckoutViewModel.ShippingProvince/District/Ward` chỉ có `[StringLength(100)]` (`CheckoutViewModel.cs:42-56`) và không Required. `CheckoutController.Index/PlaceOrder/PlaceOrderJson/SummaryJson` truyền thẳng `vm.ShippingProvince`/`vm.ShippingDistrict` (hoặc query) vào `ShippingFeeCalculator.Calculate(province, district, subtotal, level)` (`CheckoutController.cs:168,432,935,1091`). Người dùng có thể POST tỉnh/quận giả (hoặc tổ hợp không thuộc nhau) để rơi vào vùng phí rẻ nhất ("Lân cận kho Tân Phú" 15.000₫, "Nội thành TP.HCM" 20.000₫) bất kể địa chỉ giao thực tế; dữ liệu địa chỉ/đơn cũng có thể chứa tổ hợp hành chính không hợp lệ.

## Severity rationale
Medium: lách phí vận chuyển có giới hạn (chênh tối đa 20.000₫/đơn giữa vùng gần 15k và vùng xa 35k; free-ship vẫn phụ thuộc subtotal), nhưng lặp lại được theo từng đơn và làm sai dữ liệu địa chỉ/đơn/vận chuyển; đồng thời phá vỡ contract dữ liệu địa giới mà picker/API công bố. Không chiếm quyền, không gây oversell.

## Evidence (`[Verified]`)
- `CheckoutViewModel.cs:42-56` — `ShippingProvince`, `ShippingDistrict`, `ShippingWard` chỉ `[StringLength(100)]`, nullable, không `[Required]`.
- `CheckoutController.cs:168-172` (`Index`), `:432-433` (`PlaceOrder`), `:928-948` (`SummaryJson`), `:1091` (`PlaceOrderJson`) — gọi `ShippingFeeCalculator.Calculate` với chuỗi bind từ form/query.
- `ShippingFeeCalculator.cs:71-105` — `ResolveZone`: so khớp chuỗi normalized `province` (HCM/HN/metro/remote) rồi `district` (danh sách "tan phu", "tan binh", "6","10","11","12"…); không kiểm tra district thuộc province.
- `AddressesController.cs:47-49,82-84` — chỉ `CanonicalizeProvince(addr.Province)` (nếu tên khớp dataset), District/Ward chỉ trim; không check quan hệ cha-con, không Required.
- `VnLocationsService.cs:101-113,118-134` — có sẵn API tra cứu quan hệ province→district→ward nhưng controller không dùng để validate.
- `vn-location-picker.js:86-118` — option value là tên; client có thể dùng DevTools/POST trực tiếp bỏ qua picker.
- `CheckoutController.cs:370-396` — khi `AddressId` có giá trị, chỉ điền `ShippingProvince/District/Ward` nếu trường đó trống; nếu client gửi sẵn giá trị thì giữ nguyên giá trị client.

## Expected vs Actual
- **Expected**: Tỉnh/quận/phường gửi lên được đối chiếu với dataset (tên hoặc code canonical) và quan hệ cấp trên–dưới trước khi lưu địa chỉ, tính phí ship và tạo đơn; giá trị không hợp lệ bị từ chối hoặc chuẩn hoá về vùng mặc định an toàn (không rẻ hơn vùng thực tế).
- **Actual**: Bất kỳ chuỗi ≤100 ký tự nào cũng được chấp nhận và quyết định phí ship; chỉ cần `ShippingProvince="TP.HCM"` (hoặc "Hồ Chí Minh") + `ShippingDistrict="Quận Tân Phú"` là được phí 15.000₫ dù giao đi nơi khác.

## Failure scenario & impact
1. Khách đặt hàng với địa chỉ thực ở tỉnh xa (phí chuẩn 30.000₫ hoặc vùng xa 35.000₫).
2. Gửi POST `/Checkout/PlaceOrder` (hoặc `PlaceOrderJson`) với `ShippingProvince="TP.HCM"`, `ShippingDistrict="Quận Tân Phú"`, `ShippingAddress`/`ShippingDetail` thực tế (hoặc ghép chuỗi khác) → `ShippingFeeCalculator.Calculate` trả 15.000₫; nếu subtotal dưới ngưỡng, đơn tạo với `Order.ShippingFee = 15000` thay vì 30000/35000.
3. `SaveAddress=true` có thể lưu luôn tổ hợp tỉnh/quận giả vào sổ địa chỉ (`CheckoutController.cs:462-472`) mà không bị reject.
4. Vận hành: đơn/phiếu giao ghi địa giới không khớp địa chỉ thật; phí ship bị ship nội bộ (chênh lệch shop chịu) hoặc đối soát sai.

## Drift dimension
- Cross-layer contract/validation drift: UI picker/API dataset vs BE không validate vs DB lưu chuỗi tự do.
- Business logic consistency: shipping zone rule chỉ đúng nếu input đúng quan hệ province-district, nhưng BE không bảo đảm giả định đó.
- Security/fee integrity: client-controlled shipping zone.
- Edge cases: District/Ward null/rỗng, legacy name ("TP. HCM") không chuẩn hoá ở checkout `SaveAddress`.

## Recommended fix
- Thêm validator/server-side check dùng `VnLocationsService`: chuẩn hoá `Province` về tên/code trong dataset; nếu có District thì phải match danh sách `GetDistricts(provinceCode)`, Ward phải thuộc `GetWards(districtCode)`. Quyết định rõ Province/District/Ward là bắt buộc hay optional; nếu optional, dùng quan hệ đã validate và mặc định an toàn (không cho chọn vùng rẻ hơn khi thiếu dữ liệu).
- Áp validate này ở: `AddressesController.Create/Edit`, `CheckoutController.PlaceOrder/PlaceOrderJson` trước khi tính `ShippingFee` và trước khi `SaveAddress`; lưu tên canonical (và/hoặc code) thay vì text thô.
- Bổ sung test cho tổ hợp sai (HCM + district không thuộc HCM; tỉnh không tồn tại; Ward rỗng) → bị từ chối hoặc chuẩn hoá.

## Verification steps
1. Đăng nhập user test; POST `/Checkout/PlaceOrder` với địa chỉ Hà Giang nhưng `ShippingProvince=TP.HCM`, `ShippingDistrict=Quận Tân Phú`, subtotal < 500k → trước fix `ShippingFee=15000`; sau fix phải bị reject hoặc tính phí theo vùng hợp lệ.
2. POST `/Addresses/Create` với `Province=TP.HCM`, `District=Quận Cầu Giấy` (Hà Nội) → sau fix phải lỗi validation.
3. Kiểm tra `CheckoutController.SummaryJson?province=TP.HCM&district=Quận Tân Phú` cũng không trả vùng rẻ cho cặp không hợp lệ sau fix.
4. Kiểm tra địa chỉ legacy (`Province="TP. HCM"` hoặc chỉ có Detail) vẫn đặt hàng được với phí mặc định hợp lý (regression).

## Links
- [[BR-CART-06_vn-locations-data-and-shipping-zone]]
- [[BR-CART-05_address-phone-and-field-validation]]
- [[BR-CART-07_checkout-entry-preconditions]]
- [[ISSUE-CART-010_placeorderjson-unused-duplicate-validation-drift]]
- [[01-System-Design-Map]]
- [[00-Audit-Dashboard]]
- Resolved by: [[ISSUE-PRICING-001_shipping-zone-client-controlled-not-persisted]]

> **Resolved by [[ISSUE-PRICING-001_shipping-zone-client-controlled-not-persisted]]** — cùng fix `a85387a` (batch wave 22): `VnLocationsService` validate/tokenize province/district/ward theo catalog, `ShippingFeeCalculator` normalize boundary, Checkout form/JSON/Index/SummaryJson/LocationsApi resolve zone server-side + snapshot `Orders.ShippingProvince/District/Zone/EstimatedDays`; xem `## Fix Verification` trong canonical.

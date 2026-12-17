---
id: BR-CART-05
type: business-rule
severity: Medium
status: audited
source_files:
  - TaiNgheVN.Core/Entities/UserAddress.cs
  - TaiNgheVN.Web/Controllers/AddressesController.cs
  - TaiNgheVN.Web/Models/CheckoutViewModel.cs
  - TaiNgheVN.Web/Models/VnPhoneAttribute.cs
  - TaiNgheVN.Core/Validation/VnPhone.cs
  - TaiNgheVN.Web/Controllers/CheckoutController.cs
  - TaiNgheVN.Web/Views/Addresses/Create.cshtml
  - TaiNgheVN.Web/Views/Addresses/Edit.cshtml
  - TaiNgheVN.Web/Views/Checkout/Index.cshtml
tags:
  - audit/cart
  - audit/cart/validation
  - dimension/cross-layer
  - dimension/business-logic
---

# BR-CART-05 — Validate trường địa chỉ/người nhận/SĐT thống nhất giữa sổ địa chỉ, checkout form, JSON và API

## Rule statement
- `ReceiverName`/`ShippingName`: bắt buộc, tối đa 100 ký tự; `Detail`/`ShippingAddress`: bắt buộc, tối đa 300 ký tự; `ShippingDetail` tối đa 200; `Province/District/Ward` tối đa 100.
- Số điện thoại dùng **một rule duy nhất** `VnPhone`: bỏ mọi ký tự không phải số, còn 10–11 chữ số và bắt đầu bằng `0` (chấp nhận khoảng trắng/dấu chấm/gạch nối khi nhập).
- Tỉnh/thành phải được canonicalize theo dataset `vn-locations` khi lưu địa chỉ; các thành phần địa giới không được chứa dữ liệu rác/vượt độ dài.
- Mọi luồng ghi địa chỉ (Address Book Create/Edit, Checkout `SaveAddress` ở `PlaceOrder` và `PlaceOrderJson`, chọn `AddressId`) phải áp cùng bộ rule; FE không được chặn giá trị mà BE chấp nhận hoặc ngược lại.

## Source of truth
- `UserAddress.cs:14-33` — DataAnnotations cho ReceiverName/Phone/Detail; `Province/District/Ward` chỉ `[StringLength(100)]`, không Required.
- `VnPhone.cs:9-24` — `DigitsOnly` + `IsValid`; `VnPhoneAttribute.cs:12-23` — attribute dùng chung server + unobtrusive client (`data-val-vnphone`).
- `CheckoutViewModel.cs:37-67` — Required/StringLength + `[VnPhone]` cho `ShippingPhone`.
- `AddressesController.cs:42-52,80-85` — chỉ dùng `ModelState.IsValid` của `UserAddress`, canonicalize Province.
- `CheckoutController.cs:416-452,1061-1069` — validate form / DTO.

## Cross-layer matrix [UI | FE | API | BE | DB]
| Layer | Evidence | Verdict |
| :--- | :--- | :--- |
| UI | `Addresses/Create.cshtml:29-61`, `Edit.cshtml:29-61`: Phone chỉ có input text + Required/StringLength; **không** `[VnPhone]`/pattern; Province/District/Ward select không required. `Checkout/Index.cshtml:149`: input điện thoại có `pattern="0[0-9]{9,10}"` | [Verified] Address Book không validate SĐT; Checkout pattern chặn số có khoảng trắng → [[ISSUE-CART-006_address-phone-unvalidated-checkout-reinject-bypasses-vnphone]], [[ISSUE-CART-012_fe-phone-pattern-blocks-formatted-phone-accepted-by-be]] |
| FE | `Checkout/Index.cshtml:248-259` adapter `vnphone` strip non-digit giống BE; các form Addresses chỉ dùng `_ValidationScriptsPartial` không có rule SĐT; `vn-location-picker.js` chỉ gán giá trị dropdown, không validate | [Verified] lệch FE giữa 2 màn hình |
| API | `LocationsApiController` không có endpoint ghi địa chỉ; `PlaceOrderJson` (`CheckoutController.cs:1061-1069`) tự validate SĐT bằng `VnPhone.IsValid`, nhưng không validate length `ShippingDetail/Province/District/Ward` | [Verified] drift JSON vs ViewModel → [[ISSUE-CART-010_placeorderjson-unused-duplicate-validation-drift]] |
| BE | `AddressesController.Create/Edit` chấp nhận Phone bất kỳ ≤20 ký tự (vd "abc", "123"); `CheckoutController.PlaceOrder` khi form thiếu SĐT sẽ lấy `chosen.Phone` từ sổ địa chỉ và `ModelState.Remove(nameof(vm.ShippingPhone))` (`:390-394`) mà **không validate lại** `VnPhone` | [Verified] lỗ hổng rule → [[ISSUE-CART-006_address-phone-unvalidated-checkout-reinject-bypasses-vnphone]] |
| DB | `UserAddress.Phone` `HasMaxLength(20)` (`AppDbContext.cs:299`), không CHECK format; SQLite không enforce max length với chuỗi vượt | [Verified] không có constraint bù |

## Consistency verdict
**Chưa nhất quán.** `VnPhone` là SSOT tốt và được dùng ở checkout form + JSON + unit tests (`Phase2FixTests.cs:54-69`, chấp nhận `"0901 234 567"`, `"090-123-4567"`). Nhưng:
1. Sổ địa chỉ **không** áp `VnPhone` và Checkout re-inject SĐT trong sổ + bỏ ModelState → bypass rule → [[ISSUE-CART-006_address-phone-unvalidated-checkout-reinject-bypasses-vnphone]].
2. FE Checkout dùng native `pattern` chỉ cho chữ số, mâu thuẫn rule/JS/BE chấp nhận dấu phân cách → [[ISSUE-CART-012_fe-phone-pattern-blocks-formatted-phone-accepted-by-be]].
3. `PlaceOrderJson` thiếu length validation cho các trường địa giới/Detail → [[ISSUE-CART-010_placeorderjson-unused-duplicate-validation-drift]].
4. `CheckoutController.PlaceOrder` truyền `vm.ShippingPhone` chưa `Trim()` vào Order (`:508`), trong khi `PlaceOrderJson` trim (`:1136`) và `SaveAddress` trim (`:466`) → snapshot SĐT có thể kèm khoảng trắng (nhỏ, cùng gốc thiếu normalize).
5. `SaveAddress` ở `PlaceOrder` (`:467-469`) không gọi `CanonicalizeProvince` như Address Book (`AddressesController.cs:47`) → tên tỉnh lưu thô theo client.

## Gaps / edge cases
- [Verified] `VnPhone.IsValid` chấp nhận mọi chuỗi 10–11 số bắt đầu bằng 0 (kể cả `"0000000000"`, đầu số không phải di động); đây là định nghĩa rule hiện tại trong test (`Phase2FixTests.cs:56-68`) — cần xác nhận nghiệp vụ nếu muốn chặt hơn (không tự ý coi là bug).
- [Verified] `AddressesController.Create/Edit` không validate District thuộc Province / Ward thuộc District; `Province/District/Ward` có thể null (dropdown `disabled` không được submit khi chưa chọn). Liên quan [[ISSUE-CART-007_location-inputs-unvalidated-shipping-fee-trust]].
- [Verified] `PlaceOrderJson` thông báo lỗi SĐT ghi `"09xx/03xx 10 số"` (`CheckoutController.cs:1066`) mâu thuẫn rule thực (11 số, mọi đầu 0) — copy drift.
- [Unverified/Assumed] Không có test cho `UserAddress` validation/AddressesController.

## Linked issues
- [[ISSUE-CART-006_address-phone-unvalidated-checkout-reinject-bypasses-vnphone]]
- [[ISSUE-CART-010_placeorderjson-unused-duplicate-validation-drift]]
- [[ISSUE-CART-012_fe-phone-pattern-blocks-formatted-phone-accepted-by-be]]

## Evidence
- `UserAddress.cs:14-33`; `VnPhone.cs:9-24`; `VnPhoneAttribute.cs:12-23`; `CheckoutViewModel.cs:37-67`; `AddressesController.cs:42-52,80-85`; `CheckoutController.cs:390-394,416-452,456-474,506-508,1061-1069,1105-1136`; `Views/Addresses/Create.cshtml:29-61`; `Views/Addresses/Edit.cshtml:29-61`; `Views/Checkout/Index.cshtml:149,248-259`; `Phase2FixTests.cs:54-69`; `AppDbContext.cs:293-302`.

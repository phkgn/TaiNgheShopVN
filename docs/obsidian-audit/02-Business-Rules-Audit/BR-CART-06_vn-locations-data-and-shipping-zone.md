---
id: BR-CART-06
type: business-rule
severity: Medium
status: audited
source_files:
  - TaiNgheVN.Web/Services/VnLocationsService.cs
  - TaiNgheVN.Web/Controllers/Api/LocationsApiController.cs
  - TaiNgheVN.Web/wwwroot/js/vn-location-picker.js
  - TaiNgheVN.Web/Data/vn-locations.json
  - TaiNgheVN.Core/Pricing/ShippingFeeCalculator.cs
  - TaiNgheVN.Core/Entities/MembershipLevel.cs
  - TaiNgheVN.Web/Controllers/CheckoutController.cs
  - TaiNgheVN.Web/Controllers/AddressesController.cs
tags:
  - audit/cart
  - audit/cart/locations
  - dimension/cross-layer
  - dimension/business-logic
---

# BR-CART-06 — Dữ liệu địa giới Việt Nam (63 tỉnh → quận/huyện → phường/xã) và vùng phí vận chuyển theo Tỉnh/Quận

## Rule statement
- Dataset nội bộ `vn-locations.json` cung cấp đủ 63 Tỉnh/Thành → Quận/Huyện → Phường/Xã; API `/api/locations/provinces`, `/provinces/{code}/districts`, `/districts/{code}/wards` trả danh mục, 404 khi mã không tồn tại.
- Tên tỉnh được chấp nhận theo tên chính thức hoặc alias rút gọn (`TP.HCM`, `HCM`, `HN`…) và canonicalize về tên chính thức khi lưu sổ địa chỉ.
- Phí vận chuyển và vùng giao hàng tính từ **cặp Tỉnh + Quận/Huyện** (kho 31 Trịnh Đình Thảo, Tân Phú, TP.HCM) và ngưỡng free-ship theo hạng thành viên (`MembershipHelper.GetFreeShippingThreshold`: Bronze 500k, Silver 300k, Gold 0).
- FE picker chỉ là lớp nhập liệu; giá trị Tỉnh/Quận/Phường gửi lên phải được BE xác thực/chuẩn hoá trước khi dùng cho lưu địa chỉ hoặc tính phí.

## Source of truth
- `VnLocationsService.cs:27-89` — load JSON, sắp xếp ưu tiên 5 TP, dictionary code/name; `:98-113` GetProvinces/GetDistricts/GetWards; `:118-134` Match/CanonicalizeProvince.
- `LocationsApiController.cs:19-59` — 3 endpoint danh mục + `GET api/locations/shipping-fee`.
- `ShippingFeeCalculator.cs:14-69` — hằng phí, `Calculate(province, district, subtotal, membershipLevel)`, `:71-105` `ResolveZone`; `MembershipLevel.cs:27-29,55-60` — ngưỡng free-ship theo hạng.
- `vn-location-picker.js:9-249` — cache client, match tên chuẩn hoá, fill select.
- `TaiNgheVN.Web/TaiNgheVN.Web.csproj` — `Data\vn-locations.json` CopyToOutputDirectory.

## Cross-layer matrix [UI | FE | API | BE | DB]
| Layer | Evidence | Verdict |
| :--- | :--- | :--- |
| UI | `Views/Addresses/Create.cshtml:39-56`, `Edit.cshtml:39-56`, `Checkout/Index.cshtml:120-138`: select Tỉnh/Quận/Phường; quận/phường `disabled` tới khi chọn cấp trên; không required, không validation message | [Verified] chỉ là gợi ý nhập liệu; người dùng có thể bỏ trống địa giới hoặc POST giá trị bất kỳ |
| FE | `vn-location-picker.js:15-40` normalize/match tên; `:86-118` fill option value = **tên** (không phải code) + giữ option legacy nếu không match; `:236-240` hydrate `data-initial` | [Verified] hoạt động với tên chuẩn; `normalizeText("TP.HCM")` không strip tiền tố `tp.` (regex cần khoảng trắng) trong khi BE `MatchProvince("TP.HCM")` khớp — xem gap |
| API | `LocationsApiController.cs:20-42` danh mục có `[ResponseCache(Duration=86400)]`; `:45-59` `shipping-fee` tính bằng overload mặc định membership = Bronze và trả `FreeShippingThreshold` Bronze | [Verified] danh mục đúng; `shipping-fee` hard-code Bronze, không có caller FE → [[ISSUE-CART-011_locations-shipping-fee-api-hardcodes-bronze]] |
| BE | `AddressesController.cs:47,82` canonicalize Province nhưng **không** kiểm tra District/Ward hợp lệ; `CheckoutController.cs:432,1091` gọi `ShippingFeeCalculator.Calculate(vm.ShippingProvince, vm.ShippingDistrict, subtotal, level)` trực tiếp trên chuỗi client gửi; `CheckoutViewModel.cs:42-56` chỉ `[StringLength(100)]` | [Verified] tin dữ liệu tỉnh/quận từ client → [[ISSUE-CART-007_location-inputs-unvalidated-shipping-fee-trust]] |
| DB | `UserAddress.Province/District/Ward` nullable string; không FK/CHECK tới dataset (`UserAddress.cs:22-29`, `AppDbContext.cs:293-302`); Order lưu snapshot chuỗi `ShippingAddress` từ `ComposeShippingAddress` (`CheckoutController.cs:76-82`) | [Verified] dataset không nằm trong DB; validation chỉ ở app |

## Consistency verdict
**Danh mục địa giới: nhất quán tương đối [Verified].** `VnLocationsService` load 63 tỉnh, priority HCM/HN/ĐN/HP/CT và test khẳng định (`VnLocationsAndShippingTests.cs:58-109`); API trả camelCase record đúng JS (`LocationOptionDto(Code, Name)`).

**Tính phí theo vùng: không đáng tin ở biên [Verified].** Client có thể POST bất kỳ chuỗi `ShippingProvince`/`ShippingDistrict` (không cần chọn từ API), BE chỉ check độ dài rồi truyền vào `ShippingFeeCalculator`. `AddressesController` canonicalize tỉnh nhưng không xác thực quận/phường thuộc tỉnh. Hệ quả: chọn hộp vùng phí rẻ hơn thực tế (vd quận "Tân Phú" cho tỉnh xa) → [[ISSUE-CART-007_location-inputs-unvalidated-shipping-fee-trust]].

**Ngưỡng free-ship:** `CheckoutController.Index/PlaceOrder/SummaryJson` dùng đúng `user.MembershipLevel`; `CartController.Index` lấy level từ DB points (`CartController.cs:33-43`) trùng `AppUser.MembershipLevel` computed → [Verified] nhất quán. Riêng `LocationsApiController.ShippingFee` hard-code Bronze → [[ISSUE-CART-011_locations-shipping-fee-api-hardcodes-bronze]].

## Gaps / edge cases
- [Verified] `VnLocationsService` nuốt lỗi load JSON (`VnLocationsService.cs:43-62`) → dataset rỗng, API trả `[]` 200; picker trống, `CanonicalizeProvince` trả nguyên chuỗi. Đã có fallback path `ContentRoot/Data` → `AppContext.BaseDirectory/Data` (`:91-96`) và csproj copy file; rủi ro vận hành thấp nhưng silent degradation.
- [Verified] `LocationsApiController` không `[Authorize]` (public, hợp lý cho dữ liệu địa giới) và chịu global rate limit 200 req/phút/IP.
- [Verified] `vn-location-picker.js` giá trị option là **tên**, nên nếu 2 đơn vị trùng tên trong cùng cấp (không xảy ra với dataset hiện tại trong 1 tỉnh/quận) sẽ mơ hồ; `data-initial` legacy khớp normalize.
- [Verified] `VnLocationsService` singleton chỉ đọc sau khi dựng → thread-safe [Verified].
- [Unverified/Assumed] Không có test JS picker; test chỉ gọi C# service/controller.

## Linked issues
- [[ISSUE-CART-007_location-inputs-unvalidated-shipping-fee-trust]]
- [[ISSUE-CART-011_locations-shipping-fee-api-hardcodes-bronze]]

## Evidence
- `VnLocationsService.cs:27-135`; `LocationsApiController.cs:19-59`; `vn-location-picker.js:9-40,86-118,236-240`; `ShippingFeeCalculator.cs:14-105`; `MembershipLevel.cs:27-29,55-60`; `CheckoutController.cs:76-82,432,1091`; `AddressesController.cs:47,82`; `VnLocationsAndShippingTests.cs:58-163`.

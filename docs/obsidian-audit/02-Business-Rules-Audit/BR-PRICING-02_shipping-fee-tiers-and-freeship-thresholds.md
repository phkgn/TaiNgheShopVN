---
id: BR-PRICING-02
type: business-rule
severity: High
status: audited
source_files:
  - TaiNgheVN.Core/Pricing/ShippingFeeCalculator.cs
  - TaiNgheVN.Core/Entities/MembershipLevel.cs
  - TaiNgheVN.Core/Entities/Order.cs
  - TaiNgheVN.Web/Controllers/CheckoutController.cs
  - TaiNgheVN.Web/Controllers/CartController.cs
  - TaiNgheVN.Web/Controllers/Api/LocationsApiController.cs
  - TaiNgheVN.Web/Services/VnLocationsService.cs
  - TaiNgheVN.Web/Services/DbCartService.cs
  - TaiNgheVN.Web/Views/Checkout/Index.cshtml
  - TaiNgheVN.Web/Views/Cart/Index.cshtml
  - TaiNgheVN.Web/Views/Products/Details.cshtml
  - TaiNgheVN.Web/Views/Account/OrderDetails.cshtml
  - TaiNgheVN.Web/Program.cs
  - TaiNgheVN.Tests/VnLocationsAndShippingTests.cs
  - TaiNgheVN.Tests/PricingTests.cs
tags:
  - audit/pricing
  - business-rule
  - dimension/business-logic
  - dimension/cross-layer
---

# BR-PRICING-02 — Phí vận chuyển theo vùng, ngưỡng freeship theo hạng & nguồn dữ liệu địa chỉ

## Rule statement
- Phí ship tính từ kho `31 Trịnh Đình Thảo, Q. Tân Phú, TP.HCM`: lân cận kho 15.000₫ (2–4 giờ), nội thành TP.HCM 20.000₫ (1 ngày), ngoại thành TP.HCM & đô thị lân cận 25.000₫ (1–3 ngày), liên tỉnh tiêu chuẩn 30.000₫ (3–4 ngày), vùng xa/miền núi/hải đảo 35.000₫ (4–5 ngày); tỉnh rỗng/không nhận diện → 30.000₫ "Toàn quốc".
- Ngưỡng freeship theo hạng: Đồng ≥ 500.000₫, Bạc ≥ 300.000₫, Vàng mọi đơn (0₫).
- Ngưỡng so trên **subtotal tiền hàng trước giảm giá** (`Order.Total` — `ShippingFeeCalculator.Calculate(province, district, subtotal, level)` so `subtotal >= threshold` trước khi trừ membership/coupon).
- Phí ship chốt vào `Order.ShippingFee` và cộng vào `Order.DiscountedTotal`; không hoàn phí ship khi đổi trả (`OrderMath.GoodsPaidTotal` loại ship).

## Source of truth
- `TaiNgheVN.Core/Pricing/ShippingFeeCalculator.cs`: hằng phí L16-21, danh sách vùng L24-51, `Calculate` L53-69, `ResolveZone` L71-105, `NormalizeKey/NormalizeDistrictKey` L110-147.
- `MembershipHelper.GetFreeShippingThreshold` (`MembershipLevel.cs:55-60`) + `BronzeFreeShippingThreshold` L27-29.
- Nguồn tên địa giới: `VnLocationsService.cs:118-134` (`MatchProvince/CanonicalizeProvince`) trên dữ liệu `Data/vn-locations.json`.

## Cross-layer matrix [UI | FE | API | BE | DB]

| Layer | Evidence | Verdict |
| :--- | :--- | :--- |
| UI | `Views/Checkout/Index.cshtml:223-232` hiển thị phí + zone + ETA; `Cart/Index.cshtml:136-152` progress theo `ViewBag.FreeShippingThreshold` (tính từ `MembershipPoints` DB ở `CartController.cs:32-45`); nhưng `Cart/Index.cshtml:213`, `Products/Details.cshtml:352`, `Views/Home/ShippingPolicy.cshtml` hardcode "500.000₫" | Progress đúng theo hạng; copy tĩnh lệch hạng Bạc/Vàng [Verified] |
| FE | `vn-location-picker.js:206-240` hydrate Tỉnh/Quận/Phường theo tên; `Checkout/Index.cshtml:280-297` gọi `/Checkout/SummaryJson?province&district` mỗi lần đổi; `Views/Checkout/Index.cshtml:122-137` select bind tên địa giới | Chỉ gửi **tên tự do** lên server, không gửi mã code [Verified] |
| API | `Api/LocationsApiController.cs:45-58` `/api/locations/shipping-fee` gọi `Calculate(province, district, subtotal)` mặc định **Bronze** và trả `freeShippingThreshold = 500.000`; không có tham số hạng/không auth | Contract API lệch membership; FE hiện không gọi endpoint này [Verified] |
| BE | `CheckoutController.Index:168-172` (từ address mặc định), `SummaryJson:928-949` (từ `_cart.GetCart()` live DB qua `DbCartService.GetDbCart:198-235`), `PlaceOrder:432-433` & `PlaceOrderJson:1091` đều gọi cùng `ShippingFeeCalculator.Calculate(province, district, subtotal, user.MembershipLevel)` | Công thức thống nhất; đầu vào `ShippingProvince/District` không validate → [[ISSUE-PRICING-001_shipping-zone-client-controlled-not-persisted]] |
| DB | `Order.cs:42-53` chỉ lưu `ShippingName/Address/Phone`; **không** lưu Province/District/Zone/EstimatedDays; `Order.ShippingFee` (L32) chỉ là số tiền | Không thể đối soát zone sau khi đặt [Verified] |

## Consistency verdict
- **Nhất quán [Verified]:** Công thức 5 tầng + tier HCM (Tân Phú/Tân Bình/Bình Tân/Q6/Q10/Q11/Q12 = 15k; Bình Chánh/Hóc Môn/Củ Chi/Nhà Bè/Cần Giờ = 25k; còn lại HCM = 20k) và ngưỡng freeship 3 hạng khớp giữa `ShippingFeeCalculator`, `CheckoutController` (GET/POST/JSON) và test (`VnLocationsAndShippingTests.cs:26-122`; `PricingTests.cs:55-69`). `MembershipHelper.GetFreeShippingThreshold` là SSOT duy nhất cho ngưỡng; `Order.ShippingFee` snapshot khớp `DiscountedTotal` ở mọi view.
- **Drift đã xác nhận:**
  1. `ShippingProvince`/`ShippingDistrict` do client gửi (form/JSON) là chữ tự do, không kiểm tra thuộc 63 tỉnh/quận hay khớp `ShippingAddress`, và không lưu zone lên `Order` → [[ISSUE-PRICING-001_shipping-zone-client-controlled-not-persisted]].
  2. Copy tĩnh "Miễn phí giao hàng từ 500.000₫" trong `Views/Cart/Index.cshtml:213` mâu thuẫn khối progress động ngay phía trên với hạng Bạc (300k) / Vàng (mọi đơn) — ghi nhận gap, chưa tách issue riêng.
  3. `/api/locations/shipping-fee` bỏ qua hạng thành viên và luôn trả ngưỡng Đồng — gap contract API (chưa có caller trong repo).

## Gaps/edge cases
- **Địa chỉ migrate thiếu Province:** `Program.cs:629-644` tạo `UserAddress` từ `AppUser.Address` cũ chỉ set `Detail`, `Province/District = null` (vd. seed `khach@tainghe.vn`, `Program.cs:603-615`, Address "45 Lê Lợi, Q.3, TP.HCM"). `CheckoutController.Index:147-172` lấy địa chỉ mặc định → `vm.ShippingProvince = null` → quote 30.000₫ "Toàn quốc" dù địa chỉ TP.HCM (lẽ ra 20.000₫ hoặc 15.000₫), trừ khi khách tự chọn lại Tỉnh/Quận trên dropdown. [Verified]
- **Ngưỡng freeship trước giảm:** khách Bạc subtotal 310.000₫ + coupon 100% → `goodsTotal = 0`, vẫn được freeship (310k ≥ 300k) → `DiscountedTotal = 0`. Không có quy tắc rõ trong tài liệu về việc ngưỡng tính trên subtotal hay số phải trả; code hiện tính trên subtotal trước giảm. [Verified — cần chốt business rule]
- **Không cấu hình theo StoreOptions:** kho Tân Phú và phí hardcode trong `ShippingFeeCalculator` + comment; `StoreOptions` (`Core/Models/StoreOptions.cs:7-19`) chỉ dùng cho hiển thị/in hoá đơn. Đổi địa chỉ kho không làm đổi bảng phí. [Verified]
- **Tỉnh lạ/alias:** tên tỉnh không có trong 63 tỉnh hoặc alias không hỗ trợ (vd "Sài Gòn") rơi về 30.000₫; rỗng → 30.000₫. Không chặn submit nếu thiếu Tỉnh/Quận (`CheckoutViewModel.cs:42-48` không `[Required]`).
- **Lỗi validate hiển thị:** khi `PriceCartAsync` lỗi/giỏ rỗng, `subtotal = 0` nhưng `ShippingFeeCalculator.Calculate(...,0,Bronze)` vẫn trả phí gốc 15–35k vì `0 >= threshold` là false; view lỗi có thể hiển thị "Tổng thanh toán" = phí ship.
- **Hạng Vàng threshold 0:** `threshold <= 0` → luôn `IsFreeShipping = true` kể cả subtotal 0 (đúng chủ đích "freeship mọi đơn").
- **Test:** `VnLocationsAndShippingTests.cs:148-163` khẳng định `StoreOptions.FullAddress` khớp bảng phí Tân Phú nhưng không fail nếu đổi hằng trong `ShippingFeeCalculator` (test dùng `Calculate(store.Province,...)` với hằng mới).

## Linked issues
- [[ISSUE-PRICING-001_shipping-zone-client-controlled-not-persisted]]
- [[ISSUE-PRICING-007_cart-summary-omits-membership-discount]]

## Evidence
- `TaiNgheVN.Core/Pricing/ShippingFeeCalculator.cs:16-168`.
- `TaiNgheVN.Web/Controllers/CheckoutController.cs:147-172,432-433,928-949,1091`.
- `TaiNgheVN.Web/Controllers/CartController.cs:32-45`; `Views/Cart/Index.cshtml:136-152,213`.
- `TaiNgheVN.Web/Controllers/Api/LocationsApiController.cs:45-58`.
- `TaiNgheVN.Web/Program.cs:603-615,629-644`.
- `TaiNgheVN.Core/Entities/Order.cs:32,42-53`; `AppDbContext.cs:81-101`.
- Tests: `VnLocationsAndShippingTests.cs:26-122,148-163`; `PricingTests.cs:55-69`.

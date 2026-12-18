---
id: ISSUE-PRICING-001
type: issue
severity: Medium
status: fixed
fixed_at: 2026-12-18
fixed_commit: a85387a
source_files:
  - TaiNgheVN.Web/Controllers/CheckoutController.cs
  - TaiNgheVN.Core/Pricing/ShippingFeeCalculator.cs
  - TaiNgheVN.Web/Models/CheckoutViewModel.cs
  - TaiNgheVN.Web/Views/Checkout/Index.cshtml
  - TaiNgheVN.Web/Program.cs
  - TaiNgheVN.Core/Entities/Order.cs
  - TaiNgheVN.Core/Entities/UserAddress.cs
  - TaiNgheVN.Web/Controllers/Api/LocationsApiController.cs
tags:
  - audit/pricing
  - audit/issue
  - dimension/business-logic
  - dimension/cross-layer
  - dimension/data-integrity
  - dimension/security
---

# ISSUE-PRICING-001 — Phí ship tính từ Tỉnh/Quận chữ tự do do client gửi, không kiểm tra/khớp địa chỉ và không lưu zone lên Order

## Summary
`CheckoutController.PlaceOrder`/`PlaceOrderJson`/`SummaryJson` và `Index` tính phí ship từ `ShippingProvince`/`ShippingDistrict` do form/JSON gửi lên dưới dạng **chuỗi tên tự do** (`ShippingFeeCalculator.Calculate` chuẩn hóa chuỗi rồi match danh sách vùng), không đối chiếu với 63 Tỉnh/Quận trong `vn-locations.json`, không đối chiếu với `ShippingAddress` được ghi vào đơn, và không lưu `Province/District/Zone` nào vào `Order`. Hệ quả: client có thể gửi Tỉnh/Quận khác nơi nhận để chọn vùng phí rẻ hơn (15.000₫ thay vì 35.000₫), còn địa chỉ migrate cũ thiếu `Province` bị tính phí mặc định 30.000₫ dù ở TP.HCM. Admin/invoice không có dữ liệu để đối soát phí đã tính.

## Severity rationale
- **Medium**: lệch tiền thật (chênh tới 20.000₫/đơn giữa vùng gần kho 15k và vùng xa 35k; 15k giữa nội thành TP.HCM 20k và vùng xa 35k) có thể lặp lại nhiều đơn → thất thu/undercharge; đồng thời overcharge khách có địa chỉ hợp lệ (ví dụ địa chỉ TP.HCM thiếu Province → 30k thay vì 20k/15k). Không phải bypass toàn bộ thanh toán (giảm giá/giá hàng vẫn server-side), và cần gửi dữ liệu form/JSON có chủ đích → không Critical.

## Evidence (`[Verified]`)
- **Đầu vào không kiểm tra/tự do:** `CheckoutViewModel.cs:42-48` — `ShippingProvince`/`ShippingDistrict` chỉ có `[StringLength(100)]`, không `[Required]`, không ràng buộc thuộc danh mục. `CheckoutController.PlaceOrder:432` gọi `ShippingFeeCalculator.Calculate(vm.ShippingProvince, vm.ShippingDistrict, subtotal, user.MembershipLevel)`; `PlaceOrderJson:1091` gọi `Calculate(dto.ShippingProvince, dto.ShippingDistrict, ...)`; `SummaryJson:935`; `Index:168`.
- **Không đối chiếu địa chỉ/địa giới:** `CheckoutController.cs` không gọi `VnLocationsService` (không thấy `_locations`/`VnLocationsService` được inject trong constructor L44-74); `Order` chỉ lưu `ShippingName/ShippingAddress/ShippingPhone` (`Order.cs:42-53`) — sau khi tạo đơn không còn `Province/District/Zone` (`CreateOrderAsync:254-273`).
- **Bảng vùng phụ thuộc chuỗi tên:** `ShippingFeeCalculator.ResolveZone:71-105` (match `NormalizeKey`/`NormalizeDistrictKey:110-147` với `HcmNearWarehouseDistricts` L24-27, `HcmSuburbanDistricts` L30-33, `HcmKeys` L35, `HaNoiKeys` L36, `MetroNearbyKeys` L38-43, `RemoteAreaKeys` L45-51). Tỉnh rỗng/không khớp → `StandardProvinceFee` 30.000 (L73-78,104).
- **Địa chỉ migrate thiếu Province:** `Program.cs:629-644` tạo `UserAddress` từ `AppUser.Address` cũ chỉ set `Detail` + `IsDefault`, `Province/District/Ward = null` (seed `khach@tainghe.vn` có Address "45 Lê Lợi, Q.3, TP.HCM" tại `Program.cs:603-615`). `CheckoutController.Index:147-172` lấy địa chỉ mặc định → `vm.ShippingProvince = null` → quote 30.000₫ "Toàn quốc" và select Tỉnh để trống (`CheckoutViewModel` default; form `Checkout/Index.cshtml:122-137`) trừ khi khách tự chọn lại.
- **Không lưu zone/ETA:** `Order.cs:32,42-53` chỉ có `ShippingFee`; không lưu `ShippingZone` hay `EstimatedDays` từ `ShippingQuote`.
- **Hành vi UI hợp lệ:** picker chỉ đưa tên hợp lệ (`wwwroot/js/vn-location-picker.js:97-115`), nhưng server không ràng buộc client phải gửi các tên đó; POST form/JSON có thể gửi bất kỳ chuỗi nào.

## Expected vs Actual
- **Expected:** Máy chủ xác thực `(ShippingProvince, ShippingDistrict)`/mã địa giới thuộc danh mục 63 tỉnh (và quận thuộc tỉnh), kiểm tra khớp với địa chỉ giao (hoặc tự suy ra từ địa chỉ có cấu trúc), tính phí theo dữ liệu đã xác thực, và lưu snapshot `Province/District/Zone/EstimatedDays` (hoặc mã địa giới) trên `Order` để đối soát.
- **Actual:** Phí ship hoàn toàn phụ thuộc chuỗi text client gửi, không kiểm tra tồn tại/quan hệ địa giới, không lưu lên Order; địa chỉ migrate không có Province bị tính 30.000₫.

## Failure scenario & impact
1. Khách có địa chỉ giao "123 đường, Hà Giang" (vùng xa 35.000₫) gửi `ShippingProvince="Thành phố Hồ Chí Minh"`, `ShippingDistrict="Quận Tân Phú"` trong POST `/Checkout/PlaceOrder` (hoặc trường tương ứng trong JSON) → `ShippingFee=15.000₫`; đơn lưu địa chỉ Hà Giang, phí 15k, không có zone để admin phát hiện; lặp lại nhiều đơn → thất thu 20.000₫/đơn.
2. Khách HCM có địa chỉ migrate cũ (`khach@tainghe.vn`): `Province=null` → `CheckoutController.Index` báo phí 30.000₫/Toàn quốc; nếu khách bấm đặt luôn → bị thu 30k thay vì 20k (nội thành) hoặc 15k (Tân Phú), overcharge 10–15k.
3. Admin đối soát/khiếu nại phí ship: Order không lưu province/district/zone/ETA nên không thể chứng minh phí đúng; phải suy lại từ text `ShippingAddress`.
4. Báo cáo/hoá đơn không có cơ sở dữ liệu để so với vùng.

## Drift dimension
- **Business logic consistency** (phí vùng không gắn dữ liệu địa chỉ đã xác thực).
- **Cross-layer contract/validation drift** (UI picker dùng tên hợp lệ vs BE chấp nhận chuỗi tự do; DB không lưu zone).
- **Edge cases/data integrity** (địa chỉ migrate thiếu province; đơn over/undercharge; audit trail thiếu).

## Recommended fix
1. Ở server: nhận **mã địa giới** (provinceCode/districtCode) hoặc validate tên qua `VnLocationsService.MatchProvince` + kiểm tra district thuộc province đã chọn; từ chối khi thiếu/không hợp lệ với thông báo rõ.
2. Suy ra/di chuyển Province+District cho `UserAddress` migrate (parse từ `AppUser.Address` cũ hoặc bắt khách chọn lại) và với địa chỉ nhập tay: yêu cầu chọn từ picker (Tỉnh/Quận bắt buộc) thay vì cho phép rỗng.
3. Thêm snapshot `ShippingProvince`, `ShippingDistrict`, `ShippingZone`, `ShippingEstimatedDays` (hoặc `ShippingProvinceCode/DistrictCode`) vào `Order` và ghi khi tạo đơn; hiển thị ở Admin/hoá đơn/API.
4. Tách bước resolve zone thành helper nhận dữ liệu đã validate (dùng chung `VnLocationsService` + `ShippingFeeCalculator`), không nhận chuỗi thô từ client.

## Verification steps
1. POST `PlaceOrder` với Province hợp lệ nhưng District không thuộc tỉnh / Province không có trong 63 tỉnh / Province rỗng → 400/ModelState lỗi, không tạo đơn.
2. Tạo đơn địa chỉ Hà Giang + gửi Province HCM/Tân Phú → bị từ chối hoặc phí tính đúng 35k theo địa chỉ; DB `Order.ShippingFee`, `ShippingZone` khớp.
3. Chạy seed dev cho `khach@tainghe.vn` → địa chỉ TP.HCM có Province/District sau migrate; checkout quote 20k/15k không còn 30k mặc định.
4. Query `Orders` sau đặt: có cột lưu province/district/zone (migration + model snapshot cập nhật) và khớp `ShippingAddress`.

## Links
- Source rule: [[BR-PRICING-02_shipping-fee-tiers-and-freeship-thresholds]]
- Related: [[BR-PRICING-06_cart-state-repricing-and-server-authority]], [[FLOW-ORDER-01_checkout-order-finalization]], [[01-System-Design-Map]], [[00-Audit-Dashboard]]

## Fix Verification
- **Status:** fixed (batch wave 22) · **fix_commit:** `a85387a` (rework3 + demo-seed; chain `6f684bd` → `51b7cf5` → `437f3bc` → `a85387a`) · **red_commit:** `f8ff064` + `d9cfed1` + `956c6a7` + `4c98dc3` + `d3e592b` · **baseline:** `740141f` (branch `fix/shipping-zone`) · **integrator HEAD:** `5b9c6b8`.
- **Root cause:** shipping zone/phí ship tin theo input client (province/district/ward select không validate server-side, không resolve từ địa chỉ thực); đơn không lưu snapshot vùng ship → client gửi zone rẻ/free-ship giả hoặc địa chỉ lệch zone, phí ship/ước tính giao sai; legacy address thiếu component.
- **Fix tóm tắt:** thêm snapshot 4 cột nullable trên `Order` (`ShippingProvince/District/Zone/EstimatedDays`) qua migration `20261218163346_AddOrderShippingZoneSnapshot`; `VnLocationsService` chuẩn hóa token (diacritics/punctuation/tab/NBSP/multi-space/shorthand `Q1`/`P.1`/hyphen…) + match province/district/ward theo catalog `vn-locations`, `IsAddressConsistent` component-based (không whole-address substring false-positive), `MatchWard` theo district; `ShippingFeeCalculator` dùng `NormalizeTokenized` + prefix allowlist boundary (province/district/ward) trước khi tính zone; `Checkout` form + JSON + SummaryJson + Index + LocationsApi validate/resolve zone server-side, canonicalize ward, recompute consistency sau khi compose địa chỉ form (ward conflict/WardInvalid → ModelState error, không 0₫ ship/không snapshot lệch), tính lại phí ship theo zone resolved; `LegacyAddressMigrator` backfill idempotent; `DemoDataSeeder` dùng bộ triple catalog hợp lệ; hiển thị snapshot ở Admin views/API/print; giữ PRICING-007/PAYMENT-007/CART/DB-012/015/016/018.
- **Files changed (~25):** `TaiNgheVN.Core/Entities/Order.cs`, `TaiNgheVN.Core/Pricing/ShippingFeeCalculator.cs`, `TaiNgheVN.Infrastructure/Data/AppDbContext.cs`, migration `20261218163346_AddOrderShippingZoneSnapshot.cs` + `.Designer.cs` (mới), `AppDbContextModelSnapshot.cs`, `TaiNgheVN.Web/Services/VnLocationsService.cs`, `TaiNgheVN.Web/Controllers/CheckoutController.cs`, `LocationsApiController.cs`, `CartController.cs`, `OrdersApiController.cs`, Admin `OrdersController.cs` + views, `Checkout/Index.cshtml`, `Success.cshtml`, `DemoDataSeeder.cs`, `LegacyAddressMigrator` (Program), `TaiNgheVN.Tests/AuditFix_ISSUE_PRICING-001_Tests.cs` (mới) + fixture-only adaptations.
- **Reject → rework (2 prover + 1 critic, đã đóng):**
  - prover-med-b REJECT seq 904: `IsAddressConsistent` quét tên province dạng substring toàn địa chỉ → reject nhầm địa chỉ hợp lệ có tên đường/phường trùng tên tỉnh (vd "123 Điện Biên Phủ, Tân Phú, TP.HCM"; "Phường Điện Biên, Ba Đình, Hà Nội"). Rework red `d9cfed1`: bỏ scan toàn địa chỉ, chỉ so khớp component exact; migrator idempotent.
  - prover-med-b REJECT seq 908: explicit conflict vẫn bypass qua tab/NBSP/multi-space/`Q1`/`Bà Rịa Vũng Tàu` → rework red `956c6a7` / fix `51b7cf5`: `NormalizeTokenized` (mọi non-alnum → space) + prefix allowlist exact token boundary cho cả 3 cấp; prover-med-a recheck PASS seq 912.
  - critic-7 REJECT seq 915: form `PlaceOrder` blank `ShippingAddress` + `ShippingWard` conflict compose địa chỉ → bypass consistency → free ship 0₫/snapshot lệch. Rework3 red `4c98dc3` / fix `437f3bc` + seed `d3e592b`/`a85387a`: validate `ShippingWard` theo district (MatchWard canonicalize/blank→null/unmatched conflict → ModelState error), recompute consistency sau khi compose địa chỉ form, DemoSeeder catalog triples hợp lệ; critic-7 recheck PASS seq 921; prover-med-a final PASS seq 918.
- **Commands + raw result:**
  - Red `f8ff064`; rework red `d9cfed1` (7 test mới), `956c6a7` (normalization), `4c98dc3` (composed-address bypass), `d3e592b` (demo seed sibling); targeted `AuditFix_ISSUE_PRICING_001` (worktree, real SQLite `MigrateAsync` + built assembly probe) → Total 59, Passed 59, Failed 0, Skipped 0; related 400/400 pass; branch full `dotnet test TaiNgheVN.sln` → Passed 1357, Failed 0, Skipped 0, Total 1357; `has-pending-model-changes` EXIT 0.
  - Integrator batch wave 22 (seq 925, HEAD `5b9c6b8`): build 0 errors (1 pre-existing CS8602 warning `Views/Products/Edit.cshtml:148`), `Passed: 1357, Failed: 0, Skipped: 0, Total: 1357` (+59 từ batch 21); 25 migrations coherent incl `20261218163346_AddOrderShippingZoneSnapshot`; `has-pending-model-changes` EXIT 0; fresh temp DB migrate 25/25, migrate2 no-op, down tới `20261218152724_AddOrderPaymentExpiresAtUtc`, re-up clean; Web DB 11 applied + 14 pending deploy migrations.
- **Gate confirmations:** prover-med-b reject seq 904/908 → rework; prover-med-a PASS recheck seq 912, final PASS recheck seq 918 (sau critic reject seq 915 → rework3 `437f3bc`/`a85387a`) · critic-7 PASS recheck seq 921 (sau reject seq 915) · integrator-4 batch wave 22 PASS (seq 925) · coordinator duyệt (seq 926).
- **Alias resolved:** [[ISSUE-CART-007_location-inputs-unvalidated-shipping-fee-trust]] (cùng fix `a85387a`).
- **Residual (non-blocking):** catalog `vn-locations` là nguồn sự thật (địa chỉ ngoài catalog/đổi tên đơn vị hành chính sẽ reject/WardInvalid — cần cập nhật json); legacy address không resolve được giữ partial/idempotent migrator (không tự đoán); `ShippingAddress` free-text vẫn phải khớp component (khách gõ sai địa chỉ hợp lệ về hành chính nhưng thiếu phường sẽ bị error — UX cải thiện bằng picker); 4 cột snapshot nullable cho đơn cũ (đơn legacy null → views hiển thị fallback); migration SQLite; test built-assembly probe + controller + DB thật; đơn cũ không có snapshot không recalc; nhiều rework cho thấy độ phức tạp token/catalog (test 59 case cover).

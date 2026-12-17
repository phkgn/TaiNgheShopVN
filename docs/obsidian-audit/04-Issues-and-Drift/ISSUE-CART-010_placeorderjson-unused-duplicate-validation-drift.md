---
id: ISSUE-CART-010
type: issue
severity: Low
status: open
source_files:
  - TaiNgheVN.Web/Controllers/CheckoutController.cs
  - TaiNgheVN.Web/Models/CheckoutViewModel.cs
  - TaiNgheVN.Core/Entities/UserAddress.cs
  - TaiNgheVN.Web/Controllers/AddressesController.cs
tags:
  - audit/cart
  - audit/issue
  - dimension/cross-layer
  - dimension/architecture
  - dimension/edge-cases
---

# ISSUE-CART-010 — `PlaceOrderJson` là nhánh checkout trùng lặp không có caller UI, validate thiếu so với `PlaceOrder` (length địa giới/Detail) → ghi `UserAddress` vượt giới hạn

## Summary
`CheckoutController.PlaceOrderJson` (`CheckoutController.cs:1023-1186`) nhân bản gần như toàn bộ `PlaceOrder` (reprice, coupon, stock, SaveAddress, transaction, signalR, email, MoMo/VietQR) nhưng **không có bất kỳ caller nào** trong repo (không view/JS/API client nào gọi `/Checkout/PlaceOrderJson`; grep chỉ thấy định nghĩa). Nó cũng là `[HttpPost, ValidateAntiForgeryToken, FromBody]` nên không phục vụ REST client thông thường. Về validate, DTO chỉ check tay `ShippingName/ShippingAddress/ShippingPhone` (`:1061-1069`) và **không kiểm tra length** cho `ShippingDetail` (ViewModel ≤200), `ShippingProvince/District/Ward` (ViewModel ≤100) trước khi dùng tính phí và auto-save `UserAddress` (`:1105-1125`). Vì SQLite/EF không enforce `[StringLength]`/`HasMaxLength` khi insert, client authenticated có thể POST `ShippingAddress` ngắn nhưng `ShippingDetail` dài tuỳ ý để lưu `UserAddress.Detail` vượt 300 ký tự (và `Province/District/Ward` vượt 100), đồng thời thông báo lỗi SĐT ghi `"(09xx/03xx 10 số)"` mâu thuẫn rule `VnPhone` (11 số, mọi đầu 0).

## Severity rationale
Low: endpoint còn hoạt động nhưng không được UI dùng; khai thác đòi hỏi user đã đăng nhập + antiforgery token; hệ quả chính là dữ liệu địa chỉ vượt length khai báo và code maintenance kép (mỗi sửa checkout phải sửa 2 nơi). Không gây mất tiền/oversell/chiếm quyền.

## Evidence (`[Verified]`)
- `CheckoutController.cs:1023-1025` — `[HttpPost, ValidateAntiForgeryToken, EnableRateLimiting("checkout")] PlaceOrderJson([FromBody] PlaceOrderJsonDto? dto)`.
- `CheckoutController.cs:883-895` — `PlaceOrderJsonDto` không có DataAnnotations cho `ShippingProvince/District/Ward/Detail`.
- `CheckoutController.cs:1056-1069` — chỉ check non-empty + length `ShippingName>100 || ShippingAddress>300 || ShippingPhone>20` (trước trim) + `VnPhone.IsValid` + PaymentMethod.
- `CheckoutController.cs:1091` — `ShippingFeeCalculator.Calculate(dto.ShippingProvince, dto.ShippingDistrict, subtotal, ...)` với chuỗi chưa validate (xem [[ISSUE-CART-007_location-inputs-unvalidated-shipping-fee-trust]]).
- `CheckoutController.cs:1105-1124` — SaveAddress: `Detail = dto.ShippingDetail.Trim()` (nếu có) không giới hạn 300; `Province/District/Ward` không giới hạn 100.
- `UserAddress.cs:22-33` — `[StringLength(100)]` cho Province/District/Ward, `[StringLength(300)]` cho Detail; `AppDbContext.cs:298-300` chỉ cấu hình `ReceiverName/Phone/Detail` HasMaxLength (Province/District/Ward không cấu hình) và SQLite không enforce.
- `CheckoutController.cs:1066` — message `"Số điện thoại VN không hợp lệ (09xx/03xx 10 số)."`; rule thực `VnPhone.cs:20-24` + test `Phase2FixTests.cs:56-68` chấp nhận 11 số bất kỳ đầu 0.
- Không có caller: grep toàn repo (cs/cshtml/js) cho `PlaceOrderJson` chỉ ra định nghĩa trong `CheckoutController.cs:1025` và comment `:530`; không có `fetch`/form/URL nào trỏ tới `/Checkout/PlaceOrderJson`.
- `CheckoutController.cs:530-532,1152-1153` — logic Notify/Email/Stock/Coupon/Order copy từ PlaceOrder (`:234-340,524-562`).

## Expected vs Actual
- **Expected**: Một đường checkout duy nhất (hoặc nếu cần JSON cho SPA/mobile thì có DTO + validator dùng chung `CheckoutViewModel`/FluentValidator, test, client thực sự dùng, và validate đủ mọi length/location như form).
- **Actual**: Hai bản cài đặt song song; bản JSON mồ côi, thiếu validate length địa giới/Detail; thông báo SĐT sai rule; dễ drift khi sửa form chính.

## Failure scenario & impact
1. User đăng nhập, lấy antiforgery token từ trang bất kỳ, POST `/Checkout/PlaceOrderJson` JSON: `{ shippingName:"A", shippingAddress:"123 X", shippingPhone:"0901234567", shippingDetail:"<5000 ký tự>", saveAddress:true, paymentMethod:"COD", ... }`.
2. `ShippingAddress` ngắn qua check length; `ShippingDetail` dài không bị kiểm tra; `SaveAddress` lưu `UserAddress.Detail` >300 ký tự vào DB.
3. Về sau sửa địa chỉ đó qua Address Book (Model `[StringLength(300)]`) sẽ báo lỗi khó hiểu; UI danh sách/đơn hiển thị dữ liệu quá dài; báo cáo/email có thể vỡ layout.
4. Khi sửa rule checkout ở `PlaceOrder` (vd thêm validate location), `PlaceOrderJson` bị bỏ quên → lỗ hổng tồn tại trên đường phụ.

## Drift dimension
- Cross-layer contract/validation drift: ViewModel form vs DTO JSON vs entity Address Book vs DB.
- Architecture/SSOT: duplicate checkout orchestration (~160 dòng) không có caller/test.
- Edge cases/copy: error message SĐT lệch rule.

## Recommended fix
- Quyết định rõ: nếu không có client JSON, **xoá `PlaceOrderJson` + `PlaceOrderJsonDto`** (và comment liên quan) để giảm bề mặt tấn công/duy trì; nếu cần cho SPA/mobile, tách service dùng chung `CheckoutOrderService` và dùng chung validator cho cả `CheckoutViewModel` lẫn DTO (bao gồm length `ShippingDetail` ≤200, `Province/District/Ward` ≤100, location validity, trim trước khi đo length).
- Sửa message SĐT cho khớp `VnPhone` (hoặc cập nhật rule nếu nghiệp vụ muốn chặt hơn).
- Thêm test cho các giới hạn length/location trên cả 2 entrypoint.

## Verification steps
1. Đăng nhập user test; lấy antiforgery token + cookie.
2. POST `/Checkout/PlaceOrderJson` với `shippingDetail` 1000 ký tự, `shippingAddress` ngắn, `saveAddress=true` → hiện tại trả success và tạo `UserAddress` có `Detail.Length=1000`.
3. Sau fix (xoá endpoint → 404; hoặc validate → `success:false`): không còn tạo được bản ghi vượt length.
4. Kiểm tra grep `PlaceOrderJson` không còn caller/tham chiếu nếu chọn xoá.

## Links
- [[BR-CART-08_checkout-request-validation-and-abuse-guards]]
- [[BR-CART-02_cart-line-variant-quantity-stock]]
- [[BR-CART-05_address-phone-and-field-validation]]
- [[BR-CART-07_checkout-entry-preconditions]]
- [[ISSUE-CART-007_location-inputs-unvalidated-shipping-fee-trust]]
- [[01-System-Design-Map]]
- [[00-Audit-Dashboard]]

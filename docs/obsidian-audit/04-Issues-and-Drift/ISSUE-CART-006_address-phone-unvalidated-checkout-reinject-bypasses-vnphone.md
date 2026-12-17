---
id: ISSUE-CART-006
type: issue
severity: Medium
status: open
source_files:
  - TaiNgheVN.Core/Entities/UserAddress.cs
  - TaiNgheVN.Web/Controllers/AddressesController.cs
  - TaiNgheVN.Web/Controllers/CheckoutController.cs
  - TaiNgheVN.Web/Models/CheckoutViewModel.cs
  - TaiNgheVN.Web/Models/VnPhoneAttribute.cs
  - TaiNgheVN.Web/Views/Addresses/Create.cshtml
  - TaiNgheVN.Web/Views/Addresses/Edit.cshtml
tags:
  - audit/cart
  - audit/issue
  - dimension/cross-layer
  - dimension/security
  - dimension/business-logic
---

# ISSUE-CART-006 — Sổ địa chỉ không validate `VnPhone`; checkout re-inject `chosen.Phone` và xoá ModelState → lách rule số điện thoại

## Summary
`UserAddress.Phone` chỉ có `[Required]` + `[StringLength(20)]`, **không** có `[VnPhone]` (`UserAddress.cs:18-20`); form Addresses Create/Edit cũng không có pattern/JS SĐT. Vì vậy user lưu được địa chỉ với SĐT rác (`"abc"`, `"123"`, `"000"`). Khi checkout, nếu form thiếu/trống `ShippingPhone` mà `AddressId` trỏ tới địa chỉ đó, `CheckoutController.PlaceOrder` gán `vm.ShippingPhone = chosen.Phone` và gọi `ModelState.Remove(nameof(vm.ShippingPhone))` (`CheckoutController.cs:390-394`) mà **không chạy lại `VnPhone.IsValid`** trên giá trị vừa inject; sau đó `ModelState.IsValid` thành true và đơn được tạo với `Order.ShippingPhone` không hợp lệ (truyền `vm.ShippingPhone` nguyên trạng ở `:508`).

## Severity rationale
Medium: lách được rule validate SĐT dùng chung (`VnPhone`) ở đường checkout chính, tạo đơn với SĐT không liên lạc được → ảnh hưởng giao hàng/hậu mãi; không gây mất tiền/chiếm quyền. Nguyên nhân gốc là SSOT validation bị chia giữa Address Book và Checkout + thủ thuật `ModelState.Remove` không kèm re-validate.

## Evidence (`[Verified]`)
- `UserAddress.cs:14-20` — `ReceiverName`/`Phone` chỉ Required + StringLength; không `[VnPhone]`.
- `AddressesController.cs:34-62,73-95` — chỉ `ModelState.IsValid` của entity `UserAddress` → `"abc"`/`"123"` hợp lệ, lưu DB.
- `Views/Addresses/Create.cshtml:34-38`, `Edit.cshtml:34-38` — input Phone không pattern/không unobtrusive rule ngoài required/length.
- `CheckoutViewModel.cs:63-67` — `ShippingPhone` có `[Required]`, `[StringLength(20)]`, `[VnPhone]`.
- `CheckoutController.cs:390-394`:
  - điều kiện `form is null || !form.ContainsKey(nameof(vm.ShippingPhone)) || string.IsNullOrWhiteSpace(vm.ShippingPhone)`;
  - gán `vm.ShippingPhone = chosen.Phone; ModelState.Remove(nameof(vm.ShippingPhone));`.
- `CheckoutController.cs:452` — sau khi Remove, `ModelState.IsValid` không còn lỗi SĐT.
- `CheckoutController.cs:507-508` — `CreateOrderAsync(..., vm.ShippingPhone, ...)` nhận SĐT từ address book chưa qua `VnPhone`.
- `VnPhone.cs:20-24` — rule thật: 10–11 chữ số, bắt đầu bằng `0`.
- `CheckoutController.cs:372-395` — `chosen` được lọc `a.UserId == user.Id` (ownership đúng), nên đây là lỗi validation chứ không phải IDOR.

## Expected vs Actual
- **Expected**: Mọi giá trị SĐT rơi vào `Order.ShippingPhone` (kể cả lấy từ sổ địa chỉ) phải qua `VnPhone.IsValid`; sổ địa chỉ dùng chung `[VnPhone]` khi tạo/sửa; nếu giá trị được inject thay thế field trống thì phải re-validate thay vì xoá ModelState mù.
- **Actual**: SĐT rác lưu được vào sổ địa chỉ; khi form trống SĐT + `AddressId` hợp lệ, giá trị rác được inject và lỗi validation bị xoá thủ công → đơn tạo với SĐT sai.

## Failure scenario & impact
1. User vào `/Addresses/Create`, nhập ReceiverName "A", Phone "abc", Detail "123 X" → lưu thành công (ModelState hợp lệ).
2. User vào `/Checkout`, chọn địa chỉ đó từ dropdown (JS autofill "abc") rồi xoá trắng ô "Số điện thoại" (hoặc gửi POST thiếu/whitespace `ShippingPhone` + `AddressId=<id>`).
3. `PlaceOrder`: `ModelState` ban đầu có lỗi Required/VnPhone cho `ShippingPhone`; action thay bằng `chosen.Phone = "abc"` và `ModelState.Remove("ShippingPhone")` → hết lỗi → tạo Order.
4. `Order.ShippingPhone = "abc"`; email/admin/print dùng SĐT không gọi được; nếu dùng cho MoMo/đơn vị vận chuyển sẽ lỗi; rule VnPhone bị vượt qua.

## Drift dimension
- Cross-layer contract/validation drift: entity Address Book vs CheckoutViewModel/`VnPhone` vs DB (không constraint).
- Security/business rule bypass: `ModelState.Remove` sau khi inject dữ liệu chưa validate.
- Architecture/SSOT: rule `VnPhone` không được áp nhất quán cho mọi nơi lưu SĐT (Address Book, checkout auto-save, Order).

## Recommended fix
- Gắn `[VnPhone]` (và có thể `[Required]`) vào `UserAddress.Phone`; thêm adapter/pattern FE cho Addresses Create/Edit như Checkout (hoặc dùng chung partial/editor template).
- Ở `CheckoutController.PlaceOrder`: sau khi gán `chosen.*` cho các trường trống, **re-validate** giá trị thay thế (gọi `VnPhone.IsValid(vm.ShippingPhone)` / `Validator.TryValidateValue`) rồi mới quyết định `ModelState.Remove` cho đúng field đó; hoặc validate lại toàn bộ `vm` sau khi điền.
- Chuẩn hoá SĐT (trim, giữ định dạng hiển thị) trước khi lưu Order; nếu muốn lưu digits-only thì thống nhất một helper.
- Thêm test controller: address Phone="abc" + POST PlaceOrder thiếu ShippingPhone + AddressId → phải trả về view với ModelState lỗi, không tạo Order.

## Verification steps
1. POST `/Addresses/Create` với `Phone=abc` (hợp lệ các field khác + antiforgery) → sau fix phải bị từ chối với lỗi VnPhone (trước fix: 302 thành công).
2. Tạo trực tiếp `UserAddress.Phone="abc"` trong DB, POST `/Checkout/PlaceOrder` với `AddressId` của địa chỉ đó và `ShippingPhone=""` → sau fix phải trả view lỗi "Số điện thoại không hợp lệ", không có Order mới.
3. Test hồi quy SĐT hợp lệ `"0901234567"` lấy từ địa chỉ (khi để trống field) vẫn đặt hàng thành công.

## Links
- [[BR-CART-05_address-phone-and-field-validation]]
- [[BR-CART-08_checkout-request-validation-and-abuse-guards]]
- [[BR-CART-04_address-book-ownership-and-default]]
- [[01-System-Design-Map]]
- [[00-Audit-Dashboard]]

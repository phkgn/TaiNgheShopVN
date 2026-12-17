---
id: BR-CART-04
type: business-rule
severity: Low
status: audited
source_files:
  - TaiNgheVN.Web/Controllers/AddressesController.cs
  - TaiNgheVN.Web/Controllers/CheckoutController.cs
  - TaiNgheVN.Core/Entities/UserAddress.cs
  - TaiNgheVN.Infrastructure/Data/AppDbContext.cs
tags:
  - audit/cart
  - audit/cart/address-book
  - dimension/authorization
  - dimension/data-integrity
---

# BR-CART-04 — Sổ địa chỉ thuộc sở hữu user và duy nhất một địa chỉ mặc định

## Rule statement
- Mỗi `UserAddress` thuộc đúng một user (`UserId`); mọi đọc/sửa/xoá/đặt mặc định/chọn địa chỉ khi checkout phải lọc theo user hiện tại (không IDOR).
- Mỗi user có tối đa một địa chỉ `IsDefault = true`; nếu user có ít nhất một địa chỉ thì nên có đúng một mặc định. Xoá địa chỉ mặc định phải chuyển mặc định sang địa chỉ khác; user chưa có địa chỉ nào thì địa chỉ đầu tiên là mặc định.
- Checkout prefill địa chỉ mặc định (fallback địa chỉ đầu tiên) và chỉ dùng `AddressId` thuộc chính user.

## Source of truth
- `AddressesController.cs:23-29` (Index lọc `UserId`), `:64-70,73-95` (Edit lọc `UserId`), `:98-108` (SetDefault lọc `UserId`), `:111-126` (Delete lọc `UserId`).
- `CheckoutController.cs:145-160` (prefill default/fallback), `:370-396` (`chosen` lọc `a.UserId == user.Id`), `:1041-1054` (PlaceOrderJson lọc `UserId`).
- `AppDbContext.cs:293-302` — index thường trên `UserId`, không có filtered unique index cho `IsDefault`.

## Cross-layer matrix [UI | FE | API | BE | DB]
| Layer | Evidence | Verdict |
| :--- | :--- | :--- |
| UI | `Views/Addresses/Index.cshtml:79-92` nút Sửa/Đặt mặc định/Xoá; `Views/Checkout/Index.cshtml:87-111` dropdown địa chỉ (option value = Id) | [Verified] không lộ địa chỉ user khác |
| FE | `Checkout/Index.cshtml:324-341` autofill name/phone/province/district/ward/detail từ `data-*` của option; không quyết định ownership | [Verified] |
| API | Không có API address; JSON checkout `PlaceOrderJson` nhận `AddressId` và lọc `a.UserId == user.Id` (`CheckoutController.cs:1043`) | [Verified] |
| BE | Mọi truy vấn lọc `UserId`; `Create` ép `addr.UserId = user.Id` và reset `Id/CreatedAt` (`AddressesController.cs:43-52`); `SetDefault` set đúng một `a.Id == id` cho toàn bộ list của user (`:103-104`) | [Verified] ownership tốt; invariant default chưa kín → [[ISSUE-CART-008_address-default-invariant-incomplete]] |
| DB | FK `UserAddress.UserId → AppUser` cascade (`AppDbContext.cs:301`); không có ràng buộc/unique index "một default/user" | [Verified] chỉ enforce ở tầng app, không transaction/constraint |

## Consistency verdict
**Ownership/IDOR: ổn [Verified].** Cả 4 action CRUD + cả 2 luồng checkout đều ràng buộc `UserId`; test/không cần chờ để tin code path. Không thấy đường vòng đọc/sửa địa chỉ người khác.

**Invariant "một địa chỉ mặc định": chưa kín [Verified]** — `Edit` không thể bỏ tick `IsDefault` (chỉ set true), không có unique constraint/transaction chống race, và xoá mặc định chọn `FirstOrDefaultAsync()` không sắp xếp → [[ISSUE-CART-008_address-default-invariant-incomplete]].

## Gaps / edge cases
- [Verified] `SetDefault` và `Delete` chạy 2 lần `SaveChangesAsync` tách rời (`AddressesController.cs:103-105,117-122`) không transaction: lỗi giữa chừng có thể để 0 hoặc 2 default.
- [Verified] `Create` khi user đã có địa chỉ và `addr.IsDefault = false` → không có default mới nhưng vẫn giữ default cũ (ổn); khi `IsDefault = true` clear các default khác (`:53-57`).
- [Verified] Checkout `PlaceOrder` fallback prefill/gộp địa chỉ chỉ ghi đè trường trống hoặc khi form không gửi key (`CheckoutController.cs:375-394`) — không cho phép chọn địa chỉ người khác.
- [Verified] `SaveAddress` tự tạo `UserAddress` mới (`CheckoutController.cs:456-474`, `1105-1125`) không giới hạn số lượng; trùng lặp chỉ so `ReceiverName + Phone` thô (chưa trim) nên có thể tạo bản trùng khi có khoảng trắng.
- [Unverified/Assumed] Chưa có test cho `AddressesController` (grep `TaiNgheVN.Tests` không có tham chiếu `AddressesController`).

## Linked issues
- [[ISSUE-CART-008_address-default-invariant-incomplete]]
- [[ISSUE-CART-006_address-phone-unvalidated-checkout-reinject-bypasses-vnphone]]

## Evidence
- `AddressesController.cs:23-126`; `CheckoutController.cs:145-160,370-396,456-474,1041-1054,1105-1125`; `AppDbContext.cs:293-302`; `Views/Addresses/Index.cshtml:79-92`; `Views/Checkout/Index.cshtml:87-111,324-341`.

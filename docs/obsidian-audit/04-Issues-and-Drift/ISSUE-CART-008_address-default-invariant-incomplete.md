---
id: ISSUE-CART-008
type: issue
severity: Low
status: fixed
fixed_at: 2026-12-18
fixed_commit: 4fb1a68
source_files:
  - TaiNgheVN.Web/Controllers/AddressesController.cs
  - TaiNgheVN.Web/Controllers/CheckoutController.cs
  - TaiNgheVN.Core/Entities/UserAddress.cs
  - TaiNgheVN.Infrastructure/Data/AppDbContext.cs
  - TaiNgheVN.Web/Views/Addresses/Edit.cshtml
tags:
  - audit/cart
  - audit/issue
  - dimension/data-integrity
  - dimension/business-logic
  - dimension/edge-cases
---

# ISSUE-CART-008 — Invariant "một địa chỉ mặc định / user" chưa kín: không bỏ được mặc định, không transaction/constraint, fallback chọn tuỳ ý

## Summary
Rule "mỗi user có tối đa/đúng một địa chỉ mặc định khi có địa chỉ" chỉ được enforce rời rạc ở action:
- `Edit` chỉ xử lý khi `addr.IsDefault && !existing.IsDefault` (`AddressesController.cs:86-91`): nếu user **bỏ tick** `IsDefault` trên địa chỉ đang mặc định thì `existing.IsDefault` vẫn `true` → không thể bỏ mặc định, UI checkbox mâu thuẫn hành vi.
- `SetDefault` (`:98-108`) và `Create/Edit` đọc danh sách rồi sửa nhiều dòng trong 1 `SaveChanges` không transaction/concurrency token; `Delete` mặc định (`:111-126`) xoá rồi `SaveChanges`, sau đó mới query `FirstOrDefaultAsync()` không `OrderBy` để gán default trong lần `SaveChanges` thứ hai → nếu lỗi giữa chừng hoặc 2 request song song có thể còn 0 hoặc 2 default.
- DB không có filtered unique index cho `(UserId)` với `IsDefault = 1` (`AppDbContext.cs:293-302`).
- Checkout fallback `addresses.FirstOrDefault(a => a.IsDefault) ?? addresses.FirstOrDefault()` (`CheckoutController.cs:149`) nên khi có nhiều default/không default, địa chỉ prefill phụ thuộc thứ tự query (`OrderByDescending(IsDefault)` only) → không xác định.

## Severity rationale
Low: không gây mất tiền/oversell hay lộ dữ liệu; ảnh hưởng chọn địa chỉ mặc định/prefill (có thể giao nhầm địa chỉ mặc định cũ nếu user tưởng đã bỏ mặc định), dữ liệu `IsDefault` không nhất quán khi thao tác nhanh/song song. Chỉ xảy ra ở address book/checkout prefill, user vẫn sửa được trước khi đặt.

## Evidence (`[Verified]`)
- `AddressesController.cs:53-57` — Create: nếu `addr.IsDefault` clear default khác; nếu là địa chỉ đầu tiên ép `IsDefault = true`.
- `AddressesController.cs:86-91` — Edit: chỉ có nhánh set true; không có nhánh set false khi `addr.IsDefault == false && existing.IsDefault == true`.
- `Views/Addresses/Edit.cshtml:64-67` — checkbox `IsDefault` bind 2 chiều, user bỏ tick không có hiệu lực.
- `AddressesController.cs:98-108` — SetDefault đọc toàn bộ list rồi `a.IsDefault = a.Id == id` (1 SaveChanges, không transaction tường minh, không concurrency token).
- `AddressesController.cs:111-126` — Delete: `Remove(addr)` + `SaveChangesAsync`; nếu `wasDefault` → query `FirstOrDefaultAsync()` (không sắp xếp) rồi `SaveChangesAsync` lần 2.
- `AppDbContext.cs:293-302` — `UserAddress` chỉ có index thường `UserId`; không có unique/filtered index cho default.
- `CheckoutController.cs:145-160` — prefill lấy `addresses.FirstOrDefault(a => a.IsDefault) ?? addresses.FirstOrDefault()`.
- `CheckoutController.cs:456-474,1105-1125` — auto-save đặt `IsDefault = !hasAny` không lock; 2 request checkout song song trên user không có địa chỉ có thể tạo 2 default.

## Expected vs Actual
- **Expected**: Bỏ tick `IsDefault` khi sửa địa chỉ mặc định thì địa chỉ thành không mặc định (và nếu còn địa chỉ khác, hệ thống chọn/để user chọn 1 mặc định mới); mọi thao tác giữ invariant ≤1 default (và =1 khi có địa chỉ) bằng transaction/constraint; fallback checkout xác định.
- **Actual**: Không bỏ được mặc định qua Edit; race/2 SaveChanges có thể tạo 2 hoặc 0 default; khi nhiều default, checkout có thể prefill địa chỉ không phải ý muốn.

## Failure scenario & impact
1. User có 2 địa chỉ: A (default), B. Vào Edit B tích "Đặt làm mặc định" → A bị clear, B default (đúng). Sau đó muốn quay lại A: Edit A tích mặc định → B clear (đúng). Nhưng nếu muốn **không địa chỉ nào mặc định** (hoặc bỏ tick trên A) → tick bị bỏ qua, A vẫn default; UI hiển thị đã bỏ tick nhưng sau save vẫn "Mặc định".
2. Hai tab cùng bấm "Đặt mặc định" cho 2 địa chỉ khác nhau (hoặc checkout auto-save song song): cả 2 request đọc list cũ rồi ghi đè lẫn nhau → có thể còn 2 dòng `IsDefault=true` trong DB.
3. Checkout `Index` chọn `FirstOrDefault(IsDefault)` → prefill địa chỉ A thay vì B (tuỳ thứ tự SQLite trả về); user không để ý có thể đặt giao nhầm địa chỉ.

## Drift dimension
- Data integrity/invariant: thiếu DB constraint + thiếu transaction cho multi-row update.
- Business logic consistency: Edit view cho phép thao tác mà BE bỏ qua.
- Edge cases/race: delete default rồi SaveChanges 2 lần; concurrent set-default.

## Recommended fix
- Edit: nếu `!addr.IsDefault && existing.IsDefault`, cho phép set false; nếu sau đó user không còn default nào và còn địa chỉ khác, chọn địa chỉ khác làm default (theo quy tắc rõ ràng) hoặc chặn bỏ mặc định khi còn địa chỉ khác (kèm thông báo UI).
- Gói thao tác đổi default (Create/Edit/SetDefault/Delete) trong transaction; bọc trong `BeginTransactionAsync`.
- Thêm filtered unique index SQLite: `CREATE UNIQUE INDEX IX_UserAddresses_OneDefault ON UserAddresses(UserId) WHERE IsDefault = 1` (hoặc cột/trigger tương đương) để DB chặn 2 default; sắp xếp ổn định khi fallback (`OrderBy(a => a.Id)`).
- Test: Edit bỏ tick default → `IsDefault=false` hoặc lỗi rõ; 2 request SetDefault song song → vẫn ≤1 default.

## Verification steps
1. Seed user có 1 địa chỉ default; POST `/Addresses/Edit/{id}` với `IsDefault=false` → hiện tại DB vẫn `IsDefault=1`; sau fix phải đổi theo rule đã chọn.
2. Chạy 2 POST `/Addresses/SetDefault` cho 2 id khác nhau gần như đồng thời → query `SELECT UserId, SUM(IsDefault) ... GROUP BY UserId` phải luôn ≤1.
3. Kiểm tra migration/index tồn tại trong DB (sqlite pragma index_list) sau fix.
4. Mở `/Checkout` với user có 2 default (mô phỏng race) → sau fix không thể tạo trạng thái đó; fallback vẫn không lỗi.

## Links
- [[BR-CART-04_address-book-ownership-and-default]]
- [[01-System-Design-Map]]
- [[00-Audit-Dashboard]]
- Resolved by: [[ISSUE-DB-015_address-default-invariant-gap]]

> **Resolved by [[ISSUE-DB-015_address-default-invariant-gap]]** — cùng fix `4fb1a68` (batch wave 15-16): filtered unique index `UserId WHERE IsDefault = 1` + cleanup + controller invariant (set default transaction, xóa default chọn default mới, chặn bỏ tick default duy nhất với lỗi visible dưới field, Checkout `SaveAddress` đúng); xem `## Fix Verification` trong canonical.

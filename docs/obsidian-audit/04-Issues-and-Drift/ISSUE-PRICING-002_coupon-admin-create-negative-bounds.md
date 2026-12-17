---
id: ISSUE-PRICING-002
type: issue
severity: Low
status: fixed
fixed_at: 2026-12-17
fixed_commit: 2fa8567
source_files:
  - TaiNgheVN.Web/Areas/Admin/Controllers/CouponsController.cs
  - TaiNgheVN.Core/Entities/Coupon.cs
  - TaiNgheVN.Web/Controllers/CartController.cs
  - TaiNgheVN.Web/Controllers/CheckoutController.cs
  - TaiNgheVN.Infrastructure/Data/AppDbContext.cs
tags:
  - audit/pricing
  - audit/issue
  - dimension/cross-layer
  - dimension/data-integrity
  - dimension/business-logic
---

# ISSUE-PRICING-002 — Admin tạo coupon thiếu validate MinOrderAmount/MaxUsage: giá trị âm lọt DB, ngữ nghĩa "unlimited" lệch với Coupon.IsValid

## Summary
`Admin/CouponsController.Create` chỉ kiểm tra `Code`, `DiscountPercent` (1–100), `MaxDiscountAmount ≥ 0` và trùng `Code`; **không** kiểm tra `MinOrderAmount ≥ 0` hay `MaxUsage ≥ 0`, trong khi `Edit` có kiểm tra cả hai (`CouponsController.cs:71-76`). `Coupon` entity cũng không có `[Range]` cho hai trường này (`Coupon.cs:22,25`). Với `MaxUsage < 0`, logic runtime ở Cart/Checkout (`MaxUsage > 0 && TimesUsed >= MaxUsage`) coi như **không giới hạn** trong khi `Coupon.IsValid` (`MaxUsage == 0 || TimesUsed < MaxUsage`) trả **false**; `MinOrderAmount < 0` được chấp nhận và hoạt động như không có điều kiện tối thiểu.

## Severity rationale
- **Low**: chỉ Admin/Manager (role-guarded `[Authorize(Roles = "Admin,Manager")]`) tạo được dữ liệu xấu; không có bypass từ khách. Nhưng tạo ra trạng thái coupon mâu thuẫn giữa các lớp đọc (`Coupon.IsValid` vs điều kiện query ở checkout/cart/dashboard) và dữ liệu không thể hiểu nhất quán khi báo cáo/đối soát.

## Evidence (`[Verified]`)
- `TaiNgheVN.Web/Areas/Admin/Controllers/CouponsController.cs:30-41` (Create): chỉ validate `Code` non-empty, `DiscountPercent` 1–100, `MaxDiscountAmount >= 0`, `AnyAsync(Code)`; không có dòng nào cho `MinOrderAmount`/`MaxUsage`.
- `CouponsController.cs:71-76` (Edit): có check `MinOrderAmount < 0` và `MaxUsage < 0` → Create/Edit lệch validation cùng entity.
- `TaiNgheVN.Core/Entities/Coupon.cs:14-25`: `[Range(1,100)]` trên `DiscountPercent`, `[Range(0,long.MaxValue)]` trên `MaxDiscountAmount`; `MinOrderAmount` (L22) và `MaxUsage` (L25) không có annotation.
- Ngữ nghĩa runtime:
  - `CartController.cs:268-269` & `CheckoutController.cs:229` & `CartController.cs:142` & `CheckoutController.cs:300` & `CartController.cs:620`: `coupon.MaxUsage > 0 && TimesUsed >= MaxUsage` → `MaxUsage = -5` làm điều kiện false ⇒ **không giới hạn lượt**; `MaxUsage = 0` cũng không giới hạn.
  - `Coupon.IsValid` (`Coupon.cs:35-38`): `(MaxUsage == 0 || TimesUsed < MaxUsage)` → `MaxUsage = -5`, `TimesUsed = 0`: `0 < -5` false ⇒ **false (invalid)**. Kết quả lệch nhau giữa property và điều kiện runtime.
- `MinOrderAmount = -100000`: `CartController.cs:271` `total < coupon.MinOrderAmount` false với mọi giỏ → mọi đơn dùng được dù UI hiển thị "Đơn tối thiểu -100.000₫".
- `AppDbContext.cs:139-145` không có CHECK constraint cho 2 cột; SQLite lưu giá trị âm.

## Expected vs Actual
- **Expected:** Mọi entrypoint ghi `Coupon` (Create + Edit) enforce cùng bất biến: `MinOrderAmount ≥ 0`, `MaxUsage ≥ 0`, `DiscountPercent ∈ [1,100]`, `MaxDiscountAmount ≥ 0`; entity/DB là SSOT (annotation hoặc helper dùng chung); ngữ nghĩa "0 = không giới hạn" thống nhất mọi nơi.
- **Actual:** Chỉ `Edit` chặn số âm; `Create` cho lưu `MinOrderAmount/MaxUsage` âm; với `MaxUsage` âm hành vi runtime ("unlimited") khác `Coupon.IsValid` ("invalid").

## Failure scenario & impact
1. Admin tạo mã `LIVE0`: `DiscountPercent=10`, `MaxUsage=-1` (gõ nhầm dấu trừ), `MinOrderAmount=-50000`.
2. Tạo thành công (ModelState không có annotation cho 2 trường); DB lưu -1/-50000.
3. Khách áp mã: Cart/Checkout pass (điều kiện `MaxUsage > 0` false, `total < -50000` false) → mã giảm 10% vô hạn lượt dù Admin tưởng nhập "1" hoặc có giới hạn; nếu bật/tắt qua UI hiển thị "Giới hạn lượt dùng: -1".
4. Màn hình nào dùng `Coupon.IsValid` (hoặc logic tương lai/tests) coi cùng mã là invalid → hai định nghĩa trái ngược trên cùng row dữ liệu; báo cáo/Dashboard `ActiveCoupons` (`DashboardController.cs:102`: `MaxUsage == 0 || TimesUsed < MaxUsage`) cũng coi là **không active** → Admin thấy count active khác thực tế áp dụng.
5. `MinOrderAmount` âm hiển thị vô nghĩa trên UI/CSV export (`CouponsController.cs:121-122`).

## Drift dimension
- **Cross-layer contract/validation drift** (Create vs Edit vs entity annotations vs runtime predicates vs DB).
- **Business logic consistency** (định nghĩa "unlimited"/"invalid" lệch nhau).
- **Data integrity** (số âm lọt DB, không constraint).

## Recommended fix
1. Thêm `[Range(0, int.MaxValue)]` cho `Coupon.MinOrderAmount`/`MaxUsage` (hoặc validate tường minh dùng chung helper `ValidateCoupon` ở cả Create/Edit/import).
2. Gom điều kiện hợp lệ vào **một** helper (ví dụ `Coupon.IsUsable(nowUtc)` hoặc mở rộng `Coupon.IsValid` + dùng nó trong `ResolveCouponAsync`, `RevalidateSessionCouponAsync`, `ApplyCoupon*`, `CheckoutController` ExecuteUpdate và `DashboardController.ActiveCoupons`) để `MaxUsage <= 0` có một ngữ nghĩa duy nhất (khuyến nghị giữ `== 0` là unlimited, cấm số âm).
3. Thêm CHECK constraint/DB default nếu muốn phòng dữ liệu cũ (kèm migration dọn dữ liệu âm).
4. Bổ sung unit test cho Create/Edit với `MinOrderAmount=-1`, `MaxUsage=-1`.

## Verification steps
1. POST `/Admin/Coupons/Create` với `MinOrderAmount=-1` → trả View kèm lỗi ModelState, không ghi DB.
2. POST với `MaxUsage=-1` → tương tự bị chặn.
3. Sau khi có helper dùng chung: set `MaxUsage=0` → áp dụng không giới hạn ở cart/checkout/dashboard; `MaxUsage=1`, `TimesUsed=1` → bị từ chối ở cả 3 nơi; `Coupon.IsValid` cho kết quả khớp runtime.
4. Kiểm tra CSV export không còn số âm.

## Links
- Source rule: [[BR-PRICING-03_coupon-validity-limits-and-usage-lifecycle]]
- Related: [[BR-PRICING-01_order-totals-and-discount-stacking]], [[FLOW-ORDER-01_checkout-order-finalization]], [[01-System-Design-Map]], [[00-Audit-Dashboard]]
- Resolved by: [[ISSUE-ADMIN-010_coupon-create-missing-validation]]

> **Resolved by [[ISSUE-ADMIN-010_coupon-create-missing-validation]]** — cùng fix `2fa8567` (wave 8): entity Range annotations + shared `ValidateCoupon` cho Create/Edit (MinOrderAmount/MaxUsage ≥ 0, active + past expiry reject, `MaxUsage<TimesUsed` reject, Create force `TimesUsed=0`), Toggle chặn bật coupon quá hạn; xem `## Fix Verification` trong canonical.

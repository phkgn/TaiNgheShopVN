---
id: BR-PRICING-04
type: business-rule
severity: Medium
status: audited
source_files:
  - TaiNgheVN.Core/Entities/MembershipLevel.cs
  - TaiNgheVN.Core/Entities/AppUser.cs
  - TaiNgheVN.Core/Pricing/OrderMath.cs
  - TaiNgheVN.Web/Controllers/CheckoutController.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/OrdersController.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/ReturnsController.cs
  - TaiNgheVN.Web/Controllers/AccountController.cs
  - TaiNgheVN.Web/Controllers/CartController.cs
  - TaiNgheVN.Web/Views/Checkout/Success.cshtml
  - TaiNgheVN.Web/Views/Checkout/Confirmation.cshtml
  - TaiNgheVN.Web/Views/Account/OrderDetails.cshtml
  - TaiNgheVN.Web/Views/Account/Profile.cshtml
  - TaiNgheVN.Web/Views/Orders/Details.cshtml
  - TaiNgheVN.Web/Program.cs
  - TaiNgheVN.Web/Data/DemoDataSeeder.cs
  - TaiNgheVN.Infrastructure/Data/AppDbContext.cs
tags:
  - audit/pricing
  - business-rule
  - dimension/business-logic
  - dimension/cross-layer
---

# BR-PRICING-04 — Hạng thành viên, tích điểm & quyền lợi giảm giá/freeship

## Rule statement
- Hạng suy ra duy nhất từ `AppUser.MembershipPoints`: Đồng 0–1.999, Bạc 2.000–9.999, Vàng ≥ 10.000 (`MembershipLevel`/`DiscountPercent` là computed, không lưu cột).
- Quyền lợi: Đồng 0% + freeship từ 500.000₫; Bạc −3% (tối đa 250.000₫/đơn) + freeship từ 300.000₫; Vàng −5% (tối đa 500.000₫/đơn) + freeship mọi đơn.
- Tích điểm: `PointsEarned = (int)(goodsTotal / 10.000)` trên **tiền hàng sau giảm, không gồm phí ship** (`goodsTotal = GrandTotal(subtotal, memberDisc, couponDisc)`), lưu snapshot trên `Order`.
- Điểm chỉ được cộng vào `MembershipPoints` khi Admin chuyển đơn sang `Delivered` (không cộng khi đặt/hủy/xác nhận); khi duyệt đổi trả (`Approve`) thu hồi theo tỷ lệ `OrderMath.RevokePoints(order.PointsEarned, refund, GoodsPaidTotal)`.
- Khách/Admin không có màn hình sửa `MembershipPoints` trực tiếp; `Profile` POST bỏ qua binding điểm/hạng (`AccountController.cs:380-389`).

## Source of truth
- `MembershipLevel.cs`: enum L9-14, thresholds L18-19, pct L21-22, trần L24-25, ngưỡng freeship L27-29, `GetLevel` L31-36, `GetDiscountPercent` L39-44, `GetMaxDiscountCap` L47-52, `GetFreeShippingThreshold` L55-60, `PointsToNextLevel` L63-68.
- `AppUser.cs`: `MembershipPoints` L16, `MembershipLevel` L19, `DiscountPercent` L22; `AppDbContext.cs:43-44` ignore computed.
- Tích điểm/ghi nhận: `CheckoutController.cs:252-253`; cộng điểm: `Admin/OrdersController.cs:157-164`; thu hồi: `Admin/ReturnsController.cs:88-97`; `OrderMath.cs:108-114`.

## Cross-layer matrix [UI | FE | API | BE | DB]

| Layer | Evidence | Verdict |
| :--- | :--- | :--- |
| UI | `Views/Account/Profile.cshtml:87-98` hiển thị hạng/điểm/next level; `Cart/Index.cshtml:139-152` progress freeship; `Checkout/Index.cshtml:33-41` banner giảm thành viên; `Success.cshtml:260-265` ghi "sẽ nhận X điểm sau khi giao thành công"; `Account/OrderDetails.cshtml:75-78` hiển thị `+PointsEarned` **bất kể trạng thái** | Lệch trạng thái điểm → [[ISSUE-PRICING-006_points-shown-before-delivery-or-cancelled]] |
| FE | `wwwroot/js/site.js:826-830` hardcode bảng hạng/quyền lợi cho widget thành viên (3%; -3%; -5%; 250k/500k; freeship 500k/300k/0) | Trùng nội dung với `MembershipHelper` (SSOT gap) [Verified] |
| API | `Api/OrdersApiController.cs` trả `PointsEarned` (L61) cho mọi trạng thái; `Api/ProductsApiController` không liên quan | API chỉ đọc snapshot [Verified] |
| BE | `CheckoutController.Index:95-98,428` dùng `user.MembershipLevel` (từ `UserManager`); `PlaceOrder:365,428` dùng lại `user.DiscountPercent/MembershipLevel`; `PlaceOrderJson:1087-1091` giống; `Admin/OrdersController.cs:157-164` cộng điểm khi `Delivered`; `Admin/ReturnsController.cs:89-97` trừ điểm | Nhất quán rule tích/credit [Verified] |
| DB | `AppDbContext.cs:42-44` không cột level/pct (computed); `Program.cs:587` seed admin `MembershipPoints = 10000` (Vàng); `Program.cs:612` seed `khach@tainghe.vn` = 2000 (Bạc); `DemoDataSeeder.cs:139-144` PointsFor theo i%3; không có bảng ledger điểm | Không lưu lịch sử điểm; admin demo bị Vàng [Verified] |

## Consistency verdict
- **Nhất quán [Verified]:** ngưỡng hạng (2000/10000), % giảm (0/3/5), trần (0/250k/500k) và ngưỡng freeship (500k/300k/0) khớp giữa `MembershipHelper`, `OrderMath`, `ShippingFeeCalculator`, `CartController`, `CheckoutController` và test `PricingTests.cs:5-95`. `MembershipLevel`/`DiscountPercent` là computed nên không có drift dữ liệu cột. `Profile` POST loại bỏ binding `MembershipPoints/DiscountPercent` nên user không tự nâng hạng.
- **Drift đã xác nhận:**
  1. UI hiển thị điểm như đã cộng cho đơn Pending/Cancelled → [[ISSUE-PRICING-006_points-shown-before-delivery-or-cancelled]].
  2. Demo seed tính giảm không trần và `PointsEarned` khác công thức (dùng goods chưa trần) → [[ISSUE-PRICING-004_demo-seed-order-pricing-drift]].
  3. Thu hồi điểm làm tròn xuống + cắt về 0 im lặng → [[ISSUE-RMA-006_points-clawback-silent-cap]] (RMA đã ghi).
  4. View `Views/Checkout/Confirmation.cshtml` không có action render (dead) nhưng ghi "Bạn được cộng X điểm" ngay sau đặt hàng (trái `Success.cshtml`), nếu được tái sử dụng sẽ sai trạng thái.

## Gaps/edge cases
- **Admin seed là Vàng:** `Program.cs:581-590` tạo `admin@tainghe.vn` với `MembershipPoints = 10000` → nếu admin/manager mua hàng (tài khoản demo là Customer? seed Admin role + 10000 điểm) sẽ hưởng −5% + freeship mọi đơn. Chỉ ảnh hưởng dev seed nhưng dễ gây hiểu nhầm khi test.
- **Không ledger điểm:** `MembershipPoints` cộng/trừ trực tiếp; không có bảng giao dịch điểm, không audit số điểm khi Delivered/Return (`Admin/OrdersController.cs:180` chỉ audit đổi trạng thái; `Admin/ReturnsController.cs:101-102` audit không ghi điểm thu hồi). Đối soát "vì sao hạng đổi" không làm được.
- **Điểm làm tròn xuống:** `(int)(goodsTotal / 10_000)` cắt phần lẻ (99.999₫ → 9 điểm); `RevokePoints` dùng `double` + cast `int` cắt xuống, lệch so với `RefundAmount` dùng `Math.Round(AwayFromZero)` — xem [[ISSUE-PRICING-008_rounding-truncation-vs-refund-awayfromzero]].
- **Lên hạng trễ:** điểm cộng sau `Delivered`; hạng/quyền lợi trong checkout đơn kế tiếp mới phản ánh; điểm đơn đang giao chưa tính (đúng thiết kế chống đơn ảo — comment `CheckoutController.cs:322-323`).
- **Hủy đơn sau khi đã Delivered:** state machine không cho `Delivered → Cancelled`, chỉ đổi trả qua `ReturnRequest`; điểm không bị trừ khi Admin hủy từ `Processing` (chưa từng cộng) — đúng.
- **UI `Account/OrderDetails.cshtml:75-78`** dùng `(DateTime.UtcNow - Model.OrderDate).TotalDays <= 7` cho nút đổi trả (lệch cửa sổ 7 ngày tính từ log Delivered — thuộc RMA, xem [[FLOW-RMA-01_return-request-creation]]).

## Linked issues
- [[ISSUE-PRICING-006_points-shown-before-delivery-or-cancelled]]
- [[ISSUE-PRICING-004_demo-seed-order-pricing-drift]]
- [[ISSUE-RMA-006_points-clawback-silent-cap]]
- [[ISSUE-PRICING-008_rounding-truncation-vs-refund-awayfromzero]]

## Evidence
- `TaiNgheVN.Core/Entities/MembershipLevel.cs:9-76`; `AppUser.cs:15-22`; `AppDbContext.cs:42-44`.
- `TaiNgheVN.Web/Controllers/CheckoutController.cs:95-98,252-253,322-323,428,1087-1091`.
- `TaiNgheVN.Web/Areas/Admin/Controllers/OrdersController.cs:157-164`; `Areas/Admin/Controllers/ReturnsController.cs:88-97`.
- `TaiNgheVN.Web/Controllers/AccountController.cs:344-374,378-405`.
- `TaiNgheVN.Web/Program.cs:581-590,603-615`; `DemoDataSeeder.cs:139-144,358-373`.
- Views: `Checkout/Success.cshtml:260-265`; `Account/OrderDetails.cshtml:75-78`; `Account/Profile.cshtml:87-98,130-190`; `Checkout/Confirmation.cshtml:107-112`.
- Tests: `PricingTests.cs:5-53`; `Phase2FixTests.cs:85-90`; `ProductionHardeningTests.cs:160-219`.

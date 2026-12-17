---
id: BR-PRICING-03
type: business-rule
severity: High
status: audited
source_files:
  - TaiNgheVN.Core/Entities/Coupon.cs
  - TaiNgheVN.Core/Pricing/OrderMath.cs
  - TaiNgheVN.Web/Controllers/CartController.cs
  - TaiNgheVN.Web/Controllers/CheckoutController.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/CouponsController.cs
  - TaiNgheVN.Web/Areas/Admin/Views/Coupons/Create.cshtml
  - TaiNgheVN.Web/Areas/Admin/Views/Coupons/Edit.cshtml
  - TaiNgheVN.Web/Areas/Admin/Controllers/OrdersController.cs
  - TaiNgheVN.Web/Controllers/AccountController.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/DashboardController.cs
  - TaiNgheVN.Infrastructure/Data/AppDbContext.cs
tags:
  - audit/pricing
  - business-rule
  - dimension/business-logic
  - dimension/cross-layer
---

# BR-PRICING-03 — Điều kiện hợp lệ, giới hạn lượt dùng & vòng đời mã giảm giá (coupon)

## Rule statement
- Coupon hợp lệ khi: tồn tại theo `Code`, `IsActive = true`, chưa hết hạn (`ExpiryDate == null` hoặc `ExpiryDate > DateTime.UtcNow`), còn lượt (`MaxUsage == 0` hoặc `TimesUsed < MaxUsage`), và `subtotal ≥ MinOrderAmount`.
- Giảm giá = `min(floor(subtotal × DiscountPercent / 100), MaxDiscountAmount)` (nếu trần > 0); coupon xếp chồng cùng giảm thành viên trên subtotal trước giảm (BR-PRICING-01).
- Lượt dùng tăng **nguyên tử** khi tạo đơn (`TimesUsed + 1` trong transaction + điều kiện hợp lệ), giảm 1 khi đơn bị hủy (khách hủy Pending hoặc Admin hủy Pending/Confirmed/Processing).
- Checkout luôn resolve lại coupon từ DB theo `CouponCode` trong Session trước khi tạo đơn; client không gửi được % giảm hay số tiền giảm.

## Source of truth
- `Coupon.cs`: `DiscountPercent` L14-15, `MaxDiscountAmount` L18-19, `MinOrderAmount` L22, `MaxUsage` L25, `TimesUsed` L28, `ExpiryDate` L30, `IsActive` L32, `IsValid` L35-38.
- `OrderMath.cs:27-35,64-69`.
- `AppDbContext.cs:139-145` (unique index `Code`, max 50) + seed L421-425 (`WELCOME10`, `VIP20`, `SALE15`).
- Kiểm tra hợp lệ được **lặp lại** tại: `CartController.cs:132-156` (`RevalidateSessionCouponAsync`), `257-278` (`ApplyCouponJson`), `589-640` (`ApplyCoupon`), `CheckoutController.cs:222-232` (`ResolveCouponAsync`), `291-320` (atomic increment), `Admin/CouponsController.cs:30-88`.

## Cross-layer matrix [UI | FE | API | BE | DB]

| Layer | Evidence | Verdict |
| :--- | :--- | :--- |
| UI | `Views/Cart/Index.cshtml:154-191` form áp dụng + gợi ý "Mã khả dụng"; `Checkout/Index.cshtml:208-221` áp dụng/hiển thị `%` + trần; Admin `Coupons/Create.cshtml:25-70`, `Edit.cshtml:31-76` | Hiển thị khớp trường dữ liệu; danh sách gợi ý cart không lọc `MinOrderAmount` theo giỏ → chọn sẽ báo lỗi [Verified] |
| FE | `Cart/Index.cshtml:220-258` POST `/Cart/ApplyCouponJson`; `Checkout/Index.cshtml:343-361` gọi cùng endpoint rồi `location.reload()` | Không tự tính giảm giá [Verified] |
| API | Không có API coupon riêng; `OrdersApiController` chỉ trả snapshot `CouponCode/CouponDiscountPercent/couponDiscountAmount` | [Verified] |
| BE | `CartController.ApplyCoupon/ApplyJson` chuẩn hóa `code.Trim().ToUpper()` khi query; `CheckoutController.ResolveCouponAsync:225` query `c.Code == code` (session giữ `coupon.Code` gốc từ DB) + atomic `ExecuteUpdateAsync` L291-307; `AccountController.CancelOrder:509-514` & `Admin/OrdersController.UpdateStatus:140-154` giảm `TimesUsed` | Luồng hợp lệ nhất quán; **4 bản copy điều kiện** dễ lệch (Coupon.IsValid chỉ được dùng ở test) [Verified] |
| DB | `AppDbContext.cs:139-145` `Code` unique (BINARY, phân biệt hoa/thường), không CHECK cho `MinOrderAmount/MaxUsage/DiscountPercent`; không có bảng lịch sử dùng coupon | Không enforce range; đối soát lượt dùng chỉ qua `TimesUsed` [Verified] |

## Consistency verdict
- **Nhất quán [Verified]:** các nhánh áp dụng (cart page, cart JSON, checkout page, PlaceOrder, PlaceOrderJson) đều kiểm tra active/expiry/max usage/min order; PlaceOrder tái kiểm tra và tăng lượt trong transaction nên chặn vượt `MaxUsage` khi request đồng thời (`CheckoutController.cs:291-307`); hủy đơn hoàn lượt đúng ở cả khách (`AccountController.cs:509-514`) và admin (`Admin/OrdersController.cs:140-154`); snapshot `CouponCode/CouponDiscountPercent/CouponDiscountAmount` giữ giá trị lịch sử.
- **Drift/Rủi ro đã xác nhận:**
  1. Admin **Create** thiếu validate `MinOrderAmount ≥ 0`, `MaxUsage ≥ 0` (Edit có) → [[ISSUE-PRICING-002_coupon-admin-create-negative-bounds]].
  2. `ExpiryDate` nhập từ `<input type="date">` (không có giờ/múi giờ) nhưng so với `DateTime.UtcNow` → [[ISSUE-PRICING-003_coupon-expiry-date-timezone]].

## Gaps/edge cases
- **Không có helper dùng chung:** `Coupon.IsValid` (`Coupon.cs:35-38`) chỉ được gọi trong test; runtime lặp điều kiện ở 4 nơi + `DashboardController.cs:102` (`ActiveCoupons`) + `DemoDataSeeder`. Thêm luật mới (vd. per-user limit, ngày bắt đầu) phải sửa tất cả.
- **Case-sensitive:** `CheckoutController.ResolveCouponAsync` và `RevalidateSessionCouponAsync` so `c.Code == code` không chuẩn hóa; session chỉ chứa `coupon.Code` từ DB nên bình thường khớp, nhưng dữ liệu coupon lưu chữ thường (nhập tay/DB cũ) sẽ không áp dụng được qua `ApplyCoupon` vì `CartController` query `code.Trim().ToUpper()`. Seed hiện đều UPPER. [Verified — latent]
- **Gợi ý "Mã khả dụng":** `CartController.Index:63-66` chỉ lọc active/expiry/usage, không lọc `MinOrderAmount ≤ cartTotal` → UI mời chọn mã không dùng được; `Cart/Index.cshtml:175-189` vẫn label "Mã khả dụng".
- **Mini-cart không revalidate coupon:** `MiniCartJson` (`CartController.cs:72-76`) → `BuildCartSummary` đọc `CouponDiscount/CouponMaxDiscount` từ Session không kiểm tra DB → [[ISSUE-PRICING-007_cart-summary-omits-membership-discount]].
- **Hết hạn theo ngày:** input chỉ có ngày nên mã hết hạn từ 00:00 (UTC) của ngày chọn — khách dùng mã "hạn 31/12" có thể bị từ chối ngay đầu ngày 31/12 theo giờ VN; chi tiết ở [[ISSUE-PRICING-003_coupon-expiry-date-timezone]].
- **Đơn treo Pending:** coupon đã tăng `TimesUsed` lúc tạo đơn; đơn MoMo/VietQR bỏ dở giữ lượt coupon và tồn kho đến khi admin hủy (thuộc [[FLOW-PAYMENT-01_momo-sandbox-payment]] / [[FLOW-ORDER-02_order-status-state-machine]]).
- **Hủy đơn dùng `Code` string** thay vì snapshot Id; nếu mã bị xóa/đổi (Admin chặn xóa khi `TimesUsed > 0`, `CouponsController.cs:105-109`) thì không trừ được — chấp nhận được.
- **Seed demo bỏ qua MaxUsage còn lại:** xem [[ISSUE-PRICING-004_demo-seed-order-pricing-drift]].

## Linked issues
- [[ISSUE-PRICING-002_coupon-admin-create-negative-bounds]]
- [[ISSUE-PRICING-003_coupon-expiry-date-timezone]]
- [[ISSUE-PRICING-004_demo-seed-order-pricing-drift]]
- [[ISSUE-PRICING-007_cart-summary-omits-membership-discount]]

## Evidence
- `TaiNgheVN.Core/Entities/Coupon.cs:13-38`; `TaiNgheVN.Core/Pricing/OrderMath.cs:27-35,64-69`.
- `TaiNgheVN.Web/Controllers/CartController.cs:63-66,132-156,257-278,589-640`.
- `TaiNgheVN.Web/Controllers/CheckoutController.cs:100-124,222-232,290-320,419-431`.
- `TaiNgheVN.Web/Controllers/AccountController.cs:469-531`; `Areas/Admin/Controllers/OrdersController.cs:135-155`.
- `TaiNgheVN.Web/Areas/Admin/Controllers/CouponsController.cs:27-114`; `Areas/Admin/Views/Coupons/Create.cshtml:29-33`, `Edit.cshtml:36-39`.
- `TaiNgheVN.Infrastructure/Data/AppDbContext.cs:139-145,421-425`; `Migrations/20261217030400_AddOrderShippingFeeAndCouponMaxDiscount.cs:35-40`.
- Tests: `PricingTests.cs:164-178`; `VnLocationsAndShippingTests.cs:124-131`; `DashboardRevenueTests.cs`.

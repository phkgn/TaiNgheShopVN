---
id: BR-ADMIN-05
type: business-rule
severity: Medium
status: audited
source_files:
  - TaiNgheVN.Core/Entities/Coupon.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/CouponsController.cs
  - TaiNgheVN.Web/Areas/Admin/Views/Coupons/Create.cshtml
  - TaiNgheVN.Web/Areas/Admin/Views/Coupons/Edit.cshtml
  - TaiNgheVN.Web/Areas/Admin/Views/Coupons/Index.cshtml
  - TaiNgheVN.Web/Areas/Admin/Controllers/DashboardController.cs
  - TaiNgheVN.Web/Controllers/CartController.cs
  - TaiNgheVN.Web/Controllers/CheckoutController.cs
tags:
  - audit/admin
  - audit/business-rule
  - area/coupon
---

# BR-ADMIN-05 — Ngữ nghĩa hạn dùng coupon (`ExpiryDate`) theo ngày địa phương

## Rule statement
Admin nhập "Hạn dùng" dạng ngày (`yyyy-MM-dd`). Coupon phải còn hiệu lực hết ngày địa phương (VN) của `ExpiryDate` (tức đến `< ExpiryDate + 1 ngày` theo giờ VN) và hết hạn từ 00:00 ngày kế tiếp; mọi nơi kiểm tra (`Coupon.IsValid`, giỏ hàng, checkout, dashboard, list) phải dùng cùng mốc thời gian.

## Source of truth
- `Coupon.IsValid` (`Core/Entities/Coupon.cs` L35–38): `ExpiryDate > DateTime.UtcNow`.
- `CheckoutController.ResolveCouponAsync` L228, `ConfirmMoMo...`/transaction L296–301, `CartController` L65, L140, L266.
- Admin nhập liệu: `Views/Coupons/Create.cshtml` L30–32, `Edit.cshtml` (input type=date, `asp-format`), `CouponsController.Create/Edit`.
- `Coupon.ExpiryDate` là `DateTime?` (không có `DateTimeOffset`, không rõ Kind khi bind từ date input).

## Cross-layer matrix
| Layer | Evidence | Hành vi |
|---|---|---|
| UI | `Create.cshtml` L30–32 (`type="date"`); `Edit.cshtml` | Người dùng hiểu "Hạn dùng 31/12/2026" = hết ngày 31/12/2026 giờ VN. |
| FE | HTML date không gửi timezone | Model binder tạo `DateTime` Kind=Unspecified, giờ 00:00. |
| API | Không có API admin coupon | n/a |
| BE | `Coupon.IsValid` L37; `CartController` L140; `CheckoutController` L228, L296–301 | So sánh trực tiếp `ExpiryDate > DateTime.UtcNow` / `> nowUtc` → mốc 00:00 Unspecified bị coi như 00:00 **UTC** = 07:00 giờ VN. |
| DB | `AppDbContext` Coupon: `ExpiryDate` lưu như datetime text; đọc ra Kind=Unspecified | Mất ngữ cảnh múi giờ, so sánh trực tiếp với UTC ticks (xem `DateTimeExtensions` cho thấy DB lưu UTC). |

## Consistency verdict
- **[Verified] Nhất quán nội bộ BE:** tất cả nơi kiểm tra (`Coupon.IsValid`, Cart, Checkout atomic update) đều dùng `DateTime.UtcNow` và cùng biểu thức, nên không lệch giữa các lớp BE.
- **[Verified] Drift với UI (date-only) và nghiệp vụ VN:** đơn vị lưu là "ngày" nhưng so sánh với UTC timestamp; trên server VN (`Dockerfile` L17–18), coupon hết hạn lúc 07:00 sáng ngày `ExpiryDate` thay vì hết ngày; trước 00:00–07:00 sáng ngày `ExpiryDate` (giờ VN) coupon vẫn hợp lệ (vì UTC còn ngày hôm trước) → hành vi không trực giác → [[ISSUE-ADMIN-011_coupon-expiry-utc-date-boundary]].
- **[Verified] Không validate ngày quá khứ** khi tạo/bật `IsActive` (`CouponsController.Create` L32–37; `Toggle` L91–98) → coupon "active" nhưng `IsValid=false`; UI gọi là "Hết hạn" (`Views/Coupons/Index.cshtml`).
- **[Verified] Dashboard đếm `ActiveCoupons`** bằng điều kiện SQL lặp lại `ExpiryDate > now` (`DashboardController.cs` L102) — cùng lỗi biên UTC.

## Gaps/edge cases
- `ExpiryDate` biên bằng đúng `DateTime.UtcNow` hiếm khi xảy ra (tick độ chính xác cao) nên `>` vs `>=` không đáng kể; lỗi chính là lệch nam châm 00:00 vs UTC.
- Nếu DB có dữ liệu `ExpiryDate` Kind=Local (không qua SQLite) thì so sánh `DateTime` Kind khác nhau chỉ so ticks → cũng lệch tùy nguồn ghi.
- `CheckoutController` L296–301 lọc lại `ExpiryDate > nowUtc` trong `ExecuteUpdate` để tránh race với lúc admin sửa — đúng hướng atomic, nhưng vẫn theo mốc UTC nên thừa hưởng cùng lỗi biên.
- Seed coupon `WELCOME10/VIP20/SALE15` (`AppDbContext` seed) không có `ExpiryDate` nên không lộ lỗi khi demo; demo seeder khác (`DemoDataSeeder.cs` L998–1014) tạo expiry theo ngày cũng bị ảnh hưởng.

## Linked issues
- [[ISSUE-ADMIN-011_coupon-expiry-utc-date-boundary]]

## Evidence
- `Core/Entities/Coupon.cs` L35–38.
- `CartController.cs` L63–66, 140, 266–269.
- `CheckoutController.cs` L225–230, 296–301.
- `CouponsController.cs` L30–42, 91–98.
- `Views/Coupons/Create.cshtml` L30–32.
- `Dockerfile` L17–18.

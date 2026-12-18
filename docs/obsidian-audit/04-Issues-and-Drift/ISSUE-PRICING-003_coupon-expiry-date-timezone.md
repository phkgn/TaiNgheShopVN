---
id: ISSUE-PRICING-003
type: issue
severity: Medium
status: fixed
fixed_at: 2026-12-18
fixed_commit: ca063d3
source_files:
  - TaiNgheVN.Web/Areas/Admin/Controllers/CouponsController.cs
  - TaiNgheVN.Web/Areas/Admin/Views/Coupons/Create.cshtml
  - TaiNgheVN.Web/Areas/Admin/Views/Coupons/Edit.cshtml
  - TaiNgheVN.Core/Entities/Coupon.cs
  - TaiNgheVN.Web/Controllers/CartController.cs
  - TaiNgheVN.Web/Controllers/CheckoutController.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/DashboardController.cs
  - TaiNgheVN.Web/Data/DemoDataSeeder.cs
  - TaiNgheVN.Core/Utils/DateTimeExtensions.cs
tags:
  - audit/pricing
  - audit/issue
  - dimension/business-logic
  - dimension/data-integrity
  - dimension/timezone
---

# ISSUE-PRICING-003 — Hạn dùng coupon: Admin nhập ngày local/không giờ nhưng hệ thống so với UTC (lệch 7 giờ + mất mốc cuối ngày)

## Summary
`Coupon.ExpiryDate` được Admin nhập bằng `<input type="date">` (chỉ ngày, không giờ, không chuyển múi giờ) nên model binder tạo `DateTime` Kind=Unspecified với giờ 00:00; giá trị lưu nguyên vào SQLite và được so trực tiếp với `DateTime.UtcNow` ở mọi nơi kiểm tra (cart, checkout, ExecuteUpdate, `Coupon.IsValid`, dashboard). Với người dùng/Admin Việt Nam (UTC+7), mốc "31/12" trở thành 31/12 00:00 **UTC** = 07:00 31/12 giờ VN: nếu Admin kỳ vọng mã dùng đến hết ngày 31/12 thì mã bị cắt sớm ~17 giờ (chỉ dùng được tới ~07:00 giờ VN ngày 31/12); nếu Admin kỳ vọng hết hạn từ đầu ngày 31/12 (00:00 local) thì mã lại sống thêm 7 giờ tới 07:00 local. Đồng thời form không có mốc giờ nên không thể đặt hạn theo giờ.

## Severity rationale
- **Medium**: cửa sổ khuyến mãi bị cắt sai giờ/ngày trên mọi coupon Admin tạo; khách bị từ chối mã còn hạn theo ngày Admin thấy trên form (sớm ~17 giờ nếu Admin hiểu "hạn đến hết ngày") hoặc mã sống thêm 7 giờ nếu Admin hiểu "hết hạn từ đầu ngày"; đối soát khiếu nại "mã còn hạn tới 31/12" khó giải thích. Không rò tiền ngoài phạm vi giảm giá đã cấu hình, nhưng sai thời điểm áp dụng → ảnh hưởng doanh thu/CSKH; là lỗi hệ thống cho mọi coupon tạo từ UI (không phải hiếm).

## Evidence (`[Verified]`)
- **Form nhập ngày local không giờ:** `Areas/Admin/Views/Coupons/Create.cshtml:30-33` — `<input asp-for="ExpiryDate" type="date" ...>`; `Edit.cshtml:36-39` — `asp-for="ExpiryDate" asp-format="{0:yyyy-MM-dd}" type="date"`. Không có hidden time/offset; không có converter model-binding trong `Program.cs`/`AppDbContext`.
- **Lưu nguyên:** `Areas/Admin/Controllers/CouponsController.cs:30-39` (Create gán model trực tiếp) và `51-85` (Edit `existing.ExpiryDate = coupon.ExpiryDate`). `AppDbContext.cs:139-145` không cấu hình converter cho `ExpiryDate`; SQLite lưu dạng text không timezone (comment `DateTimeExtensions.cs:3-8` xác nhận EF materialize Kind=Unspecified).
- **So với UTC ở mọi điều kiện:**
  - `CartController.cs:140` (`coupon.ExpiryDate.HasValue && coupon.ExpiryDate <= DateTime.UtcNow`)
  - `CartController.cs:266` (ApplyCouponJson), `CartController.cs:614` (ApplyCoupon)
  - `CheckoutController.cs:228` (`ResolveCouponAsync`)
  - `CheckoutController.cs:299` (`ExecuteUpdateAsync` predicate `c.ExpiryDate == null || c.ExpiryDate > nowUtc`)
  - `CheckoutController.cs:312` (non-relational fallback)
  - `Coupon.cs:37` (`IsValid` dùng `DateTime.UtcNow`)
  - `DashboardController.cs:102` (`ActiveCoupons`)
  - `CartController.cs:65` (danh sách gợi ý mã)
- **Seeder thì dùng UTC:** `DemoDataSeeder.cs:1015` `ExpiryDate = DateTime.UtcNow.AddDays(plan.ExpiryDays)` → dữ liệu seed Kind=Utc, khác nguồn Admin tạo (Unspecified) → trên cùng bảng Coupons tồn tại 2 "chuẩn" thời gian khác nhau.
- **Helper chuyển đổi có sẵn nhưng không dùng:** `DateTimeExtensions.AsUtc/ToLocalFromUtc` (`Core/Utils/DateTimeExtensions.cs:9-22`) không được gọi cho `Coupon.ExpiryDate`.

## Expected vs Actual
- **Expected:** Hạn dùng coupon là một mốc thời gian UTC tường minh (ví dụ Admin chọn ngày theo giờ VN → chuyển thành `expiryDate 23:59:59` giờ VN rồi lưu UTC; hoặc cho nhập datetime + timezone). Mọi so sánh dùng cùng UTC đã chuẩn hóa; hiển thị lại theo giờ VN.
- **Actual:** Giờ Admin nhập được lưu như UTC "trần"; `<input type=date>` buộc 00:00 nên mã hết hạn từ 00:00 UTC (= 07:00 giờ VN) của ngày Admin chọn — nếu ý định là hết ngày 31/12 VN thì bị cắt sớm ~17 giờ; nếu ý định là đầu ngày 31/12 VN thì lại sống thêm 7 giờ (tới 07:00 VN ngày 31/12). Không có chuẩn hóa/kiểm tra khi đọc, và không thể nhập hạn theo giờ.

## Failure scenario & impact
1. Admin tạo mã `SALE15`, hạn dùng chọn `31/12/2026` (ý định khuyến mãi hết ngày 31/12 giờ VN, tức 31/12 23:59:59 +07 = 31/12 16:59:59 UTC).
2. Form bind `2026-12-31 00:00:00` Kind=Unspecified → SQLite lưu `2026-12-31 00:00:00`.
3. Runtime so với `DateTime.UtcNow`: mã bị coi là hết hạn khi UTC qua `2026-12-31 00:00:00` = **07:00 ngày 31/12 giờ VN** → khách ở VN không dùng được mã từ 07:00 sáng 31/12 (mất ~17 giờ khuyến mãi so với ý định hết ngày). Trường hợp Admin muốn hết hạn từ 00:00 ngày 31/12 theo giờ VN thì mã lại còn hiệu lực thêm 7 giờ tới 07:00 sáng 31/12.
4. Khách khiếu nại "hôm nay 31/12 vẫn trong hạn trên form/Admin"; admin mở Edit thấy `31/12/2026` nhưng checkout từ chối "Mã giảm giá đã hết hạn." (`CheckoutController.cs:228`).
5. Nếu deploy server TZ khác (dev/CI/host ngoài container `Asia/Ho_Chi_Minh`), lệch càng lớn; `Dockerfile` cấu hình TZ container không ảnh hưởng vì code so `UtcNow`.

## Drift dimension
- **Business logic consistency / edge cases (timezone)** — cùng một cột `ExpiryDate` mang 2 chuẩn (seed UTC vs Admin Unspecified-local) và bị diễn giải như UTC.
- **Cross-layer contract drift** — UI `date` (local day) ↔ BE/DB UTC predicate; không có quy ước chung.
- **Data integrity** — không snapshot múi giờ/cách hiểu; coupon "hết hạn" nhìn form và thực tế khác nhau.

## Recommended fix
1. Chốt ngữ nghĩa: nên hiểu ngày Admin chọn là **hết ngày theo giờ VN**. Tạo helper trong Core (ví dụ `DateTimeExtensions.EndOfDayVnToUtc(DateTime date)`) trả `DateTime.SpecifyKind(date.Date.AddDays(1).AddSeconds(-1), Kind.Unspecified)` chuyển VN→UTC (hoặc dùng `TimeZoneInfo.FindSystemTimeZoneById("Asia/Ho_Chi_Minh")` cấu hình được), dùng khi Create/Edit coupon.
2. Hoặc đổi form sang `datetime-local` + convert giờ VN → UTC khi lưu; hiển thị convert ngược khi Edit.
3. Tập trung hóa predicate hợp lệ (cùng helper với ISSUE-PRICING-002) để mọi nơi so cùng một `nowUtc`.
4. Migration/dọn dữ liệu coupon hiện có nếu đổi ngữ nghĩa (ghi rõ hoặc gia hạn đến cuối ngày); đảm bảo seeder dùng cùng helper (hiện `DemoDataSeeder.cs:1015` đang AddDays UTC).

## Verification steps
1. Tạo coupon hạn `31/12/2026` ở Admin (TZ máy VN) → DB lưu UTC tương ứng `2026-12-31T16:59:59Z` (hoặc mốc đã chốt).
2. Ở thời điểm VN `31/12 23:00` (UTC `16:00`): `ResolveCouponAsync`, `ApplyCouponJson`, `Dashboard.ActiveCoupons` đều coi coupon còn hợp lệ; ở `01/01 00:01` giờ VN thì hết hạn.
3. Edit coupon: form hiển thị đúng ngày `31/12` (không bị lùi/tiến 1 ngày).
4. Test timezone: đổi TZ server sang UTC vẫn cho kết quả trên (vì đã quy về UTC/VN cố định qua helper).
5. Seeder tạo coupon dùng cùng helper → thời điểm hết hạn khớp quy ước.

## Links
- Source rule: [[BR-PRICING-03_coupon-validity-limits-and-usage-lifecycle]]
- Related: [[ISSUE-PRICING-002_coupon-admin-create-negative-bounds]], [[BR-CATALOG-01_display-price-sale]] (SaleEndDate có vấn đề múi giờ tương tự, do catalog audit), [[FLOW-ORDER-01_checkout-order-finalization]], [[01-System-Design-Map]], [[00-Audit-Dashboard]]
- Resolved by: [[ISSUE-DB-012_local-datetime-vs-utc-comparison]]

> **Resolved by [[ISSUE-DB-012_local-datetime-vs-utc-comparison]]** — cùng fix `ca063d3` (batch wave 19): coupon expiry date-only xử lý theo VN store timezone (hết ngày VN inclusive) thống nhất giữa Admin/Cart/Checkout/Dashboard/CSV qua `Coupon.IsExpiredAt/IsValidAt/IsUsableAt` + `StoreDateInputToEndUtc`; xem `## Fix Verification` trong canonical.

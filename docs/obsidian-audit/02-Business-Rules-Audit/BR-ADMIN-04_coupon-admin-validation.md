---
id: BR-ADMIN-04
type: business-rule
severity: Medium
status: audited
source_files:
  - TaiNgheVN.Web/Areas/Admin/Controllers/CouponsController.cs
  - TaiNgheVN.Core/Entities/Coupon.cs
  - TaiNgheVN.Web/Areas/Admin/Views/Coupons/Create.cshtml
  - TaiNgheVN.Web/Areas/Admin/Views/Coupons/Edit.cshtml
  - TaiNgheVN.Web/Areas/Admin/Views/Coupons/Index.cshtml
tags:
  - audit/admin
  - audit/business-rule
  - area/coupon
---

# BR-ADMIN-04 — Quy tắc dữ liệu mã giảm giá khi admin tạo/sửa/xóa

## Rule statement
Mọi đường ghi (Create/Edit/Toggle/Delete) phải áp dụng cùng bộ ràng buộc:
- `Code`: bắt buộc, trim + uppercase, duy nhất, không đổi sau khi tạo.
- `DiscountPercent`: 1–100.
- `MaxDiscountAmount >= 0`; `MinOrderAmount >= 0`; `MaxUsage >= 0`; `TimesUsed` chỉ do hệ thống thay đổi.
- `ExpiryDate` không được ở quá khứ khi tạo/bật `IsActive` (hoặc phải cảnh báo rõ).
- Không xóa mã đã có `TimesUsed > 0`; nên tắt (`IsActive=false`) thay thế.

## Source of truth
- `TaiNgheVN.Core/Entities/Coupon.cs` — annotations `[Required]`, `[StringLength(50)]`, `[Range(1,100)]`, `[Range(0,long.MaxValue)]` (DiscountPercent, MaxDiscountAmount); `MinOrderAmount`, `MaxUsage` **không có** `[Range]`; `IsValid` (L35–38).
- `CouponsController.Create` (L30–42), `Edit` (L52–88), `Toggle` (L91–98), `Delete` (L101–114), `ExportCsv` (L118–125).
- `AppDbContext` Coupon: unique index `Code` (L~118–123).

## Cross-layer matrix
| Layer | Evidence | Hành vi |
|---|---|---|
| UI | `Views/Coupons/Create.cshtml` L53–62: `MinOrderAmount`/`MaxUsage` có `min="0"`; `Edit.cshtml` tương tự | Form chặn số âm phía trình duyệt. `ExpiryDate` là `input type=date`, không kiểm tra quá khứ; không có cảnh báo khi sửa mã đã dùng ngoài banner `TimesUsed`. |
| FE | Không có JS validate riêng | Dựa vào HTML5 `min/max`. |
| API | Không có API admin coupon | n/a |
| BE | `Create` L32–37: chỉ check Code/DiscountPercent/MaxDiscountAmount/trùng Code; **thiếu** `MinOrderAmount < 0`, `MaxUsage < 0`. `Edit` L71–77: có check cả `MinOrderAmount`, `MaxUsage`. `Delete` L105 chặn `TimesUsed > 0`. `Toggle` không kiểm tra `ExpiryDate`. | Validate lệch giữa Create và Edit. |
| DB | `AppDbContext` Coupon: `Code` unique; các số là `INTEGER`/`long`, không CHECK constraint | DB không chặn số âm; chỉ unique Code. |

## Consistency verdict
- **[Verified] Nhất quán:** Code uppercase/trim (L32), unique index DB + check `AnyAsync` (L36; race hiếm có thể ném `DbUpdateException` do unique index); `DiscountPercent`/`MaxDiscountAmount` được validate ở cả Create/Edit; `Edit` khóa `Code` và `TimesUsed` về giá trị gốc (L59–60); `Delete` chặn mã đã dùng.
- **[Verified] Drift Create vs Edit/UI:** thiếu validate `MinOrderAmount`, `MaxUsage` ở Create → [[ISSUE-ADMIN-010_coupon-create-missing-validation]].
- **[Verified] `ExpiryDate` không validate quá khứ** ở cả Create/Edit khi `IsActive=true` → mã tạo xong hiển thị "Hết hạn" ngay (`Views/Coupons/Index.cshtml` L~90–105) — ghi trong [[ISSUE-ADMIN-010_coupon-create-missing-validation]] (gộp cùng nhóm validate admin).
- **[Verified] ExportCsv** escape `Code` bằng `CsvFormat.Escape` (L122), các cột còn lại là số/ngày/bool an toàn; có UTF-8 BOM.
- **[Verified] `Coupon.IsValid` (L35–38) trùng lặp điều kiện** với `DashboardController` L102, `CartController` L65, L140, L266–269, `CheckoutController` L225–230, L296–301 — nhiều nơi viết lại thay vì dùng chung; hiện khớp logic nhưng dễ drift.

## Gaps/edge cases
- Race xóa mã: `Delete` đọc `TimesUsed > 0` rồi `Remove + SaveChanges` không có concurrency token/transaction; checkout đồng thời tăng `TimesUsed` (atomic `ExecuteUpdate`, `CheckoutController` L296–301) có thể bị xóa sau khi vừa dùng (xác suất thấp).
- `Create` khi `Code` trùng do request đồng thời: `AnyAsync` pass cả hai rồi một request ném `DbUpdateException` chưa bắt → 500 (UI vẫn thông báo lỗi chung).
- `Edit` cho phép `MaxUsage` nhỏ hơn `TimesUsed` → mã ngay lập tức không hợp lệ (IsValid false), UI hiển thị "Hết hạn" dù thực chất hết lượt (`Views/Coupons/Index.cshtml` L~94–105 phân biệt "Đã tắt"/"Hết hạn", không có "Hết lượt").
- `CartController.ApplyCouponJson` (L263) tự `Trim().ToUpper()`; `CheckoutController.ResolveCouponAsync` (L225) không upper/trim code session (session đã lưu Code chuẩn) — nhất quán trên luồng UI.
- `CouponsController.Index` không phân trang; `ExportCsv` đầy đủ.

## Linked issues
- [[ISSUE-ADMIN-010_coupon-create-missing-validation]]
- [[ISSUE-ADMIN-011_coupon-expiry-utc-date-boundary]]

## Evidence
- `CouponsController.cs` L30–125.
- `Core/Entities/Coupon.cs` L11–39.
- `Views/Coupons/Create.cshtml` L30–62; `Edit.cshtml` L~58–90; `Index.cshtml` L~90–105.
- `CartController.cs` L63–66, 140, 263–276; `CheckoutController.cs` L225–230, 296–301.

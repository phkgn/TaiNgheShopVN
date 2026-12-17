---
id: BR-PRICING-05
type: business-rule
severity: Medium
status: audited
source_files:
  - TaiNgheVN.Core/Pricing/OrderMath.cs
  - TaiNgheVN.Core/Entities/Order.cs
  - TaiNgheVN.Core/Models/StoreOptions.cs
  - TaiNgheVN.Web/Areas/Admin/Views/Orders/PrintInvoice.cshtml
  - TaiNgheVN.Web/Controllers/CheckoutController.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/ReturnsController.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/DashboardController.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/ReportsController.cs
  - TaiNgheVN.Web/Controllers/Api/OrdersApiController.cs
  - TaiNgheVN.Web/Program.cs
tags:
  - audit/pricing
  - business-rule
  - dimension/business-logic
  - dimension/cross-layer
---

# BR-PRICING-05 — Đơn vị tiền tệ, làm tròn, VAT/thuế & giao diện báo cáo doanh thu

## Rule statement
- Tiền lưu và tính bằng `long` VND nguyên (không decimal, không phần lẻ); hiển thị `N0 + " ₫"` theo culture `vi-VN` (`Program.cs:411-418`) hoặc `CultureInfo.GetCultureInfo("vi-VN")` trong JSON (`CheckoutController.cs:936,943,948`; `LocationsApiController.cs:49,53`).
- **Thuế/VAT:** domain không có khái niệm tax (không cột, không helper, không tính trong checkout/order/API); chỉ hoá đơn in Admin có dòng VAT 10%.
- **Làm tròn:** giảm giá % cắt xuống (`(long)(decimal)`) trong `OrderMath.MembershipDiscountAmount/CouponDiscountAmount`; hoàn tiền làm tròn `MidpointRounding.AwayFromZero` (`OrderMath.RefundAmount`); thu hồi điểm cắt xuống `(int)` dùng `double` (`OrderMath.RevokePoints`).
- **Metric doanh thu Admin** dùng `Order.DiscountedTotal` (đã gồm phí ship, sau giảm) cho trạng thái `Confirmed/Processing/Shipped/Delivered` — định nghĩa chi tiết ở [[BR-ADMIN-01_revenue-order-metric-definition]].

## Source of truth
- `OrderMath.cs:10-35,95-114`; `Order.cs:11-35` (không có trường tax); `StoreOptions.cs:7-19` (không có cấu hình thuế).
- Hoá đơn: `Areas/Admin/Views/Orders/PrintInvoice.cshtml:7-9,142-157`.
- Format tiền: `CheckoutController.cs:832,867-869,913-948`; `LocationsApiController.cs:49-57`; `Account/OrderDetails.cshtml:197-224`; `Admin/Orders/Details.cshtml:184-216`.

## Cross-layer matrix [UI | FE | API | BE | DB]

| Layer | Evidence | Verdict |
| :--- | :--- | :--- |
| UI | `PrintInvoice.cshtml:7-9` hardcode `taxRate=0.10m`, `subtotalBeforeTax = DiscountedTotal/1.1`, `taxAmount = DiscountedTotal - subtotalBeforeTax`; dòng "Sau giảm giá" = `DiscountedTotal` (đã gồm ship) rồi in thêm dòng VAT nhưng "Tổng thanh toán" vẫn = `DiscountedTotal` (`142-157`) | Mâu thuẫn trình bày/không snapshot thuế → [[ISSUE-ORDER-009_print-invoice-tax-hardcoded-misleading]] |
| FE | `Checkout/Index.cshtml:285` nhận `grandWithShipFormatted`; `site.js` chỉ set text; không tự format tiền | [Verified] |
| API | `Api/OrdersApiController.cs:36-68` trả số nguyên thô (`Total`, `ShippingFee`, `DiscountedTotal`, `OrderDate` UTC) — không trả tax/zone | Khớp domain không tax; API consumer phải tự hiểu `DiscountedTotal` gồm ship [Verified] |
| BE | `CheckoutController.CreateOrderAsync:239-241` không tính VAT; `OrderMath.RefundAmount:95-102` dùng `Math.Round(..., AwayFromZero)`; `OrderMath` discount floor; `ReturnsController.Approve:79` cộng refund từng dòng; báo cáo dùng `DiscountedTotal` qua `DashboardController`/`ReportsController` (xem BR-ADMIN-01) | Công thức tiền hàng thống nhất; tax không tồn tại ngoài view [Verified] |
| DB | `Orders` lưu `Total`, `DiscountedTotal`, `ShippingFee`, discount snapshots; không cột `VatAmount`, `TaxRate`, `Currency`, `ShippingZone`; `MaxDiscountAmount` thêm bởi migration `20261217030400` | Không thể tái lập hoá đơn có VAT sau khi đổi luật thuế [Verified] |

## Consistency verdict
- **Nhất quán [Verified]:** đơn vị VND `long` xuyên suốt entity → BE → DB → API; không nơi nào cộng/trừ tiền bằng decimal lưu DB; `DiscountedTotal` là tổng phải thu duy nhất mà mọi view/API/báo cáo dùng để tổng kết.
- **Drift đã xác nhận:**
  1. VAT 10% hardcode trong view, tính trên tổng đã gồm ship, hiển thị như dòng cộng thêm nhưng tổng không đổi → [[ISSUE-ORDER-009_print-invoice-tax-hardcoded-misleading]] (thuộc ORDER, liên kết chéo, không tạo trùng).
  2. Làm tròn không nhất quán giữa discount (floor), refund (AwayFromZero) và points (floor) → [[ISSUE-PRICING-008_rounding-truncation-vs-refund-awayfromzero]].
  3. Metric doanh thu/bán chạy/công nợ lệch nhau ở Admin → [[BR-ADMIN-01_revenue-order-metric-definition]] và các `ISSUE-ADMIN-*`.

## Gaps/edge cases
- **Không có trường thuế trong `Order` snapshot:** nếu cần xuất hoá đơn GTGT/đổi thuế suất, mọi hoá đơn cũ in lại bằng thuế suất mới (view lấy `DiscountedTotal` hiện tại). Cần cấu hình thuế (StoreOptions/TaxOptions) hoặc bỏ dòng VAT nếu chỉ bán giá đã gồm VAT.
- **VAT trên phí ship:** công thức view chia cả `ShippingFee` cho 1.1 → quy gán VAT cho phí vận chuyển dù không có quy tắc nghiệp vụ nào.
- **Làm tròn refund nhiều dòng:** `RefundAmount` làm tròn từng dòng (`AwayFromZero`) rồi cộng ở `Approve`; với đơn nhiều dòng cùng tỷ lệ, tổng hoàn có thể vượt `GoodsPaidTotal` vài đồng (minh hoạ ở ISSUE-PRICING-008).
- **Format tiền phụ thuộc culture request:** các view dùng `ToString("N0")` không truyền culture; đúng `vi-VN` nhờ `UseRequestLocalization` (`Program.cs:411-418`). Nếu tác vụ nền/email chạy ngoài request hoặc đổi localization sẽ ra dấu `,` kiểu en-US (email checkout hiện chạy trong request nên đúng).
- **`Order.Total`/`DiscountedTotal` ngữ nghĩa:** `DiscountedTotal` gồm ship (không phải "giá sau giảm của hàng"); API/docs dễ dùng sai nếu consumer tự trừ/ cộng ship lần nữa.

## Linked issues
- [[ISSUE-ORDER-009_print-invoice-tax-hardcoded-misleading]]
- [[ISSUE-PRICING-008_rounding-truncation-vs-refund-awayfromzero]]
- [[ISSUE-PRICING-005_order-confirmation-email-missing-discount-lines]]
- [[BR-ADMIN-01_revenue-order-metric-definition]]

## Evidence
- `TaiNgheVN.Core/Pricing/OrderMath.cs:10-35,95-114`; `TaiNgheVN.Core/Entities/Order.cs:11-35`; `TaiNgheVN.Core/Models/StoreOptions.cs:7-19`.
- `TaiNgheVN.Web/Areas/Admin/Views/Orders/PrintInvoice.cshtml:7-9,121-157`.
- `TaiNgheVN.Web/Program.cs:411-418,491-498`; `CheckoutController.cs:846-880,897-949`; `Api/OrdersApiController.cs:36-68`.
- `TaiNgheVN.Web/Areas/Admin/Controllers/ReturnsController.cs:68-104`.
- `TaiNgheVN.Tests/Phase2FixTests.cs:73-81`; `PricingTests.cs:46-95`.

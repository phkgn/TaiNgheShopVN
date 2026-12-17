---
id: ISSUE-ORDER-009
type: issue
severity: Low
status: open
source_files:
  - TaiNgheVN.Web/Areas/Admin/Views/Orders/PrintInvoice.cshtml
  - TaiNgheVN.Core/Entities/Order.cs
  - TaiNgheVN.Core/Models/StoreOptions.cs
tags:
  - audit/order
  - audit/issue
  - dimension/business-logic
  - dimension/cross-layer
---

# ISSUE-ORDER-009 — Hoá đơn in: VAT 10% hardcode trong view, tính trên tổng đã gồm phí ship, hiển thị như dòng cộng thêm nhưng tổng không đổi

## Summary
`Areas/Admin/Views/Orders/PrintInvoice.cshtml` tự hardcode `taxRate = 0.10m`, tính `subtotalBeforeTax = DiscountedTotal / 1.1` và `taxAmount = DiscountedTotal - subtotalBeforeTax` (`7-9`). Hoá đơn hiển thị dòng "Sau giảm giá" = `DiscountedTotal` (thực tế **đã bao gồm phí vận chuyển**, trong khi phí vận chuyển đã được in riêng phía trên), rồi in thêm dòng "Thuế VAT (10%)" = `taxAmount`, cuối cùng "Tổng thanh toán" vẫn = `DiscountedTotal` (`147-157`). Không có trường tax trong `Order` snapshot hay `StoreOptions`; người đọc hoá đơn cộng các dòng sẽ thấy lệch; nếu đổi thuế suất/pháp lý thì phải sửa view.

## Severity rationale
Low: không thay đổi số tiền thu của khách (tổng vẫn đúng `DiscountedTotal`), nhưng hoá đơn gây hiểu nhầm (VAT trông như cộng thêm, "Sau giảm giá" lẫn ship) và là SSOT/business logic hardcode trong view; rủi ro pháp lý/đối soát khi xuất hoá đơn.

## Evidence (`[Verified]`)
- `TaiNgheVN.Web/Areas/Admin/Views/Orders/PrintInvoice.cshtml:7-9` — `var taxRate = 0.10m; var subtotalBeforeTax = Model.DiscountedTotal / (1 + taxRate); var taxAmount = Model.DiscountedTotal - subtotalBeforeTax;`.
- `PrintInvoice.cshtml:121-157`:
  - `142-145`: dòng "Phí vận chuyển" = `Model.ShippingFee` (hoặc "Miễn phí").
  - `146-149`: dòng "Sau giảm giá" = `Model.DiscountedTotal`.
  - `150-153`: dòng "Thuế VAT (10%)" = `taxAmount`.
  - `154-157`: "Tổng thanh toán" = `Model.DiscountedTotal`.
- `TaiNgheVN.Core/Entities/Order.cs:11-35` — snapshot tiền (`Total`, `DiscountedTotal`, `ShippingFee`, discount snapshots) **không có** trường tax/VAT.
- `TaiNgheVN.Core/Models/StoreOptions.cs:7-19` — không có cấu hình thuế.
- Ngữ nghĩa `DiscountedTotal`: `CheckoutController.cs:239-241,259` — `DiscountedTotal = goodsTotal + finalShippingFee`; `OrderMath.GrandTotalWithShipping` (`OrderMath.cs:50-53`) cũng xác nhận gồm ship.
- Các view khác gọi đúng `DiscountedTotal` là "Tổng thanh toán/Tổng cộng" (`Admin/Orders/Details.cshtml:215-216`, `Account/OrderDetails.cshtml:221-224`) — hoá đơn thêm dòng VAT không nhất quán.

## Expected vs Actual
- **Expected**: Hoá đơn phản ánh đúng cấu trúc tiền: tạm tính → giảm thành viên → giảm coupon → phí ship → tổng; nếu cần VAT, cấu hình thuế suất tập trung (không hardcode view), ghi rõ "đã bao gồm VAT" hoặc tách rõ đối tượng chịu thuế (hàng hoá vs ship) và snapshot/ghi chú trong Order hoặc tính từ `OrderMath` nhất quán với báo cáo.
- **Actual**: VAT 10% hardcode; tính trên tổng gồm ship; in dòng VAT dương nhưng tổng không cộng VAT; nhãn "Sau giảm giá" không nói đã gồm ship.

## Failure scenario & impact
1. Đơn hàng 1.000.000₫, giảm còn 900.000₫, ship 20.000₫ → `DiscountedTotal = 920.000₫`.
2. Hoá đơn in: Tạm tính 1.000.000; giảm …; Phí ship 20.000; "Sau giảm giá" 920.000; "Thuế VAT (10%)" 83.636; "Tổng thanh toán" 920.000.
3. Khách/kế toán cộng 920.000 + 83.636 = 1.003.636 ≠ tổng; hoặc hiểu VAT tính cả phí ship (sai bản chất nếu ship không chịu VAT); khi thuế suất thay đổi phải sửa view; không snapshot được VAT tại thời điểm bán.

## Drift dimension
- **Business logic consistency / SSOT**: công thức thuế nằm trong view, không có config/domain.
- **Cross-layer (Order snapshot ↔ Invoice presentation)**: `DiscountedTotal` đã gồm ship nhưng hoá đơn trình bày như trước VAT của riêng hàng.

## Recommended fix
- Chuyển cấu hình thuế vào `StoreOptions` (hoặc `TaxOptions`) và tính bằng helper trong Core; hoặc bỏ dòng VAT nếu hệ thống chưa xuất hoá đơn GTGT thật.
- Làm rõ nhãn: "Tổng hàng hoá sau giảm" (= `DiscountedTotal - ShippingFee`, dùng `OrderMath.GoodsPaidTotal(order)`) tách khỏi phí ship; nếu hiển thị VAT included ghi rõ "Đã bao gồm VAT (10%)" và tính trên đúng cơ sở chịu thuế; tổng luôn khớp `DiscountedTotal`.

## Verification steps
1. In hoá đơn đơn có ship + giảm giá: kiểm tra tổng các dòng logic khớp `DiscountedTotal`; nhãn không gây cộng trùng VAT.
2. Thay đổi tax rate trong config → hoá đơn đổi theo, không cần sửa `.cshtml`.
3. Test helper tính thuế (nếu thêm) và so sánh với báo cáo doanh thu cùng công thức.

## Links
- [[FLOW-ORDER-03_order-views-and-api]]
- [[FLOW-ORDER-01_checkout-order-finalization]]
- [[01-System-Design-Map]]
- [[00-Audit-Dashboard]]

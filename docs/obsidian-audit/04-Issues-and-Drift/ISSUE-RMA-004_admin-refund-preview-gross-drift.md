---
id: ISSUE-RMA-004
type: issue
severity: Medium
status: open
source_files:
  - TaiNgheVN.Web/Areas/Admin/Views/Returns/Details.cshtml
  - TaiNgheVN.Web/Areas/Admin/Controllers/ReturnsController.cs
  - TaiNgheVN.Core/Pricing/OrderMath.cs
  - TaiNgheVN.Web/Data/DemoDataSeeder.cs
tags:
  - audit/rma
  - issue
  - contract-drift
  - pricing
---

# ISSUE-RMA-004 — Preview "Tổng hoàn dự tính" của admin dùng giá gộp, lệch với RefundAmount thực tế

## Summary
Trang Admin Return Details tính "Tổng hoàn dự tính" bằng `oi.UnitPrice * l.Quantity` (giá gộp, chưa phân bổ giảm giá thành viên/coupon), trong khi `Approve` tính refund bằng `OrderMath.RefundAmount(unitPrice, qty, order.Total, GoodsPaidTotal)` (giá thực khách đã trả, loại phí ship, phân bổ giảm giá theo tỷ lệ). Số admin thấy trước khi duyệt khác số được ghi nhận/hoàn.

## Severity rationale
- **Medium**: gây quyết định duyệt sai và tranh chấp với khách (admin hứa hoàn X, hệ thống ghi Y < X); không trực tiếp làm hỏng dữ liệu vì refund thực tế vẫn tính đúng theo công thức tỷ lệ.

## Evidence
- `TaiNgheVN.Web/Areas/Admin/Views/Returns/Details.cshtml:124-150` — `var amt = oi.UnitPrice * l.Quantity; total += amt;` và footer `Tổng hoàn dự tính = @total`.
- `TaiNgheVN.Web/Areas/Admin/Controllers/ReturnsController.cs:66,79` — `goodsPaidTotal = OrderMath.GoodsPaidTotal(order); refund += OrderMath.RefundAmount(oi.UnitPrice, qty, order.Total, goodsPaidTotal);`
- `TaiNgheVN.Core/Pricing/OrderMath.cs:58-59,95-102` — `GoodsPaidTotal = Max(0, DiscountedTotal - ShippingFee)`; `RefundAmount` nhân tỷ lệ `orderGoodsPaidTotal / orderTotal`, làm tròn AwayFromZero.
- `TaiNgheVN.Web/Data/DemoDataSeeder.cs:497` — dữ liệu mẫu `RefundAmount = item.UnitPrice` (gộp) cho request Approved/Completed → cũng lệch công thức (xem [[ISSUE-RMA-011_demo-seeder-refund-invariant-drift]]).
- Không có test nào so sánh preview view với `OrderMath.RefundAmount` (`TaiNgheVN.Tests/Phase2FixTests.cs:74-81`, `SwarmHardeningTests.cs:54-57` chỉ test hàm OrderMath).

## Expected vs Actual
- **Expected**: preview dùng đúng `OrderMath.RefundAmount` (và tổng cap theo `GoodsPaidTotal`), hiển thị rõ "chưa gồm phí ship" và số tiền thực hoàn dự kiến.
- **Actual**: preview = giá gộp. Ví dụ đơn có giảm giá: item `UnitPrice = 690.000`, `order.Total = 690.000`, `DiscountedTotal = 129.000` (gồm ship 60.000) → `GoodsPaidTotal = 69.000`; preview hiển thị 690.000₫ nhưng Approve ghi `RefundAmount = 69.000₫`.

## Failure scenario & impact
- Admin duyệt theo preview 690.000₫, thông báo khách hoàn 690.000₫; hệ thống ghi `RefundAmount = 69.000₫` và TempData "hoàn 69.000₫".
- **Impact**: lệch cam kết/đối soát, khách khiếu nại; admin phải hoàn tay ngoài hệ thống; audit log ghi số khác preview.

## Drift dimension
- Cross-layer contract/validation drift (Admin view vs BE calculation); business logic consistency.

## Recommended fix
- Dùng chung helper/view-model tính refund preview: gọi `OrderMath.RefundAmount(oi.UnitPrice, qtyClamped, order.Total, goodsPaidTotal)` và clamp `qty = Min(l.Quantity, oi.Quantity)` giống Approve; hiển thị dòng "Tổng hoàn dự tính (đã trừ giảm giá, không gồm phí ship)".
- Nếu muốn hiển thị cả giá gộp, tách 2 cột "Giá trị hàng" và "Thực hoàn dự kiến".
- Cập nhật DemoDataSeeder dùng cùng công thức (liên quan ISSUE-RMA-011).

## Verification steps
- Seed đơn có `Total=690000`, `DiscountedTotal=129000`, `ShippingFee=60000`, order item SL1 UnitPrice 690000, tạo ReturnRequest SL1 → mở Admin Details: "Tổng hoàn dự tính" phải = 69.000₫; Approve và assert `RefundAmount == 69.000₫` khớp preview.
- Thêm unit test render/VM preview vs `OrderMath.RefundAmount` cho trường hợp có coupon + membership discount + shipping.

## Links
- Source flow: [[FLOW-RMA-02_admin-return-processing]]
- Related: [[ISSUE-RMA-011_demo-seeder-refund-invariant-drift]]

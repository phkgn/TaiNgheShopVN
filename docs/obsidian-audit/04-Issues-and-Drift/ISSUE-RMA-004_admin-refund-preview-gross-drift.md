---
id: ISSUE-RMA-004
type: issue
severity: Medium
status: fixed
fixed_at: 2026-12-17
fixed_commit: eeb25c5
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

## Fix Verification
- **Status:** fixed (wave 7B) · **fix_commit:** `eeb25c5` · **red_commit:** `405d783` · **baseline:** `b3b2261` (branch `fix/rma-preview`, worktree `fix-rma-preview`) · **merge HEAD:** `a1c3bd6`.
- **Root cause:** Admin Returns Details preview tính gộp `oi.UnitPrice * l.Quantity` ad hoc trong Razor trong khi Approve persist `OrderMath.RefundAmount(unitPrice, qty, order.Total, GoodsPaidTotal)` (loại ship, phân bổ giảm giá theo tỷ lệ, cap lũy kế RMA-001, merge duplicate lines); controller truyền raw `ReturnRequest` nên view không có SSOT chung.
- **Fix tóm tắt:** thêm `ReturnRefundCalculator` (Core/Pricing) dùng chung cho cả preview và Approve (cùng prior Approved/Completed, cùng phân bổ giảm giá loại ship, merge duplicate lines, cap lũy kế `max(0, GoodsPaidTotal - prior refunded)`, cờ `QuantityExceeded` → preview 0 & Approve rollback); thêm `ReturnDetailsViewModel`; Admin `ReturnsController.Details` trả VM có preview/`TotalRefund`/`Lines`, Approve refactor dùng cùng helper và giữ atomic claim `Pending→Approved` + idempotent restock/points/audit; `Details.cshtml` render "Giá trị hàng" vs "Thực hoàn dự kiến" + note không gồm phí ship; các output đều Razor-encoded.
- **Files changed (5):** `TaiNgheVN.Core/Pricing/ReturnRefundCalculator.cs` (mới), `TaiNgheVN.Web/Areas/Admin/Models/ReturnDetailsViewModel.cs` (mới), `TaiNgheVN.Web/Areas/Admin/Controllers/ReturnsController.cs`, `TaiNgheVN.Web/Areas/Admin/Views/Returns/Details.cshtml`, `TaiNgheVN.Tests/AuditFix_ISSUE-RMA-004_Tests.cs` (mới).
- **Commands + raw result:**
  - Red `405d783` — targeted `AuditFix_RMA004_Tests` → Total 6, **Failed 6**, Passed 0 (5× `Preview` property missing; view test `Assert.DoesNotContain` còn `oi.UnitPrice * l.Quantity`); red rerun độc lập (export `405d783`) → 6/6 fail.
  - Targeted (worktree) → Total 6, Passed 6, Failed 0, Skipped 0.
  - Pre-integration full `dotnet test TaiNgheVN.sln` (worktree) → Passed 464, Failed 0, Skipped 0, Total 464 (+6 từ 458); `has-pending-model-changes` EXIT 0; không migration/model change.
  - Integrator wave 7B (seq 312, HEAD `a1c3bd6`): build succeeded 0 errors (1 pre-existing CS8602 warning `Edit.cshtml:147`), `Passed: 505, Failed: 0, Skipped: 0, Total: 505`; 15 migrations coherent; `has-pending-model-changes` EXIT 0.
- **Gate confirmations:** prover-med-a PASS (seq 305) · critic-8 PASS (seq 307) · integrator-4 wave 7B PASS (seq 312) · coordinator duyệt (seq 313).
- **Residual (non-blocking):** request đã Approved/Completed dùng `RefundAmount` đã lưu ở footer nhưng cột per-line "Thực hoàn dự kiến" tính lại theo prior hiện tại (có thể lệch cosmetic nếu request sau đã duyệt); request Rejected có thể hiện per-line khác footer 0₫ (cosmetic); `DemoDataSeeder` vẫn seed `RefundAmount` gộp ([[ISSUE-RMA-011_demo-seeder-refund-invariant-drift]] / DB-013 tách riêng, chưa sửa); `OrderMath` decimal overflow với dữ liệu cực đoan; view không được render test (controller/VM + source-text + build-time Razor compile).

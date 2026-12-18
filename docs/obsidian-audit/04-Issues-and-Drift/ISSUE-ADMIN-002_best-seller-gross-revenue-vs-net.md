---
id: ISSUE-ADMIN-002
type: issue
severity: Low
status: fixed
fixed_at: 2026-12-18
fixed_commit: 9bd0543
source_files:
  - TaiNgheVN.Web/Areas/Admin/Controllers/DashboardController.cs
  - TaiNgheVN.Web/Areas/Admin/Views/Dashboard/Index.cshtml
  - TaiNgheVN.Core/Pricing/OrderMath.cs
  - TaiNgheVN.Core/Entities/OrderItem.cs
tags:
  - audit/admin
  - audit/issue
  - drift/business-logic
  - dimension/business-logic
---

# ISSUE-ADMIN-002 — "Doanh thu" sản phẩm bán chạy dùng giá gộp, lệch định nghĩa doanh thu Dashboard

## Summary
`BestSellers.TotalRevenue` tính `Sum(oi.UnitPrice * oi.Quantity)` (giá gộp trước giảm giá, không gồm ship), trong khi `TotalRevenue` cùng Dashboard dùng `Order.DiscountedTotal` (sau giảm membership/coupon, gồm phí ship). Cột "Doanh thu" ở bảng "Sản phẩm bán chạy" cùng trang không cùng nghĩa với thẻ "Tổng doanh thu".

## Severity rationale
**Low** — chỉ là nhãn/số liệu tham khảo trong dashboard, không ghi DB; nhưng gây hiểu lầm khi so sánh đóng góp sản phẩm với tổng doanh thu.

## Evidence
- `TaiNgheVN.Web/Areas/Admin/Controllers/DashboardController.cs:55` — `totalRevenue = validOrders.Sum(o => o.DiscountedTotal)` [Verified].
- `:76-89` — best sellers lọc từ `validOrders`, nhưng `:85` `TotalRevenue = g.Sum(oi => oi.UnitPrice * oi.Quantity)` [Verified].
- `:82` — tên sản phẩm lấy từ `g.First().Product?.Name` hiện tại, không phải snapshot lúc mua (`OrderItem` không lưu tên) [Verified].
- `TaiNgheVN.Core/Entities/OrderItem.cs` — chỉ có `UnitPrice`, `Quantity`, `VariantInfo`; không phân bổ giảm giá [Verified].
- `TaiNgheVN.Core/Pricing/OrderMath.cs` — có `GoodsPaidTotal`/`RefundAmount` phân bổ theo tỷ lệ `GoodsPaidTotal / Total`, nhưng Dashboard không dùng [Verified].
- `TaiNgheVN.Web/Areas/Admin/Views/Dashboard/Index.cshtml:263-...` bảng "Sản phẩm bán chạy" cột "Doanh thu" hiển thị `item.TotalRevenue` [Verified].

## Expected vs Actual
- **Expected:** cột doanh thu sản phẩm phản ánh phần tiền thực khách trả cho hàng hóa (sau phân bổ giảm giá) hoặc nhãn rõ "doanh thu gộp (chưa giảm giá/ship)".
- **Actual:** cộng giá gộp `UnitPrice*Quantity`, bỏ qua mọi giảm giá membership/coupon; tổng các dòng best seller không thể đối chiếu với `TotalRevenue`.

## Failure scenario & impact
1. Đơn hàng 2 × tai nghe 5.000.000đ, coupon giảm 20% + membership 5%, `DiscountedTotal` ≈ 8.000.000đ (chưa ship).
2. Best seller báo `TotalRevenue = 10.000.000đ`; admin so với tổng doanh thu thấy lệch 2.000.000đ không giải thích được; đánh giá sai sản phẩm lãi/đóng góp.
3. Nếu sản phẩm đổi tên, lịch sử best seller hiển thị tên mới.

## Drift dimension
Business logic consistency (metric definition) + SSOT (công thức phân bổ đã có trong `OrderMath` nhưng bị viết lại khác).

## Recommended fix
- Với mỗi dòng best seller, phân bổ giảm giá theo tỷ lệ `GoodsPaidTotal / Total` (dùng/tách helper từ `OrderMath`), hoặc chỉ hiển thị "Số lượng bán" và đổi nhãn cột sang "Giá trị gộp".
- Lưu/đọc snapshot tên sản phẩm nếu cần lịch sử (hoặc chấp nhận hiện tại và ghi chú).
- Test: đơn có coupon/membership → tổng phân bổ theo sản phẩm khớp `GoodsPaidTotal`.

## Verification steps
1. Tạo đơn có coupon 20%, 2 dòng sản phẩm; mở Dashboard.
2. Tổng `TotalRevenue` của các dòng sản phẩm (nếu không cắt top 5) phải xấp xỉ `GoodsPaidTotal` của đơn; hoặc nhãn hiển thị rõ "gộp".

## Links
- Source rule: [[BR-ADMIN-01_revenue-order-metric-definition]]
- Related: [[ISSUE-ADMIN-001_dashboard-order-count-status-mismatch]]
- Vault: [[01-System-Design-Map]] · [[00-Audit-Dashboard]]

## Fix Verification
- **Status:** fixed (batch wave 15-16) · **fix_commit:** `9bd0543` · **red_commit:** `44296f7` · **baseline:** `04abf31` (branch `fix/best-seller-revenue`) · **integrator HEAD:** `92e854a`.
- **Root cause:** Dashboard Best Sellers tính doanh thu gộp `UnitPrice * Quantity` không trừ giảm giá/coupon/membership, không loại ship, không trừ số lượng đã đổi trả → doanh thu best-seller lệch so với net revenue.
- **Fix tóm tắt:** thêm `OrderMath.AllocatedGoodsRevenue(lineGross, orderTotal, goodsPaid)` (round AwayFromZero, goodsPaid = `GoodsPaidTotal` = `DiscountedTotal − ShippingFee` đã gồm giảm giá, loại ship; 0 nếu input ≤0); `DashboardController` best-seller SQL join Orders, phân bổ doanh thu hàng hóa theo tỷ lệ `remainingGross / Order.Total` trên số lượng còn lại (`Quantity − ReturnedQuantity`), sum theo `ProductId`, `OrderByDescending(TotalQuantity).Take(5)`; `DashboardViewModel.BestSellerItem.TotalRevenue` doc + view đổi nhãn "Doanh thu hàng hóa" + sublable/tooltip "Sau giảm giá, chưa gồm phí ship, đã trừ số lượng đổi trả".
- **Files changed (5):** `TaiNgheVN.Core/Pricing/OrderMath.cs`, `TaiNgheVN.Web/Areas/Admin/Controllers/DashboardController.cs`, `TaiNgheVN.Web/Areas/Admin/Models/DashboardViewModel.cs`, `TaiNgheVN.Web/Areas/Admin/Views/Dashboard/Index.cshtml`, `TaiNgheVN.Tests/AuditFix_ISSUE-ADMIN-002_Tests.cs` (mới).
- **Commands + raw result:**
  - Red `44296f7` (chỉ thêm test file) — red rerun độc lập seq 682 → **3/3 red tests fail** trên baseline (gross 2,000,000/1,500,000 thay vì net 1,700,000/1,275,000; view thiếu nhãn net); HEAD → 4/4 pass.
  - Targeted `AuditFix_ISSUE_ADMIN_002` (worktree) → Total 4, Passed 4, Failed 0, Skipped 0; related 172/172 pass; branch full `dotnet test TaiNgheVN.sln` → Passed 927, Failed 0, Skipped 0, Total 927.
  - Integrator batch wave 15-16 (seq 723, HEAD `92e854a`): build 0 errors (1 pre-existing CS8602 warning `Edit.cshtml:147`), `Passed: 1003, Failed: 0, Skipped: 0, Total: 1003` (+80); 22 migrations coherent; `has-pending-model-changes` EXIT 0; Web DB 11 applied + 11 pending deploy migrations.
- **Gate confirmations:** prover-rma7 PASS (seq 676) · critic-8 PASS (seq 682) · integrator-4 batch wave 15-16 PASS (seq 723) · coordinator duyệt (seq 724).
- **Residual (non-blocking):** phân bổ theo tỷ lệ `remainingGross/Order.Total` có thể lệch 1 đồng do round mỗi line (AwayFromZero) so với tổng goods; best-seller vẫn lọc theo revenue cohort all-time (không date range — pre-existing); tie `TotalQuantity` chưa tie-break (pre-existing); view test source + helper test, SQL math verified qua controller test.

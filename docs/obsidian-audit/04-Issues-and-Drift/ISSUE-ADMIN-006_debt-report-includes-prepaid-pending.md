---
id: ISSUE-ADMIN-006
type: issue
severity: Medium
status: open
source_files:
  - TaiNgheVN.Web/Areas/Admin/Controllers/ReportsController.cs
  - TaiNgheVN.Core/Entities/Order.cs
  - TaiNgheVN.Web/Controllers/CheckoutController.cs
  - TaiNgheVN.Web/Areas/Admin/Views/Reports/Index.cshtml
tags:
  - audit/admin
  - audit/issue
  - drift/business-logic
  - dimension/data-integrity
---

# ISSUE-ADMIN-006 — "Công nợ phải thu" gồm cả đơn online đã thanh toán và đơn Pending chưa xác nhận

## Summary
`ReportsController.BuildAsync` định nghĩa công nợ = mọi đơn `Status != Delivered && Status != Cancelled`, cộng `DiscountedTotal`, không xét `PaymentMethod` hay trạng thái thanh toán. Vì hệ thống không có cột payment status (`Order` chỉ có `Status` + `PaymentMethod`), báo cáo tính cả đơn MoMo/BankTransfer đã thanh toán (đã `Confirmed`) như khoản phải thu, đồng thời tính cả đơn `Pending` chưa được xác nhận là công nợ; "Quá hạn" còn tính cứng từ `OrderDate + 7 ngày`.

## Severity rationale
**Medium** — số liệu công nợ/tài chính sai bản chất, ảnh hưởng quyết định thu tiền/đối soát; không làm hỏng dữ liệu đơn.

## Evidence
- `TaiNgheVN.Web/Areas/Admin/Controllers/ReportsController.cs:47-50` — `orders.Where(o => o.Status != OrderStatus.Delivered && o.Status != OrderStatus.Cancelled)`; `DebtRow.Amount = o.DiscountedTotal`; `DaysOverdue = Math.Max(0, (now - o.OrderDate).Days - 7)`; không nhánh theo `PaymentMethod` [Verified].
- `TaiNgheVN.Core/Entities/Order.cs` — chỉ có `PaymentMethod` enum (`COD`, `BankTransfer`, `MoMo`) và `Status`; **không có** `PaymentStatus`/`PaidAt` [Verified].
- `CheckoutController.cs:668-687` — MoMo IPN/return thành công gọi `ConfirmMoMoOrderIfPendingAsync` → `order.Status = OrderStatus.Confirmed` sau khi đã thanh toán [Verified].
- `CheckoutController.cs:1235-1261` — BankTransfer khách báo chuyển khoản chỉ ghi `OrderLog` ("Chờ Admin đối soát"), trạng thái vẫn `Pending`; khi admin xác nhận sang `Confirmed` tiền đã về [Verified].
- `CheckoutController.cs:551-...` BankTransfer tạo đơn `Pending` trước khi có tiền [Verified]; `PaymentMethod.MoMo` đơn `Pending` chưa trả [Verified].
- View `Views/Reports/Index.cshtml` hiển thị thẻ "Công nợ phải thu" (`totalDebt`) + bảng "Công nợ mới nhất" [Verified].

## Expected vs Actual
- **Expected:** công nợ phải thu = khoản khách còn nợ thực sự: COD các trạng thái đã xác nhận/đang giao (chưa thu tiền), trừ đơn online đã thanh toán; đơn `Pending` chưa xác nhận nên tách khỏi công nợ (hoặc không tính); "Quá hạn" tính từ mốc đến hạn giao/chứng từ, không phải `OrderDate + 7`.
- **Actual:** đơn MoMo đã trả (`Confirmed` → `Shipped/Processing`) vẫn nằm trong công nợ; đơn BankTransfer đã admin xác nhận cũng nằm; đơn `Pending` (kể cả MoMo chưa trả, BankTransfer chưa CK) cũng nằm; mọi đơn quá 7 ngày từ lúc đặt đều bị gắn "Quá hạn".

## Failure scenario & impact
1. 100 đơn MoMo/COD; 30 đơn MoMo đã thanh toán và đang `Shipped`; 20 đơn COD `Pending` mới đặt 1 giờ trước.
2. Thẻ "Công nợ phải thu" cộng cả 50 đơn trên vào tổng nợ; bảng công nợ hiển thị đơn MoMo đã trả với badge "Đang giao".
3. Admin gọi khách MoMo đòi tiền lần 2 hoặc đánh giá dòng tiền sai; báo cáo không dùng được để đối soát công nợ.

## Drift dimension
Business logic consistency + cross-layer/data model gap (thiếu trạng thái thanh toán nên report suy diễn sai từ `Status`); phụ thuộc `PaymentMethod` không được dùng.

## Recommended fix
- Bổ sung trạng thái thanh toán (`Order.PaymentStatus` hoặc `PaidAt`/`ConfirmedPaidAt` + log), cập nhật luồng MoMo IPN/BankTransfer admin confirm.
- Tạm thời trong report: công nợ chỉ gồm `COD` với status ∈ `{Confirmed, Processing, Shipped}`; loại `MoMo`/`BankTransfer` đã `Confirmed`+ (hoặc xác định qua OrderLog "thanh toán MoMo thành công"/"Admin xác nhận CK"); `Pending` loại khỏi công nợ hoặc hiển thị riêng "Chờ xác nhận".
- Tính `DaysOverdue` từ mốc đến hạn (ví dụ `ShippedAt`/xác nhận + SLA) thay vì `OrderDate + 7`; ghi chú định nghĩa trên UI/Excel.
- Test: MoMo Confirmed không xuất hiện ở debts; COD Shipped xuất hiện; Pending không xuất hiện (hoặc nhóm riêng).

## Verification steps
1. Seed: đơn MoMo `Confirmed` (đã trả), đơn COD `Shipped` quá 10 ngày, đơn BankTransfer `Pending` mới.
2. `/Admin/Reports`: công nợ chỉ gồm COD `Shipped` (và COD confirmed nếu có); MoMo đã trả/Pending không cộng vào `TotalDebt`.
3. Kiểm tra `DaysOverdue` khớp mốc đến hạn, không tự động +7 từ ngày đặt.

## Links
- Source rule: [[BR-ADMIN-01_revenue-order-metric-definition]]
- Related: [[ISSUE-ADMIN-005_debt-row-date-utc-not-localized]]
- Vault: [[01-System-Design-Map]] · [[00-Audit-Dashboard]]

---
id: ISSUE-ADMIN-006
type: issue
severity: Medium
status: fixed
fixed_at: 2026-12-18
fixed_commit: 3690171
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

## Fix Verification
- **Status:** fixed (batch wave 15-16) · **fix_commit:** `3690171` · **red_commit:** `47d4794` · **baseline:** `04abf31` (branch `fix/debt-report`) · **integrator HEAD:** `92e854a`.
- **Root cause:** báo cáo công nợ (`ReportsController`/Excel/PDF) chọn debt theo `Order.Status` (gồm cả đơn Pending/prepaid chưa giao, loại nhầm/thiếu theo payment) và `DaysOverdue` tính từ `OrderDate` thay vì mốc fulfillment → công nợ phồng/thiếu, quá hạn sai.
- **Fix tóm tắt:** thêm `PaymentStatusHelper.IsOutstanding` (Unpaid/Pending/PendingConfirmation/Failed; loại Paid/Refunded) và `OrderMath.IsReceivable` = `OrderStateMachine.IsFulfillmentStatus(Status)` (Confirmed/Processing/Shipped/Delivered) AND `IsOutstanding` (loại Pending/Cancelled); `ReceivableGraceDays=7`, `GetReceivableDueAtUtc`/`DaysOverdue` dùng mốc fulfillment mới nhất trong `OrderLog` (fallback `OrderDate.AsUtc` khi legacy), `<=0 → 0`, floor ngày; `ReportsController` Include `OrderLogs`, debts = `IsReceivable`, dùng `OrderMath.DaysOverdue`; totals/amount giữ `DiscountedTotal`; note định nghĩa ("chưa thanh toán" + mốc + grace 7 ngày) đồng bộ Reports view/Excel/PDF; revenue cohort không đổi.
- **Files changed (6):** `TaiNgheVN.Core/Entities/PaymentStatus.cs`, `TaiNgheVN.Core/Pricing/OrderMath.cs`, `TaiNgheVN.Web/Areas/Admin/Controllers/ReportsController.cs`, `TaiNgheVN.Web/Areas/Admin/Views/Reports/Index.cshtml`, `TaiNgheVN.Web/Services/ReportExporter.cs`, `TaiNgheVN.Tests/AuditFix_ISSUE-ADMIN-006_Tests.cs` (mới).
- **Commands + raw result:**
  - Red `47d4794` (chỉ thêm test file) — red rerun độc lập seq 674 → **4/4 targeted tests fail** trên baseline; HEAD → 4/4 pass.
  - Targeted `AuditFix_ISSUE_ADMIN_006` (worktree) → Total 4, Passed 4, Failed 0, Skipped 0; related 220/220 pass; branch full `dotnet test TaiNgheVN.sln` → Passed 927, Failed 0, Skipped 0, Total 927.
  - Integrator batch wave 15-16 (seq 723, HEAD `92e854a`): build 0 errors (1 pre-existing CS8602 warning `Edit.cshtml:147`), `Passed: 1003, Failed: 0, Skipped: 0, Total: 1003` (+80 từ batch trước); 22 migrations coherent incl `20261218103223_AddUserAddressDefaultFilteredUniqueIndex`; `has-pending-model-changes` EXIT 0; fresh temp DB migrate 22/22, migrate2 no-op, down to `20261218092059_AddVariantForeignKeys`, re-up clean; Web DB 11 applied + 11 pending deploy migrations.
- **Gate confirmations:** prover-med-b PASS (seq 668) · critic-8 PASS (seq 674) · integrator-4 batch wave 15-16 PASS (seq 723) · coordinator duyệt (seq 724).
- **Residual (non-blocking):** `DaysOverdue` dùng OrderLog fulfillment mới nhất, fallback `OrderDate` cho legacy không log (có thể lệch nếu log bị thiếu); COD Delivered chưa Paid (legacy/manual) vẫn vào receivable theo `IsOutstanding`; grace 7 ngày hardcode const; view/Excel/PDF note là text tĩnh; test dùng SQLite real `MigrateAsync`.

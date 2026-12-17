---
id: ISSUE-ORDER-008
type: issue
severity: Low
status: open
source_files:
  - TaiNgheVN.Web/Controllers/CheckoutController.cs
  - TaiNgheVN.Web/Data/DemoDataSeeder.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/OrdersController.cs
  - TaiNgheVN.Web/Areas/Admin/Views/Orders/Details.cshtml
tags:
  - audit/order
  - audit/issue
  - dimension/data-integrity
  - dimension/ssot
---

# ISSUE-ORDER-008 — Đơn tạo từ Checkout không có `OrderLog` khởi tạo (Pending), lệch với seed và làm lịch sử đơn trống bước đầu

## Summary
`CheckoutController.CreateOrderAsync` tạo `Order` + `OrderItem` + `StockLog` nhưng **không** thêm `OrderLog` nào cho trạng thái ban đầu `Pending`. Trong khi đó `DemoDataSeeder.AddOrderLogs` luôn tạo log "Đơn hàng được tạo." (OldStatus=null, NewStatus=Pending) (`DemoDataSeeder.cs:422-430`). Hậu quả: đơn thật không có log khởi tạo; `Admin/Orders/Details` ẩn cả section lịch sử khi `OrderLogs` rỗng (`Details.cshtml:277`); audit trail bắt đầu từ transition đầu tiên (Confirmed/Cancelled) và không ghi nhận ai/lúc nào tạo đơn; nếu sau này MoMo confirm log `OldStatus=Pending→Confirmed` thì không có log nền Pending trước đó.

## Severity rationale
Low: không làm hỏng giao dịch/tiền; là thiếu sót audit trail + drift giữa runtime và seed, ảnh hưởng truy vết/support và tính nhất quán dữ liệu lịch sử.

## Evidence (`[Verified]`)
- `TaiNgheVN.Web/Controllers/CheckoutController.cs:254-273` — khởi tạo `Order` với `Status=Pending`, `OrderItems`, không add `OrderLog`.
- `CheckoutController.cs:325-331` — chỉ `_orderRepo.AddAsync(order)` + `SaveChangesAsync` + cập nhật `StockLog.ReferenceId`; không có `_db.OrderLogs.Add(...)`.
- `TaiNgheVN.Web/Data/DemoDataSeeder.cs:421-430` — seed luôn thêm: `OrderLog { Timestamp = order.OrderDate, PerformedBy = "Hệ thống", OldStatus = null, NewStatus = Pending, Note = "Đơn hàng được tạo." }`.
- `TaiNgheVN.Web/Areas/Admin/Views/Orders/Details.cshtml:277-311` — chỉ render section "Lịch sử đơn hàng" khi `Model.OrderLogs.Any()`.
- Các nguồn ghi log khác: Admin `UpdateStatus` (`Areas/Admin/Controllers/OrdersController.cs:166-176`), customer `CancelOrder` (`AccountController.cs:516-524`), MoMo `ConfirmMoMoOrderIfPendingAsync` (`CheckoutController.cs:675-683`), `ConfirmBankTransferNotice` (`CheckoutController.cs:1252-1260`). Không nguồn nào ghi log tạo đơn.
- `ReturnsController.GetDeliveredAtAsync` fallback `OrderDate` (`ReturnsController.cs:117-124`) cho thấy khi thiếu log sẽ mất mốc thật — tương tự việc thiếu log Pending làm mất mốc tạo đơn.

## Expected vs Actual
- **Expected**: Mỗi đơn có log khởi tạo `NewStatus=Pending` (OldStatus=null, PerformedBy=customer/system) được tạo cùng transaction tạo đơn; lịch sử đơn luôn bắt đầu từ Pending; seed và runtime cùng một contract.
- **Actual**: Đơn thật không có log Pending; đơn seed có; UI lịch sử trống với đơn mới chưa đổi trạng thái.

## Failure scenario & impact
1. Khách đặt đơn mới (COD, Pending); admin mở chi tiết đơn: `OrderLogs` rỗng → không có section lịch sử; không biết thời điểm/người tạo đơn ngoài `OrderDate`.
2. Admin xác nhận → log đầu tiên là `OldStatus=Pending, NewStatus=Confirmed`, thiếu dòng Pending ban đầu; đối chiếu audit/support không thấy mốc tạo đơn (nhất là khi `OrderDate` từng bị sửa hoặc khi so sánh với StockLog).
3. Hành vi khác nhau giữa dữ liệu demo (có log Pending) và dữ liệu thật (không) làm test/demo che lỗi.

## Drift dimension
- **Data integrity / audit trail**
- **SSOT**: seed data dùng contract khác runtime.

## Recommended fix
- Trong `CreateOrderAsync`, thêm `OrderLog { OrderId (qua navigation), PerformedBy = user.FullName ?? user.Email ?? "customer", UserId = user.Id, OldStatus = null, NewStatus = Pending, Note = "Đơn hàng được tạo." , Timestamp = order.OrderDate }` vào `order.OrderLogs` (hoặc `_db.OrderLogs`) trước `SaveChangesAsync` trong cùng transaction.
- Thêm test tạo đơn qua Checkout/Service → assert có 1 `OrderLog` NewStatus=Pending; backfill (nếu cần) cho đơn cũ trong migration/script ngoài phạm vi audit.

## Verification steps
1. Đặt đơn mới qua `/Checkout/PlaceOrder` (hoặc test `CreateOrderAsync`): query `OrderLogs` của đơn → phải có đúng 1 bản ghi `NewStatus=Pending`, `OldStatus=null`.
2. Mở `/Admin/Orders/Details/{id}` với đơn mới → section "Lịch sử đơn hàng" hiển thị dòng Pending đầu tiên.
3. Kiểm tra transaction rollback (giả lập stock fail) → không để lại OrderLog mồ côi.

## Links
- [[FLOW-ORDER-01_checkout-order-finalization]]
- [[FLOW-ORDER-02_order-status-state-machine]]
- [[01-System-Design-Map]]
- [[00-Audit-Dashboard]]

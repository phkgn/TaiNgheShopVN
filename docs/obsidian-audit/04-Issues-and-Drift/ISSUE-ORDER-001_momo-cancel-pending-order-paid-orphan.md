---
id: ISSUE-ORDER-001
type: issue
severity: High
status: fixed
fixed_at: 2026-12-17
fixed_commit: 82f1707
source_files:
  - TaiNgheVN.Web/Controllers/AccountController.cs
  - TaiNgheVN.Web/Controllers/CheckoutController.cs
  - TaiNgheVN.Web/Views/Account/OrderDetails.cshtml
  - TaiNgheVN.Web/Views/Account/MyOrders.cshtml
tags:
  - audit/order
  - audit/issue
  - dimension/business-logic
  - dimension/data-integrity
---

# ISSUE-ORDER-001 — Khách hủy được đơn MoMo đang Pending; MoMo IPN sau đó bị bỏ qua → tiền bị trừ nhưng đơn Cancelled

## Summary
`AccountController.CancelOrder` cho phép chủ đơn hủy **mọi** đơn `Pending` bất kể `PaymentMethod`. Với đơn `MoMo`, sau khi tạo đơn, khách có thể vừa quét QR/thanh toán ở tab MoMo vừa bấm "Hủy đơn" (nút vẫn hiện ở `Account/OrderDetails`). Khi IPN/Return/Query của MoMo về sau, `ConfirmMoMoOrderIfPendingAsync` thấy `Status != Pending` nên bỏ qua (`return false`), IPN vẫn trả `204`. Kết quả: tiền đã bị trừ, đơn `Cancelled`, kho đã hoàn, coupon đã trả lượt — không có log đối soát hay luồng hoàn tiền.

## Severity rationale
High: mất tiền khách + sai lệch kho/doanh thu; xảy ra ở race thực tế giữa 2 tab (trang Success đang poll + tab MoMo). Không cần quyền đặc biệt, chỉ cần thao tác hợp lệ của customer. Không có cơ chế tự phục hồi vì IPN bỏ qua im lặng.

## Evidence (`[Verified]` từ source)
- `TaiNgheVN.Web/Controllers/AccountController.cs:475-479` — `CancelOrder` chỉ lọc `o.Id == id && o.UserId == user.Id && o.Status == OrderStatus.Pending`; **không kiểm tra `o.PaymentMethod`** (không loại MoMo/BankTransfer).
- `AccountController.cs:507-514` — hoàn kho (`_stock.ReturnOnCancelAsync`) + trả lượt coupon (`TimesUsed - 1`) ngay khi hủy.
- `TaiNgheVN.Web/Views/Account/OrderDetails.cshtml:238-246` — nút "Hủy đơn" hiển thị cho mọi đơn `Pending` (kể cả MoMo Pending, cùng lúc với nút "Thanh toán MoMo" ở `127-136`); `Views/Account/MyOrders.cshtml:139-147` cũng vậy.
- `TaiNgheVN.Web/Controllers/CheckoutController.cs:668-671` — `ConfirmMoMoOrderIfPendingAsync`: `if (order.PaymentMethod != PaymentMethod.MoMo || order.Status != OrderStatus.Pending) return false;` → không ghi nhận giao dịch, không log.
- `CheckoutController.cs:796-807` — `MoMoIpn` với `ResultCode == 0` gọi `ConfirmMoMoOrderIfPendingAsync` (trả false bị bỏ qua) rồi vẫn `return NoContent()` (204 ack MoMo).
- `CheckoutController.cs:754-760` — `MoMoReturn` tương tự: `await ConfirmMoMoOrderIfPendingAsync(...)` không kiểm tra kết quả, vẫn set `TempData["Success"]` "Thanh toán MoMo thành công!" trên đơn đã Cancelled.
- `CheckoutController.cs:591-629` — `TrySyncMoMoOrderStatusAsync` chỉ chạy khi `Status == Pending`, nên đơn đã Cancelled không bao giờ được đối soát.
- Không có trạng thái/flow refund trong `OrderStatus` (`TaiNgheVN.Core/Entities/Order.cs:67-75`).

## Expected vs Actual
- **Expected**: (a) Đơn online Pending chỉ được hủy khi chưa có giao dịch thanh toán (hoặc hủy phải đi kèm đối soát/hoàn tiền); (b) nếu MoMo báo đã thanh toán cho đơn đã hủy thì phải ghi nhận giao dịch, log cảnh báo/refund, không ack im lặng; (c) UI không cho khách hủy đơn MoMo đang chờ thanh toán mà không cảnh báo.
- **Actual**: Khách hủy được đơn MoMo Pending; kho hoàn + coupon trả; IPN/Return sau đó bị bỏ qua; tiền MoMo bị trừ ngoài hệ thống; đơn vẫn `Cancelled`.

## Failure scenario & impact
1. Khách đặt đơn MoMo (`Status=Pending`), trang Success hiện QR + tự poll mỗi 3s.
2. Khách mở MoMo test app quét QR thành công (tiền bị trừ) nhưng chưa kịp IPN/Return.
3. Khách mở lại `Account/MyOrders` (hoặc tab khác) bấm "Hủy" → `CancelOrder` thành công: kho + coupon hoàn.
4. MoMo IPN gọi `MoMoIpn`: `Status != Pending` → `ConfirmMoMo...` trả false → controller trả `204`.
5. Đơn Cancelled, khách mất tiền, không có log/bản ghi giao dịch nào; admin không biết để hoàn tiền. Nếu đơn Cancelled có tồn kho đã được hoàn rồi bán lại → không sai kho, nhưng doanh thu/đối soát MoMo lệch.

## Drift dimension
- **Business logic consistency**: guard hủy đơn không tính đến trạng thái thanh toán online.
- **Edge cases / data integrity**: race giữa cancel và payment confirm; mất dữ liệu giao dịch thanh toán.

## Recommended fix
- Trong `AccountController.CancelOrder` (và UI `OrderDetails`/`MyOrders`): chỉ cho khách tự hủy khi `Pending` **và** `PaymentMethod == COD` (hoặc thêm cờ "chưa phát sinh giao dịch MoMo"); với MoMo/BankTransfer, yêu cầu liên hệ admin hoặc chỉ cho hủy nếu chưa từng `CreatePaymentAsync` (cần lưu trạng thái payment attempt).
- Trong `ConfirmMoMoOrderIfPendingAsync`/`MoMoIpn`/`MoMoReturn`: nếu đơn đã `Cancelled` nhưng MoMo báo thanh toán thành công → ghi `OrderLog` cảnh báo (PerformedBy="MoMo IPN (orphan)"), không ack im lặng; tạo/quy trình refund hoặc trạng thái `RefundPending`.
- IPN nên trả response khác biệt hoặc lưu bản ghi giao dịch orphan để admin đối soát.

## Verification steps
1. Tạo đơn MoMo Pending; gọi `POST /Account/CancelOrder/{id}` → quan sát hiện vẫn thành công (bug repro).
2. Giả lập `POST /Checkout/MoMoIpn` hợp lệ (ResultCode=0, đúng chữ ký/amount) cho đơn vừa hủy → kiểm tra không có `OrderLog` nào ghi nhận giao dịch, đơn vẫn `Cancelled`, HTTP 204.
3. Sau fix: cancel phải bị từ chối với đơn MoMo (hoặc chuyển `RefundPending`), IPN phải tạo log giao dịch orphan; thêm test hồi quy trong `TaiNgheVN.Tests`.

## Links
- [[FLOW-ORDER-01_checkout-order-finalization]]
- [[FLOW-ORDER-02_order-status-state-machine]]
- [[FLOW-ORDER-03_order-views-and-api]]
- [[01-System-Design-Map]]
- [[00-Audit-Dashboard]]

## Fix Verification
- **Status:** fixed (wave 3) · **fix commit:** `82f1707` (rework, nối tiếp `3a8bf36`) · **red commit:** `7ad920d` + follow-up red `e19e4c7`
- **Reject → rework:** critic-1 reject lần đầu (seq 170) → worker rework `82f1707` → prover-order PASS (seq 172) → critic-1 PASS (seq 174).
- **Files changed (summary):** `TaiNgheVN.Web/Services/OrderCancellationPolicy.cs` (mới — policy hủy đơn theo payment method/trạng thái), `TaiNgheVN.Web/Controllers/AccountController.cs` (CancelOrder dùng policy), `TaiNgheVN.Web/Areas/Admin/Controllers/OrdersController.cs`, `TaiNgheVN.Web/Controllers/CheckoutController.cs` (xử lý MoMo confirm/IPN cho đơn đã hủy), `TaiNgheVN.Web/Views/Account/OrderDetails.cshtml`, `MyOrders.cshtml`, `TaiNgheVN.Web/Views/Admin/Orders/Details.cshtml`, `TaiNgheVN.Tests/AuditFix_ISSUE_ORDER-001_Tests.cs` (mới).
- **Commands + raw result:**
  - Targeted `AuditFix_ISSUE_ORDER_001_Tests` → Total 28, Passed 28, Failed 0, Skipped 0.
  - Integrator wave 3 (seq 176, HEAD `4f6b570`): build succeeded 0 errors (1 warning CS8602 có sẵn), `Passed: 369, Failed: 0, Skipped: 0, Total: 369`; same 12 migrations coherent.
- **Gate confirmations:** prover-order PASS (seq 172) · critic-1 PASS (seq 174, sau reject seq 170) · integrator-test wave 3 PASS (seq 176).
- **Aliases resolved:** none.

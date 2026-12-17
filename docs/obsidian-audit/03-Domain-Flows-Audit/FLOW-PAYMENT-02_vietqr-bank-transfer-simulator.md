---
id: FLOW-PAYMENT-02
type: domain-flow
severity: High
status: audited
source_files:
  - TaiNgheVN.Web/Controllers/CheckoutController.cs
  - TaiNgheVN.Core/Models/VietQrOptions.cs
  - TaiNgheVN.Web/Controllers/PaymentSimulatorController.cs
  - TaiNgheVN.Web/Views/PaymentSimulator/BankGateway.cshtml
  - TaiNgheVN.Web/Views/Checkout/Success.cshtml
  - TaiNgheVN.Web/Areas/Admin/Controllers/OrdersController.cs
  - TaiNgheVN.Web/Controllers/AccountController.cs
  - TaiNgheVN.Web/Services/StockService.cs
  - TaiNgheVN.Web/appsettings.json
  - TaiNgheVN.Web/appsettings.Production.json
tags:
  - audit/payment
  - audit/flow
  - flow/vietqr
---

# FLOW-PAYMENT-02 — BankTransfer / VietQR, xác nhận thủ công & PaymentSimulator

## Actors & preconditions
- Customer đã đăng nhập, order `PaymentMethod=BankTransfer`, `Status=Pending`, sở hữu order.
- Nhánh A: `VietQR` cấu hình đủ `BankId/AccountNo/AccountName` (`VietQrOptions.cs:20-23`) → hiển thị QR `img.vietqr.io` trên Success.
- Nhánh B: `VietQR` chưa cấu hình (mặc định `appsettings.json:44-50` để trống `AccountNo/AccountName`; `appsettings.Production.json` không bổ sung) → redirect `PaymentSimulator/BankGateway`.

## Sequence diagram (actual code)
```mermaid
sequenceDiagram
  autonumber
  actor C as Customer
  participant CC as CheckoutController
  participant DB as AppDbContext
  participant VQ as VietQrOptions/img.vietqr.io
  participant PS as PaymentSimulatorController
  participant A as Admin OrdersController

  C->>CC: POST PlaceOrder (BankTransfer)
  CC->>DB: transaction: trừ kho + coupon++ + Order(Pending) + commit
  alt VietQR IsConfigured
    CC-->>C: Redirect /Checkout/Success?orderId
    C->>CC: GET Success (Pending + BankTransfer)
    CC-->>C: VietQrImageUrl + transferContent "TAINGHEVN {id}" + form báo CK
    C->>CC: POST ConfirmBankTransferNotice(orderId)
    CC->>DB: kiểm tra OrderLog PerformedBy="Customer VietQR"; nếu chưa có thì add log + SaveChanges
    CC->>A: SignalR new Order count=0 paymentMethod="VietQR" (signal realtime)
    CC-->>C: Redirect Success
  else VietQR not configured
    CC-->>C: Redirect /PaymentSimulator/BankGateway?orderId&amount&returnUrl
    C->>PS: GET BankGateway (Authorize + ownership + SafeLocalReturnUrl)
    PS-->>C: View QR fake + auto 3s -> PaymentCallback?status=Success
    C->>CC: GET /Checkout/PaymentCallback?orderId&status=Success&txnId
    CC-->>C: TempData success + Redirect Success (KHÔNG đổi Status)
  end
  A->>DB: POST UpdateStatus(orderId, Confirmed) — không kiểm tra chứng từ thanh toán
```

## State diagram
```mermaid
stateDiagram-v2
  [*] --> Pending: PlaceOrder(BankTransfer)
  Pending --> Pending: ConfirmBankTransferNotice (chỉ ghi OrderLog)
  Pending --> Pending: PaymentSimulator callback (chỉ TempData)
  Pending --> Confirmed: Admin UpdateStatus (thủ công, không bằng chứng thanh toán)
  Pending --> Cancelled: Customer CancelOrder (kể cả đã báo CK)
  Pending --> Cancelled: Admin UpdateStatus
  Confirmed --> Processing --> Shipped --> Delivered: Admin
  Confirmed --> Cancelled: Admin
  Processing --> Cancelled: Admin
```

## Step-by-step path & evidence
1. `PlaceOrder` nhánh BankTransfer (`CheckoutController.cs:551-560`): nếu `_vietQrOptions.IsConfigured` redirect Success; ngược lại build `callbackUrl` + redirect `PaymentSimulator/BankGateway` với `amount=grandTotal`.
2. `PlaceOrderJson` nhánh BankTransfer (`CheckoutController.cs:1175-1180`) tương tự, trả `redirectUrl`.
3. `PaymentSimulatorController.BankGateway` (`PaymentSimulatorController.cs:27-45`): `[Authorize]` class (`14`), ownership check (`31-32`), bỏ qua `amount` từ query và dùng `order.DiscountedTotal` (`42`), `SafeLocalReturnUrl` và bắt `returnUrl` phải bắt đầu bằng `/Checkout/PaymentCallback?orderId={id}` (`36-39`), sinh `TransactionId` ngẫu nhiên chỉ để hiển thị (`44`).
4. View `BankGateway.cshtml`: nhãn "Cổng thanh toán mô phỏng cho môi trường phát triển" (`105`), nút Success/Failed (`148-153`), auto sau 3s gọi `complete('Success')` (`174-181`), redirect `returnUrl + status + txnId` (`202-205`). Không có POST nào tới server để xác nhận.
5. `CheckoutController.PaymentCallback` GET (`810-821`): chỉ set `TempData` và redirect `Success`; **không** kiểm tra signature/ownership/amount, **không** cập nhật `Order.Status`/`OrderLog`.
6. Nhánh VietQR: `Success` GET (`1220-1228`) build `VietQrImageUrl = https://img.vietqr.io/image/{bank}-{acc}-{tpl}.png?amount=DiscountedTotal&addInfo=TAINGHEVN{id}` (`VietQrOptions.cs:25-41`), `BankTransferNotified` = có OrderLog `PerformedBy=="Customer VietQR"` (`1227`).
7. `ConfirmBankTransferNotice` POST antiforgery + rate limit (`1234`): ownership (`1240-1241`), guard `PaymentMethod==BankTransfer && Status==Pending` (`1243-1246`), idempotent bằng `AnyAsync(OrderLog...)` (`1248`), ghi log `OldStatus=NewStatus=order.Status` (`1252-1260`), SignalR tới group `Admins` (`1263-1279`), `TempData["Success"]` (`1282`).
8. Admin xác nhận: `Admin/OrdersController.UpdateStatus` (`89-184`) chuyển `Pending→Confirmed` hợp lệ (`296`) bằng conditional ExecuteUpdate (`116-129`); không kiểm tra `PaymentMethod`, không yêu cầu mã giao dịch/chứng từ ngân hàng; log trạng thái (`166-179`).
9. Customer hủy: `AccountController.CancelOrder` (`469-531`) chỉ yêu cầu `Status==Pending` (`477-479`), hoàn kho (`507`) + trả coupon (`509-514`) — không quan tâm đã có log "Customer VietQR" hay chưa.

## Guards / transactions / validation
| Guard | Evidence | Trạng thái |
|---|---|---|
| Ownership ở BankGateway/Success/ConfirmBankTransferNotice | `PaymentSimulatorController.cs:31-32`; `CheckoutController.cs:1195-1197, 1240-1241` | [Verified] nhất quán |
| Amount không tin client | `PaymentSimulatorController.cs:34-42`; `VietQrOptions.cs:31-41` dùng `order.DiscountedTotal` | [Verified] |
| Safe local returnUrl | `PaymentSimulatorController.cs:36-39`; `ControllerUrlHelpers.cs:42-55` | [Verified] |
| Antiforgery + rate limit cho ConfirmBankTransferNotice | `CheckoutController.cs:1234`; `Program.cs:99-108` | [Verified] |
| Idempotent notice | `CheckoutController.cs:1248-1249` | [Verified] nhưng race (xem [[ISSUE-PAYMENT-012_vietqr-notice-log-state-race]]) |
| Cập nhật trạng thái khi simulator callback | `CheckoutController.cs:810-821` | **Thiếu hoàn toàn** |
| Phân biệt đã nhận tiền vs chưa | `Order.cs:5-65` | **Thiếu** — [[ISSUE-PAYMENT-002_no-payment-state-status-conflation]] |

## Breakpoints / missing guards
- PaymentSimulator + PaymentCallback hoạt động ở **mọi môi trường**, không gate `IsDevelopment()`; với config mặc định mọi đơn BankTransfer rơi vào đây và "thanh toán thành công" ảo nhưng đơn vẫn Pending (`PaymentSimulatorController.cs:14-46`, `CheckoutController.cs:810-821`, [[ISSUE-PAYMENT-001_simulator-noop-callback]]).
- Không lưu payment status/transaction; Admin `Confirmed` không có bằng chứng nhận tiền; `ConfirmBankTransferNotice` chỉ là self-report trong OrderLog (`CheckoutController.cs:1252-1260`, [[ISSUE-PAYMENT-002_no-payment-state-status-conflation]]).
- Customer có thể hủy đơn Pending sau khi đã báo chuyển khoản → hoàn kho/trả coupon trong khi tiền có thể đang về tài khoản (`AccountController.cs:477-514`) — hệ quả của việc thiếu payment state ([[ISSUE-PAYMENT-002_no-payment-state-status-conflation]]).
- Notice dùng `OrderLog.PerformedBy` string làm state, check-then-add không transaction → 2 POST đồng thời tạo log + SignalR trùng ([[ISSUE-PAYMENT-012_vietqr-notice-log-state-race]]).
- Order BankTransfer Pending không có hạn chót/đối soát tự động (không có BackgroundService/hosted service trong repo) — [[ISSUE-PAYMENT-007_unpaid-pending-order-no-expiry]].
- UI luôn hiển thị option "Chuyển khoản ngân hàng (VietQR)" dù chưa cấu hình, khiến khách chọn đường simulator (`Checkout/Index.cshtml:181-188`, [[ISSUE-PAYMENT-008_unconfigured-methods-still-offered]]).
- SignalR notice dùng payload `itemCount=0`, `paymentMethod="VietQR"` khác payload `NewOrder` chuẩn (`CheckoutController.cs:826-835` vs `1265-1273`) — [Verified] lệch nhỏ, FE admin có thể hiển thị "0 sản phẩm".

## Linked issues
- [[ISSUE-PAYMENT-001_simulator-noop-callback]]
- [[ISSUE-PAYMENT-002_no-payment-state-status-conflation]]
- [[ISSUE-PAYMENT-007_unpaid-pending-order-no-expiry]]
- [[ISSUE-PAYMENT-008_unconfigured-methods-still-offered]]
- [[ISSUE-PAYMENT-012_vietqr-notice-log-state-race]]

Nguồn: [[01-System-Design-Map]] · Tổng hợp: [[00-Audit-Dashboard]]

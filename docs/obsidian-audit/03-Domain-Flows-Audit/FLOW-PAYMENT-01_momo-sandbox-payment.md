---
id: FLOW-PAYMENT-01
type: domain-flow
severity: High
status: audited
source_files:
  - TaiNgheVN.Web/Controllers/CheckoutController.cs
  - TaiNgheVN.Infrastructure/Services/MoMoPaymentService.cs
  - TaiNgheVN.Infrastructure/Services/MoMoOptions.cs
  - TaiNgheVN.Core/Models/MoMoModels.cs
  - TaiNgheVN.Core/Interfaces/IMoMoPaymentService.cs
  - TaiNgheVN.Web/Views/Checkout/Success.cshtml
  - TaiNgheVN.Web/Program.cs
tags:
  - audit/payment
  - audit/flow
  - flow/momo
---

# FLOW-PAYMENT-01 — MoMo Sandbox (create / return / IPN / query)

## Actors & preconditions
- Customer đã đăng nhập (cookie Identity; `CheckoutController` có `[Authorize]` class-level — `CheckoutController.cs:26`).
- Giỏ hàng hợp lệ, giá/tồn kho tính lại từ DB; user sở hữu order.
- `MoMo:PartnerCode/AccessKey/SecretKey/Endpoint` phải có giá trị (`MoMoPaymentService.cs:314-318`); mặc định `appsettings.json:52-60` để trống.
- Số tiền `order.DiscountedTotal` trong `[MinAmount=1_000, MaxAmount=50_000_000]` (`MoMoOptions.cs:24-25`, `MoMoPaymentService.cs:57-62`).

## Sequence diagram (actual code)
```mermaid
sequenceDiagram
  autonumber
  actor C as Customer
  participant CC as CheckoutController
  participant DB as AppDbContext
  participant MS as MoMoPaymentService
  participant M as MoMo Gateway

  C->>CC: POST PlaceOrder / PlaceOrderJson (PaymentMethod=MoMo)
  CC->>DB: BeginTransaction; DeductForSaleAsync; coupon TimesUsed++; Add Order(Pending); Commit
  CC->>CC: Clear cart; remove coupon session; NotifyAdmin; Send email
  CC->>MS: CreatePaymentAsync(order, redirectUrl, ipnUrl)
  MS->>M: POST /v2/gateway/api/create (HMAC-SHA256)
  M-->>MS: resultCode, payUrl, qrCodeUrl, deeplink
  MS-->>CC: MoMoCreatePaymentResult (orderId=TNV_{id}_{timestamp})
  CC->>CC: StoreMoMoSession(Session MoMoPay_{id} + static LatestMoMoOrderIds)
  CC-->>C: Redirect /Checkout/Success?orderId=id

  par MoMo server-to-server
    M->>CC: POST /Checkout/MoMoIpn (AllowAnonymous, signature)
    CC->>CC: VerifyCallbackSignature + TryParseOrderId + amount == DiscountedTotal
    CC->>DB: if ResultCode==0 ConfirmMoMoOrderIfPendingAsync -> Status=Confirmed, OrderLog
  and Browser redirect
    M-->>C: GET /Checkout/MoMoReturn?payload+sig
    C->>CC: MoMoReturn
    CC->>CC: verify sig + parse + ownership + amount
    CC->>DB: ResultCode==0 -> ConfirmMoMoOrderIfPendingAsync
  and Success page polling
    C->>CC: GET /Checkout/Success / GET /Checkout/PaymentStatus
    CC->>MS: TrySyncMoMoOrderStatusAsync -> QueryPaymentAsync
    MS->>M: POST /v2/gateway/api/query
    M-->>MS: resultCode, amount, transId
    CC->>DB: IsPaid && amount match -> ConfirmMoMoOrderIfPendingAsync
  end
```

## State diagram (Order.Status — không có PaymentStatus riêng)
```mermaid
stateDiagram-v2
  [*] --> Pending: PlaceOrder (mọi phương thức)
  Pending --> Confirmed: MoMoReturn / MoMoIpn / Query sync (chỉ PaymentMethod=MoMo)
  Pending --> Confirmed: Admin UpdateStatus (không kiểm tra đã thanh toán)
  Pending --> Cancelled: Customer/Admin CancelOrder (hoàn kho + trả coupon)
  Confirmed --> Processing: Admin
  Processing --> Shipped: Admin
  Shipped --> Delivered: Admin (+ cộng PointsEarned)
  Confirmed --> Cancelled: Admin
  Processing --> Cancelled: Admin
```

## Step-by-step path & evidence
1. `PlaceOrder` (`CheckoutController.cs:344-563`): validate PaymentMethod enum (`406-415`), tạo order + trừ kho + tăng `Coupon.TimesUsed` trong transaction rồi commit (`CreateOrderAsync`, `275-331`). Sau khi commit mới gọi `CreatePaymentAsync` (`536-548`); nếu thành công lưu session/static (`StoreMoMoSession`, `570-576`) và redirect `Success`; nếu thất bại chỉ set `TempData["Error"]` và vẫn redirect `Success` (`546-547`).
2. `PlaceOrderJson` tương tự (`1159-1174`), trả JSON `momoPayUrl/momoQrCodeUrl/paymentError` (`1185`).
3. `PayWithMoMo` (`690-721`): chỉ cho order `PaymentMethod==MoMo && Status==Pending`, tạo giao dịch mới **không hủy giao dịch cũ**.
4. `Success` GET (`1189-1231`): nếu MoMo + Pending gọi `TrySyncMoMoOrderStatusAsync` (`1203-1206`), đọc session `MoMoPay_{id}` để dựng QR (`1208-1218`).
5. `PaymentStatus` GET (`974-989`): ownership check 403 JSON (`979-981`), nếu MoMo + Pending gọi sync (`983-986`).
6. `TrySyncMoMoOrderStatusAsync` (`591-629`): throttle 2s bằng static `LastMoMoQueryAt` (`600-603`), gọi `QueryPaymentAsync` (`605`), yêu cầu `IsPaid` (`606-607`) và `query.Amount == order.DiscountedTotal` (`609-614`), rồi `ConfirmMoMoOrderIfPendingAsync` (`620`).
7. `MoMoReturn` GET (`724-765`): verify HMAC + partnerCode (`727-732`), parse internal id (`734-738`), ownership 404 (`743-744`), amount mismatch reject (`746-752`), `ResultCode==0` mới confirm (`754-759`).
8. `MoMoIpn` POST AllowAnonymous + IgnoreAntiforgery (`768-771`): same verify/parse/amount checks (`773-794`), `ResultCode==0` confirm (`796-799`), non-zero chỉ log (`800-804`), trả `204` (`807`).
9. `ConfirmMoMoOrderIfPendingAsync` (`668-687`): guard `PaymentMethod==MoMo && Status==Pending` (`670`), set `Status=Confirmed`, thêm `OrderLog` với `PerformedBy` là nguồn gọi và Note chứa `transId` (`675-683`), `SaveChangesAsync` (`685`).

## Guards / transactions / validation
| Guard | Evidence | Trạng thái |
|---|---|---|
| Ownership order ở Success/Return/PayWithMoMo/PaymentStatus | `CheckoutController.cs:696-697, 743-744, 979-981, 1195-1197` | [Verified] nhất quán |
| HMAC-SHA256 callback + partnerCode + constant-time | `MoMoPaymentService.cs:216-244` | [Verified] đúng raw signature spec v2 |
| Amount server-side = `order.DiscountedTotal` ở Return/IPN/Query | `CheckoutController.cs:609-614, 746-752, 789-794` | [Verified] chống tamper số tiền |
| Parse format `TNV_{id}_{digits}` | `MoMoPaymentService.cs:246-261` | [Verified] |
| Antiforgery cho PlaceOrder/PayWithMoMo/CreatePayment | `CheckoutController.cs:343, 690, 953` | [Verified] |
| Rate limit `checkout` | `Program.cs:99-108`; `CheckoutController.cs:343, 690, 1024` | [Verified] có; **không** áp cho `MoMoReturn/MoMoIpn/CreatePayment/PaymentStatus` |
| Transaction/atomic confirm | `CheckoutController.cs:668-687` | **Thiếu** — xem [[ISSUE-PAYMENT-005_momo-confirm-race-and-duplicate-log]] |
| Lưu payment state/transaction riêng | `Order.cs:5-65`, `AppDbContext.cs:80-101` | **Thiếu** — xem [[ISSUE-PAYMENT-002_no-payment-state-status-conflation]] |

## Breakpoints / missing guards
- Không có trạng thái payment riêng; `Order.Status=Confirmed` vừa là "admin xác nhận" vừa là "đã thanh toán MoMo" (`CheckoutController.cs:674`; [[ISSUE-PAYMENT-002_no-payment-state-status-conflation]]).
- Mỗi lần tạo/retry MoMo sinh `TNV_{id}_{timestamp}` mới (`MoMoPaymentService.cs:64-66`); session chỉ giữ 1 `MoMoPay_{id}` (`570-576`) → giao dịch cũ vẫn hợp lệ, double-charge không phát hiện ([[ISSUE-PAYMENT-003_momo-multiple-transactions-double-pay]]).
- `CreatePayment` không check `Status==Pending` và không lưu MoMo session ([[ISSUE-PAYMENT-004_createpayment-missing-status-guard]]).
- `ConfirmMoMoOrderIfPendingAsync` không transaction/conditional update, chạy song song với Admin Cancel ([[ISSUE-PAYMENT-005_momo-confirm-race-and-duplicate-log]]).
- Trang Success coi mọi status khác `Pending` là đã thanh toán (kể cả `Cancelled`) (`Success.cshtml:320-341`) — [[ISSUE-PAYMENT-006_success-polling-cancelled-marked-paid]].
- Order Pending do MoMo lỗi/abandon giữ kho + coupon vô thời hạn, không có job hủy tự động ([[ISSUE-PAYMENT-007_unpaid-pending-order-no-expiry]]).
- Static `LatestMoMoOrderIds`/`LastMoMoQueryAt` + session in-memory: mất state khi restart/multi-instance, leak entry ([[ISSUE-PAYMENT-009_static-session-momo-state]]).
- GET `Success`/`PaymentStatus` mutate state + gọi MoMo query mỗi ~3s, không cap ([[ISSUE-PAYMENT-010_get-polling-side-effects-unbounded]]).
- `MoMoReturn` báo "Thành công" dù `Confirm...` trả false (order đã Cancelled); callback non-zero không ghi log/không dọn session ([[ISSUE-PAYMENT-014_momo-return-unconditional-success]]).
- `SaveChangesAsync` nhận `HttpContext.RequestAborted`; response HTTP status của MoMo create/query không kiểm tra ([[ISSUE-PAYMENT-013_requestaborted-cancel-and-http-status]]).
- UI luôn mời chọn MoMo dù chưa cấu hình; order đã tạo + trừ kho mới phát hiện thiếu config (`Checkout/Index.cshtml:172-179`, [[ISSUE-PAYMENT-008_unconfigured-methods-still-offered]]).

## Linked issues
- [[ISSUE-PAYMENT-002_no-payment-state-status-conflation]]
- [[ISSUE-PAYMENT-003_momo-multiple-transactions-double-pay]]
- [[ISSUE-PAYMENT-004_createpayment-missing-status-guard]]
- [[ISSUE-PAYMENT-005_momo-confirm-race-and-duplicate-log]]
- [[ISSUE-PAYMENT-006_success-polling-cancelled-marked-paid]]
- [[ISSUE-PAYMENT-007_unpaid-pending-order-no-expiry]]
- [[ISSUE-PAYMENT-008_unconfigured-methods-still-offered]]
- [[ISSUE-PAYMENT-009_static-session-momo-state]]
- [[ISSUE-PAYMENT-010_get-polling-side-effects-unbounded]]
- [[ISSUE-PAYMENT-013_requestaborted-cancel-and-http-status]]
- [[ISSUE-PAYMENT-014_momo-return-unconditional-success]]

Nguồn: [[01-System-Design-Map]] · Tổng hợp: [[00-Audit-Dashboard]]

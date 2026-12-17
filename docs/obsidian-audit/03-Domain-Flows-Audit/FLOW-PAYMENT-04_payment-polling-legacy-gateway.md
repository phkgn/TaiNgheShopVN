---
id: FLOW-PAYMENT-04
type: domain-flow
severity: Medium
status: audited
source_files:
  - TaiNgheVN.Web/Controllers/CheckoutController.cs
  - TaiNgheVN.Web/Views/Checkout/Success.cshtml
  - TaiNgheVN.Web/Views/Checkout/Index.cshtml
  - TaiNgheVN.Web/Controllers/PaymentSimulatorController.cs
  - TaiNgheVN.Web/Controllers/Api/OrdersApiController.cs
  - TaiNgheVN.Infrastructure/Services/MockPaymentService.cs
  - TaiNgheVN.Web/Program.cs
  - TaiNgheVN.Web/appsettings.Development.json
  - TaiNgheVN.Web/appsettings.json
  - TaiNgheVN.Web/appsettings.Production.json
  - test-plan.md
tags:
  - audit/payment
  - audit/flow
  - flow/polling
  - flow/legacy-gateway
---

# FLOW-PAYMENT-04 — Polling trạng thái, idempotency JSON, REST/API & legacy Mock/PaymentWebhook

## Actors & preconditions
- Customer đã đăng nhập trên trình duyệt (cookie + Session in-memory) cho các route MVC.
- Mobile/API client dùng JWT Bearer chỉ có `GET /api/orders`, `GET /api/orders/{id}` (`OrdersApiController.cs:10-12, 27-68`).

## Sequence diagram — Success polling & JSON checkout
```mermaid
sequenceDiagram
  autonumber
  actor C as Customer Browser
  participant CC as CheckoutController
  participant DB as AppDbContext
  participant M as MoMo Query API

  C->>CC: GET /Checkout/Success?orderId
  CC->>DB: GetByIdWithItemsAsync + ownership
  CC->>CC: Nếu MoMo + Pending -> TrySyncMoMoOrderStatusAsync (throttle 2s)
  CC->>M: POST /v2/gateway/api/query (nếu có momoOrderId)
  C->>CC: Poll mỗi 3s GET /Checkout/PaymentStatus?orderId
  CC->>DB: ownership; nếu MoMo+Pending -> query MoMo -> có thể ghi Status=Confirmed
  CC-->>C: {success, orderId, status, total}
  C->>C: JS nếu status != "Pending" -> markPaid(status) hiển thị "Thanh toán thành công"

  C->>CC: POST /Checkout/PlaceOrderJson (X-Idempotency-Key)
  CC->>CC: Session["Idem_{key}"] -> nếu có trả lại order cũ
  CC->>CC: InFlightOrders.TryAdd("{userId}:{key}")
  CC-->>C: {success, orderId, redirectUrl, paymentError, momoPayUrl...}

  C->>CC: POST /Checkout/CreatePayment?orderId
  alt PaymentMethod=MoMo
    CC->>M: CreatePaymentAsync (không check Status, không lưu session)
  else khác
    CC->>CC: IPaymentGateway.ProcessPayment -> MockPaymentService luôn Success 1s
  end
  CC-->>C: {success, txnId, paymentUrl}

  participant Hook as Payment Gateway Webhook
  Hook->>CC: POST /Checkout/PaymentWebhook {secret, orderId...}
  CC->>CC: So sánh secret constant-time; KHÔNG đổi trạng thái; trả {success:true}
```

## Step-by-step path & evidence
1. `Success` GET (`CheckoutController.cs:1189-1231`) ownership (`1195-1197`), gọi MoMo sync nếu Pending (`1203-1206`).
2. `PaymentStatus` GET (`974-989`) ownership 403 JSON (`979-981`), sync MoMo (`983-986`), trả `{success, orderId, status, total}` (`988`).
3. `Success.cshtml` JS (`292-357`): `checkStatus()` fetch `PaymentStatus` (`333-343`), điều kiện `status !== 'Pending'` gọi `markPaid` (`339-341`); `markPaid` (`320-331`) xóa panel thanh toán, hiển thị check + "Thanh toán thành công"; poll `setInterval 3000` (`353-355`) + `focus`/`visibilitychange` (`348-351`).
4. `PlaceOrderJson` (`1025-1186`): idempotency key từ header `X-Idempotency-Key` (`1028`), cache `Session["Idem_"+key]` (`1032-1038`), static `InFlightOrders` lock (`1127-1129`), validate phone `VnPhone.IsValid` (`1065-1066`), enum payment (`1068-1069`), tạo order + payment (`1135-1185`).
5. `Checkout/Index.cshtml` (`364-392`): sinh `idempotencyKey` client (crypto.randomUUID), disable nút khi submit; không sinh lại khi server trả lại view lỗi? key cố định trong DOM/lần render — [Verified] lần render mới sinh key mới.
6. `CreatePayment` (`952-971`): ownership (`958-959`), MoMo → tạo giao dịch mới trả JSON (`960-966`) **không** kiểm tra `order.Status`, **không** `StoreMoMoSession`; phương thức khác → `_paymentGateway.ProcessPayment(order)` (`968-970`) trả `paymentUrl` tới `PaymentSimulator/BankGateway`.
7. `MockPaymentService.ProcessPayment` (`MockPaymentService.cs:11-23`): delay 1s, luôn `PaymentResult.Success` với `MOCK-...`, message dùng `order.Total` (chưa giảm giá/ship).
8. `PaymentWebhook` (`991-1013`): AllowAnonymous + IgnoreAntiforgery; đọc `Payment:WebhookSecret` (`999`), so sánh constant-time (`1003-1006`); order lookup (`1008`); **không** cập nhật gì, trả `{success:true}` (`1011-1012`).
9. Config: `appsettings.Development.json:2-4` chứa `Payment:WebhookSecret = "dev-only-webhook-secret-change-me"`; `appsettings.json` và `appsettings.Production.json` không có section `Payment` → production webhook luôn 401 [Verified theo file cấu hình, chưa xét env override [Unverified]].
10. API: `OrdersApiController` chỉ GET, map `status`/`payment` string (`41, 62`); không có endpoint tạo thanh toán/query trạng thái cho JWT client; các action `CreatePayment/PaymentStatus/PaymentWebhook` là MVC conventional routes `/Checkout/*` dù comment ghi `api/payment/*` (`CheckoutController.cs:952, 973, 991`; route map `Program.cs:527-533`).
11. Ghi chú kiểm thử: `test-plan.md:91` kỳ vọng C08 "Checkout BankTransfer | redirect PaymentSimulator, callback success" — thực tế callback chỉ set `TempData`, không xác nhận thanh toán/không đổi trạng thái (`CheckoutController.cs:810-821`) → test plan chỉ kiểm tra UI, che lệch contract [Verified].

## Guards / transactions / validation
| Guard | Evidence | Trạng thái |
|---|---|---|
| Ownership PaymentStatus/Success/CreatePayment | `CheckoutController.cs:958-959, 979-981, 1195-1197` | [Verified] |
| Antiforgery PlaceOrderJson | `CheckoutController.cs:1024` | [Verified] |
| Idempotency (Session + static lock) | `CheckoutController.cs:180, 357-363, 1032-1038, 1127-1129` | [Verified] một phần — process/session-local |
| Webhook secret fail-closed khi thiếu | `CheckoutController.cs:1000-1001` | [Verified] nhưng route no-op |
| Rate limit checkout | `Program.cs:99-108`; `CheckoutController.cs:343, 690, 1024, 1234` | [Verified]; không áp cho CreatePayment/PaymentStatus/PaymentWebhook/momo callbacks |
| Global rate limit 200/phút/IP | `Program.cs:77-86` | [Verified] |

## Breakpoints / missing guards
- Polling JS coi mọi status ≠ Pending (kể cả `Cancelled`) là thanh toán thành công → [[ISSUE-PAYMENT-006_success-polling-cancelled-marked-paid]].
- `CreatePayment` không check trạng thái đơn + không lưu MoMo session → [[ISSUE-PAYMENT-004_createpayment-missing-status-guard]].
- Legacy `IPaymentGateway`/`MockPaymentService` + `PaymentWebhook` no-op, secret dev trong repo, comment route `api/payment/*` sai → [[ISSUE-PAYMENT-011_legacy-mock-webhook-route-drift]].
- Static `LatestMoMoOrderIds/LastMoMoQueryAt` + Session `MoMoPay_{id}` per-process → [[ISSUE-PAYMENT-009_static-session-momo-state]].
- GET có side effect + polling 3s gọi MoMo query ngoài → [[ISSUE-PAYMENT-010_get-polling-side-effects-unbounded]].
- Cancellation token `HttpContext.RequestAborted` truyền vào MoMo/DB write → [[ISSUE-PAYMENT-013_requestaborted-cancel-and-http-status]].
- Không có payment endpoint cho mobile JWT API (`OrdersApiController` chỉ đọc) — [Verified]; xem [[ISSUE-PAYMENT-011_legacy-mock-webhook-route-drift]].

## Linked issues
- [[ISSUE-PAYMENT-004_createpayment-missing-status-guard]]
- [[ISSUE-PAYMENT-006_success-polling-cancelled-marked-paid]]
- [[ISSUE-PAYMENT-009_static-session-momo-state]]
- [[ISSUE-PAYMENT-010_get-polling-side-effects-unbounded]]
- [[ISSUE-PAYMENT-011_legacy-mock-webhook-route-drift]]
- [[ISSUE-PAYMENT-013_requestaborted-cancel-and-http-status]]

Nguồn: [[01-System-Design-Map]] · Tổng hợp: [[00-Audit-Dashboard]]

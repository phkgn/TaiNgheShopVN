---
id: FLOW-PAYMENT-03
type: domain-flow
severity: High
status: audited
source_files:
  - TaiNgheVN.Web/Controllers/CheckoutController.cs
  - TaiNgheVN.Web/Controllers/AccountController.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/OrdersController.cs
  - TaiNgheVN.Web/Services/StockService.cs
  - TaiNgheVN.Core/Entities/Order.cs
  - TaiNgheVN.Core/Entities/OrderLog.cs
  - TaiNgheVN.Core/Pricing/OrderMath.cs
  - TaiNgheVN.Infrastructure/Data/AppDbContext.cs
tags:
  - audit/payment
  - audit/flow
  - flow/order-state
---

# FLOW-PAYMENT-03 — Tạo đơn & hiệu ứng thanh toán (COD / online) trên kho, coupon, điểm, trạng thái

## Actors & preconditions
- Customer đã đăng nhập; giỏ có item; giá/tồn kho tính lại từ DB (`PriceCartAsync`, `CheckoutController.cs:186-220`).
- PaymentMethod ∈ {COD=0, BankTransfer=1, MoMo=2} (`Order.cs:77-82`).
- Mọi đơn mới tạo `Status=Pending` bất kể COD hay online (`CheckoutController.cs:257`).

## Sequence diagram — order side effects per payment result
```mermaid
sequenceDiagram
  autonumber
  actor C as Customer
  participant CC as CheckoutController
  participant DB as AppDbContext
  participant ST as StockService
  participant AD as Admin OrdersController

  C->>CC: POST PlaceOrder / PlaceOrderJson
  CC->>DB: PriceCartAsync + ResolveCouponAsync + stock check
  CC->>DB: BeginTransaction
  CC->>ST: DeductForSaleAsync(product, variant, qty) -> ExecuteUpdate stock>=qty + StockLog Sale
  CC->>DB: Coupon TimesUsed++ (conditional update) hoặc rollback
  CC->>DB: Add Order(Pending, DiscountedTotal, ShippingFee, PointsEarned, Coupon snapshots) + OrderItems + Save + commit
  CC->>CC: Clear cart + remove coupon session + email + SignalR NewOrder
  alt COD
    CC-->>C: Redirect Success (đơn Pending, thu tiền khi giao)
    AD->>DB: UpdateStatus Pending->Confirmed->Processing->Shipped->Delivered
    AD->>DB: Khi Delivered: buyer.MembershipPoints += PointsEarned
  else MoMo
    CC->>CC: CreatePaymentAsync (sau commit)
    CC-->>C: Pending, chờ IPN/Return/Query -> Status=Confirmed
  else BankTransfer
    CC-->>C: Pending, VietQR hoặc simulator; Admin tự Confirmed
  end
  alt Hủy Pending (Customer/Admin)
    CC->>ST: ReturnOnCancelAsync -> cộng lại stock + StockLog CancelReturn
    CC->>DB: Coupon TimesUsed-- nếu CouponCode != null
  end
```

## State diagram — shared status cho COD & online
```mermaid
stateDiagram-v2
  [*] --> Pending
  Pending --> Confirmed: Admin / MoMo callback
  Pending --> Cancelled: Customer hoặc Admin
  Confirmed --> Processing: Admin
  Confirmed --> Cancelled: Admin (hoàn kho + trả coupon)
  Processing --> Shipped: Admin
  Processing --> Cancelled: Admin
  Shipped --> Delivered: Admin (+ điểm)
  Delivered --> [*]
  Cancelled --> [*]
```

## Step-by-step path & evidence
1. `CreateOrderAsync` (`CheckoutController.cs:234-340`): `goodsTotal = OrderMath.GrandTotal(subtotal, membershipDiscount, couponDiscount)` (`239`), `grandTotal = goodsTotal + finalShippingFee` (`241`) → `Order.DiscountedTotal` (`259`); `PointsEarned = (int)(goodsTotal / 10_000)` (`253`).
2. Trong transaction (`275-331`): trừ kho nguyên tử bằng `ExecuteUpdate` có điều kiện `Stock >= qty` (`StockService.cs:62-106`); coupon conditional update (`296-301`, fallback non-relational `310-319`); `Order.Status=Pending` luôn (`257`); ghi `StockLog` rồi map `ReferenceId` sang `Order#{id}` (`328-329`); commit (`331`).
3. `PlaceOrder` sau commit: clear cart (`525`), xóa coupon session (`526-528`), notify SignalR + email (`531-532`), rồi mới gọi gateway MoMo (`536-548`) / simulator (`551-560`); lỗi gateway không rollback đơn/kho/coupon.
4. COD flow: không có bước thanh toán nào ở checkout; đơn Pending chờ admin xác nhận. Điểm chỉ cộng ở `Admin/OrdersController.UpdateStatus` khi `newStatus==Delivered` (`157-164`).
5. Hủy bởi Admin (`Admin/OrdersController.cs:136-155`): `ReturnOnCancelAsync` hoàn kho (`StockService.cs:132-164`), decrement `Coupon.TimesUsed` nếu `CouponCode` (`140-154`); log trạng thái (`167-179`).
6. Hủy bởi Customer (`AccountController.cs:469-531`): transaction + conditional update `Status==Pending` (`475-479`), hoàn kho (`507`), trả coupon (`509-514`), thêm `OrderLog` (`516-524`).
7. MoMo confirm (`CheckoutController.cs:668-687`): chỉ đổi `Status` + log, không thay đổi kho/coupon/điểm (kho đã trừ, coupon đã tăng lúc tạo đơn).
8. Admin transitions: `IsValidTransition` (`Admin/OrdersController.cs:292-305`) gồm `Pending→Confirmed`, `Confirmed→Processing/Cancelled`, `Processing→Shipped/Cancelled`, `Shipped→Delivered`; không có điều kiện theo `PaymentMethod` hay trạng thái thanh toán.

## Guards / transactions / validation
| Rule / effect | Evidence | Trạng thái |
|---|---|---|
| Trừ kho atomic theo `Stock>=qty` trong transaction đơn | `StockService.cs:66-76, 89-99`; `CheckoutController.cs:275-331` | [Verified] tốt |
| Coupon `MaxUsage/Expiry/IsActive` check lại + atomic increment | `CheckoutController.cs:222-232, 291-320` | [Verified] (non-relational branch reload + check OK) |
| Coupon trả khi hủy đơn | `Admin/OrdersController.cs:140-154`; `AccountController.cs:509-514` | [Verified] |
| Điểm chỉ cộng khi Delivered | `Admin/OrdersController.cs:158-164` | [Verified] |
| Hủy chỉ từ Pending (customer) / transition whitelist (admin) | `AccountController.cs:477-479`; `Admin/OrdersController.cs:292-305` | [Verified] |
| Thời hạn giữ kho/coupon cho đơn online chưa trả tiền | — không tồn tại field/job | **Thiếu** — [[ISSUE-PAYMENT-007_unpaid-pending-order-no-expiry]] |
| Phân tách trạng thái thanh toán vs xử lý đơn | `Order.cs:5-65` | **Thiếu** — [[ISSUE-PAYMENT-002_no-payment-state-status-conflation]] |
| Idempotency đơn | `CheckoutController.cs:357-363, 1032-1038`; static `InFlightOrders` `180` | Session/process-local, xem [[ISSUE-PAYMENT-009_static-session-momo-state]] & flow 04 |

## Breakpoints / missing guards
- COD, BankTransfer, MoMo dùng chung `Order.Status`; không thể biết đơn `Confirmed` đã thực sự thu tiền hay chưa → Admin có thể giao hàng cho đơn online chưa thanh toán ([[ISSUE-PAYMENT-002_no-payment-state-status-conflation]]).
- Đơn online Pending (MoMo lỗi, MoMo bỏ dở, BankTransfer chưa CK, simulator không callback state) giữ kho + coupon lượt dùng vô thời hạn, không có job hết hạn ([[ISSUE-PAYMENT-007_unpaid-pending-order-no-expiry]]).
- Hủy đơn sau khi khách đã báo CK VietQR vẫn được phép (`AccountController.cs:477-479`), hoàn kho/coupon trước khi admin đối soát ([[ISSUE-PAYMENT-002_no-payment-state-status-conflation]], [[FLOW-PAYMENT-02_vietqr-bank-transfer-simulator]]).
- MoMo confirm race với Admin Cancel: confirm dùng tracked `SaveChangesAsync` không điều kiện status, có thể ghi đè `Cancelled` sau khi kho/coupon đã hoàn ([[ISSUE-PAYMENT-005_momo-confirm-race-and-duplicate-log]]).
- `ConfirmMoMoOrderIfPendingAsync` không atomic khi Return/IPN/Query đồng thời → log trùng ([[ISSUE-PAYMENT-005_momo-confirm-race-and-duplicate-log]]).
- Thất bại tạo MoMo sau commit chỉ hiện `TempData` nhưng cart đã clear và coupon đã trừ; khách phải vào `PayWithMoMo` thủ công hoặc hủy đơn ([[ISSUE-PAYMENT-007_unpaid-pending-order-no-expiry]]).

## Linked issues
- [[ISSUE-PAYMENT-002_no-payment-state-status-conflation]]
- [[ISSUE-PAYMENT-005_momo-confirm-race-and-duplicate-log]]
- [[ISSUE-PAYMENT-006_success-polling-cancelled-marked-paid]]
- [[ISSUE-PAYMENT-007_unpaid-pending-order-no-expiry]]
- [[ISSUE-PAYMENT-009_static-session-momo-state]]

Nguồn: [[01-System-Design-Map]] · Tổng hợp: [[00-Audit-Dashboard]]

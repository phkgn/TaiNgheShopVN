---
id: FLOW-ORDER-02
type: domain-flow
severity: High
status: audited
source_files:
  - TaiNgheVN.Core/Entities/Order.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/OrdersController.cs
  - TaiNgheVN.Web/Areas/Admin/Views/Orders/Details.cshtml
  - TaiNgheVN.Web/Controllers/AccountController.cs
  - TaiNgheVN.Web/Controllers/CheckoutController.cs
  - TaiNgheVN.Web/Views/Account/OrderDetails.cshtml
  - TaiNgheVN.Web/Services/StockService.cs
  - TaiNgheVN.Web/Services/AuditLogger.cs
  - TaiNgheVN.Web/Controllers/ReturnsController.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/ReturnsController.cs
  - TaiNgheVN.Infrastructure/Data/AppDbContext.cs
tags:
  - audit/order
  - audit/flow
  - flow/order-state-machine
---

# FLOW-ORDER-02 — Order status state machine (customer + admin + payment)

## State diagram — toàn bộ transition endpoints thực tế

```mermaid
stateDiagram-v2
    [*] --> Pending: POST Checkout/PlaceOrder | PlaceOrderJson
    Pending --> Confirmed: POST /Admin/Orders/UpdateStatus (Admin,Manager)
    Pending --> Confirmed: MoMoReturn / MoMoIpn / MoMo Query (chỉ PaymentMethod=MoMo)
    Pending --> Cancelled: POST /Account/CancelOrder (owner — MỌI PaymentMethod)
    Pending --> Cancelled: POST /Admin/Orders/UpdateStatus
    Confirmed --> Processing: POST /Admin/Orders/UpdateStatus
    Confirmed --> Cancelled: POST /Admin/Orders/UpdateStatus (+ hoàn kho, trả coupon)
    Processing --> Shipped: POST /Admin/Orders/UpdateStatus
    Processing --> Cancelled: POST /Admin/Orders/UpdateStatus (+ hoàn kho, trả coupon)
    Shipped --> Delivered: POST /Admin/Orders/UpdateStatus (+ cộng MembershipPoints)
    Delivered --> [*]
    Cancelled --> [*]
    note right of Delivered
      Không có Refunded/Returned.
      RMA duyệt/hoàn tiền KHÔNG đổi Order.Status.
    end note
```

## Bảng transition endpoints & allowed transitions

| # | Endpoint | Actor / Authorization | Guard code | Cho phép | Side effects |
|---|---|---|---|---|---|
| 1 | `CheckoutController.PlaceOrder` / `PlaceOrderJson` (`CheckoutController.cs:254-273,344-563,1025-1186`) | `[Authorize]` user | tạo mới | → `Pending` | Trừ kho, +TimesUsed coupon, email, SignalR |
| 2 | `CheckoutController.ConfirmMoMoOrderIfPendingAsync` gọi từ `MoMoReturn` (`723-765`), `MoMoIpn` (`767-808`), `TrySyncMoMoOrderStatusAsync` (`591-629`) | MoMo signature / owner cookie / Poll owner | `PaymentMethod==MoMo && Status==Pending` (`670-671`) — **check in-memory, SaveChanges vô điều kiện** | `Pending → Confirmed` (MoMo) | Add `OrderLog` (nguồn "MoMo IPN/Return/Query") |
| 3 | `Areas.Admin.OrdersController.UpdateStatus` (`OrdersController.cs:87-184`) | `[Authorize(Roles="Admin,Manager")]` + antiforgery (`14-15,88`) | `IsValidTransition(oldStatus,newStatus)` (`292-305`): Pending→{Confirmed,Cancelled}; Confirmed→{Processing,Cancelled}; Processing→{Shipped,Cancelled}; Shipped→{Delivered}; else false. Atomic `ExecuteUpdate ... WHERE Status == oldStatus` trong transaction (`112-129`) | Như bảng trên | Cancel: `ReturnOnCancelAsync` + coupon `TimesUsed-1` (`135-155`); Delivered: cộng `MembershipPoints` (`157-164`); add `OrderLog` (`166-176`); `AuditLog` sau commit (`180`) |
| 4 | `AccountController.CancelOrder` (`AccountController.cs:468-531`) | `[Authorize]` + antiforgery; owner filter `o.UserId == user.Id` | `WHERE Status == Pending` atomic (`477-479`); không check `PaymentMethod` | `Pending → Cancelled` (mọi PaymentMethod) | `ReturnOnCancelAsync` (`507`), coupon `TimesUsed-1` (`509-514`), `OrderLog` Note "Khách hàng tự hủy đơn." (`516-524`), transaction (`475,527`) |
| 5 | `Areas.Admin.ReturnsController.Approve/Complete` (`ReturnsController.cs:59-111,129-141`) | Admin/Manager (Complete: Admin) | **Không đổi `Order.Status`** | — | Hoàn kho, revoke points, `ReturnRequest.Status`; Order vẫn `Delivered` |

## Sequence diagram — Admin UpdateStatus (happy path + cancel)

```mermaid
sequenceDiagram
    actor A as Admin/Manager
    participant AC as Admin.OrdersController
    participant DB as AppDbContext
    participant Stock as StockService
    participant Audit as AuditLogger

    A->>AC: POST /Admin/Orders/UpdateStatus (orderId, newStatus)
    AC->>DB: Load Order (Include OrderItems.Product) — SELECT ngoài transaction
    AC->>AC: IsValidTransition(oldStatus, newStatus)
    alt không hợp lệ
        AC-->>A: Redirect Details + TempData Error
    end
    AC->>DB: BEGIN TRANSACTION
    AC->>DB: ExecuteUpdate Orders SET Status=new WHERE Id=@id AND Status=@old
    alt updated == 0 (race)
        AC->>DB: ROLLBACK
        AC-->>A: Redirect Details + Error "vừa được thay đổi..."
    end
    opt newStatus == Cancelled
        AC->>Stock: ReturnOnCancelAsync(order) (cộng kho variant/product + StockLog CancelReturn)
        AC->>DB: ExecuteUpdate Coupons TimesUsed = TimesUsed-1 WHERE Code=... AND TimesUsed>0
    end
    opt newStatus == Delivered
        AC->>DB: buyer.MembershipPoints += order.PointsEarned
    end
    AC->>DB: Add OrderLog(old,new,performedBy) + SaveChanges
    AC->>DB: COMMIT
    AC->>Audit: LogStatusChangeAsync(...) (SaveChanges NGOÀI transaction)
    AC-->>A: Redirect Details + Success
```

## Sequence diagram — Customer CancelOrder + MoMo race

```mermaid
sequenceDiagram
    actor C as Customer
    participant ACC as AccountController
    participant DB as AppDbContext
    participant Stock as StockService
    participant MoMo as MoMo IPN/Return/Query
    participant CC as CheckoutController

    Note over C,CC: Đơn MoMo vừa tạo, Status=Pending, khách đang ở trang Success/quét QR
    C->>ACC: POST /Account/CancelOrder/{id}
    ACC->>DB: BEGIN; ExecuteUpdate Status=Cancelled WHERE Id AND UserId AND Status=Pending
    ACC->>Stock: ReturnOnCancelAsync (hoàn kho)
    ACC->>DB: Coupon TimesUsed-1; Add OrderLog Pending→Cancelled; COMMIT
    Note over ACC: Không kiểm tra PaymentMethod/đã thanh toán chưa
    MoMo->>CC: POST /Checkout/MoMoIpn (ResultCode=0, đã trừ tiền)
    CC->>DB: Load Order (Status=Cancelled)
    CC->>CC: ConfirmMoMoOrderIfPendingAsync: Status != Pending → return false
    CC-->>MoMo: 204 NoContent (bỏ qua, không log, không refund)
    Note over C,CC: Tiền đã bị trừ, đơn Cancelled, hàng đã hoàn kho — không có luồng đối soát/hoàn tiền
```

```mermaid
sequenceDiagram
    participant MoMo as MoMo IPN
    participant Cancel as Account.CancelOrder
    participant DB as SQLite Orders
    participant CC as ConfirmMoMoOrderIfPendingAsync

    par Cùng thời điểm
        Cancel->>DB: UPDATE Orders SET Status='Cancelled' WHERE Id=1 AND Status='Pending'
    and
        CC->>DB: SELECT Order (đọc Status='Pending')
        CC->>CC: set Status=Confirmed; add OrderLog; SaveChanges
        CC->>DB: UPDATE Orders SET Status='Confirmed' WHERE Id=1  (không predicate Status)
    end
    Note over DB: Order bị ghi đè Cancelled → Confirmed (không có concurrency token trên Order.Status, AppDbContext.cs:81-101)<br/>Trong khi Cancelled đã hoàn kho → nguy cơ oversell
```

## Guards / transaction
- **Transition guard (admin)**: `IsValidTransition` (`OrdersController.cs:292-305`) đúng như view mô tả (`Areas/Admin/Views/Orders/Details.cshtml:6-24`); transition lạ (Delivered→Cancelled, Cancelled→*, Shipped→Cancelled, self-transition) bị từ chối [Verified].
- **Atomic guard (admin)**: `ExecuteUpdateAsync ... WHERE Status == oldStatus` trong transaction (`112-129`) chặn 2 admin bấm đồng thời; test `ProductionHardeningTests.AdminUpdateStatus_AwardsPointsOnlyOnDelivered_AndCancelDoesNotDeductPriorPoints` (`155-220`) xác nhận không cộng điểm 2 lần và cancel không trừ điểm cũ [Verified].
- **Atomic guard (customer cancel)**: `ExecuteUpdate ... WHERE Status == Pending` trong transaction (`AccountController.cs:475-488`) [Verified].
- **Hoàn kho & coupon khi cancel**: Admin (`135-155`) + Customer (`507-514`), dùng `StockService.ReturnOnCancelAsync` (`StockService.cs:131-164`), có xử lý variant đã xóa; coupon decrement theo `Code` có `TimesUsed > 0`.
- **Cộng điểm khi Delivered**: chỉ ở Admin UpdateStatus (`157-164`); buyer null thì bỏ qua im lặng; `MembershipLevel`/`DiscountPercent` là computed từ `MembershipPoints` (`AppUser.cs:15-22`) nên không cần update riêng [Verified].
- **MoMo confirm**: chỉ check `Order.Status` trong memory rồi `SaveChanges` (`CheckoutController.cs:668-687`); **không** atomic, **không** transaction, không concurrency token [Verified].

## Breakpoints / missing guards
1. **Customer hủy được đơn MoMo Pending (mọi PaymentMethod)**; nếu MoMo đã/đang thanh toán thì IPN/Return/Query bị bỏ qua (`Status != Pending`) → tiền bị trừ nhưng đơn Cancelled, kho hoàn, không có luồng refund/đối soát. → [[ISSUE-ORDER-001_momo-cancel-pending-order-paid-orphan]]
2. **ConfirmMoMoOrderIfPendingAsync không atomic** → có thể ghi đè `Cancelled → Confirmed` (resurrect đơn đã hoàn kho) và tạo log trùng khi IPN+Return+Query đồng thời. → [[ISSUE-ORDER-002_momo-confirm-nonatomic-overwrite-cancelled]]
3. **Không có trạng thái Refunded/Returned**; RMA approve/complete không cập nhật `Order.Status`/`OrderLogs` → đơn đã hoàn tiền vẫn `Delivered`; không có guard/state cho refund trong lifecycle. (Thuộc luồng RMA — đã có issue riêng ở luồng RMA; ở đây chỉ ghi nhận breakpoint của state machine, không tạo issue trùng.)
4. **State machine bị lặp** ở controller (`IsValidTransition:292-305`) và view Admin Details (`6-24`), thêm map bước + label trùng ở customer view (`Views/Account/OrderDetails.cshtml:8-24`) → nguy cơ drift khi thêm trạng thái. → [[ISSUE-ORDER-005_state-machine-duplicated-in-views]]
5. **Không có customer notification/email khi Admin đổi trạng thái**: `SendEmailAsync` chỉ có ở đăng ký/reset mật khẩu (`AccountController.cs:285,766`) và email "đã được đặt" khi tạo đơn (`CheckoutController.cs:874`); SignalR chỉ `NewOrder`/`NotificationsRead` (`CheckoutController.cs:838`, Admin `OrdersController.cs:229,246`). Khách không nhận thông báo Confirmed/Shipped/Delivered/Cancelled. [Verified] — gap nghiệp vụ (không tạo issue riêng).
6. **Audit log ngoài transaction**: `_audit.LogStatusChangeAsync` chạy sau `CommitAsync` (`OrdersController.cs:179-180`); `AuditLogger.LogAsync` gọi `SaveChangesAsync` (`AuditLogger.cs:34`). Lỗi ở bước này → HTTP 500 dù trạng thái đã commit, audit thiếu. → [[ISSUE-ORDER-010_admin-status-audit-outside-transaction]]
7. **Non-relational branch** (`else order.Status = newStatus;`, `OrdersController.cs:130-133`) không có atomic guard — chỉ dùng cho test/InMemory; SQLite luôn relational (`AppDbContext` dùng SQLite) nên runtime thật không đi nhánh này. [Verified]
8. **`ReturnOnCancelAsync` đọc-sửa-ghi tuyệt đối `v.Stock += qty` rồi SaveChanges** (`StockService.cs:137-163`) chạy trong transaction cancel; có thể xung đột/lost-update với `DeductForSaleAsync` dùng `ExecuteUpdate` ở checkout đồng thời trên provider không serialize ghi (SQLite serialize ghi nên thực tế bị BUSY; rủi ro khi đổi DB). Ghi nhận breakpoint (miền stock có thể mở issue riêng).
9. **Coupon hoàn theo `order.CouponCode` (Code string)** thay vì snapshot Id; nếu mã bị xóa/đổi tên thì không hoàn lượt (chấp nhận, unique index `AppDbContext.cs:143`).
10. **Điểm khi Delivered không có guard buyer null/exception** (`OrdersController.cs:161-163`) — nếu user đã bị xóa (`Order.UserId` SetNull `AppDbContext.cs:97-100`), `PointsEarned` không được cộng, im lặng. [Verified] nhỏ.

## Linked issues
- [[ISSUE-ORDER-001_momo-cancel-pending-order-paid-orphan]]
- [[ISSUE-ORDER-002_momo-confirm-nonatomic-overwrite-cancelled]]
- [[ISSUE-ORDER-005_state-machine-duplicated-in-views]]
- [[ISSUE-ORDER-010_admin-status-audit-outside-transaction]]

## Related
- [[FLOW-ORDER-01_checkout-order-finalization]]
- [[FLOW-ORDER-03_order-views-and-api]]
- [[01-System-Design-Map]]
- [[00-Audit-Dashboard]]

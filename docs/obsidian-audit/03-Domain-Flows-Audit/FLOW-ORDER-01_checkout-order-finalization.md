---
id: FLOW-ORDER-01
type: domain-flow
severity: High
status: audited
source_files:
  - TaiNgheVN.Web/Controllers/CheckoutController.cs
  - TaiNgheVN.Web/Views/Checkout/Index.cshtml
  - TaiNgheVN.Web/Views/Checkout/Success.cshtml
  - TaiNgheVN.Web/Services/StockService.cs
  - TaiNgheVN.Core/Entities/Order.cs
  - TaiNgheVN.Core/Entities/OrderItem.cs
  - TaiNgheVN.Core/Entities/OrderLog.cs
  - TaiNgheVN.Core/Pricing/OrderMath.cs
  - TaiNgheVN.Core/Pricing/ShippingFeeCalculator.cs
  - TaiNgheVN.Infrastructure/Repositories/OrderRepository.cs
  - TaiNgheVN.Infrastructure/Data/AppDbContext.cs
tags:
  - audit/order
  - audit/flow
  - flow/checkout-finalization
---

# FLOW-ORDER-01 — Checkout finalization → tạo Order/OrderItem/StockLog/Coupon/Points

## Actors & preconditions
- **Actor**: Customer đã đăng nhập (`[Authorize]` trên `CheckoutController`, `CheckoutController.cs:26`). Giỏ hàng không rỗng (session cart qua `_cart.GetCart()`).
- **Preconditions**: Cart có item; user tồn tại; coupon (nếu có) nằm trong `HttpContext.Session["CouponCode"]`; anti-forgery token + rate limit `"checkout"` (`CheckoutController.cs:343,1024`).

## Sequence diagram — PlaceOrder / PlaceOrderJson

```mermaid
sequenceDiagram
    actor C as Customer
    participant CC as CheckoutController
    participant Cart as ICartService (Session)
    participant DB as AppDbContext (SQLite)
    participant Stock as StockService
    participant Hub as AdminHub (SignalR)
    participant Mail as IEmailSender
    participant Momo as IMoMoPaymentService

    C->>CC: POST /Checkout/PlaceOrder (vm + idempotencyKey)
    CC->>Cart: GetCart()
    alt cart rỗng
        CC-->>C: 302 /Cart (Error "Giỏ hàng trống")  ← chặn trước idempotency replay
    end
    CC->>CC: check Session["Idem_"+key] (chỉ tới được khi cart còn hàng)
    CC->>DB: Load UserAddresses; fill field trống từ AddressId (ownership)
    CC->>DB: PriceCartAsync: đọc Product+Variants, tính lại UnitPrice
    CC->>DB: ResolveCouponAsync(session code, subtotal)
    CC->>CC: OrderMath: membershipDiscount, couponDiscount, ShippingFeeCalculator(province, district)
    alt ModelState lỗi
        CC-->>C: View(Index, vm) (không tạo đơn)
    end
    CC->>DB: (nếu SaveAddress) add UserAddress (chưa save)
    CC->>CC: pre-check stock từ entity đã load
    CC->>CC: InFlightOrders.TryAdd(userId:key)
    rect rgb(235,245,255)
    Note over CC,DB: BEGIN TRANSACTION trong CreateOrderAsync
    loop mỗi line
        CC->>Stock: DeductForSaleAsync(product, variantId, qty)
        Stock->>DB: ExecuteUpdate Stock = Stock - qty WHERE Stock >= qty
        Stock->>DB: Reload product+variant, add StockLog (ReferenceId="Order(pending)")
    end
    alt coupon != null
        CC->>DB: ExecuteUpdate Coupons SET TimesUsed+1 WHERE active/expiry/MaxUsage
    end
    CC->>DB: Add Order(status=Pending, snapshot tiền/points) + OrderItems
    CC->>DB: SaveChanges (Order, Items, StockLog, UserAddress)
    CC->>DB: gán StockLog.ReferenceId = "Order#{id}"; SaveChanges
    CC->>DB: COMMIT
    end
    CC->>CC: finally InFlightOrders.TryRemove; ghi Session["Idem_"+key]=orderId
    CC->>Cart: ClearCart()
    CC->>DB: xóa Session CouponCode/CouponDiscount/CouponMaxDiscount
    CC->>Hub: Send "NewOrder" tới group Admins
    CC->>Mail: SendOrderConfirmationEmailAsync(order)
    alt PaymentMethod = MoMo
        CC->>Momo: CreatePaymentAsync(order)
        CC-->>C: 302 /Checkout/Success?orderId=...
    else BankTransfer
        CC-->>C: 302 Success (VietQR) hoặc BankGateway (simulator)
    else COD
        CC-->>C: 302 /Checkout/Success?orderId=...
    end
```

## State diagram — trạng thái Order ngay sau khi tạo

```mermaid
stateDiagram-v2
    [*] --> Pending: CreateOrderAsync (mọi PaymentMethod)
    Pending --> Pending: chờ thanh toán / chờ admin xác nhận
    note right of Pending
      PointsEarned được TÍNH và LƯU snapshot
      nhưng KHÔNG cộng vào AppUser.MembershipPoints
      cho tới khi Admin chuyển Delivered
    end note
```

## Step-by-step path (actual code)
1. `GET Checkout/Index` (`CheckoutController.cs:85-175`): tính subtotal từ session cart, membership discount, validate lại coupon trong DB (`ResolveCouponAsync:222-232`), auto-fill địa chỉ mặc định, tính ship quote (`ShippingFeeCalculator.Calculate:168`).
2. `POST Checkout/PlaceOrder` (`CheckoutController.cs:343-563`) hoặc `PlaceOrderJson` (`1023-1186`).
3. **Empty-cart guard** (`346-351` / `1071-1072`) chạy trước.
4. **Idempotency replay** từ `Session["Idem_" + key]` (`356-363` / `1032-1038`) — chỉ ở `PlaceOrder` sau empty-cart guard; `PlaceOrderJson` check trước empty-cart.
5. **Địa chỉ**: `AddressId` chỉ áp dụng nếu thuộc user (`370-396` / `1041-1054`), field khách nhập không bị ghi đè; compose `ShippingAddress` từ Province/District/Ward/Detail (`399-404` / `1056-1059`).
6. **Tiền**: `PriceCartAsync` (`186-220`) đọc DB, không tin UnitPrice trong session; từ chối variant không tồn tại / thiếu variant / giá ≤ 0. Membership discount `OrderMath.MembershipDiscountAmount` (`428`), coupon `ResolveCouponAsync` + `CouponDiscountAmount` (`429-431`), ship `ShippingFeeCalculator.Calculate(province, district, subtotal, level)` (`432`), `GrandTotalWithShipping` (`433`).
7. **Validation khác nhau giữa 2 endpoint**:
   - `PlaceOrder`: dựa vào DataAnnotations `CheckoutViewModel` (`[Required]`, `[StringLength]`, `[VnPhone]` — `CheckoutViewModel.cs:37-67`) + `Enum.IsDefined(PaymentMethod)` (`406-415`).
   - `PlaceOrderJson`: validate thủ công name/address/phone required + length (`1061-1064`), `VnPhone.IsValid` (`1065`), parse `PaymentMethod` (`1068`).
8. **SaveAddress** (`456-474` / `1105-1125`): thêm `UserAddress` vào context trước khi tạo đơn; trùng theo `ReceiverName + Phone` thì bỏ qua.
9. **Pre-check tồn kho** (`477-494` / `1093-1103`) chỉ để báo lỗi sớm; guard thật là atomic `ExecuteUpdate`.
10. **Idempotency in-flight lock**: static `ConcurrentDictionary<string,byte> InFlightOrders` (`180`, `496-501`, `1127-1129`) theo `userId:key`; chỉ khi key không rỗng.
11. **CreateOrderAsync** (`234-340`):
    - `BeginTransactionAsync` (`275`).
    - Trừ kho nguyên tử từng line qua `_stock.DeductForSaleAsync` (`279-288`); fail → rollback + lỗi.
    - Tăng `Coupon.TimesUsed` nguyên tử bằng `ExecuteUpdateAsync` có điều kiện active/expiry/MaxUsage (`291-307`); fail → rollback.
    - Không cộng `MembershipPoints` ngay; chỉ lưu `Order.PointsEarned = (int)(goodsTotal / 10_000)` (`252-253`) — nơi cộng điểm là Admin `UpdateStatus` khi `Delivered` (xem [[FLOW-ORDER-02_order-status-state-machine]]).
    - `Order`: `OrderDate=UtcNow`, `Status=Pending`, `Total=subtotal`, `DiscountedTotal=goodsTotal+shippingFee`, snapshot `DiscountPercent`, `MembershipDiscountAmount`, `CouponCode`, `CouponDiscountPercent`, `CouponDiscountAmount`, `ShippingFee`, `PointsEarned` (`254-273`).
    - `_orderRepo.AddAsync(order)` + `SaveChangesAsync` (`325-326`) → gán lại `ReferenceId` cho `StockLogs` tracked (`328-330`) → commit (`331`).
    - **Không tạo `OrderLog` cho trạng thái Pending** (xem [[ISSUE-ORDER-008_missing-initial-orderlog-on-checkout]]).
12. **Sau commit (ngoài transaction)**: clear cart (`525`), xóa session coupon (`526-528`), SignalR `NewOrder` (`531`), email xác nhận (`532`) — exception được catch/log, không rollback đơn (`823-880`).
13. **Nhánh thanh toán**: MoMo `CreatePaymentAsync` (`536-548` / `1159-1174`); BankTransfer → Success (VietQR) hoặc `PaymentSimulator/BankGateway` (`551-560` / `1175-1180`); COD → Success.

## Guards / transaction / validation
| Guard | Vị trí | Trạng thái |
|---|---|---|
| Anti-forgery + rate limit checkout | `CheckoutController.cs:343,1024` | [Verified] có |
| Ownership địa chỉ (`UserId == user.Id`) | `370-373`, `1041-1044` | [Verified] có |
| Re-price từ DB, không tin session UnitPrice | `186-220` | [Verified] có |
| Trừ kho atomic `WHERE Stock >= qty` trong transaction | `StockService.cs:62-106`, `CheckoutController.cs:275-288` | [Verified] có |
| Coupon usage atomic theo điều kiện | `CheckoutController.cs:291-307` | [Verified] có |
| Points chỉ cộng khi Delivered | `CheckoutController.cs:322-323`, Admin `OrdersController.cs:157-164` | [Verified] nhất quán |
| Idempotency form | `346-363`, `496-515`, `509-510` | [Verified] **hỏng replay sau success** — [[ISSUE-ORDER-003_placeorder-idempotency-unreachable-after-success]] |
| Coupon resolve lại trước khi tạo đơn | `419-427` / `1077-1085` | [Verified] có |
| Validate tỉnh/quận dùng tính phí ship | `432` / `1091` | [Verified] **không đối chiếu** province/district với địa chỉ hay danh mục vn-locations — client gửi tỉnh/quận rẻ hơn thực tế vẫn được tính phí theo giá trị gửi lên; pre-check/ownership không chặn. (Ghi nhận breakpoint; miền pricing/cart có thể mở issue riêng.) |

## Breakpoints / missing guards
1. **Idempotency `PlaceOrder` không bao giờ replay được sau khi đơn thành công**: cart bị clear (`525`) nên request resubmit cùng key đụng empty-cart guard (`346-351`) trước idempotency check (`356-363`) → redirect `/Cart` với lỗi "Giỏ hàng trống", không về `Success?orderId=cũ`. → [[ISSUE-ORDER-003_placeorder-idempotency-unreachable-after-success]]
2. **Idempotency chỉ lưu trong Session + static dictionary trong process**: mất khi restart / không chia sẻ giữa nhiều instance; key do client gửi, server không bắt buộc key (nếu thiếu key thì không có lock). [Verified] `CheckoutController.cs:180,358,496-497,1028,1127`.
3. **Không có `OrderLog` khởi tạo** cho đơn thật → lịch sử đơn trống bước Pending, lệch với seed (`DemoDataSeeder.cs:422-430`). → [[ISSUE-ORDER-008_missing-initial-orderlog-on-checkout]]
4. **Thứ tự validate khác nhau giữa `PlaceOrder` và `PlaceOrderJson`** (ModelState/DataAnnotations vs validate thủ công; empty-cart vs idempotency order). Rủi ro drift khi thêm field mới (hiện các rule chính tương đương: VnPhone, length, PaymentMethod).
5. **SaveAddress thêm entity trước transaction**: nếu `CreateOrderAsync` fail, address chưa lưu (context bị bỏ) — chấp nhận được; nhưng nếu `CreateOrderAsync` thành công, address được lưu chung transaction (rollback cùng đơn) — nhất quán. [Verified]
6. **Static `LatestMoMoOrderIds` / `LastMoMoQueryAt`** (`567-568`) chỉ trong process — liên quan flow thanh toán (xem [[ISSUE-ORDER-001_momo-cancel-pending-order-paid-orphan]] cho race với cancel).
7. **Coupon code so sánh bằng `==`** (`ResolveCouponAsync:225`) và `CouponCode` snapshot; unique index `Coupon.Code` (`AppDbContext.cs:143`) nên không trùng; phân biệt hoa/thường tùy collation SQLite. [Unverified/Assumed] — không thấy normalize code khi nhập ở checkout.
8. **Email/SignalR sau commit** không rollback đơn nếu lỗi (đã catch) — chấp nhận; `SendOrderConfirmationEmailAsync` map tên sản phẩm từ `lines` theo ProductId+VariantId (`854`), fallback "SP".

## Linked issues
- [[ISSUE-ORDER-003_placeorder-idempotency-unreachable-after-success]]
- [[ISSUE-ORDER-008_missing-initial-orderlog-on-checkout]]
- [[ISSUE-ORDER-001_momo-cancel-pending-order-paid-orphan]]
- [[ISSUE-ORDER-007_order-date-utc-contract-api-csv]]

## Related
- [[FLOW-ORDER-02_order-status-state-machine]]
- [[FLOW-ORDER-03_order-views-and-api]]
- [[01-System-Design-Map]]
- [[00-Audit-Dashboard]]

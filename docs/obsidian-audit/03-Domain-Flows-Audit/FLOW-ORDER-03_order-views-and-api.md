---
id: FLOW-ORDER-03
type: domain-flow
severity: Medium
status: audited
source_files:
  - TaiNgheVN.Web/Areas/Admin/Controllers/OrdersController.cs
  - TaiNgheVN.Web/Areas/Admin/Views/Orders/Index.cshtml
  - TaiNgheVN.Web/Areas/Admin/Views/Orders/Details.cshtml
  - TaiNgheVN.Web/Areas/Admin/Views/Orders/PrintInvoice.cshtml
  - TaiNgheVN.Web/Controllers/OrdersController.cs
  - TaiNgheVN.Web/Views/Orders/Index.cshtml
  - TaiNgheVN.Web/Views/Orders/Details.cshtml
  - TaiNgheVN.Web/Controllers/AccountController.cs
  - TaiNgheVN.Web/Views/Account/MyOrders.cshtml
  - TaiNgheVN.Web/Views/Account/OrderDetails.cshtml
  - TaiNgheVN.Web/Views/Account/Profile.cshtml
  - TaiNgheVN.Web/Views/Checkout/Success.cshtml
  - TaiNgheVN.Web/Controllers/Api/OrdersApiController.cs
  - TaiNgheVN.Web/Services/JwtService.cs
  - TaiNgheVN.Core/Interfaces/IRepository.cs
  - TaiNgheVN.Infrastructure/Repositories/Repository.cs
  - TaiNgheVN.Infrastructure/Repositories/OrderRepository.cs
  - TaiNgheVN.Core/Utils/DateTimeExtensions.cs
tags:
  - audit/order
  - audit/flow
  - flow/order-read-surfaces
---

# FLOW-ORDER-03 — Order views, admin details/index/invoice/export, customer history, API /api/orders

## Actors & preconditions
- **Customer**: cookie auth (`[Authorize]`), chỉ thấy đơn `UserId == user.Id`.
- **Admin/Manager**: cookie auth role `Admin,Manager` cho `/Admin/Orders/*`; `SecurityGuards.ShouldStealthHideAs404` ẩn `/Orders`, `/Orders/Index` với non-staff (`SecurityGuards.cs:45-51`).
- **Mobile client**: Bearer JWT (`AuthApiController.Token` → `JwtService.CreateToken` với claim `sub`/`email`/role, `JwtService.cs:37-52`), scheme `"Bearer"` (`Program.cs:247-263`).

## Sequence — Mobile API `/api/orders`

```mermaid
sequenceDiagram
    actor M as Mobile App
    participant Auth as AuthApiController
    participant Api as OrdersApiController
    participant Repo as IOrderRepository
    participant DB as AppDbContext

    M->>Auth: POST /api/auth/token {email,password}
    Auth->>Auth: CheckPasswordSignInAsync (lockout), từ chối nếu 2FA bật
    Auth-->>M: JWT (sub=userId, email, role)
    M->>Api: GET /api/orders (Authorization: Bearer ...)
    Api->>Api: UserId() = NameIdentifier ?? "sub" ?? ""
    Api->>DB: Orders.Include(Items.Product).Where(UserId == uid).OrderByDescending(Id)
    DB-->>Api: list (OrderDate Kind=Unspecified)
    Api-->>M: JSON: id, OrderDate, Total, ShippingFee, DiscountedTotal, CouponCode, membershipDiscountAmount (Effective*), couponDiscountAmount, status, payment, items[]
    M->>Api: GET /api/orders/{id}
    Api->>Repo: GetByIdWithItemsAsync(id)
    alt null OR o.UserId != UserId()
        Api-->>M: 404 {message:"Không tìm thấy đơn."}
    else owner
        Api-->>M: JSON chi tiết (DiscountPercent, PointsEarned, ShippingName/Address/Phone, items có VariantId)
    end
```

## Read-surface matrix (UI/FE/API/BE/DB)

| Surface | Route / symbol | Auth + ownership | Dữ liệu hiển thị | Drift / ghi chú |
|---|---|---|---|---|
| Admin list | `GET /Admin/Orders` (`Areas/Admin/Controllers/OrdersController.cs:32-72`) | `Role Admin,Manager` | paging 15, filter `status`, search `q` theo tên/SĐT/mã; `OrderDate.ToLocalFromUtc()` (`Index.cshtml:76`); `DiscountedTotal` (`90`) | [Verified] nhất quán; search `o.ShippingName.ToLower()` SQLite dịch được; `Phone.Contains(search)` không lower nhưng số không phân biệt hoa thường |
| Admin details | `GET /Admin/Orders/Details/{id}` (`74-85`) | `Role Admin,Manager` | timeline + nút nextStatuses hardcode (`Details.cshtml:6-24`), totals dùng `OrderMath.Effective*` + snapshot shipping (`186-217`), `OrderLogs` (`277-311`) | [Verified] tổng tiền khớp snapshot; nhưng nextStatuses lặp state machine → [[ISSUE-ORDER-005_state-machine-duplicated-in-views]] |
| Admin invoice | `GET /Admin/Orders/PrintInvoice/{id}` (`251-261`, `PrintInvoice.cshtml`) | `Role Admin,Manager` | snapshot totals + dòng VAT 10% hardcode tính trên `DiscountedTotal` (`PrintInvoice.cshtml:7-9,150-157`) | [Verified] VAT không có trong Order snapshot; "Sau giảm giá" = `DiscountedTotal` đã gồm ship → [[ISSUE-ORDER-009_print-invoice-tax-hardcoded-misleading]] |
| Admin export | `GET /Admin/Orders/ExportCsv?status=&q=` (`263-289`) | `Role Admin,Manager` | CSV 2000 dòng, escape `CsvFormat`; ngày `o.OrderDate.ToString("yyyy-MM-dd HH:mm")` (`279`) = UTC thô | [Verified] lệch timezone so với UI → [[ISSUE-ORDER-007_order-date-utc-contract-api-csv]] |
| Admin unread notif | `GetUnreadNotifications` / `MarkAsRead` / `MarkAllAsRead` (`188-249`) | `Role Admin,Manager` | chỉ đơn `Pending && !IsReadByAdmin`; giờ local `ToLocalFromUtc` (`213`) | [Verified] ổn; đơn rời Pending tự biến mất khỏi list; `MarkAsRead` không giới hạn trạng thái |
| Legacy `/Orders` list | `Web.Controllers.OrdersController.Index` (`OrdersController.cs:18-23`) + `Views/Orders/Index.cshtml` | `Role Admin,Manager` | gọi `_orderRepo.GetAllAsync()` qua interface; hiển thị `items[0].Product?.Name` (`58`), `order.Total` (`65`) | [Verified] `OrderRepository.GetAllAsync` là `new` không virtual → interface dispatch vào `Repository.GetAllAsync` (`Repository.cs:23`) không Include items, không sort; `Total` là tạm tính chưa giảm/ship → [[ISSUE-ORDER-006_legacy-orders-controller-broken-hidden-repo-method]] |
| Legacy `/Orders/Details/{id}` | `Web.Controllers.OrdersController.Details` (`26-29`) | `[Authorize]` (SecurityGuards cho phép mọi user login, `SecurityGuards.cs:45`) | redirect `Account/OrderDetails` | [Verified] Admin xem đơn của khách qua route này → `Account/OrderDetails` lọc `o.UserId == admin.Id` → 404; `Views/Orders/Details.cshtml` (tính giảm giá không cap/ship `8-9`) không bao giờ render → cùng [[ISSUE-ORDER-006_legacy-orders-controller-broken-hidden-repo-method]] |
| Customer list | `GET /Account/MyOrders` (`AccountController.cs:427-443`) | `[Authorize]` + `UserId` filter | tóm tắt đếm (`MyOrders.cshtml:45-46`), tối đa 3 item, `DiscountedTotal`, nút Hủy chỉ khi `Pending` (`139`) | [Verified] khớp BE `CancelOrder` (Pending only) |
| Customer details | `GET /Account/OrderDetails/{id}` (`AccountController.cs:452-466`) | `[Authorize]` + filter `Id && UserId` → 404 | timeline steps hardcode (`OrderDetails.cshtml:8-24`), totals `Effective*` + ship (`201-224`), MoMo pay nếu Pending (`127-136`), Hủy nếu Pending (`238-246`), nút đổi trả nếu Delivered & `(UtcNow - OrderDate) <= 7` (`247`) | [Verified] nút đổi trả lệch BE (`Delivered` log timestamp — thuộc luồng RMA, đã có issue riêng ở luồng RMA); nút Hủy hiện cho cả MoMo Pending → [[ISSUE-ORDER-001_momo-cancel-pending-order-paid-orphan]] |
| Customer profile | `GET/POST /Account/Profile` (`AccountController.cs:345-425`) | `[Authorize]` | `TotalSpent = non-Cancelled Sum(DiscountedTotal)` (`369`), 5 đơn gần nhất, points/level | [Verified] test `ProductionHardeningTests.Profile_TotalSpent_ExcludesCancelledOrders` chốt rule; `TotalSpent` gồm cả Pending/Confirmed chưa giao (đã là chủ ý theo test, ghi nhận không issue) |
| Success page | `GET /Checkout/Success?orderId=` (`CheckoutController.cs:1188-1231`) | `[Authorize]` + `order.UserId == user.Id` → 404 | trạng thái, QR MoMo/VietQR, poll `PaymentStatus` mỗi 3s (`Success.cshtml:292-357`) | [Verified] JS coi mọi status != Pending là "thanh toán thành công" (`339-341`) → [[ISSUE-ORDER-004_success-polling-and-callback-fake-paid]] |
| API `/api/orders` | `OrdersApiController.Mine` (`27-47`) | `Bearer` only; filter `UserId == uid` | list không paging, sort theo `Id` desc; JSON trả `OrderDate` thô | [Verified] ownership tốt; timezone contract → [[ISSUE-ORDER-007_order-date-utc-contract-api-csv]]; không có endpoint cancel/create (contract chỉ đọc) |
| API `/api/orders/{id}` | `OrdersApiController.Details` (`50-69`) | `Bearer`; `o.UserId != UserId()` → 404 | `GetByIdWithItemsAsync`, trả discount/points/items | [Verified] ownership + 404 không lộ tồn tại đơn; không trả `OrderLogs` |
| Dead view | `Views/Checkout/Confirmation.cshtml` | không action nào `View("Confirmation")` | tiêu đề "Thanh toán thành công" cứng | [Verified] dead view (grep toàn Web không có reference render) — ghi nhận dọn dead code |

## Guards / transaction / validation
- **Ownership**: Account (`AccountUser` filter `o.Id == id && o.UserId == user.Id`, `AccountController.cs:460-464`), Checkout `Success`/`PaymentStatus` (`1195-1197`, `979-981`), API (`53-54`) — [Verified] chặt, trả 404/403 thay vì lộ đơn người khác.
- **Admin role**: `[Authorize(Roles = "Admin,Manager")]` ở `Areas/Admin/OrdersController` (`14-15`) + middleware stealth 404 (`SecurityGuards.cs:35-51`) — [Verified] nhất quán.
- **XSS**: Razor encode mặc định; `Success.cshtml` nhúng `orderId` số vào JS; `Admin/Details` escape `@log.Note`; CSV dùng `CsvFormat.Escape` (`Admin OrdersController.cs:280-285`).
- **Antiforgery**: `UpdateStatus`, `MarkAsRead`, `MarkAllAsRead`, `CancelOrder`, `PayWithMoMo`, `ConfirmBankTransferNotice` đều `[ValidateAntiForgeryToken]` [Verified].
- **Không có read-only/ownership guard ở API cho admin**: API chỉ phục vụ chủ đơn (không có role admin endpoint) — đúng contract hiện tại.

## Breakpoints / missing guards
1. **Return button dùng `OrderDate`** (`Views/Account/OrderDetails.cshtml:247`) trong khi BE `ReturnsController.CheckEligible` dùng timestamp log `Delivered` (fallback `OrderDate`) (`ReturnsController.cs:117-136`) → nút bị ẩn sớm sau 7 ngày kể từ ngày đặt dù mới giao. (Thuộc luồng RMA — đã có issue riêng ở luồng RMA; không tạo issue trùng.)
2. **Success polling JS** (`Success.cshtml:333-342`) + **`PaymentCallback` GET không verify giao dịch** (`CheckoutController.cs:811-821`) báo "Thanh toán thành công" không dựa trên xác nhận thanh toán thật (status khác Pending gồm cả Cancelled; callback chỉ đọc query `status=Success`). → [[ISSUE-ORDER-004_success-polling-and-callback-fake-paid]]
3. **API/CSV timezone**: `DateTime` lưu UTC nhưng SQLite materialize `Kind=Unspecified` (`DateTimeExtensions.cs:3-5`); API trả `o.OrderDate` thô (`OrdersApiController.cs:38,57`), CSV format thô (`Admin OrdersController.cs:279`) → client hiểu nhầm giờ địa phương. → [[ISSUE-ORDER-007_order-date-utc-contract-api-csv]]
4. **Hóa đơn in**: VAT 10% hardcode (`PrintInvoice.cshtml:7-9`), tính trên tổng gồm phí ship, hiển thị thành dòng cộng thêm nhưng "Tổng thanh toán" vẫn = `DiscountedTotal`; "Sau giảm giá" thực chất đã gồm ship (ship hiển thị riêng phía trên) → dễ hiểu sai/không có SSOT tax. → [[ISSUE-ORDER-009_print-invoice-tax-hardcoded-misleading]]
5. **Order không hiển thị trạng thái đổi trả/hoàn tiền** trên Account/OrderDetails và API (RMA không sync `Order.Status`). (Thuộc luồng RMA — đã có issue riêng ở luồng RMA; không tạo issue trùng.)
6. **Legacy `/Orders` broken/dead** (hidden repo method + redirect ownership 404 + dead `Views/Orders/Details.cshtml`). → [[ISSUE-ORDER-006_legacy-orders-controller-broken-hidden-repo-method]]
7. **API `Mine` không phân trang** (`OrdersApiController.cs:31-35`) — trả toàn bộ đơn của user; [Verified] rủi ro hiệu năng khi user có nhiều đơn (ghi nhận, chưa tạo issue).
8. **Admin/Manager không xem được đơn khách qua `/Orders/Details/{id}`** dù SecurityGuards comment ghi "mở cho user đã login" (`SecurityGuards.cs:45`) — route nằm trong [[ISSUE-ORDER-006_legacy-orders-controller-broken-hidden-repo-method]].

## Linked issues
- [[ISSUE-ORDER-004_success-polling-and-callback-fake-paid]]
- [[ISSUE-ORDER-005_state-machine-duplicated-in-views]]
- [[ISSUE-ORDER-006_legacy-orders-controller-broken-hidden-repo-method]]
- [[ISSUE-ORDER-007_order-date-utc-contract-api-csv]]
- [[ISSUE-ORDER-009_print-invoice-tax-hardcoded-misleading]]
- [[ISSUE-ORDER-001_momo-cancel-pending-order-paid-orphan]]

## Related
- [[FLOW-ORDER-01_checkout-order-finalization]]
- [[FLOW-ORDER-02_order-status-state-machine]]
- [[01-System-Design-Map]]
- [[00-Audit-Dashboard]]

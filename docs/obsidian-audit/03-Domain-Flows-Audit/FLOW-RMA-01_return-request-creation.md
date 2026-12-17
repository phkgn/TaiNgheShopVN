---
id: FLOW-RMA-01
type: domain-flow
severity: High
status: audited
source_files:
  - TaiNgheVN.Web/Controllers/ReturnsController.cs
  - TaiNgheVN.Web/Views/Returns/Create.cshtml
  - TaiNgheVN.Web/Views/Returns/Index.cshtml
  - TaiNgheVN.Web/Views/Account/OrderDetails.cshtml
  - TaiNgheVN.Web/Controllers/AccountController.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/ReturnsController.cs
  - TaiNgheVN.Core/Entities/ReturnRequest.cs
  - TaiNgheVN.Core/Entities/Order.cs
  - TaiNgheVN.Core/Utils/DateTimeExtensions.cs
  - TaiNgheVN.Infrastructure/Data/AppDbContext.cs
tags:
  - audit/rma
  - domain-flow
---

# FLOW-RMA-01 — Khách tạo yêu cầu đổi trả (ReturnRequest)

Liên quan: [[01-System-Design-Map]] · [[00-Audit-Dashboard]] · Bước xử lý phía admin: [[FLOW-RMA-02_admin-return-processing]]

## Actors & Preconditions
- **Actor**: Customer đã đăng nhập (`[Authorize]` trên `ReturnsController`, `TaiNgheVN.Web/Controllers/ReturnsController.cs:12`).
- **Preconditions**:
  1. Order thuộc về user: `o.UserId == user.Id` (GET/POST `ReturnsController.cs:51,66`). [Verified]
  2. `order.Status == OrderStatus.Delivered` (`CheckEligible`, `ReturnsController.cs:129-130`). [Verified]
  3. Trong cửa sổ 7 ngày tính từ mốc giao hàng thực tế: log `OrderLog.NewStatus == Delivered` mới nhất, fallback `OrderDate` nếu đơn cũ không có log (`GetDeliveredAtAsync`, `ReturnsController.cs:117-125`; `CheckEligible`, `:131-134`). [Verified]
  4. `reason` trim ≥ 10 ký tự (`ReturnsController.cs:71-75`; FE `minlength="10" required` tại `Views/Returns/Create.cshtml:74`). [Verified]
  5. Số lượng trả mỗi `OrderItem` > 0 và không vượt quá `đã mua − tổng SL các ReturnRequest chưa bị Rejected` (`ReturnsController.cs:78-93`). [Verified]
- **Entry points**: nút "Yêu cầu đổi trả" ở `Views/Account/OrderDetails.cshtml:247-252`; hoặc truy cập trực tiếp `GET /Returns/Create?orderId=` (`ReturnsController.cs:45`). Không có endpoint REST cho RMA (`OrdersApiController` chỉ có `Mine`/`Details`, `Controllers/Api/OrdersApiController.cs:27-69`). [Verified]

## Sequence Diagram (actual code path)

```mermaid
sequenceDiagram
    actor C as Customer
    participant V as OrderDetails.cshtml
    participant RC as ReturnsController
    participant DB as AppDbContext (SQLite)

    C->>V: Mở chi tiết đơn
    V-->>C: Hiện nút "Yêu cầu đổi trả" nếu Status==Delivered AND (UtcNow-OrderDate)<=7
    Note over V: Gate FE dùng OrderDate (OrderDetails.cshtml:247) — khác BE dùng deliveredAt
    C->>RC: GET /Returns/Create?orderId=X
    RC->>DB: Orders.Include(OrderItems.Product) WHERE Id=X AND UserId=me
    RC->>DB: OrderLogs WHERE OrderId=X AND NewStatus=Delivered ORDER BY Timestamp DESC first
    RC->>RC: CheckEligible(order, deliveredAt) — status Delivered + <=7 ngày
    alt Không hợp lệ
        RC-->>C: Redirect OrderDetails + TempData Error
    else Hợp lệ
        RC-->>C: View(order) — form qty[OrderItemId], max=item.Quantity
        C->>RC: POST /Returns/Create (anti-forgery) qty, reason
        RC->>DB: Load order (ownership) + Delivered log
        RC->>RC: CheckEligible lần 2
        RC->>RC: Validate reason >= 10 ký tự
        RC->>DB: ReturnRequests WHERE OrderId=X AND Status != Rejected
        RC->>RC: priorQty[OrderItemId] = sum(ParseLines(ItemsJson).Quantity)
        loop mỗi OrderItem
            RC->>RC: q = Min(q, oi.Quantity - priorQty[oi.Id]) (clamp im lặng)
        end
        alt lines.Count == 0
            RC-->>C: Redirect Create + TempData Error
        else có dòng
            RC->>DB: INSERT ReturnRequest (Status=Pending, ItemsJson, Reason, UserId)
            RC-->>C: Redirect /Returns + Success
        end
    end
```

## State (ReturnRequest)

```mermaid
stateDiagram-v2
    [*] --> Pending: Customer POST Create
    Pending --> Approved: Admin/Manager Approve
    Pending --> Rejected: Admin/Manager Reject (bắt buộc adminNote)
    Approved --> Completed: Admin Complete
    Rejected --> [*]
    Completed --> [*]
```

## Step-by-step với evidence
1. **Hiển thị nút đổi trả (FE gate)**: `Views/Account/OrderDetails.cshtml:247` — `Model.Status == Delivered && (DateTime.UtcNow - Model.OrderDate).TotalDays <= 7`. OrderDetails yêu cầu ownership (`AccountController.cs:453-465`). [Verified]
2. **GET Create**: load order kèm items + product, lọc `o.Id == orderId && o.UserId == user.Id`; không thấy trả `NotFound` (`ReturnsController.cs:45-57`). [Verified]
3. **Tính deliveredAt**: `GetDeliveredAtAsync` lấy `OrderLog` mới nhất có `NewStatus == Delivered`, fallback `order.OrderDate`, chuẩn hóa `.AsUtc()` (`ReturnsController.cs:117-125`, `DateTimeExtensions.cs:9-14`). [Verified]
4. **Eligibility**: `CheckEligible` chỉ kiểm tra `Status == Delivered` và `(UtcNow - start).TotalDays > 7` (`ReturnsController.cs:127-136`). [Verified]
5. **POST Create**:
   - Load lại order + ownership, gọi lại `CheckEligible` (`:62-70`).
   - Validate reason (chỉ lower bound 10 ký tự) (`:71-75`).
   - Đọc các ReturnRequest cùng `OrderId` có `Status != Rejected`, cộng dồn qty theo `OrderItemId` từ `ItemsJson` (`:78-84`).
   - Với mỗi `OrderItem` của order (KHÔNG tin `OrderItemId` client gửi), lấy `qty[oi.Id]`, bỏ qua `<= 0`, clamp `Math.Min(q, oi.Quantity - already)` (`:87-93`).
   - Nếu không còn dòng nào → báo lỗi; ngược lại INSERT `ReturnRequest` với `Status = Pending`, `RefundAmount` mặc định 0 (`:94-108`; entity `ReturnRequest.cs:28,30`). [Verified]
6. **Xem danh sách của tôi**: `Index` lọc `r.UserId == user.Id`, order by Id desc (`ReturnsController.cs:32-41`); view hiển thị status, `RefundAmount` (chỉ có sau khi duyệt), `AdminNote`, `RequestedAt.ToLocalFromUtc()` (`Views/Returns/Index.cshtml:75-103`). [Verified]

## Guards / transactions / validation
- **Guards đúng [Verified]**: ownership ở GET/POST/Index; `Status == Delivered`; cửa sổ 7 ngày theo log Delivered; `OrderItemId` được đối chiếu từ `order.OrderItems` nên không inject item của đơn khác; `[ValidateAntiForgeryToken]` trên POST (`ReturnsController.cs:59`); `ItemsJson` parse lỗi → list rỗng (`:25-29`).
- **Không có transaction/idempotency** cho POST Create: đọc `prior` rồi INSERT tách rời (`:78-108`), dẫn tới race (xem [[ISSUE-RMA-002_create-race-over-request]]). [Verified]
- **Ràng buộc DB**: `ReturnRequests` chỉ có index thường `IX_ReturnRequests_OrderId`, `IX_ReturnRequests_UserId`; không unique/check constraint cho items (`AppDbContext.cs:305-315`; migration `20261027084435_AddRmaAndChat.cs:33-65,114-122`). `Status` lưu string (`AppDbContext.cs:312`). [Verified]

## Breakpoints / missing guards
| # | Breakpoint | Evidence | Issue |
|---|---|---|---|
| 1 | FE gate dùng `OrderDate`, BE dùng `Delivered` log timestamp → nút bị ẩn oan khi đơn đặt >7 ngày nhưng mới giao ≤7 ngày | `OrderDetails.cshtml:247` vs `ReturnsController.cs:117-125,131-134` | [[ISSUE-RMA-003_ui-return-button-orderdate-drift]] |
| 2 | Check-then-insert race: 2 POST đồng thời cùng đọc `prior = 0` → tạo 2 request chồng SL vượt số đã mua | `ReturnsController.cs:78-108`; không transaction/unique | [[ISSUE-RMA-002_create-race-over-request]] |
| 3 | Form không trừ SL đã yêu cầu trước đó (`max=@item.Quantity`), BE clamp im lặng nhưng vẫn báo thành công | `Create.cshtml:48,61,89-94`; `ReturnsController.cs:90-92,109` | [[ISSUE-RMA-008_form-prior-qty-silent-clamp]] |
| 4 | Không validate max length `reason` (DB config 500) | `ReturnsController.cs:71`; `AppDbContext.cs:310`; `Create.cshtml:74` | [[ISSUE-RMA-009_reason-adminnote-maxlength-drift]] |
| 5 | Khách không có endpoint rút/hủy yêu cầu Pending; không có API trả về RMA | `ReturnsController.cs` (chỉ Index/Create); `OrdersApiController.cs:27-69` | Ghi nhận trong flow, không tạo issue riêng |
| 6 | Fallback `deliveredAt = OrderDate` khi thiếu log Delivered → đơn cũ giao trễ có thể bị từ chối oan | `ReturnsController.cs:117-125,132` | Ghi nhận (dependency vào log) |

## Linked issues
- [[ISSUE-RMA-002_create-race-over-request]]
- [[ISSUE-RMA-003_ui-return-button-orderdate-drift]]
- [[ISSUE-RMA-008_form-prior-qty-silent-clamp]]
- [[ISSUE-RMA-009_reason-adminnote-maxlength-drift]]

## Evidence
- `TaiNgheVN.Web/Controllers/ReturnsController.cs:12,25-29,32-41,45-57,59-111,117-136`
- `TaiNgheVN.Web/Views/Returns/Create.cshtml:23-24,48,61,74,89-94`
- `TaiNgheVN.Web/Views/Returns/Index.cshtml:75-103`
- `TaiNgheVN.Web/Views/Account/OrderDetails.cshtml:247-252`
- `TaiNgheVN.Web/Controllers/AccountController.cs:453-466`
- `TaiNgheVN.Core/Entities/ReturnRequest.cs:3-37`
- `TaiNgheVN.Infrastructure/Data/AppDbContext.cs:304-315`
- `TaiNgheVN.Infrastructure/Migrations/20261027084435_AddRmaAndChat.cs:33-65,114-122`

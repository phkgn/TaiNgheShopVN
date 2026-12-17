---
id: FLOW-RMA-02
type: domain-flow
severity: High
status: audited
source_files:
  - TaiNgheVN.Web/Areas/Admin/Controllers/ReturnsController.cs
  - TaiNgheVN.Web/Areas/Admin/Views/Returns/Details.cshtml
  - TaiNgheVN.Web/Areas/Admin/Views/Returns/Index.cshtml
  - TaiNgheVN.Web/Areas/Admin/Controllers/OrdersController.cs
  - TaiNgheVN.Web/Services/StockService.cs
  - TaiNgheVN.Web/Services/AuditLogger.cs
  - TaiNgheVN.Core/Pricing/OrderMath.cs
  - TaiNgheVN.Core/Entities/ReturnRequest.cs
  - TaiNgheVN.Core/Entities/Order.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/DashboardController.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/ReportsController.cs
  - TaiNgheVN.Web/Program.cs
tags:
  - audit/rma
  - domain-flow
---

# FLOW-RMA-02 — Admin xử lý đổi trả, hoàn tiền, hoàn kho & thu hồi điểm

Liên quan: [[01-System-Design-Map]] · [[00-Audit-Dashboard]] · Tạo yêu cầu: [[FLOW-RMA-01_return-request-creation]]

## Actors & Preconditions
- **Actor**: `Admin` hoặc `Manager` (`[Authorize(Roles = "Admin,Manager")]`, `Areas/Admin/Controllers/ReturnsController.cs:12-13`); riêng `Complete` yêu cầu `Admin` (`:130-131`). Role "Admin","Manager","Customer" được seed tại `Program.cs:550`. [Verified]
- **Precondition**: tồn tại `ReturnRequest` ở trạng thái tương ứng (`Pending` cho Approve/Reject, `Approved` cho Complete). [Verified]
- **Không kiểm tra lại**: eligibility 7 ngày, `Order.Status == Delivered`, hay tổng SL đã duyệt tích lũy của các request khác — chỉ check `Status` của chính request (`:64,117,135`). [Verified]

## State Diagram (ReturnRequest)

```mermaid
stateDiagram-v2
    [*] --> Pending: Customer Create
    Pending --> Pending: Approve lỗi/tx rollback (redirect Details)
    Pending --> Approved: POST Approve (Admin/Manager) — refund + restock + clawback points
    Pending --> Rejected: POST Reject (Admin/Manager) — bắt buộc adminNote
    Approved --> Completed: POST Complete (CHỈ Admin) — chỉ đổi Status
    Rejected --> [*]
    Completed --> [*]
    note right of Approved
      Order.Status vẫn là Delivered
      Không ghi OrderLog
      Không ảnh hưởng báo cáo doanh thu
    end note
```

## Sequence Diagram — Approve (nhánh chính)

```mermaid
sequenceDiagram
    actor A as Admin/Manager
    participant RC as Admin ReturnsController
    participant DB as AppDbContext
    participant ST as StockService
    participant AU as AuditLogger

    A->>RC: POST /Admin/Returns/Approve/{id} (anti-forgery, adminNote?)
    RC->>DB: Load ReturnRequest.Include(Order.OrderItems) WHERE Id=id
    alt r null hoặc r.Status != Pending
        RC-->>A: Redirect Index (im lặng)
    else Pending
        RC->>RC: goodsPaidTotal = OrderMath.GoodsPaidTotal(order)
        RC->>DB: BEGIN TRANSACTION
        loop mỗi line trong ParseLines(r.ItemsJson)
            RC->>RC: oi = order.OrderItems.Find(OrderItemId); qty = Min(l.Quantity, oi.Quantity)
            RC->>RC: refund += OrderMath.RefundAmount(oi.UnitPrice, qty, order.Total, goodsPaidTotal)
            RC->>ST: ReturnItemsAsync(ProductId, VariantId, qty, "Return#id", ...)
            ST->>DB: Product.Variants.Stock += qty (hoặc Product.Stock += qty nếu variant đã xóa)
            ST->>DB: Add StockLog(Type=CancelReturn) [variant + sync product]
        end
        RC->>RC: r.RefundAmount = refund; r.Status = Approved; AdminNote/ResolvedBy/ResolvedAt
        opt PointsEarned > 0 && goodsPaidTotal > 0 && refund > 0
            RC->>DB: Users.Find(order.UserId)
            RC->>RC: revoke = OrderMath.RevokePoints(order.PointsEarned, refund, goodsPaidTotal)
            RC->>RC: buyer.MembershipPoints = Max(0, current - revoke)
        end
        RC->>DB: SaveChanges + COMMIT
        RC->>AU: LogAsync("Approve", "ReturnRequest", ...) [NGOÀI transaction, trong try]
        RC-->>A: Redirect Details + TempData Success/Error
    end
```

## Step-by-step với evidence

### 1. Danh sách & chi tiết
- `Index(status)` lọc theo enum, đếm `PendingCount` toàn cục (`Areas/Admin/Controllers/ReturnsController.cs:31-38`); view hiển thị refund, trạng thái, thời gian local (`Areas/Admin/Views/Returns/Index.cshtml:93-115`). [Verified]
- `Details(id)` include Order.OrderItems.Product + User (`:41-49`); view dựng bảng dự tính bằng `oi.UnitPrice * l.Quantity` (giá gộp) (`Details.cshtml:124-150`). [Verified]
- Nút action theo trạng thái: `Pending` → form Approve + Reject; `Approved` → form Complete — view không kiểm tra role (`Details.cshtml:157-203`). [Verified]

### 2. Approve — tiền hoàn
- `goodsPaidTotal = OrderMath.GoodsPaidTotal(order) = Max(0, DiscountedTotal - ShippingFee)` (`OrderMath.cs:58-59`) → loại phí ship khỏi cơ sở hoàn. [Verified]
- Mỗi dòng: `refund += RefundAmount(unitPrice, qty, order.Total, goodsPaidTotal)` với `paid = unitPrice*qty * goodsPaidTotal / orderTotal`, làm tròn AwayFromZero (`OrderMath.cs:95-102`). `order.Total` là subtotal hàng gộp lúc tạo đơn (`CheckoutController.cs:239,258-259`); `DiscountedTotal` = goods sau giảm + ship (`:259,265`) → tỷ lệ phân bổ giảm giá nhất quán. [Verified]
- `qty = Math.Min(l.Quantity, oi.Quantity)` — chỉ cap theo từng dòng đơn, **không trừ SL của các ReturnRequest Approved/Completed khác** (`Areas/Admin/Controllers/ReturnsController.cs:72-81`). [Verified]
- `RefundAmount` snapshot vào `ReturnRequest` chỉ khi Approve (`:82`); trước đó là 0 (`ReturnRequest.cs:28`). [Verified]

### 3. Approve — hoàn kho & StockLog
- `StockService.ReturnItemsAsync` (`StockService.cs:193-220`): nếu `variantId > 0` và variant còn → `v.Stock += qty`, log `CancelReturn` cho variant + log sync `Product.Stock = Sum(Variants)`; variant đã xóa → cộng vào `Product.Stock`; không variant → cộng `Product.Stock`. Reference `Return#{r.Id}`. [Verified]
- Không có kiểm tra idempotency theo `ReferenceId`; gọi lại sẽ cộng kho lần nữa (bảo vệ duy nhất là check `r.Status != Pending` ở `:64`). [Verified]
- Không có thay đổi `OrderItem`/cờ "returned" trên dòng hàng. [Verified]

### 4. Approve — thu hồi điểm
- Chỉ chạy khi `order.UserId` non-empty, `order.PointsEarned > 0`, `goodsPaidTotal > 0`, `refund > 0` (`:89-97`). [Verified]
- `revoke = RevokePoints(pointsEarned, refund, goodsPaidTotal)` = `Min(pointsEarned, (int)(pointsEarned * refund / goodsPaidTotal))` (double cast cắt phần thập phân) (`OrderMath.cs:108-114`). [Verified]
- Trừ trực tiếp `buyer.MembershipPoints = Math.Max(0, buyer.MembershipPoints - revoke)` — không lưu lại số điểm đã thu hồi, không audit field points; nếu điểm hiện tại thấp hơn `revoke` thì phần thiếu bị xóa nợ im lặng (`:94-96`). [Verified]
- `MembershipLevel` là thuộc tính computed từ `MembershipPoints` (`AppUser.cs:19-22`) nên không có drift level lưu cứng. [Verified — đạt]

### 5. Transaction & lỗi
- Toàn bộ loop hoàn kho + refund + điểm + `SaveChanges` nằm trong `BeginTransactionAsync` → `CommitAsync`, catch → `RollbackAsync` + TempData Error (`:69-109`). [Verified]
- `_audit.LogAsync` chạy **sau** `CommitAsync` nhưng vẫn trong `try`; `AuditLogger.LogAsync` gọi `SaveChangesAsync` nên có thể throw (`AuditLogger.cs:18-35`); catch gọi `tx.RollbackAsync()` trên transaction đã commit (`:105-109`). [Verified]
- Catch không log exception (`:105-109`) → mất dấu vết lỗi. [Verified]

### 6. Reject
- `FindAsync(id)`, bắt buộc `adminNote` non-whitespace, set `Status=Rejected`, `AdminNote=trim`, `ResolvedBy/ResolvedAt`, `SaveChanges`, audit (`:113-127`). Không giới hạn max length `adminNote`. [Verified]

### 7. Complete
- `FindAsync(id)`, yêu cầu `Status == Approved`, set `Completed`, `SaveChanges`, audit status change; **không** set/refund thêm gì, không cập nhật `Order`; chỉ role `Admin` (`:130-141`). [Verified]

## Guards / transactions / validation (tóm tắt)
| Kiểm tra | Trạng thái | Evidence |
|---|---|---|
| Role Admin/Manager cho Index/Details/Approve/Reject | [Verified — đạt] | `Areas/Admin/Controllers/ReturnsController.cs:12-13` |
| Antiforgery trên Approve/Reject/Complete | [Verified — đạt] | `:58,113,130` |
| Ownership admin (staff-only area) | [Verified — đạt] | `:12-13` |
| Order item id đối chiếu trong order của request | [Verified — đạt] | `:74` |
| Refund loại phí ship + phân bổ giảm giá | [Verified — đạt] | `OrderMath.cs:58-59,95-102` |
| Refund khớp preview admin | **Không đạt** | `Details.cshtml:124-150` vs `OrderMath.RefundAmount` |
| Cap SL lũy kế theo OrderItem | **Thiếu** | `:76` chỉ cap theo `oi.Quantity` |
| Atomic state transition (chống approve trùng) | **Thiếu** | `:61-64` read-check, không `ExecuteUpdate WHERE Status=Pending` (so sánh `OrdersController.cs:116-129`) |
| Thu hồi điểm không vượt/không mất nợ, có ledger | **Thiếu** | `:89-97` `Math.Max(0, ...)` |
| Đồng bộ Order.Status/OrderLog/báo cáo doanh thu | **Thiếu** | không mutate Order; `DashboardController.cs:31-37,50-55`; `ReportsController.cs:23,31-33` |
| Manager có thể Complete | **Không** (UI vẫn hiện nút) | `:130-131` vs `Details.cshtml:187-203` |
| Max length AdminNote 500 | **Thiếu validate BE** | `AppDbContext.cs:311`; `Details.cshtml:167,180` |
| Audit nằm trong transaction / lỗi được log | **Không** | `:100-109` |

## Breakpoints / missing guards
1. Approve không cap lũy kế + không atomic → double refund/restock/points nếu có request chồng SL hoặc 2 admin approve đồng thời → [[ISSUE-RMA-001_approve-double-refund-no-atomic-guard]].
2. Preview "Tổng hoàn dự tính" dùng giá gộp → lệch số thực hoàn → [[ISSUE-RMA-004_admin-refund-preview-gross-drift]].
3. Manager thấy nút Complete nhưng bị 403 (action Admin-only) → [[ISSUE-RMA-005_manager-complete-role-mismatch]].
4. Clawback điểm bị giới hạn bởi số dư hiện tại, không ledger → [[ISSUE-RMA-006_points-clawback-silent-cap]].
5. Return/refund không cập nhật Order.Status/OrderLog/doanh thu → [[ISSUE-RMA-007_return-not-synced-order-reports]].
6. Max length adminNote/reason drift → [[ISSUE-RMA-009_reason-adminnote-maxlength-drift]].
7. Audit sau commit + rollback đã commit + catch không log → [[ISSUE-RMA-010_approve-audit-outside-tx]].
8. Demo seeder tạo RefundAmount gộp, không restock/StockLog → [[ISSUE-RMA-011_demo-seeder-refund-invariant-drift]].

## Linked issues
- [[ISSUE-RMA-001_approve-double-refund-no-atomic-guard]]
- [[ISSUE-RMA-004_admin-refund-preview-gross-drift]]
- [[ISSUE-RMA-005_manager-complete-role-mismatch]]
- [[ISSUE-RMA-006_points-clawback-silent-cap]]
- [[ISSUE-RMA-007_return-not-synced-order-reports]]
- [[ISSUE-RMA-009_reason-adminnote-maxlength-drift]]
- [[ISSUE-RMA-010_approve-audit-outside-tx]]
- [[ISSUE-RMA-011_demo-seeder-refund-invariant-drift]]

## Evidence
- `TaiNgheVN.Web/Areas/Admin/Controllers/ReturnsController.cs:12-13,31-38,41-49,59-111,113-127,130-141`
- `TaiNgheVN.Web/Areas/Admin/Views/Returns/Details.cshtml:124-150,157-203`
- `TaiNgheVN.Web/Services/StockService.cs:193-220`
- `TaiNgheVN.Web/Services/AuditLogger.cs:18-35`
- `TaiNgheVN.Core/Pricing/OrderMath.cs:58-59,95-114`
- `TaiNgheVN.Web/Controllers/CheckoutController.cs:239-266`
- `TaiNgheVN.Web/Areas/Admin/Controllers/OrdersController.cs:112-129`
- `TaiNgheVN.Web/Areas/Admin/Controllers/DashboardController.cs:31-37,50-55`
- `TaiNgheVN.Web/Areas/Admin/Controllers/ReportsController.cs:23,31-33`
- `TaiNgheVN.Web/Program.cs:550`

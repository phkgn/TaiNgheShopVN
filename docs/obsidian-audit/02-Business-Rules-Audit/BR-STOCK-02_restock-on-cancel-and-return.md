---
id: BR-STOCK-02
type: business-rule
severity: High
status: audited
source_files:
  - TaiNgheVN.Web/Services/StockService.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/OrdersController.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/ReturnsController.cs
  - TaiNgheVN.Web/Controllers/AccountController.cs
  - TaiNgheVN.Web/Controllers/ReturnsController.cs
  - TaiNgheVN.Core/Entities/StockLog.cs
  - TaiNgheVN.Core/Entities/Order.cs
tags:
  - audit/stock
  - business-rule
---

# BR-STOCK-02 — Hoàn kho khi hủy đơn & duyệt đổi trả

## Rule statement
- Đơn bị hủy (khách tự hủy khi `Pending`, hoặc admin hủy từ `Pending/Confirmed/Processing`) phải hoàn đúng số lượng từng `OrderItem` về variant (nếu `VariantId > 0`) hoặc `Product.Stock` (nếu không variant), ghi `StockLog Type=CancelReturn` với `ReferenceId = Order#<id>`; mỗi đơn chỉ hoàn kho tối đa 1 lần.
- Khi admin duyệt `ReturnRequest` (`Approve`), từng dòng trả hoàn kho tối đa số lượng đã mua (`min(qty, oi.Quantity)`), ghi log `CancelReturn`, `ReferenceId = Return#<id>`.
- Nếu variant trong đơn đã bị xóa, hệ thống fallback cộng vào `Product.Stock` để không mất tồn kho.

## Source of truth
`StockService.ReturnOnCancelAsync` (L132-164), `StockService.ReturnItemsAsync` (L193-220), `Admin/Controllers/OrdersController.UpdateStatus` (L135-155), `AccountController.CancelOrder` (L468-531), `Admin/Controllers/ReturnsController.Approve` (L57-111). [Verified]

## Cross-layer matrix

| Layer | Hành vi thực tế | Evidence |
|---|---|---|
| UI | Admin order có nút đổi trạng thái theo state machine (chỉ hủy từ Pending/Confirmed/Processing); khách thấy nút hủy khi Pending. | `Areas/Admin/Controllers/OrdersController.cs:292-305`; `Views/Account/OrderDetails.cshtml` (gọi `CancelOrder`) [Verified] |
| FE | Không có JS tính lại tồn; form POST kèm antiforgery. | `AccountController.CancelOrder` `[ValidateAntiForgeryToken]` L469 [Verified] |
| API | Không có API hủy/hoàn kho (`OrdersApiController` chỉ đọc). | `Controllers/Api/OrdersApiController.cs` [Verified] |
| BE | Khách hủy: `ExecuteUpdate` atomic `WHERE Status == Pending` rồi mới `ReturnOnCancelAsync` + trả lượt coupon. Admin hủy: `ExecuteUpdate WHERE Status == oldStatus` trong transaction rồi `ReturnOnCancelAsync`. `ReturnOnCancelAsync`/`ReturnItemsAsync` tải `Products.Include(Variants)`, cộng stock và ghi log; variant không còn → cộng `p.Stock`. | `AccountController.cs:475-527`; `Admin/OrdersController.cs:112-155`; `StockService.cs:132-164,193-220` [Verified] |
| DB | `StockLog.VariantId/ProductId` FK `SetNull`; `OrderItem.VariantId` là int thường (không FK) nên vẫn giữ id variant đã xóa. `OrderLog` ghi Old/NewStatus. | `AppDbContext.cs:250-262`; `Core/Entities/OrderItem.cs` [Verified] |

## Consistency verdict
- **Chống hoàn kho 2 lần khi hủy (relational)**: đạt nhờ `ExecuteUpdate` điều kiện trạng thái (khách + admin) và state machine admin cấm hủy sau `Delivered` → không restock đơn đã giao. [Verified]
- **Fallback variant đã xóa phá invariant cho product còn variant khác** và số lượng hoàn sẽ bị mất ở lần sync variant kế tiếp. [Verified] → [[ISSUE-STOCK-006_deleted-variant-restock-loses-invariant]]
- **`ReturnsController.Approve` (admin) có TOCTOU tương tự PO**: đọc `r.Status != Pending` ngoài transaction, không có conditional update → 2 admin duyệt đồng thời có thể hoàn kho/refund 2 lần trên DB không khóa (SQLite có thể chặn bằng write lock). [Verified code path, race trên SQLite [Unverified/Assumed]] — chủ yếu thuộc phạm vi RMA, ghi nhận ở đây vì tác động tồn kho.
- Test hiện có chỉ kiểm tra fallback trên product **không có variant** (`SwarmHardeningTests.cs:140-186`), không phủ nhánh product còn variant khác → test che mất lỗi. [Verified]

## Gaps/edge cases
- `ReturnOnCancelAsync` không idempotent tự thân (không kiểm tra OrderLog/đã hoàn chưa) — an toàn chỉ nhờ guard trạng thái phía caller. [Verified]
- `ReturnItemsAsync` bỏ qua im lặng nếu product không tồn tại hoặc `qty <= 0`. [Verified]
- `ReturnOnCancelAsync` xử lý `oi.Quantity <= 0` bằng `continue` (không log). [Verified]
- Coupon `TimesUsed` giảm khi hủy đơn (chỉ ảnh hưởng pricing, tham chiếu chéo). [Verified]

## Linked issues
- [[ISSUE-STOCK-006_deleted-variant-restock-loses-invariant]]
- [[ISSUE-STOCK-001_product-stock-vs-variant-stock-invariant-drift]]
- [[ISSUE-STOCK-003_po-complete-double-import-race]] (cùng pattern TOCTOU)

## Evidence
- `TaiNgheVN.Web/Services/StockService.cs:131-220`
- `TaiNgheVN.Web/Areas/Admin/Controllers/OrdersController.cs:135-155,292-305`
- `TaiNgheVN.Web/Controllers/AccountController.cs:468-531`
- `TaiNgheVN.Web/Areas/Admin/Controllers/ReturnsController.cs:57-111`
- `TaiNgheVN.Tests/SwarmHardeningTests.cs:140-186`

---
id: BR-DB-04
type: business-rule
severity: High
status: audited
source_files:
  - TaiNgheVN.Web/Controllers/CheckoutController.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/OrdersController.cs
  - TaiNgheVN.Web/Controllers/AccountController.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/ReturnsController.cs
  - TaiNgheVN.Web/Controllers/ReturnsController.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/InventoryController.cs
  - TaiNgheVN.Web/Services/StockService.cs
tags:
  - audit/db
  - db/transactions
  - db/race
---

# BR-DB-04 — Workflow nhiều write phải atomic, idempotent và có guard trạng thái ở DB

## Rule statement
Mỗi nghiệp vụ ghi nhiều bảng (tạo đơn + trừ kho + coupon; đổi trạng thái + kho + điểm + log; duyệt RMA + hoàn kho + hoàn tiền + thu điểm; hoàn tất PO + nhập kho) phải nằm trong transaction, có guard trạng thái điều kiện (`WHERE Status = ...` hoặc concurrency token) để chống double-submit/race, và không silent-skip dòng hàng.

## Source of truth
- Checkout: `CheckoutController.cs:234-340` (transaction 275, deduct 279-288, coupon conditional update 293-307, SaveChanges 326/330, commit 331).
- Admin order status: `Areas/Admin/Controllers/OrdersController.cs:89-184` (conditional `ExecuteUpdate` 118-120, restock/coupon 136-155, points 158-164, log 167-178).
- Customer cancel: `AccountController.cs:475-526` (transaction + conditional update 479 + log 526).
- RMA: `Areas/Admin/Controllers/ReturnsController.cs:59-112` (Approve), `Controllers/ReturnsController.cs:59-111` (customer Create).
- PO: `Areas/Admin/Controllers/InventoryController.cs:95-113`; `StockService.cs:167-190`.

## Cross-layer matrix
| UI | FE | API | BE | DB |
| :-- | :-- | :-- | :-- | :-- |
| Double-click/2 tab admin | JS không chặn submit trùng | `/Checkout/PlaceOrderJson` có `X-Idempotency-Key` (Session key, không DB unique) | Checkout/AdminOrders/AccountCancel có transaction + guard; Returns/PO chưa | Không concurrency token trên Order/ReturnRequest/PurchaseOrder; `InFlightOrders` là static in-memory theo process |

Bằng chứng:
- **Đạt** [Verified]: Checkout transaction + `DeductForSaleAsync` `ExecuteUpdate` guard `Stock >= qty` (`StockService.cs:65-70, 88-92`); coupon conditional `TimesUsed < MaxUsage` (`CheckoutController.cs:296-301`); Admin `UpdateStatus` conditional `WHERE Status == oldStatus` + tx (`Areas/Admin/Controllers/OrdersController.cs:112-128`); customer cancel cũng conditional (`AccountController.cs:475-481`).
- **Hổng** [Verified]: `ReturnsController.Approve` kiểm tra `r.Status != Pending` ở `:64` **trước** `BeginTransactionAsync` `:69`, sau đó set `Approved` và SaveChanges không có `WHERE Status='Pending'` (`:82-100`).
- **Hổng** [Verified]: customer Returns `Create` đọc prior quantity (`Controllers/ReturnsController.cs:78-84`) rồi insert (`:100-108`) ngoài transaction/không unique constraint.
- **Hổng** [Verified]: `InventoryController.CompletePO` đọc PO kiểm tra Draft ở `:97-99` trước tx `:100`, không conditional update; `StockService.ImportFromPOAsync` `continue` im lặng nếu product/variant không tìm thấy (`:172-177`).
- MoMo confirm `CheckoutController.cs:668-687` chỉ check `order.Status != Pending` trong memory rồi SaveChanges, không conditional.

## Consistency verdict
**Không nhất quán** — checkout/cancel/order-status tốt; RMA, PO completion và MoMo confirm thiếu guard/idempotency ([Verified]).

## Gaps/edge cases
- `InFlightOrders` (`CheckoutController.cs:180`) chỉ chống trùng trong 1 process; multi-instance/restart không bảo vệ; idempotency key lưu trong Session (cookie), không phải bảng DB unique.
- `ReturnRequest.ItemsJson` parse không dedupe `OrderItemId` (`Areas/Admin/Controllers/ReturnsController.cs:51-57, 72-81`) → một dòng trùng có thể hoàn/hoàn kho 2 lần trong cùng request.
- `PurchaseOrderItem.VariantId` không FK → dòng nhập sai bị bỏ qua im lặng nhưng PO vẫn `Completed` và `TotalQty` tính cả dòng đó.

## Linked issues
- [[ISSUE-DB-004_return-approve-not-idempotent]]
- [[ISSUE-DB-005_return-create-quantity-race]]
- [[ISSUE-DB-006_po-complete-race-silent-skip]]
- [[ISSUE-DB-019_momo-confirm-non-atomic]]

## Evidence
`CheckoutController.cs:275-331, 668-687`, `Areas/Admin/Controllers/OrdersController.cs:112-178`, `AccountController.cs:475-526`, `Areas/Admin/Controllers/ReturnsController.cs:59-101`, `Controllers/ReturnsController.cs:78-108`, `InventoryController.cs:95-113`, `StockService.cs:167-190` — [Verified].

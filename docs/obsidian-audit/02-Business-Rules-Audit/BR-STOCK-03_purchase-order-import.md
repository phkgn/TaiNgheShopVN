---
id: BR-STOCK-03
type: business-rule
severity: High
status: audited
source_files:
  - TaiNgheVN.Web/Areas/Admin/Controllers/InventoryController.cs
  - TaiNgheVN.Web/Services/StockService.cs
  - TaiNgheVN.Web/Areas/Admin/Views/Inventory/CreatePO.cshtml
  - TaiNgheVN.Web/Areas/Admin/Views/Inventory/PurchaseOrders.cshtml
  - TaiNgheVN.Core/Entities/PurchaseOrder.cs
  - TaiNgheVN.Infrastructure/Data/AppDbContext.cs
tags:
  - audit/stock
  - business-rule
---

# BR-STOCK-03 — Phiếu nhập hàng (PurchaseOrder) & nhập kho

## Rule statement
- `Manager` hoặc `Admin` được tạo phiếu nhập ở trạng thái `Draft`; **chỉ `Admin`** được `CompletePO` (nhập kho thật) hoặc `CancelPO`.
- `CompletePO` chỉ hợp lệ khi phiếu đang `Draft`; khi hoàn tất: cộng tồn kho theo từng dòng (`VariantId > 0` → variant + sync `Product.Stock = SUM(variants)`; `VariantId = 0` → `Product.Stock`), ghi `StockLog Type=Import ReferenceId=PO#<id>`, đặt `Status=Completed`, `CompletedAt=UtcNow`, ghi `AuditLog`, tất cả trong 1 transaction.
- `CancelPO` chỉ hủy được phiếu `Draft`; phiếu đã `Completed/Cancelled` không đổi được.
- Mỗi dòng PO phải có `Quantity > 0`, `CostPrice >= 0`; `TotalQty`/`TotalCost` là tổng các dòng.

## Source of truth
`InventoryController` (`CreatePO` L59-90, `CompletePO` L92-114, `CancelPO` L116-128) + `StockService.ImportFromPOAsync` (L167-190) + `Core/Entities/PurchaseOrder.cs` (L3-54). [Verified]

## Cross-layer matrix

| Layer | Hành vi thực tế | Evidence |
|---|---|---|
| UI | `CreatePO` cho chọn **mọi product**: với product có variant vẫn có thêm option `vid = 0` "(kho chung)". Nút Nhập kho/Hủy chỉ hiện với `Admin`; `Manager` thấy "Chờ Admin duyệt". | `Views/Inventory/CreatePO.cshtml:82-91`; `Views/Inventory/PurchaseOrders.cshtml:89-110` [Verified] |
| FE | JS dựng `select` option `pid|vid`, hidden `productIds/variantIds` + `quantities/costPrices`; không validate variant thuộc product hay product tồn tại (chỉ lấy từ danh sách render). | `Views/Inventory/CreatePO.cshtml:93-120` [Verified] |
| API | Không có REST API cho PO. | — [Verified] |
| BE | `CreatePO` kiểm tra `supplierName` rỗng, bỏ dòng `productId<=0 || qty<=0`, `CostPrice = Math.Max(0, ...)`, yêu cầu ≥1 dòng; **không** kiểm tra product tồn tại, variant thuộc product, hay trùng dòng. `CompletePO` load PO + Items, check `Status != Draft` **trước** khi `BeginTransactionAsync`, rồi `ImportFromPOAsync` + `SaveChanges`; `ImportFromPOAsync` bỏ qua im lặng item nếu product/variant không tìm thấy. `AuditLog` ghi sau commit. | `InventoryController.cs:59-128`; `StockService.cs:167-190` [Verified] |
| DB | `PurchaseOrder.Status` lưu string (`Draft/Completed/Cancelled`), không có unique/version guard; `PurchaseOrderItem.ProductId` FK `Restrict`, `PurchaseOrderId` cascade; không FK tới `ProductVariant` (VariantId chỉ là int). | `AppDbContext.cs:264-279`; `Entities/PurchaseOrder.cs:35-54` [Verified] |

## Consistency verdict
- **Phân quyền Admin/Manager nhất quán UI ↔ BE**: class `[Authorize(Roles="Admin,Manager")]`, `CompletePO/CancelPO` có thêm `[Authorize(Roles="Admin")]` (kết hợp AND → chỉ Admin). [Verified]
- **Trạng thái PO khi Complete có race**: check `Draft` ngoài transaction, cập nhật không điều kiện → có thể nhập kho 2 lần khi request đồng thời trên DB không serialize. [Verified code] → [[ISSUE-STOCK-003_po-complete-double-import-race]]
- **Nhập "kho chung" cho product có variant phá invariant & mất tồn kho** sau lần sync variant kế tiếp. [Verified] → [[ISSUE-STOCK-002_po-product-level-import-for-variant-product]]
- **CompletePO báo thành công `+TotalQty` dù có thể bỏ qua dòng lỗi**; `View` không hiển thị variant của dòng PO (chỉ `Product.Name xQty`). [Verified] → [[ISSUE-STOCK-013_createpo-line-validation-and-false-summary]]
- Không có test nào cho `InventoryController`/`ImportFromPOAsync`. [Verified]

## Gaps/edge cases
- `costPrices` là `List<long>` bind theo vị trí; lệch độ dài list được xử lý fallback 0 nhưng không báo lỗi. Số lượng/giá vốn không có upper bound. [Verified]
- `CompletePO` catch mọi exception → `TempData["Error"] = "Lỗi nhập kho."`, không log chi tiết exception. [Verified]
- `CancelPO` không có audit nếu SaveChanges lỗi; ghi audit sau SaveChanges (không transaction chung). [Verified]
- `CreatedBy/CreatedAt` lưu string/UTC đúng convention; view hiển thị `ToLocalFromUtc()`. [Verified]

## Linked issues
- [[ISSUE-STOCK-002_po-product-level-import-for-variant-product]]
- [[ISSUE-STOCK-003_po-complete-double-import-race]]
- [[ISSUE-STOCK-013_createpo-line-validation-and-false-summary]]

## Evidence
- `TaiNgheVN.Web/Areas/Admin/Controllers/InventoryController.cs:59-128`
- `TaiNgheVN.Web/Services/StockService.cs:166-190`
- `TaiNgheVN.Web/Areas/Admin/Views/Inventory/CreatePO.cshtml:82-120`
- `TaiNgheVN.Web/Areas/Admin/Views/Inventory/PurchaseOrders.cshtml:77-112`
- `TaiNgheVN.Infrastructure/Data/AppDbContext.cs:264-279`

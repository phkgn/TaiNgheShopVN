---
id: ISSUE-DB-007
type: issue
severity: Medium
status: open
source_files:
  - TaiNgheVN.Infrastructure/Data/AppDbContext.cs
  - TaiNgheVN.Infrastructure/Migrations/AppDbContextModelSnapshot.cs
  - TaiNgheVN.Web/Controllers/ProductsController.cs
  - TaiNgheVN.Web/Services/StockService.cs
  - TaiNgheVN.Core/Entities/OrderItem.cs
  - TaiNgheVN.Core/Entities/PurchaseOrder.cs
tags:
  - audit/db
  - db/foreign-keys
  - db/integrity
  - db/stock
---

# ISSUE-DB-007 — `OrderItem.VariantId`/`PurchaseOrderItem.VariantId` không có FK; xóa variant để lại tham chiếu mồ côi

## Summary
Schema lưu `OrderItems.VariantId` và `PurchaseOrderItems.VariantId` là `int` không FK/index. `ProductsController.Edit` xóa variant không có trong form (`RemoveRange`) mà không kiểm tra OrderItems/PurchaseOrderItems. Hệ quả: order/PO trỏ tới variant đã mất; các luồng hoàn/hủy phải fallback cộng `Product.Stock`, lệch với tổng variant.

## Severity rationale
Medium: dữ liệu lịch sử vẫn còn `VariantInfo` snapshot nên đơn cũ không vỡ hoàn toàn, nhưng tồn kho hoàn/hủy bị cộng sai chỗ (Product thay vì variant) và PO import có thể silent-skip; không chặn được variant không thuộc product ở DB.

## Evidence
- `AppDbContext.cs:104-116`: `OrderItem` chỉ cấu hình FK `Order` và `Product` (Restrict); không có quan hệ với `ProductVariant` — [Verified].
- `AppDbContextModelSnapshot.cs:591-622`: `OrderItems` chỉ index `OrderId`, `ProductId`; `VariantId` là `INTEGER` thường. Tương tự `PurchaseOrderItems` (`:1060-1092`) — [Verified].
- Live DB `PRAGMA index`/schema: không có `IX_OrderItems_VariantId` hay FK tới `ProductVariants` — [Verified].
- `ProductsController.cs:403-407`: `var incomingExistingIds = postedVariants...; var toDelete = existing.Variants.Where(v => !incomingExistingIds.Contains(v.Id)); _db.ProductVariants.RemoveRange(toDelete);` — không check tham chiếu — [Verified].
- `StockService.cs:141-155`: nếu variant đã xóa thì cộng `p.Stock += oi.Quantity` và log "variant đã xóa"; `:176-177` PO import `continue` nếu variant không tìm thấy — [Verified].
- Đã có fallback `Reorder` bỏ qua dòng variant đã xóa (`AccountController.Reorder`) — [Verified].

## Expected vs Actual
- Expected: không thể xóa variant đang được OrderItem/PurchaseOrderItem tham chiếu (Restrict) hoặc có soft-delete/archive; FK đảm bảo toàn vẹn.
- Actual: xóa tự do; tham chiếu mồ côi; tồn kho hoàn về Product thay vì variant; admin Edit/Adjust sau đó tính lại tổng variant sẽ nuốt số đã hoàn.

## Failure scenario & impact
1) Product có variant "Đen" đã bán trong 2 đơn. 2) Admin Edit Product, xóa variant "Đen" khỏi bảng (hoặc form không post variant đó) → `RemoveRange`. 3) Khách hủy đơn cũ / RMA duyệt hoàn: `ReturnOnCancelAsync`/`ReturnItemsAsync` không tìm thấy variant → cộng vào `Product.Stock` (không vào variant nào). 4) Admin chỉnh variant khác → `Product.Stock = sum(variants)` ghi đè, số lượng hoàn biến mất. 5) PO cũ chứa variant đó CompletePO → dòng bị bỏ qua im lặng ([[ISSUE-DB-006_po-complete-race-silent-skip]]).

## Drift dimension
Edge cases/data integrity (referential integrity, null/missing variant).

## Recommended fix
- Thêm FK `OrderItems.VariantId` (nullable/0 = none khó với FK; nên chuẩn hóa nullable `int?` hoặc bảng mapping) với `OnDelete(Restrict)`; tương tự `PurchaseOrderItems.VariantId` hoặc bỏ cột.
- Trong `ProductsController.Edit`, chặn xóa variant đang có OrderItem/PurchaseOrderItem/Return đang xử lý; hoặc soft-delete (`IsDeleted`) để giữ tham chiếu.
- Sửa `ReturnOnCancelAsync`/`ReturnItemsAsync` để báo lỗi nếu variant mất thay vì cộng lặng lẽ vào Product.Stock.

## Verification steps
1. Thử xóa variant đã có OrderItem → request bị chặn (hoặc FK exception được bắt và báo lỗi).
2. Query live: `SELECT COUNT(*) FROM OrderItems oi WHERE oi.VariantId>0 AND NOT EXISTS (SELECT 1 FROM ProductVariants v WHERE v.Id=oi.VariantId AND v.ProductId=oi.ProductId)` phải = 0 (hiện tại 0 nhưng chưa được bảo vệ).
3. Test hủy/RMA sau khi soft-delete variant → tồn kho và StockLog khớp variant.

## Links
- Source rule: [[BR-DB-03_referential-integrity-and-cascade]]
- Liên quan: [[ISSUE-DB-002_stock-dual-source-of-truth-drift]], [[ISSUE-DB-006_po-complete-race-silent-skip]]

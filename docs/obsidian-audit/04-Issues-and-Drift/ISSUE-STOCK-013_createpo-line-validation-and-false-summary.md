---
id: ISSUE-STOCK-013
type: issue
severity: Low
status: audited
source_files:
  - TaiNgheVN.Web/Areas/Admin/Controllers/InventoryController.cs
  - TaiNgheVN.Web/Services/StockService.cs
  - TaiNgheVN.Web/Areas/Admin/Views/Inventory/CreatePO.cshtml
  - TaiNgheVN.Web/Areas/Admin/Views/Inventory/PurchaseOrders.cshtml
tags:
  - audit/stock
  - issue
  - validation-drift
  - error-handling
---

# ISSUE-STOCK-013 — Tạo/Complete PO thiếu validate dòng hàng; `ImportFromPOAsync` bỏ qua dòng lỗi nhưng `CompletePO` vẫn báo nhập đủ `+TotalQty`

> **Partial coverage note (wave 2–3, chưa đánh fixed):** phần silent-skip/rollback đã được xử lý bởi [[ISSUE-DB-006_po-complete-race-silent-skip]] (fix `c13ca35`); phần validate dòng PO/CreatePO liên quan đã được xử lý một phần bởi [[ISSUE-STOCK-002_po-product-level-import-for-variant-product]] (fix `8a6641f`). Các item còn lại (hiển thị variant trong `PurchaseOrders.cshtml`, `DbUpdateException` → 500, gộp dòng trùng) **chưa được xác minh đóng** — file giữ `status: audited`, không mark alias fixed.

## Summary
`CreatePO` không validate `productId` tồn tại, `variantId` thuộc đúng product, hay trùng dòng; `variantIds`/`quantities`/`costPrices` là list bind theo vị trí. Khi `CompletePO`, `ImportFromPOAsync` `continue` im lặng nếu product/variant không tìm thấy, nhưng PO vẫn được đánh dấu `Completed`, `AuditLog` ghi `TotalQty`, và thông báo thành công "Đã nhập kho phiếu #id (+{po.TotalQty} sp)". View `PurchaseOrders` không hiển thị variant của dòng PO nên admin không phát hiện dòng nào bị bỏ. [Verified]

## Severity rationale
Low: UI hiện chỉ cho chọn option hợp lệ từ danh sách render, nên kịch bản cần sửa form (Manager/Admin) hoặc dữ liệu bị xóa (variant bị xóa trước khi Complete). Hậu quả là tồn kho nhập thiếu nhưng hệ thống báo đủ, khó phát hiện. [Verified]

## Evidence
- `TaiNgheVN.Web/Areas/Admin/Controllers/InventoryController.cs:61-85`: `CreatePO(string supplierName, string? note, List<int> productIds, List<int> variantIds, List<int> quantities, List<long> costPrices)` — chỉ check `supplierName` rỗng, dòng `productId<=0 || qty<=0` bị skip, `CostPrice = Math.Max(0, ...)`; không truy vấn DB validate product/variant, không kiểm tra `variantId > 0` thuộc `productId`, không kiểm tra SKU/variant còn tồn tại tại thời điểm tạo.
- `TaiNgheVN.Web/Services/StockService.cs:167-189`: `ImportFromPOAsync` — `var p = ... FirstOrDefaultAsync(x => x.Id == item.ProductId); if (p is null) continue;` (L172-173); `if (item.VariantId > 0) { var v = p.Variants.FirstOrDefault(x => x.Id == item.VariantId); if (v is null) continue; ... }` (L174-177). Không trả về số dòng/số lượng bị bỏ qua.
- `TaiNgheVN.Web/Areas/Admin/Controllers/InventoryController.cs:103-110`: sau `ImportFromPOAsync` → `po.Status = Completed` → save → `TempData["Success"] = $"Đã nhập kho phiếu #{id} (+{po.TotalQty} sp)."` dù có thể không cộng gì.
- `TaiNgheVN.Web/Areas/Admin/Views/Inventory/PurchaseOrders.cshtml:84-86`: cột chi tiết chỉ `@string.Join("; ", po.Items.Select(i => $"{i.Product?.Name ?? $"SP#{i.ProductId}"} x{i.Quantity}"))` — không thể hiện `VariantId`/SKU.
- Nếu `productIds` chứa id không tồn tại (sửa hidden input) → `PurchaseOrderItem.ProductId` FK `Restrict` (`AppDbContext.cs:277`) ném `DbUpdateException` không try/catch trong `CreatePO` → HTTP 500. [Verified]

## Expected vs Actual
- **Expected**: `CreatePO` validate từng dòng (product tồn tại; variant thuộc product; gộp hoặc chặn dòng trùng; giới hạn hợp lý qty/cost); `CompletePO` chỉ đánh dấu Completed khi mọi dòng import thành công, nếu skip phải báo rõ dòng nào/số lượng thực nhập; view PO hiển thị cả variant.
- **Actual**: Dòng không tìm thấy bị bỏ qua im lặng; PO vẫn Completed; thông báo/AuditLog dùng `TotalQty` kế hoạch; view che mất thông tin variant; input rác gây 500.

## Failure scenario & impact
1. Manager tạo PO cho variant V (SL 10). Trước khi Admin Complete, variant V bị xóa ở tab khác (Products/Edit) → `ImportFromPOAsync` bỏ dòng V; PO vẫn `Completed`, báo "+10 sp", `TotalCost` ghi nhận 10 đơn vị nhưng tồn kho không tăng; kế toán thấy đã nhập hàng nhưng kho trống.
2. Sửa hidden `productIds` sang id không tồn tại → POST CreatePO → `DbUpdateException` 500.
3. Tạo 2 dòng trùng cùng product+variant (UI cho phép "Thêm dòng") → 2 item riêng, tổng SL nhập đúng nhưng lịch sử PO/StockLog tách 2 lần; đối chiếu chứng từ khó hơn (minor).

## Drift dimension
Cross-layer contract/validation drift (UI options vs BE validation) + error handling (silent skip + misleading success) + data integrity (nhập thiếu không phát hiện).

## Recommended fix
- `CreatePO`: validate server-side danh sách dòng (tải Products.Include(Variants) theo tập `productIds`; mỗi dòng: product tồn tại, `variantId == 0` chỉ hợp lệ khi product không có variant [xem ISSUE-STOCK-002], variant tồn tại & thuộc product; qty ≥ 1 và ≤ trần hợp lý, costPrice ≥ 0); chặn hoặc gộp dòng trùng; bọc `SaveChangesAsync` catch `DbUpdateException` → TempData Error.
- `ImportFromPOAsync`: trả về `(int importedQty, int skippedQty)` hoặc throw/abort nếu có dòng không import được; `CompletePO` chỉ set Completed + báo `+importedQty` khi skipped = 0; nếu skipped > 0 → rollback + báo lỗi dòng cụ thể.
- `PurchaseOrders.cshtml`: hiển thị `Variant`/SKU cho từng dòng PO.

## Verification steps
1. Tạo PO → xóa variant → CompletePO → phải báo lỗi/không Completed, tồn kho không đổi (hiện tại Completed + báo thành công).
2. POST CreatePO với `productIds` chứa 999999 → báo lỗi tiếng Việt, không 500.
3. POST CreatePO với variant của product khác → bị từ chối.
4. View PurchaseOrders hiển thị tên variant/SKU của từng dòng.

## Links
- [[BR-STOCK-03_purchase-order-import]]
- [[ISSUE-STOCK-002_po-product-level-import-for-variant-product]]
- [[ISSUE-STOCK-003_po-complete-double-import-race]]

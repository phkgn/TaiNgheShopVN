---
id: BR-STOCK-04
type: business-rule
severity: High
status: audited
source_files:
  - TaiNgheVN.Web/Areas/Admin/Controllers/InventoryController.cs
  - TaiNgheVN.Web/Services/StockService.cs
  - TaiNgheVN.Web/Areas/Admin/Views/Inventory/Index.cshtml
  - TaiNgheVN.Web/Controllers/ProductsController.cs
  - TaiNgheVN.Web/Views/Products/Edit.cshtml
  - TaiNgheVN.Web/Services/AuditLogger.cs
tags:
  - audit/stock
  - business-rule
---

# BR-STOCK-04 — Điều chỉnh tồn kho thủ công & thay đổi tồn qua sửa sản phẩm

## Rule statement
- **Chỉ `Admin`** được điều chỉnh tồn kho thủ công (`Inventory/Adjust`). Tồn mới phải `>= 0`; nếu `VariantId > 0` phải thuộc đúng product và sau đó `Product.Stock = SUM(variants)`.
- Mỗi điều chỉnh hợp lệ phải tạo `StockLog Type=Adjust` (kèm `OldStock`, `NewStock`, `ChangeQty = new - old`, `PerformedBy`, `UserId`, `Note`) và 1 `AuditLog` entity `Product`.
- Mọi thay đổi tồn kho (kể cả qua form sửa sản phẩm) phải để lại vết trong `StockLog` để đối soát lịch sử kho.
- Sửa sản phẩm qua `Products/Edit`: stock variant nhập tay `>= 0`, SKU unique, và nếu product có variant thì `Product.Stock = tổng stock variant posted`.

## Source of truth
`InventoryController.Adjust` (L130-142) + `StockService.AdjustAsync` (L222-251) + `ProductsController.Edit` (L269-462) + `Views/Products/Edit.cshtml` (L56-70,224-229,341-352). [Verified]

## Cross-layer matrix

| Layer | Hành vi thực tế | Evidence |
|---|---|---|
| UI | Form Adjust chỉ render cho `User.IsInRole("Admin")`; option là từng variant nếu product có variant, ngược lại mới có "toàn sản phẩm" (`variantId = 0`), `newStock min="0"`, note maxlength 300. Form Edit sản phẩm: với variant product, ô `Stock` là readonly + JS cộng tổng variant; bảng variant cho sửa `Stock` trực tiếp. | `Views/Inventory/Index.cshtml:45-99`; `Views/Products/Edit.cshtml:58-64,225,341-352` [Verified] |
| FE | JS `sync()` ghi `productId/variantId` ẩn từ option; JS Edit tự tính tổng stock variant (không gọi server preview). | `Views/Inventory/Index.cshtml:86-98`; `Views/Products/Edit.cshtml:341-358` [Verified] |
| API | Không có API điều chỉnh tồn. | — [Verified] |
| BE | `Adjust`: check `newStock < 0`; gọi `_stock.AdjustAsync`; `SaveChanges`; `_audit.LogAsync("Update","Product",...)`; luôn set `TempData["Success"]`. `AdjustAsync`: variant path tìm `x.Id == variantId && x.ProductId == productId`, **return im lặng nếu null**, ghi log + set stock + sync product; product path **return im lặng nếu không tìm thấy**. `Products/Edit`: validate variant thủ công, set `existing.Stock = product.Stock` rồi gọi `ev.Stock = pv.Stock`/add variant, cuối cùng nếu `postedVariants.Count > 0` thì `existing.Stock = postedVariants.Sum(v => v.Stock)`; **không gọi `StockService`, không ghi `StockLog`**; có `ConcurrencyStamp` cho Product. | `InventoryController.cs:130-142`; `StockService.cs:222-251`; `ProductsController.cs:338-461` [Verified] |
| DB | `Product.Stock`/`ProductVariant.Stock` không có concurrency token/CHECK constraint; `StockLog.Type` lưu string; `StockLog` FK `ProductId/VariantId` SetNull. | `AppDbContext.cs:56-78,210-222,250-262` [Verified] |

## Consistency verdict
- **Adjust variant hợp lệ**: ghi log + sync product trong 1 `SaveChanges` (implicit transaction), UI ẩn product-level cho variant product. [Verified]
- **Adjust phản hồi sai khi target không tồn tại/hợp lệ**: no-op nhưng controller vẫn báo thành công và ghi AuditLog; POST tự chế `variantId=0` cho variant product cũng ghi đè `Product.Stock` lệch tổng variant. [Verified] → [[ISSUE-STOCK-011_adjust-silent-noop-false-success]]
- **Products/Edit là "cửa hậu" không log kho & có lost-update race**: sửa stock variant/product trực tiếp qua entity, không `StockLog`, không chặn ghi đè checkout đồng thời (variant không có concurrency token). [Verified] → [[ISSUE-STOCK-004_product-edit-bypasses-stocklog-and-race]]
- Xóa hết variant trong Edit sẽ đặt `Product.Stock` theo ô readonly đã JS tính về 0 → tồn sản phẩm về 0 dù trước đó có hàng; không có log. [Verified code path] (nằm trong phạm vi ISSUE-STOCK-004/BR gap).

## Gaps/edge cases
- `AdjustAsync` throw `ArgumentOutOfRangeException` cho `newStock < 0` nhưng controller đã chặn trước; service tự vệ nhưng controller không catch. [Verified]
- `Note` Adjust không trim/không chặn > 300 server-side (UI chỉ maxlength). [Verified]
- Chỉ Admin thấy nút Adjust; `Products/Edit` lại cho cả `Admin,Manager` sửa stock → phân quyền thay đổi tồn không nhất quán giữa 2 màn hình. [Verified]

## Linked issues
- [[ISSUE-STOCK-004_product-edit-bypasses-stocklog-and-race]]
- [[ISSUE-STOCK-011_adjust-silent-noop-false-success]]
- [[ISSUE-STOCK-001_product-stock-vs-variant-stock-invariant-drift]]

## Evidence
- `TaiNgheVN.Web/Areas/Admin/Controllers/InventoryController.cs:130-142`
- `TaiNgheVN.Web/Services/StockService.cs:222-251`
- `TaiNgheVN.Web/Areas/Admin/Views/Inventory/Index.cshtml:45-99`
- `TaiNgheVN.Web/Controllers/ProductsController.cs:269-462`
- `TaiNgheVN.Web/Views/Products/Edit.cshtml:56-70,224-229,341-358`
- `TaiNgheVN.Tests/SwarmHardeningTests.cs:113-138` (chỉ test newStock âm)

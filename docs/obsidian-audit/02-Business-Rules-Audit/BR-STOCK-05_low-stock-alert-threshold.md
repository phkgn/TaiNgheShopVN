---
id: BR-STOCK-05
type: business-rule
severity: Medium
status: audited
source_files:
  - TaiNgheVN.Web/Services/StockService.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/DashboardController.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/ReportsController.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/ProductsController.cs
  - TaiNgheVN.Web/Areas/Admin/Views/Dashboard/Index.cshtml
  - TaiNgheVN.Web/Areas/Admin/Views/Inventory/Index.cshtml
  - TaiNgheVN.Web/Areas/Admin/Views/Products/Index.cshtml
  - TaiNgheVN.Web/Views/Shared/_ProductCard.cshtml
tags:
  - audit/stock
  - business-rule
---

# BR-STOCK-05 — Ngưỡng & phạm vi cảnh báo sắp hết hàng

## Rule statement
- Nguồn tập trung duy nhất (SSOT) cho ngưỡng sắp hết hàng là `StockService.LowStockThreshold = 5`; `IsLowStock(stock) = stock < 5`.
- Dashboard và trang Inventory dùng `GetLowStockAsync()` để liệt kê sản phẩm sắp hết; báo cáo kho dùng `StockService.IsLowStock(...)` cho từng đơn vị tồn (variant nếu có, product nếu không).
- UI phải phản ánh đúng cùng ngưỡng và cùng đơn vị tồn (variant vs product).

## Source of truth
`TaiNgheVN.Web/Services/StockService.cs` L10, L16, L18-22. [Verified]

## Cross-layer matrix

| Layer | Hành vi thực tế | Evidence |
|---|---|---|
| UI | Dashboard "Sắp hết hàng" liệt kê `LowStockProducts` (product-level, `< 5`), badge đỏ khi `Stock == 0`. Inventory alert "Sắp hết hàng (dưới @threshold)". Admin Products filter label "Sắp hết hàng (≤ 5)" và badge "Sắp hết" khi `stockDisplay <= 5`. Product card đổi màu `low-stock` khi `cardStock < 10`. | `Views/Dashboard/Index.cshtml:205-244`; `Views/Inventory/Index.cshtml:101-119`; `Views/Products/Index.cshtml:55,124-135`; `Views/Shared/_ProductCard.cshtml:71` [Verified] |
| FE | Không có JS tính low-stock; card dùng `TotalVariantStock` nếu có variant. | `_ProductCard.cshtml:14` [Verified] |
| API | Không expose cờ low-stock trong API. | `ProductsApiController.cs` [Verified] |
| BE | `GetLowStockAsync` chỉ query `_db.Products.Where(p => p.Stock < t)` — **không xét variant**. ReportsController build inventory: variant rows dùng `IsLowStock(v.Stock)`, product rows dùng `IsLowStock(p.Stock)`. Admin ProductsController filter `"low"` = `p.Stock > 0 && p.Stock <= 5`, `"out"` = `p.Stock <= 0` (dùng `p.Stock`, không sync variant). | `StockService.cs:18-22`; `ReportsController.cs:35-44`; `Admin/Controllers/ProductsController.cs:43-44` [Verified] |
| DB | Không có cột/cờ low-stock; chỉ `Product.Stock`, `ProductVariant.Stock`. | `AppDbContext.cs` [Verified] |

## Consistency verdict
- **Không nhất quán ngưỡng**: `StockService.IsLowStock` là `< 5` nhưng Admin Products filter/badge dùng `<= 5` (tồn đúng 5 bị coi sắp hết ở Products, không ở Dashboard/Inventory/Reports). [Verified] → [[ISSUE-STOCK-005_low-stock-threshold-scope-drift]]
- **Không nhất quán phạm vi**: Dashboard/Inventory cảnh báo theo `Product.Stock`; Reports theo từng variant. Variant có stock ≤ 4 trên product tổng > 5 **không** xuất hiện trên cảnh báo Dashboard/Inventory; ngược lại product có variant chỉ còn hàng ở 1 variant không được cảnh báo ở 2 màn hình này. [Verified] → cùng issue.
- Danh sách sản phẩm "hết hàng" trong Admin Products (`p.Stock <= 0`) có thể lệch với `stockDisplay = TotalVariantStock` ở cột kế bên nếu `p.Stock` không đồng bộ. [Verified] → [[ISSUE-STOCK-001_product-stock-vs-variant-stock-invariant-drift]]

## Gaps/edge cases
- Ngưỡng "low-stock" phía UI ProductCard lại là `< 10` (khác hoàn toàn 5) — chỉ là style hiển thị, nằm ngoài rule cảnh báo kho nhưng là drift ngưỡng thứ ba. [Verified]
- `GetLowStockAsync(threshold)` hỗ trợ tham số nhưng caller luôn dùng mặc định. [Verified]
- Không có cơ chế cảnh báo chủ động (email/SignalR) khi sắp hết hàng; chỉ là truy vấn khi mở trang. [Verified]

## Linked issues
- [[ISSUE-STOCK-005_low-stock-threshold-scope-drift]]
- [[ISSUE-STOCK-001_product-stock-vs-variant-stock-invariant-drift]]

## Evidence
- `TaiNgheVN.Web/Services/StockService.cs:10,16-22`
- `TaiNgheVN.Web/Areas/Admin/Controllers/DashboardController.cs:91-92`
- `TaiNgheVN.Web/Areas/Admin/Controllers/ReportsController.cs:35-44,73`
- `TaiNgheVN.Web/Areas/Admin/Controllers/ProductsController.cs:40-46`
- `TaiNgheVN.Web/Areas/Admin/Views/Products/Index.cshtml:55,85,124-135`
- `TaiNgheVN.Web/Views/Shared/_ProductCard.cshtml:14,71`

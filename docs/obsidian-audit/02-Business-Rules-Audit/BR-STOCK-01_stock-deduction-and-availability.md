---
id: BR-STOCK-01
type: business-rule
severity: High
status: audited
source_files:
  - TaiNgheVN.Web/Services/StockService.cs
  - TaiNgheVN.Web/Controllers/CheckoutController.cs
  - TaiNgheVN.Web/Controllers/CartController.cs
  - TaiNgheVN.Web/Controllers/ProductsController.cs
  - TaiNgheVN.Web/Controllers/HomeController.cs
  - TaiNgheVN.Web/Controllers/Api/ProductsApiController.cs
  - TaiNgheVN.Infrastructure/Repositories/ProductRepository.cs
  - TaiNgheVN.Infrastructure/Data/AppDbContext.cs
  - TaiNgheVN.Core/Entities/Product.cs
  - TaiNgheVN.Core/Entities/ProductVariant.cs
  - TaiNgheVN.Web/Views/Shared/_ProductCard.cshtml
  - TaiNgheVN.Web/Views/Products/Details.cshtml
tags:
  - audit/stock
  - business-rule
---

# BR-STOCK-01 — Tồn kho khả dụng & trừ kho khi đặt hàng

## Rule statement
- Sản phẩm **không có variant**: tồn kho khả dụng = `Product.Stock`.
- Sản phẩm **có variant**: chỉ bán theo variant; tồn kho khả dụng của variant = `ProductVariant.Stock`; `Product.Stock` phải luôn bằng `SUM(ProductVariant.Stock)` (auto-sync).
- Khi checkout, mọi dòng hàng phải qua kiểm tra tồn rồi trừ kho **nguyên tử** trong transaction tạo Order: lệnh trừ chỉ thành công nếu `Stock >= qty`, mỗi lần trừ ghi 1 `StockLog Type=Sale` gắn `ReferenceId = Order#<id>`.
- Sản phẩm có variant nhưng thiếu `VariantId` trong giỏ bị từ chối bán ("Vui lòng chọn biến thể").

## Source of truth
`TaiNgheVN.Web/Services/StockService.cs` (`DeductForSaleAsync` L56-129, `CanSellAsync` L24-34) + `TaiNgheVN.Core/Entities/Product.cs` (`TotalVariantStock` L84, `HasVariants` L59) + transaction `CheckoutController.CreateOrderAsync` (L234-340). [Verified]

## Cross-layer matrix

| Layer | Hành vi thực tế | Evidence |
|---|---|---|
| UI | Variant product: chọn màu/tùy chọn, nút disable khi `match.stock <= 0`; card hiển thị `TotalVariantStock` cho variant product, `Product.Stock` cho product thường. | `Views/Products/Details.cshtml:13-16,275-295,685-713`; `Views/Shared/_ProductCard.cshtml:14,71-74` [Verified] |
| FE | JS cập nhật `selectedVariantId`/giá/tồn theo variant; `Details` tính `displayStock = variants.Any() ? TotalVariantStock : product.Stock`. | `Views/Products/Details.cshtml:49,588-715` [Verified] |
| API | `GET /api/products` và `/api/products/{id}` trả `p.Stock` (product-level) và `variants[].stock`. | `Controllers/Api/ProductsApiController.cs:48,68,70` [Verified] |
| BE | `PriceCartAsync` chặn thiếu variant/giỏ âm; pre-check tồn (không khóa) rồi `CreateOrderAsync` gọi `DeductForSaleAsync` trong transaction; variant dùng `ExecuteUpdate WHERE Stock >= qty`; product thường dùng `ExecuteUpdate WHERE Stock >= qty`; lỗi bất kỳ → rollback. `StockLog.ReferenceId` ban đầu `"Order(pending)"`, sau khi có Order.Id được ghi lại `Order#id`. | `CheckoutController.cs:186-220,275-288,325-331`; `StockService.cs:62-106` [Verified] |
| DB | `Product.Stock` và `ProductVariant.Stock` là int không có CHECK/enum constraint; `Product.ConcurrencyStamp` là concurrency token nhưng không được đổi khi trừ kho; `StockLog` lưu `OldStock/NewStock/ChangeQty/Type/ReferenceId`. | `AppDbContext.cs:56-78,210-222,250-262`; `StockService.cs:62-105` [Verified] |

## Consistency verdict
- **Đồng nhất ở luồng checkout (SQLite/relational)**: trừ variant an toàn trước race nhờ `ExecuteUpdate` có điều kiện `Stock >= qty` + rollback transaction. [Verified]
- **Không đồng nhất invariant `Product.Stock == SUM(variants.Stock)`** giữa các lớp: seed, Product Edit, PO nhập "kho chung", restock variant đã xóa đều có thể phá invariant; nhiều read-path dùng `p.Stock` trong khi checkout/chi tiết dùng stock variant. [Verified] → [[ISSUE-STOCK-001_product-stock-vs-variant-stock-invariant-drift]], [[ISSUE-STOCK-002_po-product-level-import-for-variant-product]], [[ISSUE-STOCK-004_product-edit-bypasses-stocklog-and-race]], [[ISSUE-STOCK-006_deleted-variant-restock-loses-invariant]]
- **`CanSellAsync` không được caller production nào dùng** (chỉ test) — trùng logic kiểm tra tồn với checkout nhưng không được đảm bảo đồng bộ nếu rule đổi. [Verified]

## Gaps/edge cases
- Pre-check tồn ở `PlaceOrder` (L477-494) và `PlaceOrderJson` (L1093-1103) chỉ để báo lỗi sớm, không phải guard cuối; guard cuối là `DeductForSaleAsync`. [Verified]
- Variant path ghi thêm 1 `StockLog` product-level ("Sync từ variant") cho mỗi lần bán → 2 dòng log/lượt bán; `OldStock/NewStock` product-level được tính lại từ `new + qty` chứ không đọc snapshot cũ. [Verified]
- Trên DB relational không phải SQLite (vd SQL Server/Postgres), `product.Stock = Sum(variants)` là read-modify-write trong entity tracking, không có khóa; đây là rủi ro lý thuyết ngoài SQLite, chưa có test. [Unverified/Assumed]
- `CartController` chặn `quantity > stock` khi thêm giỏ nhưng đây chỉ là UI guard; không ảnh hưởng tính đúng của checkout. [Verified]

## Linked issues
- [[ISSUE-STOCK-001_product-stock-vs-variant-stock-invariant-drift]]
- [[ISSUE-STOCK-002_po-product-level-import-for-variant-product]]
- [[ISSUE-STOCK-004_product-edit-bypasses-stocklog-and-race]]
- [[ISSUE-STOCK-006_deleted-variant-restock-loses-invariant]]

## Evidence
- `TaiNgheVN.Web/Services/StockService.cs:56-129`
- `TaiNgheVN.Web/Controllers/CheckoutController.cs:186-220,234-340,476-494,1093-1103`
- `TaiNgheVN.Web/Controllers/CartController.cs:227-233,473-503`
- `TaiNgheVN.Web/Controllers/Api/ProductsApiController.cs:41-49,63-71`
- `TaiNgheVN.Web/Views/Shared/_ProductCard.cshtml:10-14`
- `TaiNgheVN.Web/Views/Products/Details.cshtml:13-16,49`
- `TaiNgheVN.Tests/SwarmHardeningTests.cs:76-111` (chỉ test qty ≤ 0, không test race/oversell)

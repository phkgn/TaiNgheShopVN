---
id: ISSUE-STOCK-001
type: issue
severity: Medium
status: fixed
fixed_at: 2026-12-17
fixed_commit: a7717b1
source_files:
  - TaiNgheVN.Infrastructure/Data/AppDbContext.cs
  - TaiNgheVN.Web/Controllers/Api/ProductsApiController.cs
  - TaiNgheVN.Infrastructure/Repositories/ProductRepository.cs
  - TaiNgheVN.Web/Controllers/HomeController.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/ProductsController.cs
  - TaiNgheVN.Web/Services/StockService.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/ReportsController.cs
  - TaiNgheVN.Web/Views/Shared/_ProductCard.cshtml
  - TaiNgheVN.Web/Views/Products/Details.cshtml
  - TaiNgheVN.Web/Controllers/ProductsController.cs
tags:
  - audit/stock
  - issue
  - data-integrity
---

# ISSUE-STOCK-001 — Invariant `Product.Stock == SUM(variants.Stock)` bị phá từ seed & các read-path dùng `p.Stock`

## Summary
Model tồn kho có 2 nguồn song song (`Product.Stock` và `ProductVariant.Stock`) nhưng không có ràng buộc DB/cơ chế bảo đảm đồng bộ. Seed dữ liệu gốc đã lệch (Product #1: `Stock=25` vs tổng variant = 35) và nhiều read-path dùng `p.Stock` trong khi checkout/chi tiết/card dùng stock variant → hiển thị, lọc và cảnh báo sắp hết hàng mâu thuẫn nhau. [Verified]

## Severity rationale
Medium: không gây oversell trực tiếp vì checkout trừ theo `ProductVariant.Stock` có điều kiện; nhưng gây sai lệch tồn hiển thị/cảnh báo/lọc "hết hàng" trên catalog/admin/API và là gốc của nhiều mutation phá invariant khác. [Verified]

## Evidence
- Seed: `TaiNgheVN.Infrastructure/Data/AppDbContext.cs:345` (`Product Id=1 Stock=25`) vs `:407-408` (variant 1 `Stock=25` + variant 2 `Stock=10` = 35). Các product 2-6 seed khớp (40=20+20, 30=15+15, 15=8+7, 50=30+20, 20=12+8). [Verified]
- Không có code nào sync lại `Product.Stock` cho 6 seed product sau migrate; `Program.cs:1026` chỉ sync cho `ExtendedCatalogSeed`; `AppDbContext` không có trigger/CHECK. [Verified]
- Read-path dùng `p.Stock`:
  - `ProductsApiController.cs:48,68` trả `p.Stock` (list & details), trong khi details trả thêm `variants[].stock`. [Verified]
  - `ProductRepository.cs:18` (`GetInStockAsync`), `:127` (`GetRelatedAsync`), `:143` (`GetOnSaleAsync`) đều `p.Stock > 0`. [Verified]
  - `HomeController.cs:47` đếm sản phẩm theo category dùng `p.Stock > 0`. [Verified]
  - `Admin/Controllers/ProductsController.cs:43-44` filter `"low"/"out"` dùng `p.Stock`, trong khi view hiển thị `stockDisplay = HasVariants ? TotalVariantStock : p.Stock` (`Areas/Admin/Views/Products/Index.cshtml:85,124-135`). [Verified]
  - `StockService.GetLowStockAsync` (`Services/StockService.cs:21`) lọc `Products.Where(p => p.Stock < t)`. [Verified]
- Read-path dùng stock variant: `Views/Shared/_ProductCard.cshtml:14`; `Views/Products/Details.cshtml:49`; `ReportsController.cs:39-41`; `CheckoutController.cs:479-493,1093-1103`; `StockService.DeductForSaleAsync` (`StockService.cs:63-86`). [Verified]
- Sync chỉ xảy ra khi bán/hoàn/nhập/điều chỉnh variant hoặc sửa product (`StockService.cs:84,118,147,181,205,239`; `ProductsController.cs:442-445`). [Verified]

## Expected vs Actual
- **Expected**: `Product.Stock` luôn bằng tổng variant khi product có variant; mọi màn hình/API dùng cùng một nguồn tồn khả dụng.
- **Actual**: seed Product #1 có tồn product 25 ≠ tồn variant 35; API/list/dashboard/low-stock báo 25, card/chi tiết/checkout dùng 35. Sau lần bán variant đầu tiên, `Product.Stock` tự nhảy về tổng variant. [Verified]

## Failure scenario & impact
1. DB mới migrate: Product "Sony WH-1000XM5" hiển thị "Còn 35" trên card/chi tiết nhưng API `GET /api/products/1` trả `stock: 25`; `GetInStockAsync`/related/on-sale dựa `p.Stock` có thể loại/không loại sản phẩm sai nếu `p.Stock` về 0 trong khi variant còn hàng (sau chỉnh sửa/PO "kho chung").
2. Low-stock Dashboard/Inventory dựa `p.Stock` (25) bỏ sót variant thực tế thấp (variant "Bạc" còn 10; sau khi giảm còn 4 vẫn không cảnh báo).
3. Đối soát kho giữa admin Reports (theo variant) và Dashboard (theo product) lệch số. [Verified]

## Drift dimension
Cross-layer contract/validation drift (API/BE đọc `p.Stock` vs UI/BE checkout đọc variant stock) + architecture/SSOT (2 nguồn tồn không ràng buộc) + data integrity (seed lệch). [Verified]

## Recommended fix
- Lựa chọn 1 nguồn: coi `ProductVariant.Stock` là nguồn chính khi `HasVariants`, và tạo helper/view-model tồn khả dụng duy nhất (ví dụ `StockResolver`/`Product.EffectiveStock`) dùng ở API, filter, low-stock.
- Bổ sung DB-level invariant/periodic sync (migration data fix `Product #1 Stock = 35`; trigger hoặc unique constraint/CHECK khó với SUM trong SQLite → ít nhất là cập nhật seed `HasData` + job/startup backfill `Product.Stock = SUM(variants)` cho mọi product có variant).
- Cập nhật các filter LINQ (`GetInStockAsync`, `GetRelatedAsync`, `GetOnSaleAsync`, Home count, Admin filter) dùng `p.Variants.Any() ? p.Variants.Sum(v => v.Stock) : p.Stock`.
- Ghi rõ trong `AppDbContext` seed comment rằng khi thêm/sửa seed variant phải cập nhật `Product.Stock`.

## Verification steps
1. Tạo DB mới (`EnsureCreated`/migrate) → query `SELECT p.Id, p.Stock, SUM(v.Stock) FROM Products p JOIN ProductVariants v ON v.ProductId=p.Id GROUP BY p.Id HAVING p.Stock <> SUM(v.Stock)` → phải rỗng.
2. `GET /api/products/1` → `stock == 35` (hoặc bằng tổng variant).
3. Bán 1 variant của Product #1 → `Product.Stock` và tổng variant cùng giảm 1, không nhảy số.
4. Kiểm tra Dashboard/Inventory/Reports cho cùng một sản phẩm có variant stock thấp → cùng cảnh báo.

## Links
- [[BR-STOCK-01_stock-deduction-and-availability]]
- [[BR-STOCK-05_low-stock-alert-threshold]]
- [[ISSUE-STOCK-002_po-product-level-import-for-variant-product]]
- [[ISSUE-STOCK-004_product-edit-bypasses-stocklog-and-race]]
- [[ISSUE-STOCK-006_deleted-variant-restock-loses-invariant]]
- [[01-System-Design-Map]]
- Resolved by: [[ISSUE-DB-002_stock-dual-source-of-truth-drift]]

> **Resolved by [[ISSUE-DB-002_stock-dual-source-of-truth-drift]]** — cùng fix `a7717b1` (wave 7D): `EffectiveStock` expression CASE/EXISTS (`Variants.Any() ? Sum : Stock`) + `SyncStockFromVariants` cho mọi write path + migration `20261217165028_ReconcileStockSsot` + deleted-variant return giữ invariant; xem `## Fix Verification` trong canonical.

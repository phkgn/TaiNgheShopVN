---
id: ISSUE-STOCK-005
type: issue
severity: Medium
status: audited
source_files:
  - TaiNgheVN.Web/Services/StockService.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/ProductsController.cs
  - TaiNgheVN.Web/Areas/Admin/Views/Products/Index.cshtml
  - TaiNgheVN.Web/Areas/Admin/Controllers/DashboardController.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/ReportsController.cs
  - TaiNgheVN.Web/Areas/Admin/Views/Inventory/Index.cshtml
  - TaiNgheVN.Web/Views/Shared/_ProductCard.cshtml
tags:
  - audit/stock
  - issue
  - drift
  - ssot
---

# ISSUE-STOCK-005 — Quy tắc "sắp hết hàng" drift ngưỡng (`< 5` vs `≤ 5`) và scope (product vs variant) giữa các màn hình

## Summary
SSOT `StockService` định nghĩa low-stock là `stock < 5` và `GetLowStockAsync` chỉ xét `Product.Stock`. Tuy nhiên Admin Products filter/badge dùng `p.Stock <= 5` (bao gồm cả 5) trên `p.Stock`; Reports xét từng variant bằng `IsLowStock`; ProductCard dùng ngưỡng `< 10`; Dashboard/Inventory cảnh báo theo `Product.Stock` nên bỏ sót variant sắp hết. [Verified]

## Severity rationale
Medium: không chặn bán, nhưng cảnh báo nhập hàng sai/thiếu (variant sắp hết không được cảnh báo; sản phẩm tồn=5 bị coi sắp hết ở nơi này nhưng không ở nơi khác) → ảnh hưởng vận hành kho. [Verified]

## Evidence
- SSOT: `TaiNgheVN.Web/Services/StockService.cs:10` `LowStockThreshold = 5`; `:16` `IsLowStock(stock) => stock < LowStockThreshold`; `:18-22` `GetLowStockAsync` query `Products.Where(p => p.Stock < t)` (không Include/không xét Variants). [Verified]
- Admin Products filter: `Areas/Admin/Controllers/ProductsController.cs:43` `"low" => query.Where(p => p.Stock > 0 && p.Stock <= 5)`; `:44` `"out" => query.Where(p => p.Stock <= 0)`. [Verified]
- Admin Products UI: `Areas/Admin/Views/Products/Index.cshtml:55` label "Sắp hết hàng (≤ 5)"; `:124-131` badge "Hết hàng" khi `stockDisplay <= 0`, "Sắp hết" khi `stockDisplay <= 5` (`stockDisplay = HasVariants ? TotalVariantStock : p.Stock`, L85). → filter dùng `p.Stock` nhưng cột hiển thị dùng `TotalVariantStock`. [Verified]
- Dashboard: `DashboardController.cs:91-92` `lowStockProducts = await _stock.GetLowStockAsync()` → chỉ product-level `< 5`; view `Views/Dashboard/Index.cshtml:214-237` hiển thị `p.Stock`. [Verified]
- Inventory: `InventoryController.cs:36-37` ViewBag.LowStock từ `GetLowStockAsync()` + `Threshold`; view `Views/Inventory/Index.cshtml:101-119` "Sắp hết hàng (dưới @threshold)". [Verified]
- Reports: `ReportsController.cs:39-43` nếu product có variant → tạo InventoryRow cho **từng variant** với `IsLowStock(v.Stock)`; không có variant → `IsLowStock(p.Stock)`; `:73` `ViewBag.LowCount = inv.Count(x => x.IsLow)`. [Verified]
- ProductCard style: `Views/Shared/_ProductCard.cshtml:71` `cardStock < 10 ? "low-stock"` (ngưỡng thứ ba). [Verified]

## Expected vs Actual
- **Expected**: Một ngưỡng duy nhất (5, so sánh `<`), một đơn vị tồn duy nhất (variant khi có variant) cho mọi cảnh báo/filter/badge.
- **Actual**:
  - Tồn đúng 5: Admin Products filter "low" + badge "Sắp hết" bắt; `IsLowStock(5) == false` nên Dashboard/Inventory/Reports không bắt.
  - Product có variant với tổng 100 nhưng 1 variant còn 2: Dashboard/Inventory **không** cảnh báo; Reports **có**; Admin Products filter **không** (vì `p.Stock` 100); ProductCard cảnh báo `<10` theo `TotalVariantStock`. [Verified]

## Failure scenario & impact
1. Variant "Sony WH-1000XM5 Đen" chỉ còn 3 nhưng variant "Bạc" còn 30 → Dashboard/Inventory báo ổn (tổng 33), Reports báo low cho variant Đen; nhân viên nhập hàng dựa vào Dashboard bỏ sót variant Đen → hết hàng trên storefront trong khi kho tổng còn.
2. Tồn sản phẩm không variant = 5: xuất hiện trong filter "Sắp hết hàng (≤ 5)" ở Admin Products nhưng không nằm trong danh sách cảnh báo Inventory/Dashboard (`< 5`) → admin tưởng filter sai.
3. `"out"` filter dùng `p.Stock <= 0` trong khi cột hiển thị `TotalVariantStock` → nếu `p.Stock` lệch (ISSUE-STOCK-001) filter "Hết hàng" và badge "Hết hàng" không khớp. [Verified]

## Drift dimension
Business logic consistency (rule ngưỡng/scope) + cross-layer drift (UI filter/badge vs BE service vs Reports) + SSOT vi phạm (3 ngưỡng/2 scope).

## Recommended fix
- Tập trung toàn bộ tính toán low/out vào `StockService` (hoặc `StockRules`): thêm helper cho một đơn vị tồn `EffectiveStock`/`VariantStock` và method/expression dùng chung cho filter EF và cảnh báo.
- Sửa Admin ProductsController filter `"low"` dùng `StockService.LowStockThreshold` với `<=` hoặc `<` thống nhất (khuyến nghị `< LowStockThreshold` theo SSOT) và xét variant khi `HasVariants` (vd `p.Variants.Any() ? p.Variants.Any(v => v.Stock < t) : p.Stock < t`); `"out"` tương tự.
- `GetLowStockAsync`: trả về cả product-level lẫn variant-level (hoặc danh sách item có nhãn variant) để Dashboard/Inventory hiển thị đúng variant thấp.
- Đồng bộ label UI ("dưới 5" thay vì "≤ 5"), thống nhất ngưỡng style card (`<5` hoặc lớp CSS riêng không gọi là low-stock).
- Thêm test cho `IsLowStock(4/5/6)` và filter variant.

## Verification steps
1. Seed product variant có 1 variant stock=4, tổng > 5 → Dashboard & Inventory phải cảnh báo variant đó; Reports LowCount nhất quán.
2. Tạo product không variant stock=5 → filter "low" và Inventory/Dashboard cho cùng kết quả (cùng bị hoặc cùng không).
3. Grep các hằng số 5/10 liên quan low-stock: chỉ còn trong `StockService` (và `ProductCard` dùng helper/threshold).

## Links
- [[BR-STOCK-05_low-stock-alert-threshold]]
- [[ISSUE-STOCK-001_product-stock-vs-variant-stock-invariant-drift]]

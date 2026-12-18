---
id: ISSUE-STOCK-005
type: issue
severity: Medium
status: fixed
fixed_at: 2026-12-18
fixed_commit: 4df3801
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

## Fix Verification
- **Status:** fixed (wave 11) · **fix_commit:** `4df3801` · **red_commit:** `6721b55` · **baseline:** `6725c96` (branch `fix-stock-low`, worktree `fix-stock-low`) · **merge HEAD:** `ed42cee`.
- **Root cause:** ngưỡng/scope low-stock drift: `StockService` dùng `Product.Stock`/tổng (không theo variant), Admin Products filter `p.Stock <= 5`/label `≤ 5`, view card/compare/quickview/details dùng `< 10` hoặc `<= 5` hardcode → cảnh báo/filter/badge lệch nhau giữa Dashboard/Inventory/Admin/Reports/storefront, đặc biệt sản phẩm variant có tổng cao nhưng 1 variant thấp.
- **Fix tóm tắt:** SSOT `StockService.LowStockThreshold=5`, `IsLowStock(stock) = stock < 5`, `IsOutOfStock(stock) = stock <= 0`; thêm `Product.HasLowStockUnit`/`LowStockVariants`/`LowStockAlertExpression`/`LowStockFilterExpression`, `StockService.HasLowStockAlert`/`LowStockAlertExpression`/`LowStockFilterExpression`; `GetLowStockAsync` dùng expression variant-aware (`variant.Any(v.Stock<5) ELSE Stock<5`) + Include(Variants); Admin low filter `EffectiveStock>0 AND (variant.Any(<5) OR Stock<5)` (loại hàng đã hết, đẩy sang "out" `EffectiveStock<=0`), out filter dùng `OutOfStockExpression`; Reports dùng `IsLowStock` theo variant row/`EffectiveStock` cho plain; Dashboard/Inventory hiển thị low variant details; 7 view (Dashboard/Inventory/Admin Products/Compare/Details/`_QuickView`/`_ProductCard`) dùng helper/threshold chung, bỏ `<10`/`≤5` hardcode, Details JS nhận `@StockService.LowStockThreshold`; giữ DB-002 `EffectiveStock`/write invariants/STOCK-004, không đổi migration/schema.
- **Files changed (12):** `TaiNgheVN.Core/Entities/Product.cs`, `TaiNgheVN.Web/Services/StockService.cs`, `TaiNgheVN.Web/Areas/Admin/Controllers/ProductsController.cs`, `TaiNgheVN.Web/Areas/Admin/Controllers/ReportsController.cs`, 7 view (`Areas/Admin/Views/Dashboard/Index.cshtml`, `Inventory/Index.cshtml`, `Products/Index.cshtml`, `Views/Compare/Index.cshtml`, `Views/Products/Details.cshtml`, `_QuickView.cshtml`, `Views/Shared/_ProductCard.cshtml`), `TaiNgheVN.Tests/AuditFix_ISSUE-STOCK-005_Tests.cs` (mới).
- **Commands + raw result:**
  - Red `6721b55` (chỉ thêm test file) — red rerun độc lập seq 540 → **2 failed / 1 passed** (fail: `LowStockAlertsAndFilters_ShareStrictThresholdAndVariantScope`, `LowStockViews_UseCentralizedThresholdAndVariantDetails`; pass: `IsLowStock_StrictlyLessThanThreshold` guard); HEAD → 3/3 pass.
  - Targeted (`STOCK-005 + STOCK-002/004 + DB-002 + DB-011 + ADMIN-003/004/009`) (worktree) → 57/57 pass; targeted STOCK-005 → 3/3.
  - Pre-integration full `dotnet test TaiNgheVN.sln` (worktree) → Passed 739, Failed 0, Skipped 0, Total 739; `has-pending-model-changes` EXIT 0; không migration/model change.
  - Integrator wave 11 (seq 553, HEAD `ed42cee`): build succeeded 0 errors (1 pre-existing CS8602 warning `Edit.cshtml:147`), `Passed: 772, Failed: 0, Skipped: 0, Total: 772` (+36 từ wave 10); 19 migrations coherent; `has-pending-model-changes` EXIT 0; Web DB 11 applied + 8 pending deploy migrations.
- **Gate confirmations:** prover-med-b PASS (seq 534) · critic-8 PASS (seq 540) · integrator-4 wave 11 PASS (seq 553) · coordinator duyệt (seq 554).
- **Residual (non-blocking):** `GetLowStockAsync` cố ý gồm cả unit hết hàng (0 < 5, legacy semantics) trong khi Admin "low" filter loại chúng sang "out" → Dashboard/Inventory danh sách "Sắp hết (dưới 5)" có thể gồm cả hàng hết (badge danger); Reports LowCount đếm theo dòng/unit (mỗi low variant + plain) còn Dashboard/Inventory đếm theo sản phẩm (nhãn khác "dòng" vs "sản phẩm", số không bằng khi 1 SP nhiều variant low); storefront card/compare/details/quickview vẫn đánh giá low theo tổng `EffectiveStock` (variant product tổng cao nhưng 1 variant thấp không cảnh báo trên card, chỉ Admin Dashboard/Inventory/Products/Reports); `Product.StockLessThan/StockAtMost` từ DB-002 giờ unused production (dead public helpers); view test source-text (không render), controller test cover model/list; thay đổi UX chủ ý: ngưỡng cảnh báo storefront từ `<10` → `<5` (label `≤5` → `dưới 5`), sản phẩm tồn 6–9 giờ hiển thị bình thường trên card/details/compare.

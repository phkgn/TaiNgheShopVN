---
id: ISSUE-DB-002
type: issue
severity: High
status: fixed
fixed_at: 2026-12-17
fixed_commit: a7717b1
source_files:
  - TaiNgheVN.Infrastructure/Data/AppDbContext.cs
  - TaiNgheVN.Core/Entities/Product.cs
  - TaiNgheVN.Web/Services/StockService.cs
  - TaiNgheVN.Web/Controllers/ProductsController.cs
  - TaiNgheVN.Web/Controllers/CartController.cs
  - TaiNgheVN.Web/Controllers/CheckoutController.cs
tags:
  - audit/db
  - db/stock
  - db/integrity
---

# ISSUE-DB-002 — `Product.Stock` và tổng `ProductVariant.Stock` là hai nguồn sự thật và đã drift thực tế

## Summary
Tồn kho được lưu song song ở `Products.Stock` và `ProductVariants.Stock`, đồng bộ bằng code ở nhiều nhánh khác nhau. Seed đã lệch ngay từ model; DB thực có 4 sản phẩm lệch; các màn hình/validator khác nhau đọc nguồn khác nhau.

## Severity rationale
High: bán theo variant kiểm `variant.Stock`, hiển thị/low-stock/filter có chỗ đọc `Product.Stock`; lệch tồn kho dẫn tới hiển thị sai, cảnh báo sai, oversell hoặc khóa bán sai.

## Evidence
- `AppDbContext.cs:345` Product 1 `Stock = 25`; `:407-408` variants 1/2 `Stock = 25` + `10` = 35 → seed lệch 10 — [Verified].
- Sync rải rác: `StockService.cs:84, 118, 147, 181, 205, 239`; `ProductsController.cs:442-445`; `ProductsController.cs:349` (set trực tiếp từ form) — [Verified].
- Live `TaiNgheVN.Web/TaiNgheVN.db`: Products 4/5/8/10 lệch `Product.Stock - sum(variant.Stock)` = −1, −1, +21, +10 — [Verified].
- Đọc khác nguồn: Checkout variant check `variant.Stock` (`CheckoutController.cs:479-487`; `StockService.cs:65-70`), non-variant check `Product.Stock` (`CheckoutController.cs:489-493`); low-stock dùng `p.Stock` (`StockService.cs:22-25`); `ProductsController` filter `p.Stock` (`ProductsController.cs:43-44`); hiển thị variant dùng `TotalVariantStock` (`Views/Products/Edit.cshtml:58-62`) — [Verified].
- Không có DB CHECK/trigger; SQLite `Products.Stock` INTEGER không ràng buộc — [Verified].

## Expected vs Actual
- Expected: một nguồn chuẩn theo loại sản phẩm; `Product.Stock` luôn = tổng variant với SP có variant; không âm.
- Actual: seed lệch; live lệch ±; không có cơ chế reconcile hay constraint.

## Failure scenario & impact
- Product 8 (`Sony WH-1000XM6`): `Product.Stock=43` nhưng tổng variant=22. Filter low-stock/out-stock dùng `Product.Stock` báo còn 43; khách chọn variant thấy hết hàng/không đủ; báo cáo inventory (`ReportsController.cs:37-43`) tính theo variant còn 22. Ngược lại Products 4/5 tổng variant > Product.Stock −1: điều chỉnh variant/aggregate có thể ghi đè hoặc báo thiếu 1.
- Admin sửa Product có variant và gửi `Stock` (readonly trên UI nhưng vẫn bind) → `ProductsController.cs:349` gán `existing.Stock = product.Stock`, sau đó `:442-445` ghi đè bằng tổng posted variants; nếu form thiếu variant bị disable/không post, tổng có thể sai.

## Drift dimension
Business logic consistency + Architecture/SSOT/state sync.

## Recommended fix
- Bỏ cột lưu trùng hoặc coi `Product.Stock` là computed (không map cột) cho SP có variant; nếu giữ, mọi write phải đi qua một helper duy nhất trong transaction và thêm ràng buộc/trigger hoặc background reconcile.
- Sửa seed Product 1 (`Stock = 35` hoặc bỏ cột), thêm migration/backfill `Products.Stock = (SELECT SUM(Stock) FROM ProductVariants WHERE ProductId=Products.Id)` cho SP có variant.
- Thống nhất mọi check/display/filter dùng cùng hàm lấy tồn kho khả dụng.

## Verification steps
1. Query live: `SELECT p.Id,p.Stock,SUM(v.Stock) FROM Products p JOIN ProductVariants v ON v.ProductId=p.Id GROUP BY p.Id HAVING p.Stock<>SUM(v.Stock)` → 0 dòng.
2. Test tạo SP có 2 variant, bán 1 variant, hủy đơn, hoàn RMA, Adjust từng variant, Edit product → `Product.Stock` luôn = sum.
3. Chạy filter low/out và low-stock alert trên SP variant → khớp tổng variant.

## Links
- Source rule: [[BR-DB-02_stock-integrity-and-concurrency]]
- Liên quan: [[ISSUE-DB-003_concurrency-token-bypassed-by-stock-writes]]

## Fix Verification
- **Status:** fixed (wave 7D) · **fix_commit:** `a7717b1` (rework; prior `46578d1`) · **red_commit:** `2ba27e3` + follow-up `e8d61be` · **baseline:** `422ea41` (branch `fix/db-ssot`, worktree `fix-db-ssot`) · **merge HEAD:** `e6d3e97`.
- **Root cause:** `Product.Stock` là stored aggregate song song với `SUM(ProductVariant.Stock)` nhưng read/write paths không thống nhất: read dùng `p.Stock` (stale), `StockService` chỉ sync variant cho một số path, `EffectiveStock` không tồn tại; migration/seed không reconcile; deleted-variant return ghi trực tiếp `p.Stock` phá invariant.
- **Fix tóm tắt:** thêm `EffectiveStock`/`InStockExpression`/`OutOfStockExpression`/`StockLessThan/AtMost/AtLeast` + `SyncStockFromVariants` trên `Product`; expression EF-translatable `p.Variants.Any() ? p.Variants.Sum(v => v.Stock) : p.Stock` (CASE/EXISTS, có `ToQueryString` test); `AppDbContext` Ignore `EffectiveStock` + chỉnh seed Product 1 Stock 25→35; migration `20261217165028_ReconcileStockSsot` reconcile các sản phẩm có variant về `SUM(variants)` (non-variant giữ nguyên) + `Down` restore seed; `StockService` mọi write path (`DeductForSaleAsync`, `ReturnOnCancelAsync`, `ImportFromPOAsync`, `ReturnItemsAsync`, `AdjustAsync`) sync `Product.Stock` từ variants, reject deduct/Adjust product-level cho sản phẩm có variant, deleted-variant return chỉ ghi `p.Stock` khi `p.Variants.Count==0` (còn variant: giữ invariant + `StockLog` ChangeQty=0 note); `ProductRepository`/`StockService`/Admin Products filters/`InventoryController`/`ProductsApiController`/`HomeController`/`ProductsController`/`SemanticSuggestService`/`DemoDataSeeder` + views (Details, `_ProductCard`, `_QuickView`, Compare, Home, Delete, Edit, Dashboard, Inventory, Admin Products Index) dùng `EffectiveStock`/expression.
- **Files changed (25):** `TaiNgheVN.Core/Entities/Product.cs`, `TaiNgheVN.Infrastructure/Data/AppDbContext.cs`, `TaiNgheVN.Infrastructure/Migrations/20261217165028_ReconcileStockSsot.cs` + `.Designer.cs` (mới), `TaiNgheVN.Infrastructure/Migrations/AppDbContextModelSnapshot.cs`, `TaiNgheVN.Infrastructure/Repositories/ProductRepository.cs`, `TaiNgheVN.Web/Services/StockService.cs`, `TaiNgheVN.Web/Services/SemanticSuggestService.cs`, `TaiNgheVN.Web/Controllers/Api/ProductsApiController.cs`, `TaiNgheVN.Web/Controllers/HomeController.cs`, `TaiNgheVN.Web/Controllers/ProductsController.cs`, `TaiNgheVN.Web/Data/DemoDataSeeder.cs`, `TaiNgheVN.Web/Areas/Admin/Controllers/InventoryController.cs`, `TaiNgheVN.Web/Areas/Admin/Controllers/ProductsController.cs`, 10 view files (`Areas/Admin/Views/Dashboard/Index.cshtml`, `Inventory/Index.cshtml`, `Products/Index.cshtml`, `Views/Compare/Index.cshtml`, `Views/Home/Index.cshtml`, `Views/Products/Delete.cshtml`, `Details.cshtml`, `Edit.cshtml`, `_QuickView.cshtml`, `Views/Shared/_ProductCard.cshtml`), `TaiNgheVN.Tests/AuditFix_ISSUE-DB-002_Tests.cs` (mới).
- **Reject → rework (đã đóng):** prover-dbssot REJECT seq 394 nêu 2 blocking findings: (1) expression `COALESCE(SUM(v.Stock),0) ?? p.Stock` có fallback chết → mọi non-variant product bị coi stock 0 ở `InStock`/`OutOfStock`/low/`CanSell`/Home/Related/OnSale; (2) deleted-variant return vẫn `p.Stock += qty` khi variant null → phá invariant và mất restock khi sản phẩm còn variant. Rework `a7717b1` (red `e8d61be`): đổi sang `Variants.Any() ? Sum : Stock` (CASE/EXISTS), deleted-variant return guard `Variants.Count==0` + log ChangeQty=0, reject deduct product-level cho variant product; test non-variant Stock=10/0 + deleted-variant invariant. Prover-dbssot recheck PASS seq 396; critic-8 PASS seq 398.
- **Commands + raw result:**
  - Red `2ba27e3` → **4 failed / 1 passed** (FreshMigratedDatabase invariant, Migrate_BackfillsExistingDrift, ReadPaths_UseVariantSum, SemanticSuggestAndApi_ExposeEffectiveVariantStock); red rework `e8d61be` (trên `46578d1`) → **2 failed / 6 passed** (`NonVariantProducts_UseAuthoritativeProductStock_AcrossAllReadPaths`, `DeletedVariantReturn_WithRemainingVariants_PreservesInvariantAndLogsNotApplied`); red rerun độc lập seq 398: đúng như trên.
  - Targeted `AuditFix_ISSUE_DB_002` (worktree) → Total 9, Passed 9, Failed 0, Skipped 0.
  - Related filter (DB-011, STOCK-002/004, CATALOG-002, DB-006/001, RMA-001/002) → 64/64 passed.
  - Pre-integration full `dotnet test TaiNgheVN.sln` (worktree) → Passed 541, Failed 0, Skipped 0, Total 541; build 0 warnings/0 errors (incremental; full compile chỉ còn 1 pre-existing CS8602 warning `Edit.cshtml:147`); `has-pending-model-changes` EXIT 0; fresh temp DB `MigrateAsync` 2 lần → 16 migrations applied cả 2, drift 0, Product 1 Stock=35=VSum 35; `Down` về `AddPaymentTransactions` chạy clean.
  - Integrator wave 7D (seq 400, HEAD `e6d3e97`): build succeeded 0 errors (1 pre-existing CS8602 warning `Edit.cshtml:147`), `Passed: 566, Failed: 0, Skipped: 0, Total: 566` (+34 từ wave 7C); 17 migrations coherent (mới `20261217165028_ReconcileStockSsot`, `20261217165201_AddPointLedgerAndDebt`); `has-pending-model-changes` EXIT 0; fresh DB migrate 2 lần ổn định; Web DB 11 applied + 6 pending deploy migrations.
- **Gate confirmations:** prover-dbssot PASS recheck (seq 396; sau reject seq 394 → rework `a7717b1`) · critic-8 PASS (seq 398) · integrator-4 wave 7D PASS (seq 400) · coordinator duyệt (seq 401).
- **Alias resolved:** [[ISSUE-STOCK-001_product-stock-vs-variant-stock-invariant-drift]], [[ISSUE-CATALOG-003_product-stock-vs-variant-stock-invariant]] (cùng fix `a7717b1`).
- **Residual (non-blocking):** `Product.Stock` vẫn là stored aggregate redundant (không computed column/trigger/CHECK DB); invariant phụ thuộc mọi write path đi qua `StockService` (raw SQL/tương lai bypass có thể drift lại); deleted-variant return khi sản phẩm còn variant giờ không restock (log ChangeQty=0, cần Admin Adjust nếu muốn nhập lại — business choice fail-safe); một số read site vẫn dùng `p.Stock` (`CartController` variant-less branch, Checkout product-level fallback, Account cancel restock fallback, Reports non-variant row, PurchaseOrderLineOption) chỉ đúng khi invariant giữ; `Down` chỉ restore seed Product 1, không khôi phục giá trị drifted khác (irreversible reconciliation); low-stock semantics legacy (`GetLowStockAsync` gồm stock 0 vì `0 < threshold`, Admin low filter `1..5`/out `<=0`); in-memory `EffectiveStock` phụ thuộc navigation `Variants` (không caller nào filtered Include); migration SQL SQLite-specific; test `ToQueryString` thêm trong rework (guard, không red-proven baseline).

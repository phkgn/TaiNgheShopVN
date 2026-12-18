---
id: ISSUE-DB-007
type: issue
severity: Medium
status: fixed
fixed_at: 2026-12-18
fixed_commit: 198ccc7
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

## Fix Verification
- **Status:** fixed (batch wave 12-14) · **fix_commit:** `198ccc7` (rework 2; chain `a8d578c` → `f4d2bb4` → `198ccc7`) · **red_commit:** `5944153` + rework `930910f` + `086c808` · **baseline:** `27117e9` (branch `fix-db-variant-fk`) · **integrator HEAD:** `04abf31`.
- **Root cause:** `OrderItem.VariantId`/`PurchaseOrderItem.VariantId` là `int` không FK (0 sentinel) nên variant bị xóa để lại orphan ref; không thể phân biệt "không có variant" với "variant đã xóa", và xóa variant đang được đơn/PO tham chiếu không bị chặn.
- **Fix tóm tắt:** đổi `VariantId` sang `int?` nullable (`OrderItem`, `PurchaseOrderItem`) + 2 migration `20261218092037_MakeVariantIdsNullable` (nullable hóa + cleanup `<=0`/dangling/mismatched về NULL giữ rows/`VariantInfo`) và `20261218092059_AddVariantForeignKeys` (FK `Restrict` + index); `AppDbContext` cấu hình FK Restrict; `ProductsController.Edit` chặn xóa variant đang được tham chiếu trước mọi mutation (validation error); propagate nullable-aware semantics qua `StockService`/`Returns`/`Checkout`/`AccountController.Reorder` (skip `oiVariantId<=0` khi product còn variant hoặc có `VariantInfo` snapshot; plain base product vẫn add variantId 0)/`SendOrderConfirmationEmailAsync` (`l.VariantId == (oi.VariantId ?? 0)` để base line lấy đúng tên SP)/`Inventory`/`DemoDataSeeder`/`Program`; API `OrdersApiController.Details` project `variantId = i.VariantId ?? 0` giữ wire-contract 0 sentinel; adapt test cũ sang nullable sentinel (không weaken).
- **Files changed (26):** `OrderItem.cs`, `PurchaseOrderItem.cs`, `AppDbContext.cs`, migration `20261218092037_MakeVariantIdsNullable.cs` + `.Designer.cs` (mới), migration `20261218092059_AddVariantForeignKeys.cs` + `.Designer.cs` (mới), `AppDbContextModelSnapshot.cs`, `StockService.cs`, `ProductsController.cs` (Web), `ReturnsController.cs` (Admin), `CheckoutController.cs`, `AccountController.cs`, `OrdersApiController.cs`, `InventoryController.cs`, `DemoDataSeeder.cs`, `Program.cs`, `TaiNgheVN.Tests/AuditFix_ISSUE_DB-007_Tests.cs` (mới) + các test cũ adapt nullable sentinel (DB-002/006/STOCK-002/ORDER-001/PAYMENT-002/RMA-004/005/SwarmHardening).
- **Reject → rework (đã đóng 2 lần):**
  - prover-med-a REJECT seq 597: `VariantId` nullable làm lifted comparison sai ở `AccountController.Reorder` (`null <= 0` false → add base-product cart line cho variant product) và `SendOrderConfirmationEmailAsync` (`0 == null` false → email hiện "SP"). Rework red `930910f` / fix `f4d2bb4`: derive `oiVariantId = oi.VariantId ?? 0`, skip khi `<=0 && (Variants.Count>0 || VariantInfo non-empty)`, dùng `(oi.VariantId ?? 0)` khi so PricedLine; prover recheck PASS seq 611.
  - critic-7 REJECT seq 620: `GET /api/orders/{id}` serialize `variantId: null` cho base-product lines thay vì `0` (breaking JWT mobile API contract). Rework red `086c808` / fix `198ccc7`: `OrdersApiController.Details` project `variantId = i.VariantId ?? 0` + regression test JSON number 0/real id; prover recheck PASS seq 629; critic-7 PASS seq 635.
- **Commands + raw result:**
  - Red `5944153` (chỉ thêm test file); follow-up red `930910f` fail 2 bug tests (Reorder/email) / plain-base guard pass; follow-up red `086c808` fail test sentinel API (`null` thay `0`).
  - Targeted `AuditFix_ISSUE_DB_007` (worktree) → Total 13, Passed 13, Failed 0, Skipped 0; related → 52/52 pass; branch full `dotnet test TaiNgheVN.sln` → Passed 785, Failed 0, Skipped 0, Total 785.
  - Migration `has-pending-model-changes` EXIT 0; integrator batch wave 12-14 (seq 656, HEAD `04abf31`): 21 migrations coherent incl 2 migration DB-007; fresh temp DB migrate1 21/21, migrate2 no-op, downgrade tới `20261218075209_AddOrderRefundState` EXIT 0 (revert cả 2), re-up EXIT 0; `Passed: 923, Failed: 0, Skipped: 0, Total: 923` (+151 từ wave 11); build 0 errors (1 pre-existing CS8602 warning `Edit.cshtml:147`); Web DB 11 applied + 10 pending deploy migrations.
- **Gate confirmations:** prover-med-a final PASS recheck (seq 629; sau reject seq 597 → rework `f4d2bb4`) · critic-7 final PASS (seq 635; sau reject seq 620 → rework `198ccc7`) · integrator-4 batch wave 12-14 PASS (seq 656) · coordinator duyệt (seq 657).
- **Alias resolved:** [[ISSUE-STOCK-006_deleted-variant-restock-loses-invariant]] (kết hợp [[ISSUE-DB-002_stock-dual-source-of-truth-drift]]: variant bị tham chiếu không xóa được + cleanup NULL + restock không ghi `Product.Stock` khi còn variant).
- **Residual (non-blocking):** cleanup migration đặt các ref `<=0`/dangling/mismatched về NULL, giữ `VariantInfo` snapshot; FK Restrict nghĩa là PHẢI cleanup/xóa đơn/PO tham chiếu trước khi xóa variant cứng (Edit guard chặn sớm cho path UI); `OrderItem` cũ có `VariantId=null` + `VariantInfo` snapshot không thể reorder tự động (skip, Success "hết hàng"); API `Mine` không có `variantId` (không đổi); Cart/PricedLine vẫn `int` 0-sentinel (chỉ `OrderItem`/`PurchaseOrderItem` nullable); Smart phone/DB provider khác có thể cần review FK/index; non-relational fallback không có FK thật.

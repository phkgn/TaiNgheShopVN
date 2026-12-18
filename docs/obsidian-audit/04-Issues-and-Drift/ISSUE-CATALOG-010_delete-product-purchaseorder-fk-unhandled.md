---
id: ISSUE-CATALOG-010
type: issue
severity: Medium
status: fixed
fixed_at: 2026-12-18
fixed_commit: fc40654
source_files:
  - TaiNgheVN.Web/Controllers/ProductsController.cs
  - TaiNgheVN.Infrastructure/Repositories/ProductRepository.cs
  - TaiNgheVN.Infrastructure/Data/AppDbContext.cs
tags:
  - audit/catalog
  - data-integrity
  - delete-flow
---

# ISSUE-CATALOG-010 — Admin xóa sản phẩm chỉ kiểm tra `OrderItems`; sản phẩm từng nhập kho (`PurchaseOrderItem` FK Restrict) gây 500 và file ảnh đã bị xóa trước đó

## Summary
[Verified] `ProductsController.DeleteConfirmed` chỉ chặn xóa khi `HasOrdersAsync` (có `OrderItem`). `PurchaseOrderItem.ProductId` là FK `DeleteBehavior.Restrict` (`AppDbContext.cs` L277) và controller không kiểm tra bảng này. Khi sản phẩm từng nằm trong phiếu nhập kho, `SaveChangesAsync` ném `DbUpdateException` không được bắt → HTTP 500; tệ hơn, ảnh chính và ảnh gallery đã bị `DeleteFileAsync` xóa trên đĩa trước đó (L510-519) trong khi bản ghi sản phẩm vẫn còn.

## Severity rationale
Medium: thao tác Admin hợp lệ trên bản ghi hợp lệ trả 500 khó hiểu; đồng thời làm hỏng ảnh của sản phẩm vẫn đang tồn tại (dữ liệu DB trỏ file đã xóa). Không mất bản ghi sản phẩm/đơn hàng nhưng gây lỗi vận hành và dữ liệu hiển thị hỏng.

## Evidence
- [Verified] `TaiNgheVN.Web/Controllers/ProductsController.cs` L499-524 `DeleteConfirmed`: L504-508 chỉ `if (await _repo.HasOrdersAsync(id))`; L510-519 xóa file chính + gallery trên đĩa; L521-522 `_repo.Delete(product); await _repo.SaveChangesAsync();` — không try/catch DB exception.
- [Verified] `TaiNgheVN.Infrastructure/Repositories/ProductRepository.cs` L20-21 `HasOrdersAsync => await _context.OrderItems.AnyAsync(oi => oi.ProductId == productId);` — không xét `PurchaseOrderItems`.
- [Verified] `TaiNgheVN.Infrastructure/Data/AppDbContext.cs` L273-279: `PurchaseOrderItem` → `HasOne(i => i.Product).WithMany().HasForeignKey(i => i.ProductId).OnDelete(DeleteBehavior.Restrict)`.
- [Verified] `AppDbContext.cs` L183-190 `ProductImage` cascade DB; L179 Review cascade; L161 Wishlist cascade — controller tự xóa file gallery trước khi DB cascade xảy ra.

## Expected vs Actual
- Expected: kiểm tra đầy đủ mọi FK Restrict (PurchaseOrderItem; các tham chiếu khác) trước khi xóa file/DB, trả thông báo thân thiện `TempData["Error"]` như trường hợp có đơn hàng; mọi thay đổi file chỉ thực hiện sau khi DB commit (hoặc có rollback/compensation).
- Actual: sản phẩm đã có PurchaseOrderItem → 500; ảnh đã mất khỏi wwwroot dù sản phẩm không bị xóa.

## Failure scenario & impact
1. Admin tạo PO nhập 10 sản phẩm X (`InventoryController`/PurchaseOrderItem), sau đó xóa X dù chưa có đơn bán.
2. `HasOrdersAsync=false` → controller xóa file ảnh chính + gallery; `SaveChangesAsync` ném `DbUpdateException: FOREIGN KEY constraint failed` → 500.
3. Sản phẩm X vẫn trong DB với `ImageUrl` và `ProductImages` trỏ file không tồn tại → vỡ ảnh trên storefront/Admin; log lỗi 500.
4. Lặp lại thao tác vẫn 500 vì không có hướng dẫn.

## Drift dimension
Data integrity (DB restrict vs application guard) + transaction/side-effect ordering.

## Recommended fix
- Mở rộng guard xóa: kiểm tra `PurchaseOrderItems` (và mọi bảng tham chiếu Restrict khác) trong repository/`HasReferencesAsync`, trả lỗi nghiệp vụ rõ ràng.
- Hoặc chuyển FK PO→Product sang `SetNull`/snapshot nếu muốn cho xóa; nhưng phải nhất quán báo cáo tồn kho.
- Chuyển xóa file ra **sau** `SaveChangesAsync` thành công; bọc DB + kiểm tra trong try/catch `DbUpdateException` để trả 200/redirect có thông báo thay vì 500.

## Verification steps
1. Tạo sản phẩm mới, tạo phiếu nhập kho chứa nó (chưa có đơn bán).
2. POST `/Products/Delete/{id}` (Admin): phải nhận thông báo lỗi có kiểm soát (không 500), sản phẩm còn nguyên, file ảnh còn nguyên.
3. Xóa sản phẩm không có PO/đơn → xóa thành công, file bị xóa sau commit.
4. Kiểm tra log/DB sau thao tác lỗi: không có `DbUpdateException` chưa xử lý.

## Links
- Source rules: [[BR-CATALOG-05_admin-product-write-validation]]
- Related: [[ISSUE-CATALOG-011_file-storage-side-effects-before-db-commit]], [[ISSUE-STOCK-002_po-product-level-import-for-variant-product]]
- Canonical duplicate cluster: [[ISSUE-DB-008_product-delete-po-guard-missing]] (QA dedupe)
- [[00-Audit-Dashboard]]

## Fix Verification
- **Status:** fixed (batch wave 17) · **fix_commit:** `fc40654` · **red_commit:** `88c9ec5` · **baseline:** `00cfc9e` (branch `fix/product-delete-fk`) · **integrator HEAD:** `33939b9`.
- **Root cause:** `ProductsController.DeleteConfirmed` chỉ guard `HasOrdersAsync` (OrderItems.ProductId); các FK `Restrict` khác (`PurchaseOrderItems.ProductId/VariantId`, `OrderItems.VariantId` trỏ variant thuộc product) không được kiểm tra → xóa sản phẩm có PO/Restrict ref ném `DbUpdateException` 500 không bắt.
- **Fix tóm tắt:** `IProductRepository`/`ProductRepository` thêm `HasReferencesAsync(productId)` kiểm tra `OrderItems.ProductId`, `PurchaseOrderItems.ProductId`, và `VariantId` (cả `OrderItems`/`PurchaseOrderItems` với variant thuộc product, cover legacy mismatch); `DeleteConfirmed` guard trước khi xóa → hiển thị `TempData` lỗi thân thiện; bắt race `DbUpdateException` FK SQLite (`IsForeignKeyConstraintViolation`) → thông báo lỗi thay vì 500; file deletion sau commit + cache invalidation + cascade (ProductImages/Reviews/Wishlist/Cart/StockLog SetNull) giữ nguyên như CATALOG-011/CATALOG-016; `CompareControllerTests` fake stub +1 method (fixture only).
- **Files changed (5):** `TaiNgheVN.Core/Interfaces/IProductRepository.cs`, `TaiNgheVN.Infrastructure/Repositories/ProductRepository.cs`, `TaiNgheVN.Web/Controllers/ProductsController.cs`, `TaiNgheVN.Tests/CompareControllerTests.cs` (stub fixture), `TaiNgheVN.Tests/AuditFix_ISSUE-CATALOG-010_Tests.cs` (mới).
- **Commands + raw result:**
  - Red `88c9ec5` (chỉ thêm test file) — red rerun độc lập seq 765 → **3 failed / 4 passed** trên baseline (PO ref unhandled 500, FK race); HEAD → 7/7 pass.
  - Targeted `AuditFix_ISSUE_CATALOG_010` (worktree, real SQLite `MigrateAsync`) → Total 7, Passed 7, Failed 0, Skipped 0; related 111/111 pass; branch full `dotnet test TaiNgheVN.sln` → Passed 1038, Failed 0, Skipped 0, Total 1038.
  - Integrator batch wave 17 (seq 770, HEAD `33939b9`): build 0 errors (1 pre-existing CS8602 warning `Edit.cshtml:147`), `Passed: 1065, Failed: 0, Skipped: 0, Total: 1065` (+62); 22 migrations coherent; `has-pending-model-changes` EXIT 0; Web DB 11 applied + 11 pending deploy migrations.
- **Gate confirmations:** prover-med-b PASS (seq 759) · critic-8 PASS (seq 765) · integrator-4 batch wave 17 PASS (seq 770) · coordinator duyệt (seq 771).
- **Residual (non-blocking):** `HasReferencesAsync` dùng nhiều EXISTS query trước delete (bounded, sản phẩm ít); race vẫn có thể xảy ra giữa guard và SaveChanges → được bắt `DbUpdateException` FK SQLite (message bắt theo SQLite text "FOREIGN KEY constraint failed"); FK `Restrict` mới từ DB-007 làm hành vi xóa thay đổi (không cho xóa khi còn ref, trước đây DB-007 chưa có FK); stub interface new method cần fake khác cập nhật nếu thêm; file deletion vẫn best-effort sau commit (CATALOG-011).

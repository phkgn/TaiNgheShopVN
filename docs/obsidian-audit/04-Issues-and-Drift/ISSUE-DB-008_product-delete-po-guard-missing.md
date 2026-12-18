---
id: ISSUE-DB-008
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
  - audit/db
  - db/foreign-keys
  - db/errors
---

# ISSUE-DB-008 — Guard xóa Product bỏ sót PurchaseOrderItems → FK Restrict ném 500

## Summary
`ProductsController.DeleteConfirmed` chỉ chặn xóa khi sản phẩm đã có `OrderItems` (`HasOrdersAsync`). `PurchaseOrderItem.ProductId` có FK `Restrict` nhưng không được kiểm tra; xóa sản phẩm từng nhập kho (chưa bán) sẽ để SQLite FK ném `DbUpdateException` không bắt → 500.

## Severity rationale
Medium: lỗi vận hành admin rõ ràng nhưng chỉ ở thao tác xóa sản phẩm chưa bán; không mất dữ liệu, nhưng trải nghiệm 500 và không có thông báo nghiệp vụ.

## Evidence
- `TaiNgheVN.Web/Controllers/ProductsController.cs:499-524`: kiểm tra `if (await _repo.HasOrdersAsync(id))` `:504-508`, sau đó `_repo.Delete(product); SaveChangesAsync()` `:521-522` không try/catch — [Verified].
- `TaiNgheVN.Infrastructure/Repositories/ProductRepository.cs:20-21`: `HasOrdersAsync` chỉ `_context.OrderItems.AnyAsync(oi => oi.ProductId == productId)` — [Verified].
- `AppDbContext.cs:273-279`: `PurchaseOrderItem` → `Product` `OnDelete(DeleteBehavior.Restrict)`; snapshot `:1060-1092` — [Verified].
- Live DB có 5 `PurchaseOrders`, 9 `PurchaseOrderItems` tham chiếu Product — [Verified].
- `AppDbContext.cs:236-248` UserCartItem/Wishlist/Review/Image cascade theo Product (không chặn) — [Verified].

## Expected vs Actual
- Expected: chặn xóa với thông báo rõ nếu sản phẩm đã có chứng từ nhập kho (hoặc cascade/soft-delete theo chính sách); không trả 500.
- Actual: thử xóa sản phẩm có PurchaseOrderItem → `DbUpdateException` (FOREIGN KEY constraint failed) chưa bắt → trang lỗi 500.

## Failure scenario & impact
Sản phẩm mới nhập PO (chưa phát sinh đơn bán) → admin muốn xóa → `HasOrdersAsync` false → controller xóa file ảnh sản phẩm/gallery trên đĩa trước (`ProductsController.cs:510-519`), rồi `SaveChangesAsync` fail FK Restrict. Hệ quả: DB rollback nhưng **file ảnh đã bị xóa khỏi đĩa** (mất dữ liệu ảnh), admin nhận 500. Đây là domino effect ngoài DB.

## Drift dimension
Cross-layer contract/validation drift (UI cho xóa vs DB Restrict) + Edge cases/errors.

## Recommended fix
- Mở rộng guard: kiểm tra cả `PurchaseOrderItems.AnyAsync(i => i.ProductId == id)` (và Return/RMA nếu cần) trước khi xóa file/DB; thông báo lỗi nghiệp vụ tiếng Việt.
- Đảo thứ tự: chỉ xóa file sau khi `SaveChangesAsync` thành công (hoặc dùng transaction + xóa file best-effort sau commit).
- Bọc `DbUpdateException` để trả thông báo thân thiện.

## Verification steps
1. Tạo PO chứa Product X (chưa có Order); gọi DeleteConfirmed X → nhận thông báo chặn, ảnh còn nguyên, DB còn product.
2. Kiểm tra live: `SELECT COUNT(*) FROM PurchaseOrderItems WHERE ProductId=...` cho sản phẩm bị xóa thử.
3. Test xóa sản phẩm chỉ có cart/wishlist/review → vẫn cascade bình thường.

## Links
- Source rule: [[BR-DB-03_referential-integrity-and-cascade]]
- Liên quan: [[ISSUE-DB-007_variantid-no-fk-orphan-refs]]
- Resolved by: [[ISSUE-CATALOG-010_delete-product-purchaseorder-fk-unhandled]]

> **Resolved by [[ISSUE-CATALOG-010_delete-product-purchaseorder-fk-unhandled]]** — cùng fix `fc40654` (batch wave 17): `HasReferencesAsync` guard toàn bộ FK `Restrict` (OrderItems.ProductId/VariantId, PurchaseOrderItems.ProductId/VariantId) trước khi xóa sản phẩm + bắt race `DbUpdateException` FK SQLite với thông báo thân thiện; xem `## Fix Verification` trong canonical.

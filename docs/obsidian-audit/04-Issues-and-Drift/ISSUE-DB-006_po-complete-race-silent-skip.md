---
id: ISSUE-DB-006
type: issue
severity: High
status: fixed
fixed_at: 2026-12-17
fixed_commit: c13ca35
source_files:
  - TaiNgheVN.Web/Areas/Admin/Controllers/InventoryController.cs
  - TaiNgheVN.Web/Services/StockService.cs
  - TaiNgheVN.Infrastructure/Data/AppDbContext.cs
  - TaiNgheVN.Core/Entities/PurchaseOrder.cs
tags:
  - audit/db
  - db/race
  - db/stock
  - db/transactions
---

# ISSUE-DB-006 — CompletePO không có guard trạng thái atomic và silent-skip dòng nhập sai

## Summary
`InventoryController.CompletePO` đọc PO và kiểm tra `Draft` trước khi mở transaction; không có conditional UPDATE/concurrency token trên `PurchaseOrder`, nên 2 request hoàn tất đồng thời có thể nhập kho 2 lần. Ngoài ra `StockService.ImportFromPOAsync` bỏ qua im lặng item có `VariantId` không tồn tại/không thuộc product, nhưng PO vẫn được đánh `Completed` với `TotalQty` tính cả dòng bị bỏ.

## Severity rationale
High: nhập kho kép làm sai tồn kho/cost; silent skip làm mất hàng nhập thực tế mà không có log/lỗi, ảnh hưởng trực tiếp dữ liệu kho và đối soát nhà cung cấp.

## Evidence
- `Areas/Admin/Controllers/InventoryController.cs:95-113`: load PO `:97`; check `po.Status != Draft` `:99`; `BeginTransactionAsync` `:100`; `ImportFromPOAsync` `:103`; set `Completed`/`CompletedAt` `:104-105`; SaveChanges `:106`; commit `:107` — [Verified].
- Không có `ExecuteUpdate` điều kiện `Status == Draft`; `PurchaseOrder` không có concurrency token (`AppDbContext.cs:265-272`) — [Verified].
- `StockService.cs:167-190`: `if (item.Quantity <= 0) continue;`; `if (p is null) continue;`; với variant: `var v = p.Variants.FirstOrDefault(x => x.Id == item.VariantId); if (v is null) continue;` — không add log/không báo lỗi — [Verified].
- `PurchaseOrderItem.VariantId` là int thường, không FK tới ProductVariant (`AppDbContext.cs:273-279`; snapshot `:1060-1092`) — [Verified].
- So sánh pattern tốt: `Admin/OrdersController.UpdateStatus` dùng conditional `ExecuteUpdate` + transaction (`Areas/Admin/Controllers/OrdersController.cs:112-128`) — [Verified].

## Expected vs Actual
- Expected: chỉ một request Draft→Completed thành công; mọi dòng PO hợp lệ được nhập kho hoặc báo lỗi rõ ràng trước khi commit; variant phải thuộc đúng product.
- Actual: 2 request đều thấy Draft; item variant không hợp lệ bị bỏ qua âm thầm, PO vẫn Completed.

## Failure scenario & impact
- Race: 2 admin bấm "Hoàn tất" cùng lúc; cả hai load PO Draft trước tx; A commit cộng kho +qty + StockLog; B (deferred tx bắt đầu sau) cũng chạy `ImportFromPOAsync` với po tracked Draft → cộng kho/lần 2 + log lần 2, `CompletedAt` ghi đè. Tồn kho ảo, giá vốn/báo cáo sai.
- Silent skip: Admin tạo PO chọn variant đã bị xóa (hoặc request sửa `variantIds` không khớp product); CompletePO thành công, `TotalQty` báo +40 nhưng kho không tăng, không StockLog → mất hàng thực tế, không phát hiện được.

## Drift dimension
Edge cases/data integrity (race, transaction) + Cross-layer contract (PO item variant validation).

## Recommended fix
- Conditional update: `UPDATE PurchaseOrders SET Status=Completed, CompletedAt=... WHERE Id=@id AND Status=Draft`; nếu affected=0 rollback; hoặc thêm concurrency token cho PurchaseOrder.
- Trong `CreatePO` validate `productIds` tồn tại, `variantIds` (nếu >0) thuộc product; thêm FK/index cho `PurchaseOrderItem.VariantId` (hoặc bỏ cột nếu không dùng).
- Trong `ImportFromPOAsync` không silent skip: gom lỗi và throw để rollback toàn bộ transaction; trả thông báo lỗi cụ thể.

## Verification steps
1. Test 2 CompletePO đồng thời (2 DbContext) → chỉ 1 commit; số StockLog Import đúng 1 lần/PO.
2. Test CompletePO với `VariantId` không thuộc product → bị từ chối, PO giữ Draft, kho không đổi.
3. Test PO có 1 dòng hợp lệ + 1 dòng sai → toàn bộ rollback (không nhập nửa vời).

## Links
- Source rule: [[BR-DB-04_transactional-atomicity-multi-write]]
- Liên quan: [[BR-DB-03_referential-integrity-and-cascade]], [[ISSUE-DB-007_variantid-no-fk-orphan-refs]]

## Fix Verification
- **Status:** fixed (wave 3) · **fix commit:** `c13ca35` · **red commit:** `6860148`
- **Files changed (summary):** `TaiNgheVN.Web/Areas/Admin/Controllers/InventoryController.cs` (conditional guard trạng thái PO khi CompletePO, không silent skip), `TaiNgheVN.Web/Services/StockService.cs` (ImportFromPOAsync không bỏ qua dòng lỗi âm thầm), `TaiNgheVN.Tests/AuditFix_ISSUE_DB-006_Tests.cs` (mới).
- **Commands + raw result:**
  - Targeted `AuditFix_ISSUE_DB_006_Tests` → Total 9, Passed 9, Failed 0, Skipped 0.
  - Integrator wave 3 (seq 176, HEAD `4f6b570`): build succeeded 0 errors (1 warning CS8602 có sẵn), `Passed: 369, Failed: 0, Skipped: 0, Total: 369`; same 12 migrations coherent.
- **Gate confirmations:** prover-stock PASS (seq 167) · critic-1 PASS (seq 169) · integrator-test wave 3 PASS (seq 176).
- **Aliases resolved:** [[ISSUE-STOCK-003_po-complete-double-import-race]]. Lưu ý: [[ISSUE-STOCK-013_createpo-line-validation-and-false-summary]] chỉ được cover một phần (line validation qua [[ISSUE-STOCK-002_po-product-level-import-for-variant-product]] + silent-skip qua DB-006); không đánh fixed alias cho STOCK-013.

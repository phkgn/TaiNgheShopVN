---
id: ISSUE-STOCK-011
type: issue
severity: Low
status: fixed
fixed_at: 2026-12-18
fixed_commit: 67de307
source_files:
  - TaiNgheVN.Web/Services/StockService.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/InventoryController.cs
  - TaiNgheVN.Web/Areas/Admin/Views/Inventory/Index.cshtml
tags:
  - audit/stock
  - issue
  - error-handling
  - validation-drift
---

# ISSUE-STOCK-011 — `AdjustAsync` im lặng no-op khi product/variant không hợp lệ; controller vẫn báo "thành công" và ghi AuditLog thành công

## Summary
`StockService.AdjustAsync` `return` im lặng khi không tìm thấy variant thuộc product (`v is null`) hoặc không tìm thấy product (`p is null`), không tạo StockLog. `InventoryController.Adjust` không kiểm tra kết quả, luôn `TempData["Success"] = "Đã điều chỉnh tồn kho + ghi log."` và gọi `_audit.LogAsync(...)` như thể đã cập nhật. Ngoài ra POST tự chế `variantId=0` cho sản phẩm có variant sẽ ghi đè `Product.Stock` lệch tổng variant (UI đã ẩn option này nhưng BE không chặn). [Verified]

## Severity rationale
Low: cần Admin POST dữ liệu không hợp lệ/tự chế (UI chỉ đưa option hợp lệ), hậu quả là audit log sai sự thật + (với crafted variantId=0) lệch invariant tồn kho; không gây lỗi 500 hay leo thang quyền. [Verified]

## Evidence
- `TaiNgheVN.Web/Services/StockService.cs:228-231`: `if (variantId > 0) { var v = await _db.ProductVariants.FirstOrDefaultAsync(x => x.Id == variantId && x.ProductId == productId); if (v is null) return; ... }`
- `:243-246`: `else { var p = await _db.Products.FirstOrDefaultAsync(x => x.Id == productId); if (p is null) return; ... }`
- `TaiNgheVN.Web/Areas/Admin/Controllers/InventoryController.cs:133-141`: check `newStock < 0` → gọi `_stock.AdjustAsync(...)` (không nhận return) → `SaveChangesAsync` → `_audit.LogAsync("Update","Product", productId, ... new { NewStock = newStock ... })` → luôn `TempData["Success"]`.
- UI chỉ render Adjust cho `User.IsInRole("Admin")` và chỉ option variant cho variant product (`Views/Inventory/Index.cshtml:45-61`), nhưng controller không validate lại `variantId=0` với product có variant hay `productId > 0`.
- `AdjustAsync` product-level path (`StockService.cs:243-250`) chỉ set `p.Stock = newStock`, không sync variants → phá invariant BR-STOCK-01; với variant product sẽ bị sync sau ghi đè (mất điều chỉnh). [Verified]

## Expected vs Actual
- **Expected**: Điều chỉnh vào target không tồn tại/không thuộc product → trả lỗi rõ ràng ("Không tìm thấy sản phẩm/biến thể"), không tạo AuditLog, không báo thành công; product có variant mà `variantId=0` → bị từ chối.
- **Actual**: Không có thay đổi DB, không StockLog, nhưng UI báo "Đã điều chỉnh tồn kho + ghi log." và AuditLog ghi Update thành công với `NewStock` mơ hồ; crafted `variantId=0` ghi đè `Product.Stock` lệch tổng variant.

## Failure scenario & impact
1. Variant vừa bị xóa ở tab khác; Admin submit Adjust variant cũ → no-op nhưng vẫn thấy thông báo thành công và AuditLog "Update Product {NewStock}" → tưởng đã điều chỉnh, kiểm kê thực tế vẫn lệch.
2. Admin/script POST `productId=1&variantId=0&newStock=999` cho product có variant → `Product.Stock=999`, variant giữ nguyên; mọi hiển thị dùng `TotalVariantStock` bỏ qua, lần sync sau reset về tổng variant (điều chỉnh 999 mất).
3. AuditLog ghi thao tác không xảy ra → nhiễu truy vết kiểm toán.

## Drift dimension
Error handling / edge cases + validation drift (BE service im lặng vs controller báo thành công) + data integrity (invariant).

## Recommended fix
- Đổi `AdjustAsync` trả `Task<(bool ok, string? error)>` (hoặc throw `InvalidOperationException` có thông điệp) khi không tìm thấy product/variant hoặc target không hợp lệ; controller xử lý lỗi → `TempData["Error"]`, không ghi AuditLog success.
- Trong `AdjustAsync`/controller: nếu product có variant và `variantId <= 0` → reject "Vui lòng chọn biến thể".
- Chỉ ghi AuditLog với giá trị thực sự đã lưu (đọc lại stock sau save hoặc trả old/new từ service).
- Thêm test cho target không tồn tại (hiện test chỉ phủ `newStock < 0`, `SwarmHardeningTests.cs:113-138`).

## Verification steps
1. POST `/Admin/Inventory/Adjust` với `productId=999999&variantId=0&newStock=10` → báo lỗi, không có AuditLog mới.
2. POST với `productId` có variant + `variantId=0` → bị từ chối, `Product.Stock` không đổi.
3. POST variant của product khác → bị từ chối, không báo thành công.

## Links
- [[BR-STOCK-04_manual-stock-adjustment]]
- [[ISSUE-STOCK-001_product-stock-vs-variant-stock-invariant-drift]]
- [[ISSUE-STOCK-004_product-edit-bypasses-stocklog-and-race]]

## Fix Verification
- **Status:** fixed (batch wave 19) · **fix_commit:** `67de307` · **red_commit:** `55c6de4` · **baseline:** `d9bcd63` (branch `fix/stock-adjust`) · **integrator HEAD:** `5cedb7b`.
- **Root cause:** `StockService.AdjustAsync` không trả old/new thực và không ném lỗi khi target không hợp lệ/không có thay đổi (newStock âm, product/variant thiếu/sai, variantId 0 trên product có variants) → `InventoryController.Adjust` âm thầm thành công giả, audit/StockLog sai, không atomic với audit/cache.
- **Fix tóm tắt:** thêm `StockAdjustResult(ProductId, VariantId, OldStock, NewStock, OldProductStock, NewProductStock)`; `AdjustAsync` load Product+Variants một lần, ném `ArgumentOutOfRangeException` khi `newStock<0`, `InvalidOperationException` với message rõ khi product thiếu, variant thiếu/sai product, `variantId<0`, `variantId=0` trên product có variants — không mutate/ghi StockLog trước khi validate; path hợp lệ cập nhật `variant.Stock`, ghi `StockLog` Adjust old/new + product sync log, `SyncStockFromVariants` (`Product.Stock=SUM`), rotate `Product.ConcurrencyStamp`, invalidate cache; `InventoryController.Adjust` chạy transaction `Serializable`, stage audit `AddLog` dùng old/new thực, rollback/clear tracker + `TempData` lỗi khi fail, invalidate cache sau commit; giữ callers.
- **Files changed (3):** `TaiNgheVN.Web/Services/StockService.cs`, `TaiNgheVN.Web/Areas/Admin/Controllers/InventoryController.cs`, `TaiNgheVN.Tests/AuditFix_ISSUE-STOCK-011_Tests.cs` (mới).
- **Commands + raw result:**
  - Red `55c6de4` (chỉ thêm test file) — red proof bởi code inspection: baseline im lặng no-op/false success; HEAD → 15/15 pass.
  - Targeted `AuditFix_ISSUE_STOCK_011` (worktree) → Total 15, Passed 15, Failed 0, Skipped 0; related 128/128 pass; branch full `dotnet test TaiNgheVN.sln` → Passed 1144, Failed 0, Skipped 0, Total 1144; `has-pending-model-changes` EXIT 0.
  - Integrator batch wave 19 (seq 837, HEAD `5cedb7b`): build 0 errors (1 pre-existing CS8602 warning `Edit.cshtml:147`), `Passed: 1223, Failed: 0, Skipped: 0, Total: 1223` (+103); 23 migrations coherent; `has-pending-model-changes` EXIT 0; Web DB 11 applied + 12 pending deploy migrations.
- **Gate confirmations:** prover-med-a PASS (seq 808) · critic-7 PASS (seq 810) · integrator-4 batch wave 19 PASS (seq 837) · coordinator duyệt (seq 838).
- **Residual (non-blocking):** `AdjustAsync` giờ ném exception thay vì no-op (caller ngoài InventoryController phải bắt — các caller hiện có giữ; test phủ); `InventoryController` bắt `InvalidOperationException`/`ArgumentOutOfRange` → TempData; audit rollback cùng transaction; non-relational fallback không tx; cache invalidation sau commit (CATALOG-016); variant product base adjust vẫn reject (DB-002); `Inventory/Index` view hiển thị lỗi qua TempData; test real SQLite `MigrateAsync`; Product Edit/PO/RMA callers dùng `AdjustAsync` đã pass full suite.

---
id: ISSUE-STOCK-002
type: issue
severity: High
status: fixed
fixed_at: 2026-12-17
fixed_commit: 8a6641f
source_files:
  - TaiNgheVN.Web/Areas/Admin/Views/Inventory/CreatePO.cshtml
  - TaiNgheVN.Web/Areas/Admin/Controllers/InventoryController.cs
  - TaiNgheVN.Web/Services/StockService.cs
tags:
  - audit/stock
  - issue
  - data-integrity
  - ssot
---

# ISSUE-STOCK-002 — PO "kho chung" cho sản phẩm có variant: nhập kho vào `Product.Stock` rồi bị sync variant ghi đè, mất số lượng đã nhập

## Summary
Form tạo phiếu nhập (`CreatePO`) render cho **mọi** sản phẩm một dòng option `vid = 0` "(kho chung)", kể cả sản phẩm đang có variant. Khi Admin CompletePO dòng đó, `ImportFromPOAsync` chỉ cộng `Product.Stock` (không đụng variant). Lần bán/hoàn/nhập variant kế tiếp sẽ gán `Product.Stock = SUM(variants.Stock)`, xóa sạch số lượng vừa nhập. [Verified]

## Severity rationale
High: mất dữ liệu tồn kho (hàng nhập NCC bị "bốc hơi") qua thao tác admin hoàn toàn bình thường trên UI, không có cảnh báo hay log sai lệch; ảnh hưởng trực tiếp khả năng bán và đối soát kho. [Verified]

## Evidence
- UI render option product-level cho mọi sản phẩm: `Areas/Admin/Views/Inventory/CreatePO.cshtml:82-91` — vòng `foreach (var v in p.Variants)` thêm dòng variant, sau đó luôn thêm `{ pid, vid: 0, label: "... (kho chung) - kho @p.Stock" }` kể cả khi `p.Variants.Any()`. [Verified]
- `InventoryController.CreatePO` không validate `variantId == 0` chỉ dành cho product không có variant, cũng không validate variant thuộc product: `Areas/Admin/Controllers/InventoryController.cs:61-85`. [Verified]
- `StockService.ImportFromPOAsync`: khi `item.VariantId <= 0` chỉ làm `p.Stock += item.Quantity` và ghi log product-level (`StockService.cs:184-188`), không kiểm tra `p.Variants.Any()`. [Verified]
- Mọi thao tác variant sau đó sync lại product stock từ variants: `StockService.cs:84,118,147,181,205,239`; `CheckoutController.cs:282` gọi `DeductForSaleAsync` → `product.Stock = product.Variants.Sum(x => x.Stock)`. [Verified]
- Hiển thị/card dùng `TotalVariantStock` cho variant product (`_ProductCard.cshtml:14`, `Products/Details.cshtml:49`) → số đã nhập không bao giờ bán được. [Verified]

## Expected vs Actual
- **Expected**: Với product có variant, nhập kho bắt buộc chọn variant (hoặc nhập vào variant "mặc định" có chủ đích và được cộng vào variant stock); tổng product stock sync đúng.
- **Actual**: Chọn "(kho chung)" → CompletePO báo "Đã nhập kho phiếu #id (+N sp)" nhưng chỉ `Product.Stock` tăng tạm thời; variant không tăng; sync kế tiếp reset `Product.Stock` về tổng variant cũ → mất N. [Verified]

## Failure scenario & impact
1. Manager tạo PO cho "Sony WH-1000XM5" chọn "(kho chung)", SL 20, Admin bấm Nhập kho → `Product.Stock` 25→45; tồn variant vẫn 25/10.
2. Một khách mua 1 variant bất kỳ → `DeductForSaleAsync` reload product, set `product.Stock = 34` (chỉ trừ variant), 20 chiếc vừa nhập biến mất khỏi mọi báo cáo/khả năng bán.
3. StockLog có 2 dòng mâu thuẫn (Import +20 product, rồi Sync -20) không giải thích được cho kế toán; `TotalVariantStock` không bao giờ tăng. [Verified]

## Drift dimension
Business logic consistency (variant vs product stock) + edge/data integrity + SSOT.

## Recommended fix
- `CreatePO.cshtml`: chỉ render option `vid = 0` khi `!p.Variants.Any()`.
- Server-side `InventoryController.CreatePO`/`ImportFromPOAsync`: nếu product có variant và `VariantId <= 0` → reject dòng (TempData Error) hoặc map vào variant cụ thể; validate variant thuộc product.
- Thêm guard phòng thủ trong `ImportFromPOAsync`: product có variant + `VariantId <= 0` → throw/return lỗi thay vì cộng product stock.
- Viết test hồi quy: tạo PO product-level cho variant product → phải bị từ chối; CompletePO không làm lệch tổng variant.

## Verification steps
1. Mở `/Admin/Inventory/CreatePO` → option "(kho chung)" không xuất hiện cho product có variant.
2. POST thủ công `variantIds[0]=0` cho product có variant → trả lỗi, không tạo/không nhập kho.
3. Tạo PO variant thật, CompletePO → `SUM(variants.Stock)` tăng đúng SL; sau 1 đơn bán, `Product.Stock == SUM(variants.Stock)`.

## Links
- [[BR-STOCK-03_purchase-order-import]]
- [[BR-STOCK-01_stock-deduction-and-availability]]
- [[ISSUE-STOCK-001_product-stock-vs-variant-stock-invariant-drift]]
- [[ISSUE-STOCK-013_createpo-line-validation-and-false-summary]]

## Fix Verification
- **Status:** fixed (wave 2) · **fix commit:** `8a6641f` (rework, nối tiếp `39a2b46`) · **red commit:** `c9fab89` · **branch:** `fix/stock-po-variant`
- **Reject → rework:** critic-2 reject lần đầu (seq 134) → worker rework (`8a6641f`, Program.cs seed POs dùng `Include(Variants)`) → prover-stock PASS lại (seq 147) → critic-2 PASS (seq 149).
- **Files changed (summary):** `TaiNgheVN.Web/Services/StockService.cs` (guard product-level import cho sản phẩm có variant), `TaiNgheVN.Web/Areas/Admin/Controllers/InventoryController.cs` (validate dòng PO), `TaiNgheVN.Web/Areas/Admin/Views/Inventory/CreatePO.cshtml` (ẩn option kho chung khi có variant), `PurchaseOrderLineOption.cs`, `TaiNgheVN.Infrastructure/Data/DemoDataSeeder.cs`, `TaiNgheVN.Web/Program.cs`, `TaiNgheVN.Tests/AuditFix_ISSUE-STOCK-002_Tests.cs` (mới).
- **Commands + raw result:**
  - Targeted `AuditFix_ISSUE_STOCK_002_Tests` → Total 14, Passed 14, Failed 0, Skipped 0.
  - Integrator wave 2 (seq 153, HEAD `277355a`): build succeeded 0 errors (1 warning CS8602 có sẵn), `Passed: 326, Failed: 0, Skipped: 0, Total: 326`; 12 migrations coherent.
- **Gate confirmations:** prover-stock PASS (seq 147) · critic-2 PASS (seq 149, sau reject seq 134) · integrator-test wave 2 PASS (seq 153).
- **Aliases resolved:** none.

---
id: ISSUE-STOCK-006
type: issue
severity: Medium
status: fixed
fixed_at: 2026-12-18
fixed_commit: 198ccc7
source_files:
  - TaiNgheVN.Web/Services/StockService.cs
  - TaiNgheVN.Tests/SwarmHardeningTests.cs
  - TaiNgheVN.Web/Controllers/ProductsController.cs
tags:
  - audit/stock
  - issue
  - data-integrity
---

# ISSUE-STOCK-006 — Fallback "variant đã xóa" cộng vào `Product.Stock` của sản phẩm còn variant khác → phá invariant và mất số lượng hoàn ở lần sync kế tiếp

## Summary
`ReturnOnCancelAsync` và `ReturnItemsAsync` khi `VariantId > 0` nhưng variant không còn tồn tại sẽ cộng `oi.Quantity` vào `Product.Stock` (comment: "để không mất tồn kho"). Với sản phẩm vẫn còn variant khác, product này không bán được theo product-level và lần sync variant kế tiếp (`Product.Stock = SUM(variants)`) sẽ xóa số đã cộng → thực tế vẫn **mất tồn kho** và tạm thời làm lệch dữ liệu. [Verified]

## Severity rationale
Medium: chỉ xảy ra khi variant bị xóa trong khi còn đơn Pending/Confirmed/Processing cần hủy hoặc RMA đã giao, nhưng xóa variant là thao tác có sẵn trên Products/Edit nên khả thi; hậu quả mất hàng hoàn + sai báo cáo kho. [Verified]

## Evidence
- `TaiNgheVN.Web/Services/StockService.cs:139-156` (`ReturnOnCancelAsync`): `if (v is not null) { ... p.Stock = p.Variants.Sum(x => x.Stock); ... } else { // Variant đã bị xóa: vẫn hoàn số lượng vào p.Stock ... p.Stock += oi.Quantity; AddLog(... "variant #... đã xóa"); }`. [Verified]
- `TaiNgheVN.Web/Services/StockService.cs:197-213` (`ReturnItemsAsync`): cùng logic fallback `p.Stock += qty`. [Verified]
- Variant có thể bị xóa tự do qua `ProductsController.Edit` (`TaiNgheVN.Web/Controllers/ProductsController.cs:403-407` `_db.ProductVariants.RemoveRange(toDelete)`), không chặn theo đơn hàng/RMA đang mở (chỉ Product có đơn bị chặn xóa). [Verified]
- Lần sync kế tiếp luôn ghi đè `Product.Stock = product.Variants.Sum(x => x.Stock)` trong `DeductForSaleAsync` (`StockService.cs:84,118`), `ImportFromPOAsync:181`, `ReturnItemsAsync:205`, `AdjustAsync:239`. → phần cộng thêm biến mất. [Verified]
- Test duy nhất cho fallback (`TaiNgheVN.Tests/SwarmHardeningTests.cs:140-186`) tạo Product **không có variant nào** (`Stock = 4`, `deletedVariantId = 9999`) → không bao phủ tình huống product còn variant khác; test đang "chứng minh" hành vi chỉ đúng cho product không variant. [Verified]
- Hiển thị/khả dụng: storefront variant product hiển thị `TotalVariantStock` (`Views/Shared/_ProductCard.cshtml:14`, `Products/Details.cshtml:49`) và checkout chặn thiếu variant (`CheckoutController.cs:212-213`) → hàng cộng vào `Product.Stock` không thể bán. [Verified]

## Expected vs Actual
- **Expected**: Khi variant bị xóa, hoàn hàng vào một đích còn bán được/đối soát được: chặn xóa variant đang có đơn/RMA chưa đóng, hoặc ghi nhận kho "lost/discarded" rõ ràng (stock log riêng, không giả vờ là tồn bán được), hoặc giữ tồn một cách không bị sync ghi đè + cảnh báo admin.
- **Actual**: Cộng vào `Product.Stock` → hiển thị lệch tạm thời, lần sync sau ghi đè mất số đã hoàn; StockLog ghi CancelReturn +qty trên product nhưng tổng thực tế không tăng. [Verified]

## Failure scenario & impact
1. Product X có variant A (10), B (10). Khách đặt 2 A (Pending/Confirmed) → A=8, Product.Stock=18.
2. Admin xóa variant A trong Edit (hoặc variant A "đã xóa" do dữ liệu cũ) → product còn variant B=10; Product.Stock được sync = 10 khi save Edit? Edit sync theo posted (chỉ B) → 10. Hủy đơn 2 A → fallback cộng 2 vào Product.Stock = 12 (trong khi B=10).
3. Khách mua 1 B → Deduct variant B → Product.Stock = SUM = 9. Hai chiếc hoàn từ đơn hủy biến mất khỏi mọi con số/khả năng bán. [Verified logic]
4. Tương tự với duyệt RMA sau khi variant bị xóa. Kiểm kê thấy lệch 2 chiếc, log lại ghi đã hoàn 2 → mất khả năng truy vết. [Verified]

## Drift dimension
Edge cases/data integrity + SSOT (invariant product vs variant) + audit trail (log ghi hoàn nhưng tồn thực không tăng).

## Recommended fix
- Chặn xóa variant nếu còn đơn `Pending/Confirmed/Processing` hoặc ReturnRequest chưa `Completed/Rejected` tham chiếu variant; hoặc soft-delete variant (`IsDeleted`) thay vì remove cứng để restock vẫn cộng đúng chỗ.
- Nếu vẫn phải remove cứng: không cộng vào `Product.Stock` khi product còn variant; thay vào đó tạo `StockLog` với `VariantId = null`, `ReferenceId`/`Note` rõ "variant deleted — adjust/ghost stock", và ghi vào một kho riêng/Adjust riêng cần Admin xử lý; hoặc đưa số lượng vào variant fallback còn tồn tại (có chủ đích, log rõ).
- Cập nhật test `SwarmHardeningTests` thêm case product còn variant khác và assert `Product.Stock == SUM(variants)` sau sync.

## Verification steps
1. Unit test: product có variant A, B; order item variant A bị xóa; gọi `ReturnOnCancelAsync` → sau đó gọi 1 lần `DeductForSaleAsync` cho B → `Product.Stock` phải phản ánh đúng tổng tồn có thể bán (không mất 2), và `StockLog` không ghi hoàn vào product rồi bị xóa dấu.
2. Thử xóa variant đang có đơn Pending trong Edit → bị chặn kèm thông báo.
3. Kiểm kê: tổng StockLog CancelReturn khớp với tồn tăng thực tế (trừ Adjust ghi nhận hàng ghost).

## Links
- [[BR-STOCK-02_restock-on-cancel-and-return]]
- [[BR-STOCK-01_stock-deduction-and-availability]]
- [[ISSUE-STOCK-001_product-stock-vs-variant-stock-invariant-drift]]
- [[ISSUE-STOCK-004_product-edit-bypasses-stocklog-and-race]]
- Resolved by: [[ISSUE-DB-007_variantid-no-fk-orphan-refs]], [[ISSUE-DB-002_stock-dual-source-of-truth-drift]]

## Fix Verification (resolved by DB-007 + DB-002)
- **Status:** fixed (alias resolved; batch wave 12-14) · **fixed_commit:** `198ccc7` · resolved cùng [[ISSUE-DB-007_variantid-no-fk-orphan-refs]] (fix `a8d578c` → `f4d2bb4` → `198ccc7`, batch wave 12-14) và [[ISSUE-DB-002_stock-dual-source-of-truth-drift]] (wave 7D, `a7717b1`).
- **Cách đóng root:**
  - DB-007 biến `OrderItem.VariantId`/`PurchaseOrderItem.VariantId` thành `int?` + 2 migration `20261218092037_MakeVariantIdsNullable` (cleanup ref `<=0`/dangling/mismatched → NULL, giữ rows/`VariantInfo`) + `20261218092059_AddVariantForeignKeys` (FK `Restrict`); `ProductsController.Edit` chặn xóa variant đang được đơn/PO tham chiếu trước mọi mutation (validation error) → không còn đường xóa cứng variant đang có đơn mở/RMA; variant đã xóa legacy được chuẩn hóa NULL thay vì trỏ id mồ côi (prover seq 597/611/629, critic seq 620/635, targeted 13/13, branch full 785/785).
  - DB-002 (`a7717b1`): `ReturnOnCancelAsync`/`ReturnItemsAsync` khi variant không còn tồn tại mà sản phẩm còn variant khác thì **không** cộng `p.Stock` nữa; giữ invariant `Product.Stock == SUM(variants)` và ghi `StockLog` ChangeQty=0 kèm note "không áp dụng restock" (thay vì cộng rồi bị sync ghi đè); variant product không còn add product-level (deduct/Adjust product-level bị reject).
- **Commands + raw result:** xem chi tiết `## Fix Verification` của [[ISSUE-DB-007_variantid-no-fk-orphan-refs]] (targeted 13/13, branch full 785/785, integrator batch seq 656 HEAD `04abf31` 923/923, 21 migrations coherent, has-pending EXIT 0) và [[ISSUE-DB-002_stock-dual-source-of-truth-drift]] (targeted 9/9, related 64/64, integrator wave 7D seq 400).
- **Gate confirmations (canonical liên quan):** DB-007 prover-med-a final recheck seq 629, critic-7 final pass seq 635, integrator batch seq 656, coordinator seq 657; DB-002 prover-dbssot recheck seq 396, critic-8 seq 398, integrator wave 7D seq 400, coordinator seq 401.
- **Residual (non-blocking):** deleted-variant return/cancel khi sản phẩm còn variant giờ **không restock** số lượng (log ChangeQty=0, cần Admin Adjust nếu muốn nhập lại — business choice fail-safe); `OrderItem` legacy `VariantId=null` + `VariantInfo` snapshot không reorder tự động (skip); FK `Restrict` yêu cầu cleanup/xóa tham chiếu trước khi xóa cứng variant (Edit guard chặn sớm UI); cleanup migration không khôi phục được variant đã xóa (chỉ giữ snapshot `VariantInfo`).
